using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>The case inventory is fixed: its ids, the controls each query implies, and that every pin agrees with the resolver.</summary>
public sealed class PlacementCasesTests
{
    [Fact]
    public void LiveRows_AreTheThirteenDesignRowsInOrder()
    {
        string[] ids = [.. PlacementCases.Live.Select(@case => @case.Id), .. PlacementCases.Refusals.Select(refusal => refusal.Id)];

        ids.ShouldBe(
        [
            "placement.search.owner", "placement.search.leak", "placement.search.collision", "placement.include.paged",
            "placement.include.collision", "placement.revinclude.owner", "placement.chain.local", "placement.chain.distributed",
            "placement.count.zero", "placement.count.summary", "placement.count.total-accurate", "placement.count.total-estimate",
            "placement.export.disabled",
        ]);
        PlacementCases.Live.ShouldAllBe(@case => @case.Snapshot == PlacementFixtures.Detached);
        PlacementCases.Live.Single(@case => @case.Host == Host.Leak).Id.ShouldBe("placement.search.leak");
    }

    [Fact]
    public void Refusals_AreExactStatusAndCodeGuards()
    {
        PlacementCases.Refusals.Select(refusal => $"{refusal.Request} {refusal.Status} {refusal.Code}").ShouldBe(
        [
            "/Patient?_id=tok-pat-east&_count=0 400 not-supported",
            "/Patient?_id=tok-pat-east&_summary=count 400 not-supported",
            "/Patient?_id=tok-pat-east&_total=accurate 400 not-supported",
            "/Patient?_id=tok-pat-east&_total=estimate 400 not-supported",
            "/$export 501 not-supported",
        ]);
    }

    [Theory]
    [InlineData("placement.search.owner", "Search", "Search", "None", 1, 1)]
    [InlineData("placement.include.collision", "Include", "Include", "None", 3, 3)]
    [InlineData("placement.revinclude.owner", "RevInclude", "RevInclude", "None", 1, 1)]
    [InlineData("placement.chain.local", "Chain", "Chain", "None", 2, 4)]
    [InlineData("offline.count.owner", "Count", "Search", "CountOnly", 20, 1)]
    [InlineData("offline.count.collisions", "Count", "Search", "CountOnly", 0, 2)]
    [InlineData("offline.count.paged", "Count", "Search", "Total", 1, 2)]
    [InlineData("offline.count.include-paged", "Count", "Include", "Total", 1, 2)]
    public void Case_DerivesItsSurfaceAndControlsFromItsQuery(string id, string surface, string rowSurface, string form, int pageSize, int total)
    {
        PlacementCase @case = PlacementCases.Get(id);

        @case.Surface.ShouldBe(Enum.Parse<Surface>(surface));
        @case.RowSurface.ShouldBe(Enum.Parse<Surface>(rowSurface));
        @case.CountForm.ShouldBe(Enum.Parse<CountForm>(form));
        @case.PageSize.ShouldBe(pageSize);
        @case.ExpectedTotal.ShouldBe(total);
        @case.Request.ShouldBe("/" + @case.Query);
    }

    [Fact]
    public void DistributedChain_SelectsObservationsByTheirOwnersPatient_NotBySameIdPatients()
    {
        PlacementCase chain = PlacementCases.Get("placement.chain.distributed");

        chain.Expected.Matches.Select(key => key.ToString()).ShouldBe(
            ["east:Observation/obs-dup", "east:Observation/ref-dup-own", "west:Observation/obs-dup-xref"]);
        chain.PageSize.ShouldBe(20);
    }

    [Fact]
    public void CountCases_ArePairedWithTheirRowWalks()
    {
        PlacementCases.Get("offline.count.owner").Companion!.Id.ShouldBe("placement.search.owner");
        PlacementCases.Get("offline.count.collisions").Companion!.Id.ShouldBe("placement.search.collision");
        PlacementCases.Get("offline.count.owner").Expected.Matches.ShouldBe(PlacementCases.Get("placement.search.owner").Expected.Matches);
    }

    // Count-only (_summary=count or _count=0) is one plan (spec §7.2); an ordinary _total beside it, in either order,
    // does not turn the case back into a row walk.
    [Theory]
    [InlineData("Patient?_id=tok-pat-east&_summary=count&_total=accurate")]
    [InlineData("Patient?_id=tok-pat-east&_total=accurate&_summary=count")]
    [InlineData("Patient?_id=tok-pat-east&_summary=count&_total=estimate")]
    [InlineData("Patient?_id=tok-pat-east&_total=estimate&_summary=count")]
    [InlineData("Patient?_id=tok-pat-east&_count=0&_total=accurate")]
    [InlineData("Patient?_id=tok-pat-east&_total=accurate&_count=0")]
    public void CountOnly_BesideAnOrdinaryTotal_StaysCountOnly(string query)
    {
        PlacementCase @case = Pair(query, PlacementFixtures.Detached, "east:Patient/tok-pat-east", PlacementCases.Get("placement.search.owner"));

        @case.CountForm.ShouldBe(CountForm.CountOnly);
        @case.Surface.ShouldBe(Surface.Count);
    }

