using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.FindingReason;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// Includes and revincludes are judged per page: the fixture edges of that page's actual matches, minus those
/// matches, each expected exactly once on that page. No global include set; a shared target is due on every page
/// that references it. Each mutation pins its exact findings; each untouched baseline is its corrected twin.
/// </summary>
public sealed class AuthoritativeCopyDetectorIncludeTests
{
    private const string EastOwnerKey = "east:Patient/tok-pat-east";

    private static readonly Dictionary<string, (string Case, Func<IReadOnlyList<ObservedPage>> Walk, Finding[] Findings)> Mutations = new(StringComparer.Ordinal)
    {
        ["duplicate locally"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude(), EastOwner.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
            [Include(1, DuplicateAuthoritativeCopy, EastOwnerKey, EastOwnerKey, 1, 2)]),
        ["deduplicated across pages"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude()], [EastTok3]),
            [Include(2, MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
        ["moved to the page that does not reference it"] = (
            "placement.include.paged",
            () => Walk(PagedInclude, [EastTok1, EastOwner.AsInclude(), EastOwner.AsInclude()], [EastTok2]),
            [Include(1, DuplicateAuthoritativeCopy, EastOwnerKey, EastOwnerKey, 1, 2), Include(2, MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
        ["wrong version"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude()], [EastTok3, EastOwner.AsInclude().WithVersion("2")]),
            [new Finding(Surface.Include, InvalidArtifact, 2, ResourceKey.Parse(EastOwnerKey), null, 0, 0, "Entry 2 versionId differs from its physical row.")]),
        ["match repeated as include"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude(), EastTok1.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
            [Include(1, DuplicateAuthoritativeCopy, "east:Observation/tok-e-1", "east:Observation/tok-e-1", 1, 2)]),
        ["staged match as an include beside it"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude(), StageTok1.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
            [Include(1, DuplicateAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 1, 2)]),
        ["staged match as an include on a page it does not match"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude()], [EastTok3, EastOwner.AsInclude(), StageTok1.AsInclude()]),
            [Include(2, NonAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 0, 1)]),
        ["staged target beside the owner"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude(), StageOwner.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
            [Include(1, DuplicateAuthoritativeCopy, "stage:Patient/tok-pat-east", EastOwnerKey, 1, 2)]),
        ["staged target instead of the owner"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude()], [EastTok3, StageOwner.AsInclude()]),
            [Include(2, NonAuthoritativeCopy, "stage:Patient/tok-pat-east", EastOwnerKey, 0, 1), Include(2, MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
        ["unrelated include"] = (
            "offline.include.shared",
            () => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude(), EastDup.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
            [Include(1, UnexpectedMatch, "east:Patient/dup", null, 0, 1)]),
        ["type/id dedup of the two dups"] = (
            "placement.include.collision",
            () => Walk(CollisionInclude, [EastObsDup, WestObsDup, WestObsDupXref, EastDup.AsInclude()]),
            [Include(1, SameIdConflation, "west:Patient/dup", null, 1, 0)]),
        ["shared east dup once per referencing match"] = (
            "placement.include.collision",
            () => Walk(CollisionInclude, [EastObsDup, WestObsDup, WestObsDupXref, EastDup.AsInclude(), WestDup.AsInclude(), EastDup.AsInclude()]),
            [Include(1, DuplicateAuthoritativeCopy, "east:Patient/dup", "east:Patient/dup", 1, 2)]),
        ["omitted revinclude"] = (
            "placement.revinclude.owner",
            () => Walk(OwnerRevInclude, [EastOwner, EastTok1.AsInclude(), EastTok2.AsInclude(), EastTok4.AsInclude()]),
            [RevInclude(MissingAuthoritativeCopy, "east:Observation/tok-e-3", null, 1, 0)]),
        ["staged revinclude"] = (
            "placement.revinclude.owner",
            () => Walk(OwnerRevInclude, [EastOwner, EastTok1.AsInclude(), EastTok2.AsInclude(), EastTok3.AsInclude(), EastTok4.AsInclude(), StageTok1.AsInclude()]),
            [RevInclude(DuplicateAuthoritativeCopy, "stage:Observation/tok-e-1", "east:Observation/tok-e-1", 1, 2)]),
        ["staged match as a revinclude beside it"] = (
            "placement.revinclude.owner",
            () => Walk(OwnerRevInclude, [EastOwner, EastTok1.AsInclude(), EastTok2.AsInclude(), EastTok3.AsInclude(), EastTok4.AsInclude(), StageOwner.AsInclude()]),
            [RevInclude(DuplicateAuthoritativeCopy, "stage:Patient/tok-pat-east", EastOwnerKey, 1, 2)]),
        ["match repeated and staged as revincludes"] = (
            "placement.revinclude.owner",
            () => Walk(OwnerRevInclude, [EastOwner, EastTok1.AsInclude(), EastTok2.AsInclude(), EastTok3.AsInclude(), EastTok4.AsInclude(), EastOwner.AsInclude(), StageOwner.AsInclude()]),
            [RevInclude(DuplicateAuthoritativeCopy, EastOwnerKey, EastOwnerKey, 1, 3), RevInclude(DuplicateAuthoritativeCopy, "stage:Patient/tok-pat-east", EastOwnerKey, 1, 3)]),
        ["staged target on a total-bearing page"] = (
            "offline.count.include-paged",
            () => WalkWithTotal(PagedIncludeCount, 2, [EastTok1, EastOwner.AsInclude()], [EastTok2, EastOwner.AsInclude(), StageOwner.AsInclude()]),
            [Include(2, DuplicateAuthoritativeCopy, "stage:Patient/tok-pat-east", EastOwnerKey, 1, 2)]),
        ["include omitted from a total-bearing page"] = (
            "offline.count.include-paged",
            () => WalkWithTotal(PagedIncludeCount, 2, [EastTok1], [EastTok2, EastOwner.AsInclude()]),
            [Include(1, MissingAuthoritativeCopy, EastOwnerKey, null, 1, 0)]),
    };

    /// <summary>A staged row relabeled as an include, on surfaces whose query requests none: the walk is refused, never tallied around.</summary>
    private static readonly Dictionary<string, (string Case, Func<IReadOnlyList<ObservedPage>> Walk, Finding Finding)> Unrequested = new(StringComparer.Ordinal)
    {
        ["search"] = (
            "placement.search.owner",
            () => Walk(OwnerSearch, [EastOwner, StageOwner.AsInclude()]),
            new Finding(Surface.Search, InvalidArtifact, 1, ResourceKey.Parse("stage:Patient/tok-pat-east"), null, 0, 0, "Entry 2 is an include, but the query requested none.")),
        ["chain"] = (
            "placement.chain.local",
            () => Walk(ZaneChain, [EastTok1, EastTok2, StageTok1.AsInclude()], [EastTok3, EastTok4]),
            new Finding(Surface.Chain, InvalidArtifact, 1, ResourceKey.Parse("stage:Observation/tok-e-1"), null, 0, 0, "Entry 3 is an include, but the query requested none.")),
        ["total-bearing walk"] = (
            "offline.count.paged",
            () => WalkWithTotal(PagedCount, 2, [EastDup], [WestDup, StageOwner.AsInclude()]),
            new Finding(Surface.Count, InvalidArtifact, 2, ResourceKey.Parse("stage:Patient/tok-pat-east"), null, 0, 0, "Entry 2 is an include, but the query requested none.")),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    public static TheoryData<string> UnrequestedNames => [.. Unrequested.Keys];

    public static TheoryData<string> BaselineCases =>
        ["offline.include.shared", "placement.include.paged", "placement.include.collision", "placement.revinclude.owner", "offline.count.include-paged"];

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

    [Theory]
    [MemberData(nameof(UnrequestedNames))]
    public void IncludeTheQueryDidNotRequest_IsAnInvalidArtifact(string surface)
    {
        (string caseId, Func<IReadOnlyList<ObservedPage>> walk, Finding finding) = Unrequested[surface];
        IReadOnlyList<ObservedPage> observed = walk();

        IReadOnlyList<Finding> judged = AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, observed);

        judged.ShouldBe([finding]);
        ServedText.ShouldNotBeEchoedBy(judged, observed);
    }

    [Fact]
    public void LostMatch_ReportsTheMatchNotItsInclude()
    {
        // tok-e-2 is gone from page 1; page 1's remaining match still references the owner, so the include stays due.
        IReadOnlyList<ObservedPage> walk = Walk(SharedInclude, [EastTok1, EastTok3, EastOwner.AsInclude()], []);

        AuthoritativeCopyDetector.Judge(PlacementCases.Get("offline.include.shared"), PlacementFixtures.GatewayRoot, walk)
            .ShouldBe([new Finding(Surface.Search, MissingAuthoritativeCopy, null, ResourceKey.Parse("east:Observation/tok-e-2"), null, 1, 0)]);
    }

    private static IReadOnlyList<ObservedPage> Baseline(string caseId) => caseId switch
    {
        "offline.include.shared" => Walk(SharedInclude, [EastTok1, EastTok2, EastOwner.AsInclude()], [EastTok3, EastOwner.AsInclude()]),
        "placement.include.paged" => Walk(PagedInclude, [EastTok1, EastOwner.AsInclude()], [EastTok2, EastOwner.AsInclude()]),
        "placement.include.collision" => Walk(CollisionInclude, [WestObsDupXref, EastDup.AsInclude(), EastObsDup, WestDup.AsInclude(), WestObsDup]),
        "placement.revinclude.owner" => Walk(OwnerRevInclude, [EastOwner, EastTok1.AsInclude(), EastTok2.AsInclude(), EastTok3.AsInclude(), EastTok4.AsInclude()]),
        "offline.count.include-paged" => WalkWithTotal(PagedIncludeCount, 2, [EastTok1, EastOwner.AsInclude()], [EastTok2, EastOwner.AsInclude()]),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "No baseline."),
    };

    private static Finding Include(int page, FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.Include, reason, page, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);

    private static Finding RevInclude(FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.RevInclude, reason, 1, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);
}
