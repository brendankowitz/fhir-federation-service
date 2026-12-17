using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.FindingReason;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// Forward chains are judged on the Observations they return, not on the Patient witnesses. The judged set includes
/// foreign absolute hits and excludes wrong-owner relative hits, tallied across pages like search. Each mutation pins
/// its exact findings, and each untouched baseline is its corrected twin.
/// </summary>
public sealed class AuthoritativeCopyDetectorChainTests
{
    private static readonly Dictionary<string, (string Case, Func<IReadOnlyList<ObservedPage>> Walk, Finding[] Findings)> Mutations = new(StringComparer.Ordinal)
    {
        ["remote absolute hit omitted"] = (
            "placement.chain.distributed",
            () => ChainDistributed.EditPage(1, bundle => bundle["entry"]!.AsArray().RemoveAt(2)),
            [Chain(MissingAuthoritativeCopy, "west:Observation/obs-dup-xref", null, 1, 0)]),
        ["local same-id non-hit added"] = (
            "placement.chain.distributed",
            () => ChainDistributed.EditPage(1, bundle => bundle["entry"]!.AsArray().Add(WestObsDup.ToJson())),
            [Chain(UnexpectedMatch, "west:Observation/obs-dup", null, 0, 1)]),
        ["staged Observation beside its owner"] = (
            "placement.chain.local",
            () => Walk(ZaneChain, [EastTok1, EastTok2], [EastTok3, EastTok4], [StageTok1]),
            [Chain(DuplicateAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 1, 2)]),
        ["staged Observation instead of its owner"] = (
            "placement.chain.local",
            () => Walk(ZaneChain, [StageTok1, EastTok2], [EastTok3, EastTok4]),
            [Chain(NonAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 0, 1), Chain(MissingAuthoritativeCopy, "east:Observation/tok-e-1", null, 1, 0)]),
        ["resolved through the staged-only Patient"] = (
            "offline.chain.stage-only-patient",
            () => Walk(ZaneChain, [EastTok1, EastTok2], [EastTok3, EastTok4], [EastRefARel]),
            [Chain(UnexpectedMatch, "east:Observation/ref-a-rel", null, 0, 1)]),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    public static TheoryData<string> BaselineCases => ["placement.chain.distributed", "placement.chain.local", "offline.chain.stage-only-patient"];

    [Theory]
    [MemberData(nameof(BaselineCases))]
    public void Baseline_HasNoFindings(string caseId) =>
        AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, Baseline(caseId)).ShouldBeEmpty();

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Mutation_YieldsExactlyItsFindings(string mutation)
    {
        (string caseId, Func<IReadOnlyList<ObservedPage>> walk, Finding[] findings) = Mutations[mutation];
        IReadOnlyList<ObservedPage> observed = walk();

        IReadOnlyList<Finding> judged = AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, observed);

        judged.ShouldBe(findings);
        ServedText.ShouldNotBeEchoedBy(judged, observed);
    }

    [Fact]
    public void DistributedChain_IsOrderIndependent()
    {
        IReadOnlyList<ObservedPage> reversed = ChainDistributed.EditPage(1, bundle =>
        {
            var entries = bundle["entry"]!.AsArray();
            var copies = entries.Select(entry => entry!.DeepClone()).Reverse().ToList();
            entries.Clear();
            copies.ForEach(entries.Add);
        });

        AuthoritativeCopyDetector.Judge(PlacementCases.Get("placement.chain.distributed"), PlacementFixtures.GatewayRoot, reversed).ShouldBeEmpty();
    }

    [Fact]
    public void DistributedChain_SplitShortOfTheStockPageSize_IsInvalid()
    {
        // No _count, so the gateway's stock page size governs: three hits never span two pages.
        JsonObject bundle = JsonNode.Parse(ChainDistributed[0].Body)!.AsObject();
        JsonObject[] entries = [.. bundle["entry"]!.AsArray().Select(entry => entry!.DeepClone().AsObject())];
        IReadOnlyList<ObservedPage> split =
        [
            Page(entries[..1], next: PlacementFixtures.GatewayRoot + "/Observation?ct=" + Cursor(1)),
            Page(entries[1..], next: null),
        ];

        IReadOnlyList<Finding> findings = AuthoritativeCopyDetector.Judge(PlacementCases.Get("placement.chain.distributed"), PlacementFixtures.GatewayRoot, split);

        findings.ShouldBe([new Finding(Surface.Chain, FindingReason.InvalidArtifact, 1, null, null, 0, 0, "The page has 1 matches, not the page size 20.")]);
        ServedText.ShouldNotBeEchoedBy(findings, split);

        ObservedPage Page(JsonObject[] rows, string? next)
        {
            var page = new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["type"] = "searchset",
                ["link"] = next is null ? new JsonArray(Self()) : new JsonArray(Self(), Link("next", next)),
                ["entry"] = new JsonArray(rows),
            };
            return new ObservedPage(200, page.ToJsonString());
        }

        static JsonObject Self() => Link("self", PlacementFixtures.GatewayRoot + "/Observation?subject:Patient.given=Eli");

        static JsonObject Link(string relation, string url) => new() { ["relation"] = relation, ["url"] = url };
    }

    private static IReadOnlyList<ObservedPage> Baseline(string caseId) => caseId switch
    {
        "placement.chain.distributed" => ChainDistributed,
        "placement.chain.local" or "offline.chain.stage-only-patient" => Walk(ZaneChain, [EastTok1, EastTok2], [EastTok3, EastTok4]),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "No baseline."),
    };

    private static Finding Chain(FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.Chain, reason, null, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);
}
