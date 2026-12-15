using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Containers;
using Ignixa.Federation.Tests.BackendContracts;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// One scenario's shard owners as real containers on one private SQL Server: Ignixa as <c>east</c>, Microsoft FHIR
/// Server as <c>west</c>, and, for the unique-id corpus, a second Ignixa as the oracle server. Each serves HTTPS with the
/// run's certificate on a loopback port. The scenario's seeds are written, read back and searchable before this returns.
/// </summary>
[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Released through OracleReleases, which attempts every release independently.")]
internal sealed class OracleShards : IAsyncDisposable
{
    private static readonly TimeSpan ServerReadyBudget = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan SeedSearchableBudget = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly FhirSqlContainers _containers = new("fhir-container-oracle");
    private readonly Dictionary<string, string> _bases = new(StringComparer.Ordinal);

    private OracleShards(OracleCertificate certificate) => Http = new ShardHttp(certificate.Trust);

    public ShardHttp Http { get; }

    /// <summary>Gets each shard owner's base, without a trailing slash: <c>east</c> (Ignixa tenant 1) and <c>west</c>.</summary>
    public IReadOnlyDictionary<string, string> Bases => _bases;

    /// <summary>Gets the unique-id oracle server's base, or null when the scenario has none.</summary>
    public string? OracleBase { get; private set; }

    /// <exception cref="BackendEvidenceException">A container did not start, become ready, or take its seeds.</exception>
    public static async Task<OracleShards> StartAsync(
        OracleScenario scenario, OracleSeedSet seeds, OracleSeedSet? oracleSeeds, OracleCertificate certificate, CancellationToken cancellationToken)
    {
        var shards = new OracleShards(certificate);
        try
        {
            await shards.StartCoreAsync(seeds, oracleSeeds, certificate, cancellationToken);
            return shards;
        }
        catch (Exception e)
        {
            // Docker exceptions can include configuration; only the harness's own messages are forwarded.
            string detail = e switch
            {
                BackendEvidenceException evidence => evidence.Message,
                InvalidOperationException harness => harness.Message,
                OperationCanceledException => "startup exceeded its deadline or was cancelled.",
                _ => $"starting the {scenario.Name} scenario failed ({e.GetType().Name}).",
            };
            shards.Http.Dispose();
            string[] details = await shards._containers.ReportAndRemoveAsync();
            throw new BackendEvidenceException(BackendFailureKind.Startup, $"{detail} {string.Join(" ", details)}".TrimEnd());
        }
    }

    /// <summary>Writes every container's log tail to standard error, for a failure found after startup.</summary>
    public Task WriteLogsAsync() => _containers.WriteLogsAsync();

    public async ValueTask DisposeAsync() =>
        await OracleReleases.ReleaseAllAsync(
            null,
            () =>
            {
                Http.Dispose();
                return ValueTask.CompletedTask;
            },
            () => _containers.DisposeAsync());

    private async Task StartCoreAsync(OracleSeedSet seeds, OracleSeedSet? oracleSeeds, OracleCertificate certificate, CancellationToken cancellationToken)
    {
        IReadOnlyList<(byte[] Content, string Path)> files = [(certificate.Pfx, OracleCertificate.ContainerPath)];
        await _containers.StartSqlAsync(cancellationToken);

        Dictionary<string, string> microsoft = MicrosoftFhirServerImage.Environment(_containers.SqlPassword, scheme: "https");
        foreach ((string key, string value) in certificate.KestrelEnvironment())
        {
            microsoft[key] = value;
        }

        IContainer west = await _containers.StartServerAsync(
            "Microsoft FHIR west", MicrosoftFhirServerImage.Image, MicrosoftFhirServerImage.Port, microsoft, files, cancellationToken);
        IContainer east = await _containers.StartServerAsync(
            "Ignixa east",
            IgnixaFhirServerImage.Image,
            IgnixaFhirServerImage.Port,
            IgnixaFhirServerImage.Environment(_containers.SqlPassword, "IgnixaEast", certificate.KestrelEnvironment()),
            files,
            cancellationToken);
        IContainer? oracle = oracleSeeds is null
            ? null
            : await _containers.StartServerAsync(
                "Ignixa oracle",
                IgnixaFhirServerImage.Image,
                IgnixaFhirServerImage.Port,
                IgnixaFhirServerImage.Environment(_containers.SqlPassword, "IgnixaOracle", certificate.KestrelEnvironment()),
                files,
                cancellationToken);

        _bases["east"] = $"https://127.0.0.1:{east.GetMappedPublicPort(IgnixaFhirServerImage.Port)}{IgnixaFhirServerImage.TenantPath}";
        _bases["west"] = $"https://127.0.0.1:{west.GetMappedPublicPort(MicrosoftFhirServerImage.Port)}";
        OracleBase = oracle is null ? null : $"https://127.0.0.1:{oracle.GetMappedPublicPort(IgnixaFhirServerImage.Port)}{IgnixaFhirServerImage.TenantPath}";

        List<Task> ready = [WaitForMetadataAsync("east", east, _bases["east"], cancellationToken), WaitForMetadataAsync("west", west, _bases["west"], cancellationToken)];
        if (oracle is not null)
        {
            ready.Add(WaitForMetadataAsync("oracle", oracle, OracleBase!, cancellationToken));
        }

        await Task.WhenAll(ready);

        await SeedAsync(seeds, _bases, cancellationToken);
        if (oracleSeeds is not null)
        {
            await SeedAsync(oracleSeeds, new Dictionary<string, string> { ["oracle"] = OracleBase! }, cancellationToken);
        }
    }

    // Polls metadata until the server answers an R4 capability statement, then logs its software block, so a pin mismatch
    // is visible in the job log before any admission.
    private async Task WaitForMetadataAsync(string owner, IContainer container, string baseUrl, CancellationToken cancellationToken)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(ServerReadyBudget);
        string last = "no probe completed";
        try
        {
            while (true)
            {
                if (container.State != TestcontainersStates.Running)
                {
                    throw new InvalidOperationException($"The {owner} container stopped before its metadata was ready (last probe: {last}).");
                }

                try
                {
                    (HttpStatusCode status, JsonNode? body) = await Http.GetAsync($"{baseUrl}/metadata", phase.Token);
                    if (status == HttpStatusCode.OK && (string?)body?["resourceType"] == "CapabilityStatement")
                    {
                        Console.WriteLine($"[container-oracle] {owner} /metadata software: {body!["software"]?.ToJsonString() ?? "none"}; fhirVersion: {(string?)body["fhirVersion"] ?? "none"}");
                        return;
                    }

                    last = $"HTTP {(int)status}";
                }
                catch (HttpRequestException e)
                {
                    last = e.GetType().Name;
                }

                await Task.Delay(PollInterval, phase.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The {owner} metadata was not ready within {ServerReadyBudget.TotalMinutes:0} minutes (last probe: {last}).");
        }
    }

    // Writes the seeds in plan order, reads every resource back as written, then waits until an _id search finds them all.
    private async Task SeedAsync(OracleSeedSet seeds, Dictionary<string, string> bases, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Owner, JsonObject Resource)> plan = seeds.PutOrder(bases);
        foreach ((string owner, JsonObject resource) in plan)
        {
            await Http.PutAsync(bases[owner], resource, cancellationToken);
        }

        foreach ((string owner, JsonObject resource) in plan)
        {
            string key = $"{resource["resourceType"]}/{resource["id"]}";
            (HttpStatusCode status, JsonNode? stored) = await Http.GetAsync($"{bases[owner]}/{key}", cancellationToken);
            bool same = status == HttpStatusCode.OK && ((string?)resource["resourceType"] == "Observation"
                ? (string?)stored?["subject"]?["reference"] == (string?)resource["subject"]?["reference"]
                : Names(stored).SequenceEqual(Names(resource)));
            if (!same)
            {
                throw new InvalidOperationException($"{owner} {key} does not read back as written (HTTP {(int)status}).");
            }
        }

        foreach (IGrouping<(string Owner, string Type), string> ids in plan.GroupBy(put => (put.Owner, Type: (string)put.Resource["resourceType"]!), put => (string)put.Resource["id"]!))
        {
            await WaitForSearchableAsync(bases[ids.Key.Owner], ids.Key.Owner, ids.Key.Type, [.. ids], cancellationToken);
        }
    }

    // Each name's family and given names, as start.py's verify compares them; servers may add other elements.
    private static IEnumerable<string> Names(JsonNode? patient) =>
        (patient?["name"] as JsonArray ?? []).Select(name => $"{(string?)name?["family"]}|{string.Join(',', (name?["given"] as JsonArray ?? []).Select(given => (string?)given))}");

    private async Task WaitForSearchableAsync(string baseUrl, string owner, string type, string[] ids, CancellationToken cancellationToken)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(SeedSearchableBudget);
        string last = "no search completed";
        try
        {
            while (true)
            {
                try
                {
                    IReadOnlyList<JsonNode> pages = await Http.SearchAllAsync(baseUrl, $"{type}?_id={string.Join(',', ids)}&_count=100", phase.Token);
                    string[] found = [.. pages.SelectMany(page => page["entry"] as JsonArray ?? []).Select(entry => (string?)entry?["resource"]?["id"]).OfType<string>().Order(StringComparer.Ordinal)];
                    if (found.SequenceEqual(ids.Order(StringComparer.Ordinal)))
                    {
                        return;
                    }

                    last = $"{found.Length} of {ids.Length} found";
                }
                catch (InvalidOperationException e)
                {
                    last = e.Message;
                }

                await Task.Delay(PollInterval, phase.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{owner}'s seeded {type}s were not searchable within {SeedSearchableBudget.TotalMinutes:0} minutes ({last}).");
        }
    }
}
