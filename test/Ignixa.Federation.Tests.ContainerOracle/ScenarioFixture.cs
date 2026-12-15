using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// One scenario's run: its containers seeded, the stock gateway over them (and a second one listing the subject path as
/// Passthrough) ready, or observed staying cold when the seeds admit nothing, and its cases planned against the real bases.
/// The expected admission is derived from the seeds and the pinned images' include declarations before anything starts. A
/// run that cannot start fails every test in the class; nothing is skipped.
/// </summary>
[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Released through OracleReleases, which attempts every release independently.")]
public abstract class ScenarioFixture : IAsyncLifetime
{
    private static readonly TimeSpan ShardBudget = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan GatewayReadyBudget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ColdObservation = TimeSpan.FromSeconds(90);

    private readonly OracleCertificate _certificate = OracleCertificate.Create();
    private OracleShards? _shards;
    private OracleGateway? _gateway;
    private OracleGateway? _passthroughGateway;

    private protected ScenarioFixture(OracleScenario scenario)
    {
        Scenario = scenario;
        Seeds = scenario.LoadSeeds();
        Verdict = ExpectedAdmission.ForDeployment(Seeds, PinnedImageCapabilities.DeploymentQualifies());
    }

    internal OracleScenario Scenario { get; }

    internal OracleSeedSet Seeds { get; }

    /// <summary>Gets the admission derived from the seeds, never from the gateway.</summary>
    internal AdmissionVerdict Verdict { get; }

    internal OracleShards Shards => _shards ?? throw new InvalidOperationException("The scenario did not start.");

    internal OracleGateway Gateway => _gateway ?? throw new InvalidOperationException("The scenario did not start.");

    internal OracleGateway PassthroughGateway => _passthroughGateway ?? throw new InvalidOperationException("The scenario did not start.");

    internal IReadOnlyList<OracleCase> Plan { get; private set; } = [];

    /// <summary>Gets the case ids a scenario plans; they do not depend on the bases or the derived admission.</summary>
    internal static TheoryData<string> CaseIds(OracleScenario scenario)
    {
        OracleSeedSet seeds = scenario.LoadSeeds();
        var placeholders = new OracleBases(
            new Dictionary<string, string> { ["east"] = "https://127.0.0.1:1/tenant/1", ["west"] = "https://127.0.0.1:2" },
            "https://127.0.0.1:3/tenant/1");
        return [.. OracleCasePlan.For(scenario, seeds, ExpectedAdmission.ForDeployment(seeds, PinnedImageCapabilities.DeploymentQualifies()), placeholders).Select(c => c.Id)];
    }

    public async ValueTask InitializeAsync()
    {
        Console.WriteLine($"[container-oracle] {Scenario.Name}: admission derived from the seeds is {Verdict.State} ({Verdict.Reason}).");
        try
        {
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                budget.CancelAfter(ShardBudget);
                _shards = await OracleShards.StartAsync(Scenario, Seeds, Scenario.LoadOracleSeeds(), _certificate, budget.Token);
            }

            Plan = OracleCasePlan.For(Scenario, Seeds, Verdict, new OracleBases(Shards.Bases, Shards.OracleBase));
            _gateway = OracleGateway.Start(Shards.Bases, _certificate.Trust, passthrough: false);
            _passthroughGateway = OracleGateway.Start(Shards.Bases, _certificate.Trust, passthrough: true);
            await Task.WhenAll(
                Settle(Gateway, TestContext.Current.CancellationToken),
                Settle(PassthroughGateway, TestContext.Current.CancellationToken));
        }
        catch (Exception startup)
        {
            // The containers' log tails explain a gateway that never became ready. Writing them and every release are each
            // attempted, whether or not the runner disposes a fixture whose initialization failed, and any of their
            // failures is reported with the startup failure.
            await OracleReleases.ReleaseAllAsync(
                startup,
                [() => _shards is { } shards ? new ValueTask(shards.WriteLogsAsync()) : ValueTask.CompletedTask, .. Releases()]);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await OracleReleases.ReleaseAllAsync(null, Releases());
        GC.SuppressFinalize(this);
    }

    internal OracleCase Case(string id) => Plan.Single(c => c.Id == id);

    // Each owned resource's release, each taking what it releases so a second disposal releases nothing again.
    private Func<ValueTask>[] Releases() =>
    [
        () =>
        {
            Interlocked.Exchange(ref _gateway, null)?.Dispose();
            return ValueTask.CompletedTask;
        },
        () =>
        {
            Interlocked.Exchange(ref _passthroughGateway, null)?.Dispose();
            return ValueTask.CompletedTask;
        },
        async () =>
        {
            if (Interlocked.Exchange(ref _shards, null) is { } shards)
            {
                await shards.DisposeAsync();
            }
        },
        () =>
        {
            _certificate.Dispose();
            return ValueTask.CompletedTask;
        },
    ];

    // A host expected to admit something must become ready; one expected to admit nothing must probe the first owner whose
    // seeds refuse it (fewer than two Patients, in shard order) and stay cold.
    private Task Settle(OracleGateway gateway, CancellationToken cancellationToken) =>
        Verdict.State == OracleAdmission.Cold
            ? gateway.StayColdAsync(
                ColdObservation,
                Shards.Bases.Keys.Order(StringComparer.Ordinal).First(owner => Seeds.Owners[owner].Count(r => r.Type == "Patient") < 2),
                cancellationToken)
            : gateway.WaitReadyAsync(GatewayReadyBudget, cancellationToken);

    /// <summary>A Passthrough federation's answer: each shard runs the search natively, every page, and the matches are merged.</summary>
    internal async Task<IReadOnlyList<JsonNode>> EmulatedPassthroughAsync(string query, CancellationToken cancellationToken)
    {
        var shards = new List<(string Owner, string BaseUrl, IReadOnlyList<JsonNode> Pages)>();
        foreach (string owner in Shards.Bases.Keys.Order(StringComparer.Ordinal))
        {
            shards.Add((owner, Shards.Bases[owner], await NativeSearchAsync(owner, Shards.Bases[owner], query, cancellationToken)));
        }

        // Every page is validated before merging, so a bogus answer from either shard fails rather than counting as empty.
        return [NativeSearchsets.Merge(shards)];
    }

    /// <summary>The unique-id oracle server's own pages for a search.</summary>
    internal async Task<IReadOnlyList<JsonNode>> OracleSearchAsync(string query, CancellationToken cancellationToken) =>
        [.. (await NativeSearchAsync("oracle", Shards.OracleBase!, query, cancellationToken)).Select(page => NativeSearchsets.Resolve(page, Shards.OracleBase!))];

    // A server's own pages, every next link followed. Ignixa answers some searches with relative fullUrls (Type/id), which
    // NativeSearchsets resolves against the base searched; their number is logged here.
    private async Task<IReadOnlyList<JsonNode>> NativeSearchAsync(string owner, string baseUrl, string query, CancellationToken cancellationToken)
    {
        IReadOnlyList<JsonNode> pages = await Shards.Http.SearchAllAsync(baseUrl, query, cancellationToken);
        int relative = pages.SelectMany(page => page["entry"] as JsonArray ?? [])
            .Count(entry => (string?)entry?["fullUrl"] is { } fullUrl && !fullUrl.Contains("://", StringComparison.Ordinal));
        if (relative > 0)
        {
            Console.WriteLine($"[container-oracle] {owner} returned {relative} relative fullUrl(s) for {query}; resolved against its base.");
        }

        return pages;
    }
}

public sealed class UniqueIdColocatedScenario() : ScenarioFixture(OracleScenario.UniqueIdColocated);

public sealed class UniqueIdCrossShardScenario() : ScenarioFixture(OracleScenario.UniqueIdCrossShard);

public sealed class CollisionScenario() : ScenarioFixture(OracleScenario.Collision);

public sealed class ReferenceScenario() : ScenarioFixture(OracleScenario.Reference);
