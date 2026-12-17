using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.FindingReason;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// Totals are compared with the authoritative predicate cardinality, never with the observed length. A count-only
/// answer is one page with a nonnegative integer total and no entries or paging. A total-bearing walk carries the
/// exact total on every page beside its full rows. A missing row and a leak can cancel in a total, so every
/// count-only case is paired with its companion row walk. Each mutation pins its exact findings, and each untouched
/// baseline is its corrected twin.
/// </summary>
public sealed class AuthoritativeCopyDetectorCountTests
{
    private const string Owner = "offline.count.owner";
    private const string Collisions = "offline.count.collisions";
    private const string Paged = "offline.count.paged";

    private const string SelfLink = "The page does not carry exactly one self link naming the case's request.";

    private static readonly Dictionary<string, (string Case, Func<IReadOnlyList<ObservedPage>> Walk, Func<IReadOnlyList<ObservedPage>?> Companion, Finding[] Findings)> Mutations = new(StringComparer.Ordinal)
    {
        ["count-only total one short"] = (
            Collisions,
            () => WalkWithTotal(CollisionCount, 1, [[]]),
            () => Companion(Collisions),
            [Total(CountDeficit, 1, 2, 1)]),
        ["count-only total one over"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["total"] = 2),
            () => Companion(Owner),
            [Total(CountExcess, 1, 1, 2)]),
        ["count-only total missing"] = (
            Collisions,
            () => Walk(CollisionCount, [[]]),
            () => Companion(Collisions),
            [Invalid(1, "The page has no total, but one was requested.")]),
        ["count-only total fractional"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["total"] = 1.5),
            () => Companion(Owner),
            [Invalid(1, "The page total is not a nonnegative integer.")]),
        ["count-only total a string"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["total"] = "1"),
            () => Companion(Owner),
            [Invalid(1, "The page total is not a nonnegative integer.")]),
        ["count-only total negative"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["total"] = -1),
            () => Companion(Owner),
            [Invalid(1, "The page total is not a nonnegative integer.")]),
        ["count-only stray entry"] = (
            Collisions,
            () => WalkWithTotal(CollisionCount, 2, [EastDup]),
            () => Companion(Collisions),
            [Invalid(1, "The count-only page carries entries.")]),
        ["count-only entry null"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["entry"] = null),
            () => Companion(Owner),
            [Invalid(1, "The entry element is not an array of objects.")]),
        ["count-only total null"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["total"] = null),
            () => Companion(Owner),
            [Invalid(1, "The page total is not a nonnegative integer.")]),
        ["count-only stray next"] = (
            Owner,
            () => CountOwner.EditPage(1, bundle => bundle["link"]!.AsArray().Add(new JsonObject { ["relation"] = "next", ["url"] = PlacementFixtures.GatewayRoot + "/Patient?ct=" + Cursor(1) })),
            () => Companion(Owner),
            [Invalid(1, "The count-only page has a next link.")]),
        ["count-only second page"] = (
            Collisions,
            () => WalkWithTotal(CollisionCount, 2, [], []),
            () => Companion(Collisions),
            [Invalid(null, "A count-only answer is 2 pages, not one.")]),
        ["count-only without its companion walk"] = (
            Owner,
            () => CountOwner,
            () => null,
            [Invalid(null, "The count requires its companion walk 'placement.search.owner'.")]),
        ["equal total over a substituted owner"] = (
            Owner,
            () => CountOwner,
            () => Walk(OwnerSearch, [StageOwner]),
            [
                Row(NonAuthoritativeCopy, "stage:Patient/tok-pat-east", "east:Patient/tok-pat-east", 0, 1),
                Row(MissingAuthoritativeCopy, "east:Patient/tok-pat-east", null, 1, 0),
            ]),
        ["equal total over a collapsed collision"] = (
            Collisions,
            () => WalkWithTotal(CollisionCount, 2, [[]]),
            () => Walk(CollisionSearch, [EastDup], [EastDup]),
            [
                Row(DuplicateAuthoritativeCopy, "east:Patient/dup", "east:Patient/dup", 1, 2),
                Row(SameIdConflation, "west:Patient/dup", null, 1, 0),
            ]),
        ["count of another predicate with the same total"] = (
            Collisions,
            () => Baseline(Collisions).EditPage(1, bundle => bundle["link"]![0]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?_id=dup&_count=0"),
            () => Companion(Collisions),
            [Invalid(1, SelfLink)]),
        ["companion of another predicate with the same rows"] = (
            Collisions,
            () => Baseline(Collisions),
            () => Companion(Collisions)!.EditPage(1, bundle => bundle["link"]![0]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?_id=dup&_count=1"),
            [new Finding(Surface.Search, InvalidArtifact, 1, null, null, 0, 0, SelfLink)]),
        ["companion whose later page names another predicate"] = (
            Collisions,
            () => Baseline(Collisions),
            () => Companion(Collisions)!.EditPage(2, bundle => bundle["link"]![0]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?_id=dup&_count=1"),
            [new Finding(Surface.Search, InvalidArtifact, 2, null, null, 0, 0, SelfLink)]),
        ["paged total whose later page names another predicate"] = (
            Paged,
            () => WalkWithTotal(PagedCount, 2, [EastDup], [WestDup]).EditPage(2, bundle => bundle["link"]![0]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?_id=dup&_total=accurate&_count=1"),
            () => null,
            [Invalid(2, SelfLink)]),
        ["paged total inconsistent on a later page"] = (
            Paged,
            () => WalkWithTotal(PagedCount, 2, [EastDup], [WestDup]).EditPage(2, bundle => bundle["total"] = 3),
            () => null,
            [Total(CountExcess, 2, 2, 3)]),
        ["paged total missing on a later page"] = (
            Paged,
            () => WalkWithTotal(PagedCount, 2, [EastDup], [WestDup]).EditPage(2, bundle => bundle.Remove("total")),
            () => null,
            [Invalid(2, "The page has no total, but one was requested.")]),
        ["paged total kept while a row is lost"] = (
            Paged,
            () => WalkWithTotal(PagedCount, 2, [EastDup], [EastDup]),
            () => null,
            [
                Row(DuplicateAuthoritativeCopy, "east:Patient/dup", "east:Patient/dup", 1, 2),
                Row(SameIdConflation, "west:Patient/dup", null, 1, 0),
            ]),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    public static TheoryData<string> BaselineCases => [Owner, Collisions, Paged];

    [Theory]
    [MemberData(nameof(BaselineCases))]
    public void Baseline_HasNoFindings(string caseId) =>
        AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, Baseline(caseId), Companion(caseId)).ShouldBeEmpty();

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Mutation_YieldsExactlyItsFindings(string mutation)
    {
        (string caseId, Func<IReadOnlyList<ObservedPage>> walk, Func<IReadOnlyList<ObservedPage>?> companion, Finding[] findings) = Mutations[mutation];
        (IReadOnlyList<ObservedPage> observed, IReadOnlyList<ObservedPage>? observedCompanion) = (walk(), companion());

        IReadOnlyList<Finding> judged = AuthoritativeCopyDetector.Judge(PlacementCases.Get(caseId), PlacementFixtures.GatewayRoot, observed, observedCompanion);

        judged.ShouldBe(findings);
        ServedText.ShouldNotBeEchoedBy(judged, observed, observedCompanion);
    }

    [Fact]
    public void TotalOnASearchThatRequestedNone_IsInvalid()
    {
        IReadOnlyList<ObservedPage> walk = WalkWithTotal(OwnerSearch, 1, [EastOwner]);

        IReadOnlyList<Finding> findings = AuthoritativeCopyDetector.Judge(PlacementCases.Get("placement.search.owner"), PlacementFixtures.GatewayRoot, walk);

        findings.ShouldBe([new Finding(Surface.Search, InvalidArtifact, 1, null, null, 0, 0, "The page carries a total, but none was requested.")]);
        ServedText.ShouldNotBeEchoedBy(findings, walk);
    }

    [Fact]
    public void CompanionForACaseWithoutOne_IsRefused() =>
        Should.Throw<ArgumentException>(() =>
            AuthoritativeCopyDetector.Judge(PlacementCases.Get(Paged), PlacementFixtures.GatewayRoot, Baseline(Paged), Walk(CollisionSearch, [EastDup], [WestDup])));

    // A case pins its answer at construction: emptying the caller's lists afterwards must not let an empty companion
    // walk and a count of zero pass for an answer of one.
    [Fact]
    public void ExpectationsEmptiedAfterConstruction_StillRequireTheAuthoritativeCopy()
    {
        PlacementCase ownerCount = PlacementCases.Get(Owner);
        PlacementCase owner = PlacementCases.Get("placement.search.owner");
        List<ResourceKey> ownerMatches = [.. owner.Expected.Matches];
        List<ResourceKey> countMatches = [.. ownerCount.Expected.Matches];
        var companion = new PlacementCase(owner.Id, owner.Host, owner.Query, owner.Snapshot, new ExpectedAnswer(ownerMatches, []), [], null);
        var count = new PlacementCase(ownerCount.Id, ownerCount.Host, ownerCount.Query, ownerCount.Snapshot, new ExpectedAnswer(countMatches, []), [], companion);

        ownerMatches.Clear();
        countMatches.Clear();

        AuthoritativeCopyDetector.Judge(count, PlacementFixtures.GatewayRoot, CountOwner, Walk(OwnerSearch, [[]]))
            .ShouldBe([Row(MissingAuthoritativeCopy, "east:Patient/tok-pat-east", null, 1, 0)]);
    }

    private static IReadOnlyList<ObservedPage> Baseline(string caseId) => caseId switch
    {
        Owner => CountOwner,
        Collisions => WalkWithTotal(CollisionCount, 2, [[]]),
        Paged => WalkWithTotal(PagedCount, 2, [EastDup], [WestDup]),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "No baseline."),
    };

    /// <summary>The corrected row walk a count-only case is paired with, or null when the case needs none.</summary>
    private static IReadOnlyList<ObservedPage>? Companion(string caseId) => caseId switch
    {
        Owner => Walk(OwnerSearch, [EastOwner]),
        Collisions => Walk(CollisionSearch, [EastDup], [WestDup]),
        _ => null,
    };

    private static Finding Total(FindingReason reason, int page, int expected, int actual) => new(Surface.Count, reason, page, null, null, expected, actual);

    private static Finding Invalid(int? page, string detail) => new(Surface.Count, InvalidArtifact, page, null, null, 0, 0, detail);

    private static Finding Row(FindingReason reason, string key, string? authoritative, int expected, int actual) =>
        new(Surface.Search, reason, null, ResourceKey.Parse(key), authoritative is null ? null : ResourceKey.Parse(authoritative), expected, actual);
}
