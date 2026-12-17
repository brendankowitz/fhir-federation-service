using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.FindingReason;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// Search matches are tallied across every page by public key, regardless of order: one occurrence of each expected
/// key and nothing else. Each mutation pins its exact findings; each untouched baseline is its corrected twin.
/// </summary>
public sealed class AuthoritativeCopyDetectorSearchTests
{
    private const string EastOwnerKey = "east:Patient/tok-pat-east";

    private const string StageOwnerKey = "stage:Patient/tok-pat-east";

    private static readonly WireEntry EastOnly = new(
        "https://east.placement.test/tenant-a/Patient/east-only",
        "k7q2",
        """{"resourceType":"Patient","id":"east-only","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"active":true,"name":[{"family":"Cedar","given":["Fay"]}]}""");

    /// <summary>The stage's receipted copy of <see cref="EastOnly"/>, which no Orchid search expects.</summary>
    private static readonly WireEntry StageEastOnly = new(
        "https://stage.placement.test/tenant-c/Patient/east-only",
        "s3t9",
        """{"resourceType":"Patient","id":"east-only","meta":{"versionId":"1","lastUpdated":"2026-12-02T00:00:00.000Z"},"active":true,"name":[{"family":"Cedar","given":["Fay"]}]}""");

    /// <summary>The stage-only Zane, a staged row that no receipt explains.</summary>
    private static readonly WireEntry StageRefA = new(
        "https://stage.placement.test/tenant-c/Patient/ref-a",
        "s3t9",
        """{"resourceType":"Patient","id":"ref-a","meta":{"versionId":"1","lastUpdated":"2026-12-02T00:00:00.000Z"},"active":true,"name":[{"family":"Birch","given":["Zane"]}]}""");

    private static readonly PlacementCase Mixed = PlacementCases.Get("offline.search.mixed");

    private static readonly PlacementCase Collision = PlacementCases.Get("placement.search.collision");

    /// <summary>The owner search over the placement whose stage also holds an unreceipted Patient.</summary>
    private static readonly PlacementCase OwnerBesideStageOnlyPatient = new(
        "offline.search.owner-beside-stage-only-patient",
        Host.Public,
        "Patient?_id=tok-pat-east&_count=1",
        PlacementFixtures.StageOnlyPatient,
        new ExpectedAnswer([ResourceKey.Parse(EastOwnerKey)], []),
        [],
        companion: null);

    private static readonly Dictionary<string, (PlacementCase Case, Func<IReadOnlyList<ObservedPage>> Walk, Finding[] Findings)> Mutations = new(StringComparer.Ordinal)
    {
        ["drop owner"] = (Mixed, () => Walk(MixedSearch, [EastDup], [WestDup]), [Search(MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
        ["repeat owner across pages"] = (
            Mixed,
            () => Walk(MixedSearch, [EastOwner], [EastDup], [WestDup], [EastOwner]),
            [Search(DuplicateAuthoritativeCopy, EastOwnerKey, EastOwnerKey, 1, 2)]),
        ["dup three times"] = (
            Mixed,
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastDup], [EastOwner], [EastDup]),
            [Search(DuplicateAuthoritativeCopy, "east:Patient/dup", "east:Patient/dup", 1, 3), Search(DuplicateAuthoritativeCopy, "east:Patient/dup", "east:Patient/dup", 1, 3)]),
        ["add mapped stage copy"] = (
            Mixed,
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner], [StageOwner]),
            [Search(DuplicateAuthoritativeCopy, StageOwnerKey, EastOwnerKey, 1, 2)]),
        ["stage copy and a repeated owner"] = (
            Mixed,
            () => Walk(MixedSearch, [StageOwner], [EastDup], [EastOwner], [WestDup], [EastOwner]),
            [Search(DuplicateAuthoritativeCopy, EastOwnerKey, EastOwnerKey, 1, 3), Search(DuplicateAuthoritativeCopy, StageOwnerKey, EastOwnerKey, 1, 3)]),
        ["substitute stage only"] = (
            Mixed,
            () => Walk(MixedSearch, [EastDup], [WestDup], [StageOwner]),
            [Search(NonAuthoritativeCopy, StageOwnerKey, EastOwnerKey, 0, 1), Search(MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
        ["collapse dup to east"] = (Mixed, () => Walk(MixedSearch, [EastDup], [EastOwner]), [Search(SameIdConflation, "west:Patient/dup", null, 1, 0)]),
        ["collapse dup to west"] = (Mixed, () => Walk(MixedSearch, [WestDup], [EastOwner]), [Search(SameIdConflation, "east:Patient/dup", null, 1, 0)]),
        ["both dups missing"] = (
            Mixed,
            () => Walk(MixedSearch, [EastOwner]),
            [Search(MissingAuthoritativeCopy, "east:Patient/dup", null, 1, 0), Search(MissingAuthoritativeCopy, "west:Patient/dup", null, 1, 0)]),
        ["wrong-predicate row"] = (
            Mixed,
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner], [EastOnly]),
            [Search(UnexpectedMatch, "east:Patient/east-only", null, 0, 1)]),
        ["receipted copy of an unexpected row"] = (
            Collision,
            () => Walk(CollisionSearch, [WestDup], [EastDup], [StageEastOnly]),
            [Search(NonAuthoritativeCopy, "stage:Patient/east-only", "east:Patient/east-only", 0, 1)]),
        ["staged row without a receipt"] = (
            OwnerBesideStageOnlyPatient,
            () => Walk(OwnerSearch, [EastOwner], [StageRefA]),
            [Search(NonAuthoritativeCopy, "stage:Patient/ref-a", null, 0, 1)]),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    public static TheoryData<string> BaselineCases => ["offline.search.mixed", "placement.search.owner", "placement.search.collision"];

    [Theory]
    [MemberData(nameof(BaselineCases))]
    public void Baseline_HasNoFindings(string caseId) =>
        AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, Baseline(caseId)).ShouldBeEmpty();

    [Fact]
    public void Baseline_InAnotherPageOrder_HasNoFindings() =>
        AuthoritativeCopyDetector.Judge(PlacementCases.Get("offline.search.mixed"), PlacementFixtures.GatewayRoot, Walk(MixedSearch, [EastOwner], [WestDup], [EastDup]))
            .ShouldBeEmpty();

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Mutation_YieldsExactlyItsFindings(string mutation)
    {
        (PlacementCase @case, Func<IReadOnlyList<ObservedPage>> walk, Finding[] findings) = Mutations[mutation];
        IReadOnlyList<ObservedPage> observed = walk();

        IReadOnlyList<Finding> judged = AuthoritativeCopyDetector.Judge(@case, PlacementFixtures.GatewayRoot, observed);

        judged.ShouldBe(findings);
        ServedText.ShouldNotBeEchoedBy(judged, observed);
    }

    [Fact]
    public void LeakRow_ObservedThroughAStageHost_YieldsItsPinnedFinding()
    {
        PlacementCase leak = PlacementCases.Get("placement.search.leak");

        AuthoritativeCopyDetector.Judge(leak, PlacementFixtures.GatewayRoot, Walk(OwnerSearch, [EastOwner], [StageOwner])).ShouldBe(leak.ExpectedFindings);
    }

    private static IReadOnlyList<ObservedPage> Baseline(string caseId) => caseId switch
    {
        "offline.search.mixed" => SearchMixed,
        "placement.search.owner" => Walk(OwnerSearch, [EastOwner]),
        "placement.search.collision" => Walk(CollisionSearch, [WestDup], [EastDup]),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "No baseline."),
    };

    private static Finding Search(FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.Search, reason, null, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);
}
