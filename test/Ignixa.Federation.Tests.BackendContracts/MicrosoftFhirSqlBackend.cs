using System.Diagnostics.CodeAnalysis;
using DotNet.Testcontainers.Containers;

namespace Ignixa.Federation.Tests.BackendContracts;

/// <summary>
/// One real Microsoft FHIR Server R4 on SQL Server, started in a private Docker network for the
/// lifetime of this object. Only the FHIR port is published, and only on the loopback interface
/// with a Docker-assigned port. SQL Server is reachable only from the FHIR container.
/// </summary>
internal sealed class MicrosoftFhirSqlBackend : IAsyncDisposable
{
    private static readonly TimeSpan StartupBudget = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan ServerReadyBudget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SeedSearchableBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly FhirSqlContainers _containers = new("fhir-backend-contract");

    private MicrosoftFhirSqlBackend()
    {
    }

    /// <summary>The base the test client uses against the backend, with a trailing slash.</summary>
    public string LocalBaseUrl { get; private set; } = string.Empty;

    public BackendHttpClient Client { get; private set; } = null!;
    public string SoftwareIdentity { get; private set; } = string.Empty;

    /// <summary>
    /// Starts SQL Server and the FHIR server, seeds <paramref name="seed"/>, and returns only after the
    /// seeded resources are searchable. Anything started before a failure is removed again.
    /// </summary>
    /// <exception cref="BackendEvidenceException">Docker is unavailable, startup or seeding failed or timed out.</exception>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The fixture owns the returned backend; failure invokes bounded cleanup and reports its outcome.")]
    public static async Task<MicrosoftFhirSqlBackend> StartAsync(BackendSeed seed, CancellationToken cancellationToken)
    {
        var backend = new MicrosoftFhirSqlBackend();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(StartupBudget);
        try
        {
            await backend.StartCoreAsync(seed, budget.Token);
            return backend;
        }
        catch (Exception e)
        {
            // Docker exceptions can include configuration. Never forward the original exception.
            BackendEvidenceException failure = e switch
            {
                BackendEvidenceException evidence => evidence,
                OperationCanceledException => new(
                    BackendFailureKind.Startup, "startup exceeded its deadline or was cancelled."),
                _ => new(BackendFailureKind.Startup, $"initializing the backend failed ({e.GetType().Name})."),
            };
            backend.Client?.Dispose();
            string[] details = await backend._containers.ReportAndRemoveAsync();
            if (details.Length > 0)
            {
                throw new BackendEvidenceException(failure.Kind, $"{failure.Detail} {string.Join(" ", details)}");
            }

            throw failure;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        await _containers.DisposeAsync();
    }

    private async Task StartCoreAsync(BackendSeed seed, CancellationToken cancellationToken)
    {
        await _containers.StartSqlAsync(cancellationToken);
        IContainer server = await _containers.StartServerAsync(
            "FHIR", MicrosoftFhirServerImage.Image, MicrosoftFhirServerImage.Port, MicrosoftFhirServerImage.Environment(_containers.SqlPassword), [], cancellationToken);

        LocalBaseUrl = $"http://127.0.0.1:{server.GetMappedPublicPort(MicrosoftFhirServerImage.Port)}/";
        Client = new BackendHttpClient(new Uri(LocalBaseUrl));

        SoftwareIdentity = await WaitForMetadataAsync(server, cancellationToken);
        await SeedAsync(seed, cancellationToken);
        await WaitForSeedSearchableAsync(
            (query, ct) => Client.SearchAsync(seed.ResourceType, query, ct),
            seed.ResourceType,
            seed.Ids,
            SeedSearchableBudget,
            cancellationToken);
    }

    private async Task<string> WaitForMetadataAsync(IContainer server, CancellationToken cancellationToken)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(ServerReadyBudget);
        string probeUrl = $"{LocalBaseUrl}metadata";
        string lastFailure = "no probe completed.";
        try
        {
            while (true)
            {
                if (server.State != TestcontainersStates.Running)
                {
                    throw new BackendEvidenceException(
                        BackendFailureKind.Startup,
                        $"the FHIR container stopped before {probeUrl} was ready (state {server.State}). Last probe: {lastFailure}");
                }

                try
                {
                    return await Client.GetSoftwareIdentityAsync(phase.Token);
                }
                catch (BackendEvidenceException e) when (e.Kind == BackendFailureKind.Startup)
                {
                    lastFailure = e.Detail;
                }

                await Task.Delay(PollInterval, phase.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BackendEvidenceException(
                BackendFailureKind.Startup,
                $"{probeUrl} was not ready within {ServerReadyBudget.TotalMinutes:0} minutes. Last probe: {lastFailure}");
        }
    }

    private async Task SeedAsync(BackendSeed seed, CancellationToken cancellationToken)
    {
        foreach (SeedResource resource in seed.Resources(LocalBaseUrl))
        {
            await Client.PutAsync(resource, cancellationToken);
            if (seed.WriteSpacing > TimeSpan.Zero)
            {
                await Task.Delay(seed.WriteSpacing, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Metadata alone says nothing about the search index. This polls an <c>_id</c> search until every
    /// seeded resource is returned, so a later missing id or total is a contract result and not lag.
    /// It never uses a count query to gate readiness.
    /// </summary>
    internal static async Task WaitForSeedSearchableAsync(
        Func<string, CancellationToken, Task<SearchsetEvidence>> search,
        string resourceType,
        IReadOnlyCollection<string> seededIds,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        string query = $"_id={string.Join(',', seededIds)}";
        string[] expected = [.. seededIds.Order(StringComparer.Ordinal)];

        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(budget);
        string lastObservation = "no search attempt completed";
        try
        {
            while (true)
            {
                try
                {
                    SearchsetEvidence found = await search(query, phase.Token);
                    if (found.MatchIds.SequenceEqual(expected))
                    {
                        return;
                    }

                    int seededCount = expected.Intersect(found.MatchIds, StringComparer.Ordinal).Count();
                    lastObservation = $"complete search page contained {seededCount} of {expected.Length} seeded {resourceType}s ({found.MatchIds.Count} total matches)";
                }
                catch (BackendEvidenceException e) when (e.Kind == BackendFailureKind.IncompleteSearch)
                {
                    lastObservation = $"incomplete search response: {e.Detail}";
                }

                await Task.Delay(PollInterval, phase.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BackendEvidenceException(
                BackendFailureKind.IncompleteSearch,
                $"seed search did not return the expected page within {budget.TotalSeconds:0} seconds. Last observation: {lastObservation}. No contract can be judged.");
        }
    }
}
