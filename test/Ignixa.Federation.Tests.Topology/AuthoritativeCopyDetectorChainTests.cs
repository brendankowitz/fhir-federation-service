using Ignixa.Federation.Tests.Topology.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Topology.Fixtures.FindingReason;
using static Ignixa.Federation.Tests.Topology.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Topology;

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
            "topology.chain.distributed",
            () => ChainDistributed.EditPage(1, bundle => bundle["entry"]!.AsArray().RemoveAt(2)),
            [Chain(MissingAuthoritativeCopy, "west:Observation/obs-dup-xref", null, 1, 0)]),
        ["local same-id non-hit added"] = (
            "topology.chain.distributed",
            () => ChainDistributed.EditPage(1, bundle => bundle["entry"]!.AsArray().Add(WestObsDup.ToJson())),
            [Chain(UnexpectedMatch, "west:Observation/obs-dup", null, 0, 1)]),
        ["staged Observation beside its owner"] = (
            "topology.chain.local",
            () => Walk("Observation", [EastTok1, EastTok2], [EastTok3, EastTok4], [StageTok1]),
            [Chain(DuplicateAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 1, 2)]),
        ["staged Observation instead of its owner"] = (
            "topology.chain.local",
            () => Walk("Observation", [StageTok1, EastTok2], [EastTok3, EastTok4]),
            [Chain(NonAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 0, 1), Chain(MissingAuthoritativeCopy, "east:Observation/tok-e-1", null, 1, 0)]),
        ["resolved through the staged-only Patient"] = (
            "offline.chain.stage-only-patient",
            () => Walk("Observation", [EastTok1, EastTok2], [EastTok3, EastTok4], [EastRefARel]),
            [Chain(UnexpectedMatch, "east:Observation/ref-a-rel", null, 0, 1)]),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    public static TheoryData<string> BaselineCases => ["topology.chain.distributed", "topology.chain.local", "offline.chain.stage-only-patient"];

    [Theory]
    [MemberData(nameof(BaselineCases))]
    public void Baseline_HasNoFindings(string caseId) =>
        AuthoritativeCopyDetector.Judge(TopologyCases.Get(caseId), TopologyFixtures.GatewayRoot, Baseline(caseId)).ShouldBeEmpty();

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Mutation_YieldsExactlyItsFindings(string mutation)
    {
        (string caseId, Func<IReadOnlyList<ObservedPage>> walk, Finding[] findings) = Mutations[mutation];

        AuthoritativeCopyDetector.Judge(TopologyCases.Get(caseId), TopologyFixtures.GatewayRoot, walk()).ShouldBe(findings);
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

        AuthoritativeCopyDetector.Judge(TopologyCases.Get("topology.chain.distributed"), TopologyFixtures.GatewayRoot, reversed).ShouldBeEmpty();
    }

    private static IReadOnlyList<ObservedPage> Baseline(string caseId) => caseId switch
    {
        "topology.chain.distributed" => ChainDistributed,
        "topology.chain.local" or "offline.chain.stage-only-patient" => Walk("Observation", [EastTok1, EastTok2], [EastTok3, EastTok4]),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "No baseline."),
    };

    private static Finding Chain(FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.Chain, reason, null, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);
}