    private static readonly Dictionary<string, (Func<PlacementCase> Build, string Fragment)> Mispaired = new(StringComparer.Ordinal)
    {
        ["count-only without a companion"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", PlacementFixtures.Detached, "east:Patient/tok-pat-east", null),
            "Count-only case 'paired' has no companion row walk"),
        ["count over another snapshot's walk"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", PlacementFixtures.StageOnlyPatient, "east:Patient/tok-pat-east", PlacementCases.Get("placement.search.owner")),
            "companion 'placement.search.owner' runs over another snapshot"),
        ["public count over the leak-host walk"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", PlacementFixtures.Detached, "east:Patient/tok-pat-east", PlacementCases.Get("placement.search.leak")),
            "companion 'placement.search.leak' runs on another host"),
        ["count over another predicate's walk"] = (
            () => Pair("Patient?name=Orchid&_summary=count", PlacementFixtures.Detached, "east:Patient/dup,west:Patient/dup", PlacementCases.Get("placement.search.owner")),
            "companion 'placement.search.owner' selects by another predicate"),
        ["count over a count"] = (
            () => Pair("Patient?_id=tok-pat-east&_count=0", PlacementFixtures.Detached, "east:Patient/tok-pat-east", PlacementCases.Get("offline.count.owner")),
            "companion 'offline.count.owner' is not a row walk"),
        ["row walk with a companion"] = (
            () => Pair("Patient?_id=tok-pat-east&_count=1", PlacementFixtures.Detached, "east:Patient/tok-pat-east", PlacementCases.Get("placement.search.owner")),
            "Case 'paired' is not count-only, so it pairs with no companion"),
    };

    public static TheoryData<string> MispairedNames => [.. Mispaired.Keys];

    [Theory]
    [MemberData(nameof(MispairedNames))]
    public void CountPairing_ThatCouldHideACancellation_IsRefused(string pairing)
    {
        (Func<PlacementCase> build, string fragment) = Mispaired[pairing];

        Should.Throw<ArgumentException>(build).Message.ShouldContain(fragment, Case.Sensitive);
    }

    private static PlacementCase Pair(string query, PlacementSnapshot snapshot, string matches, PlacementCase? companion) =>
        new("paired", Host.Public, query, snapshot, new ExpectedAnswer([.. matches.Split(',').Select(ResourceKey.Parse)], []), [], companion);

    [Theory]
    [InlineData("east:Patient/dup", "", "pins matches [east:Patient/dup]")]
    [InlineData("east:Patient/tok-pat-east,stage:Patient/tok-pat-east", "", "pins matches [east:Patient/tok-pat-east, stage:Patient/tok-pat-east]")]
    [InlineData("east:Patient/tok-pat-east", "east:Patient/tok-pat-east>east:Observation/tok-e-1", "edges [east:Patient/tok-pat-east -> east:Observation/tok-e-1]")]
    public void Case_WithAPinTheResolverDisagreesWith_IsRefused(string matches, string edges, string fragment)
    {
        ArgumentException refused = Should.Throw<ArgumentException>(() => new PlacementCase(
            "wrong",
            Host.Public,
            "Patient?_id=tok-pat-east",
            PlacementFixtures.Detached,
            new ExpectedAnswer(
                [.. matches.Split(',').Select(ResourceKey.Parse)],
                [.. edges.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(edge => edge.Split('>')).Select(pair => new IncludeEdge(ResourceKey.Parse(pair[0]), ResourceKey.Parse(pair[1])))]),
            [],
            null));

        refused.Message.ShouldContain(fragment, Case.Sensitive);
        refused.Message.ShouldContain("the resolver answers [east:Patient/tok-pat-east]", Case.Sensitive);
    }

    [Theory]
    [InlineData("Patient?_id=tok-pat-east&_summary=data")]
    [InlineData("Patient?_id=tok-pat-east&_summary=true")]
    [InlineData("Patient?_id=tok-pat-east&_sort=family")]
    public void Case_OutsideTheGrammar_IsRefused(string query)
    {
        Should.Throw<ArgumentException>(() => new PlacementCase(
            "outside", Host.Public, query, PlacementFixtures.Detached, new ExpectedAnswer([ResourceKey.Parse("east:Patient/tok-pat-east")], []), [], null));
    }
}
