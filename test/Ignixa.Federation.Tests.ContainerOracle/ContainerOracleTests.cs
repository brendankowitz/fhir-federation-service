using System.Net;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;
using Shouldly;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// The differential oracle against real containers. For every scenario: the gateway admits exactly the view derived
/// from the seeds; every compared case's pages meet its expectation; every refused case gets its exact 400 with no shard
/// sent anything; and the emulated Passthrough federation meets the manifest's Passthrough answers while the cross-shard
/// negative control misses exactly the cross-shard match.
/// </summary>
public abstract class ContainerOracleTests
{
    // The refresher re-sweeps every ten minutes; a send count read later could include its probes.
    private static readonly TimeSpan SendAttributionWindow = TimeSpan.FromMinutes(9);
    private static readonly TimeSpan MetadataBudget = TimeSpan.FromMinutes(2);

    private readonly ScenarioFixture _fixture;

    private protected ContainerOracleTests(ScenarioFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BothGateways_AdmitTheViewDerivedFromTheSeeds()
    {
        OracleAdmission derived = _fixture.Verdict.State;

        (await ObservedAdmissionAsync(_fixture.Gateway, derived)).ShouldBe(derived, $"derived: {_fixture.Verdict}");
        (await ObservedAdmissionAsync(_fixture.PassthroughGateway, derived)).ShouldBe(derived, "listing a Passthrough path must not change admission");
    }

    private protected async Task RunAsync(string id)
    {
        OracleCase c = _fixture.Case(id);
        Console.WriteLine($"[container-oracle] {_fixture.Scenario.Name} {c.Id} ({c.Kind}): {c.Query}");
        switch (c.Kind)
        {
            case OracleCaseKind.Compared:
                OracleGateway gateway = c.PassthroughHost ? _fixture.PassthroughGateway : _fixture.Gateway;
                Report(c, OraclePageComparator.Compare(c.Bound!, await gateway.SearchAllAsync(c.Query, Ct), await OraclePagesAsync(c.Bound!)))
                    .ShouldBeEmpty();
                break;
            case OracleCaseKind.Refused:
                await RefusedAsync(c);
                break;
            case OracleCaseKind.PassthroughEquivalence:
                Report(c, OraclePageComparator.Compare(c.Bound!, await _fixture.EmulatedPassthroughAsync(c.Query, Ct), await OraclePagesAsync(c.Bound!)))
                    .ShouldBeEmpty();
                break;
            case OracleCaseKind.NegativeControl:
                Report(c, OraclePageComparator.Compare(c.Bound!, await _fixture.EmulatedPassthroughAsync(c.Query, Ct), await OraclePagesAsync(c.Bound!)))
                    .ShouldBe(c.ExpectedFailures, "the comparator must report exactly the cross-shard match a Passthrough federation misses");
                break;
            default:
                throw new InvalidOperationException($"Unknown case kind {c.Kind}.");
        }
    }

    // An inadmissible search is refused with its exact code before the gateway sends any shard anything.
    private async Task RefusedAsync(OracleCase c)
    {
        OracleGateway gateway = c.PassthroughHost ? _fixture.PassthroughGateway : _fixture.Gateway;
        TimeProvider.System.GetElapsedTime(gateway.Started).ShouldBeLessThan(
            SendAttributionWindow, "a refusal's send count is only attributable before the refresher's next sweep");
        int before = gateway.Sends.Total;

        (HttpStatusCode status, JsonNode? body) = await gateway.GetAsync("/" + c.Query, Ct);

        int sent = gateway.Sends.Total - before;
        status.ShouldBe(HttpStatusCode.BadRequest, body?.ToJsonString());
        ((string?)body?["issue"]?[0]?["code"]).ShouldBe(c.IssueCode, body?.ToJsonString());
        sent.ShouldBe(0, "a refusal sends no shard anything");
    }

    private async Task<IReadOnlyList<JsonNode>?> OraclePagesAsync(BoundCase bound) =>
        bound.OracleBase is null ? null : await _fixture.Shards.Http.SearchAllAsync(_fixture.Shards.OracleBase!, bound.Query, Ct);

    // The view /metadata publishes: Patient only; Observation and the reverse include; or also the typed forward include.
    private static async Task<OracleAdmission?> ObservedAdmissionAsync(OracleGateway gateway, OracleAdmission expected)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        phase.CancelAfter(MetadataBudget);
        OracleAdmission? observed = null;
        try
        {
            while (true)
            {
                (HttpStatusCode status, JsonNode? body) = await gateway.GetAsync("/metadata", phase.Token);
                observed = status == HttpStatusCode.OK ? Admission(body) : null;
                if (observed == expected)
                {
                    return observed;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), phase.Token);
            }
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            return observed;
        }
    }

    private static OracleAdmission? Admission(JsonNode? capabilities)
    {
        JsonObject[] resources = [.. (capabilities?["rest"]?[0]?["resource"] as JsonArray ?? []).OfType<JsonObject>()];
        JsonObject? patient = resources.FirstOrDefault(r => (string?)r["type"] == "Patient");
        JsonObject? observation = resources.FirstOrDefault(r => (string?)r["type"] == "Observation");
        bool revInclude = Strings(patient?["searchRevInclude"]).Contains("Observation:subject");
        return (patient, observation) switch
        {
            (null, _) => null,
            (_, null) => OracleAdmission.PatientOnly,
            _ when !revInclude => null,
            _ when Strings(observation["searchInclude"]).Contains("Observation:subject:Patient") => OracleAdmission.TokenCertified,
            _ => OracleAdmission.Reference,
        };
    }

    private static string[] Strings(JsonNode? node) => [.. (node as JsonArray ?? []).Select(item => (string?)item).OfType<string>()];

    private static IReadOnlyList<string> Report(OracleCase c, IReadOnlyList<string> failures)
    {
        foreach (string failure in failures)
        {
            Console.WriteLine($"[container-oracle] {c.Id}: {failure}");
        }

        return failures;
    }
}

[Collection(nameof(ContainerOracleTests))]
public sealed class UniqueIdColocatedOracleTests(UniqueIdColocatedScenario fixture) : ContainerOracleTests(fixture), IClassFixture<UniqueIdColocatedScenario>
{
    public static TheoryData<string> Cases => ScenarioFixture.CaseIds(OracleScenario.UniqueIdColocated);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Case(string id) => RunAsync(id);
}

[Collection(nameof(ContainerOracleTests))]
public sealed class UniqueIdCrossShardOracleTests(UniqueIdCrossShardScenario fixture) : ContainerOracleTests(fixture), IClassFixture<UniqueIdCrossShardScenario>
{
    public static TheoryData<string> Cases => ScenarioFixture.CaseIds(OracleScenario.UniqueIdCrossShard);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Case(string id) => RunAsync(id);
}

[Collection(nameof(ContainerOracleTests))]
public sealed class CollisionOracleTests(CollisionScenario fixture) : ContainerOracleTests(fixture), IClassFixture<CollisionScenario>
{
    public static TheoryData<string> Cases => ScenarioFixture.CaseIds(OracleScenario.Collision);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Case(string id) => RunAsync(id);
}

[Collection(nameof(ContainerOracleTests))]
public sealed class ReferenceOracleTests(ReferenceScenario fixture) : ContainerOracleTests(fixture), IClassFixture<ReferenceScenario>
{
    public static TheoryData<string> Cases => ScenarioFixture.CaseIds(OracleScenario.Reference);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Case(string id) => RunAsync(id);
}
