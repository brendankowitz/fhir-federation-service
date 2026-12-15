using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// One scenario's run: its containers seeded, the stock gateway over them (and a second one listing the subject path as
/// Passthrough) ready, and its cases planned against the real bases. The expected admission is derived from the seeds
/// before anything starts. A run that cannot start fails every test in the class; nothing is skipped.
/// </summary>
public abstract class ScenarioFixture : IAsyncLifetime
{
    private static readonly TimeSpan ShardBudget = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan GatewayReadyBudget = TimeSpan.FromMinutes(10);

    private readonly OracleCertificate _certificate = OracleCertificate.Create();
    private OracleShards? _shards;
    private OracleGateway? _gateway;
    private OracleGateway? _passthroughGateway;

    private protected ScenarioFixture(OracleScenario scenario)
    {
        Scenario = scenario;
        Seeds = scenario.LoadSeeds();
        Verdict = ExpectedAdmission.Derive(Seeds);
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
        return [.. OracleCasePlan.For(scenario, seeds, ExpectedAdmission.Derive(seeds), placeholders).Select(c => c.Id)];
    }

    public async ValueTask InitializeAsync()
    {
        Console.WriteLine($"[container-oracle] {Scenario.Name}: admission derived from the seeds is {Verdict.State} ({Verdict.Reason}).");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(ShardBudget);
        _shards = await OracleShards.StartAsync(Scenario, Seeds, Scenario.LoadOracleSeeds(), _certificate, budget.Token);
        try
        {
            Plan = OracleCasePlan.For(Scenario, Seeds, Verdict, new OracleBases(Shards.Bases, Shards.OracleBase));
            _gateway = OracleGateway.Start(Shards.Bases, _certificate.Trust, passthrough: false);
            _passthroughGateway = OracleGateway.Start(Shards.Bases, _certificate.Trust, passthrough: true);
            await Task.WhenAll(
                Gateway.WaitReadyAsync(GatewayReadyBudget, TestContext.Current.CancellationToken),
                PassthroughGateway.WaitReadyAsync(GatewayReadyBudget, TestContext.Current.CancellationToken));
        }
        catch
        {
            // The containers' log tails explain a gateway that never became ready; then everything is released here,
            // whether or not the runner disposes a fixture whose initialization failed.
            await Shards.WriteLogsAsync();
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _gateway?.Dispose();
        _passthroughGateway?.Dispose();
        (_gateway, _passthroughGateway) = (null, null);
        try
        {
            if (_shards is { } shards)
            {
                _shards = null;
                await shards.DisposeAsync();
            }
        }
        finally
        {
            _certificate.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    internal OracleCase Case(string id) => Plan.Single(c => c.Id == id);

    /// <summary>A Passthrough federation's answer: each shard runs the search natively, every page, and the matches are merged.</summary>
    internal async Task<IReadOnlyList<JsonNode>> EmulatedPassthroughAsync(string query, CancellationToken cancellationToken)
    {
        var entries = new JsonArray();
        foreach (string owner in Shards.Bases.Keys.Order(StringComparer.Ordinal))
        {
            foreach (JsonNode page in await Shards.Http.SearchAllAsync(Shards.Bases[owner], query, cancellationToken))
            {
                foreach (JsonNode? entry in page["entry"] as JsonArray ?? [])
                {
                    entries.Add(entry!.DeepClone());
                }
            }
        }

        return [new JsonObject { ["resourceType"] = "Bundle", ["type"] = "searchset", ["entry"] = entries }];
    }
}

public sealed class UniqueIdColocatedScenario() : ScenarioFixture(OracleScenario.UniqueIdColocated);

public sealed class UniqueIdCrossShardScenario() : ScenarioFixture(OracleScenario.UniqueIdCrossShard);

public sealed class CollisionScenario() : ScenarioFixture(OracleScenario.Collision);

public sealed class ReferenceScenario() : ScenarioFixture(OracleScenario.Reference);
