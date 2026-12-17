using Ignixa.Federation.Tests.Topology.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Topology;

/// <summary>The case inventory is fixed: its ids, the controls each query implies, and that every pin agrees with the resolver.</summary>
public sealed class TopologyCasesTests
{
    [Fact]
    public void LiveRows_AreTheThirteenDesignRowsInOrder()
    {
        string[] ids = [.. TopologyCases.Live.Select(@case => @case.Id), .. TopologyCases.Refusals.Select(refusal => refusal.Id)];

        ids.ShouldBe(
        [
            "topology.search.owner", "topology.search.leak", "topology.search.collision", "topology.include.paged",
            "topology.include.collision", "topology.revinclude.owner", "topology.chain.local", "topology.chain.distributed",
            "topology.count.zero", "topology.count.summary", "topology.count.total-accurate", "topology.count.total-estimate",
            "topology.export.disabled",
        ]);
        TopologyCases.Live.ShouldAllBe(@case => @case.Snapshot == TopologyFixtures.Detached);
        TopologyCases.Live.Single(@case => @case.Host == Host.Leak).Id.ShouldBe("topology.search.leak");
    }

    [Fact]
    public void Refusals_AreExactStatusAndCodeGuards()
    {
        TopologyCases.Refusals.Select(refusal => $"{refusal.Request} {refusal.Status} {refusal.Code}").ShouldBe(
        [
            "/Patient?_id=tok-pat-east&_count=0 400 not-supported",
            "/Patient?_id=tok-pat-east&_summary=count 400 not-supported",
            "/Patient?_id=tok-pat-east&_total=accurate 400 not-supported",
            "/Patient?_id=tok-pat-east&_total=estimate 400 not-supported",
            "/$export 501 not-supported",
        ]);
    }

    [Theory]
    [InlineData("topology.search.owner", "Search", "Search", "None", 1, 1)]
    [InlineData("topology.include.collision", "Include", "Include", "None", 3, 3)]
    [InlineData("topology.revinclude.owner", "RevInclude", "RevInclude", "None", 1, 1)]
    [InlineData("topology.chain.local", "Chain", "Chain", "None", 2, 4)]
    [InlineData("offline.count.moved", "Count", "Search", "CountOnly", 20, 1)]
    [InlineData("offline.count.collisions", "Count", "Search", "CountOnly", 0, 2)]
    [InlineData("offline.count.paged", "Count", "Search", "Total", 1, 2)]
    [InlineData("offline.count.include-paged", "Count", "Include", "Total", 1, 2)]
    public void Case_DerivesItsSurfaceAndControlsFromItsQuery(string id, string surface, string rowSurface, string form, int pageSize, int total)
    {
        TopologyCase @case = TopologyCases.Get(id);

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
        TopologyCase chain = TopologyCases.Get("topology.chain.distributed");

        chain.Expected.Matches.Select(key => key.ToString()).ShouldBe(
            ["east:Observation/obs-dup", "east:Observation/ref-dup-own", "west:Observation/obs-dup-xref"]);
        chain.PageSize.ShouldBe(20);
    }

    [Fact]
    public void CountCases_ArePairedWithTheirRowWalks()
    {
        TopologyCases.Get("offline.count.moved").Companion!.Id.ShouldBe("topology.search.owner");
        TopologyCases.Get("offline.count.collisions").Companion!.Id.ShouldBe("topology.search.collision");
        TopologyCases.Get("offline.count.moved").Expected.Matches.ShouldBe(TopologyCases.Get("topology.search.owner").Expected.Matches);
    }

    private static readonly Dictionary<string, (Func<TopologyCase> Build, string Fragment)> Mispaired = new(StringComparer.Ordinal)
    {
        ["count-only without a companion"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", TopologyFixtures.Detached, "east:Patient/tok-pat-east", null),
            "Count-only case 'paired' has no companion row walk"),
        ["relocated count over the detached walk"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", TopologyFixtures.Relocated, "dest:Patient/tok-pat-east", TopologyCases.Get("topology.search.owner")),
            "companion 'topology.search.owner' runs over another snapshot"),
        ["public count over the leak-host walk"] = (
            () => Pair("Patient?_id=tok-pat-east&_summary=count", TopologyFixtures.Detached, "east:Patient/tok-pat-east", TopologyCases.Get("topology.search.leak")),
            "companion 'topology.search.leak' runs on another host"),
        ["count over another predicate's walk"] = (
            () => Pair("Patient?name=Orchid&_summary=count", TopologyFixtures.Detached, "east:Patient/dup,west:Patient/dup", TopologyCases.Get("topology.search.owner")),
            "companion 'topology.search.owner' selects by another predicate"),
        ["count over a count"] = (
            () => Pair("Patient?_id=tok-pat-east&_count=0", TopologyFixtures.Detached, "east:Patient/tok-pat-east", TopologyCases.Get("offline.count.moved")),
            "companion 'offline.count.moved' is not a row walk"),
        ["row walk with a companion"] = (
            () => Pair("Patient?_id=tok-pat-east&_count=1", TopologyFixtures.Detached, "east:Patient/tok-pat-east", TopologyCases.Get("topology.search.owner")),
            "Case 'paired' is not count-only, so it pairs with no companion"),
    };

    public static TheoryData<string> MispairedNames => [.. Mispaired.Keys];

    [Theory]
    [MemberData(nameof(MispairedNames))]
    public void CountPairing_ThatCouldHideACancellation_IsRefused(string pairing)
    {
        (Func<TopologyCase> build, string fragment) = Mispaired[pairing];

        Should.Throw<ArgumentException>(build).Message.ShouldContain(fragment, Case.Sensitive);
    }

    private static TopologyCase Pair(string query, TopologySnapshot snapshot, string matches, TopologyCase? companion) =>
        new("paired", Host.Public, query, snapshot, new ExpectedAnswer([.. matches.Split(',').Select(ResourceKey.Parse)], []), [], companion);

    [Theory]
    [InlineData("east:Patient/dup", "", "pins matches [east:Patient/dup]")]
    [InlineData("east:Patient/tok-pat-east,stage:Patient/tok-pat-east", "", "pins matches [east:Patient/tok-pat-east, stage:Patient/tok-pat-east]")]
    [InlineData("east:Patient/tok-pat-east", "east:Patient/tok-pat-east>east:Observation/tok-e-1", "edges [east:Patient/tok-pat-east -> east:Observation/tok-e-1]")]
    public void Case_WithAPinTheResolverDisagreesWith_IsRefused(string matches, string edges, string fragment)
    {
        ArgumentException refused = Should.Throw<ArgumentException>(() => new TopologyCase(
            "wrong",
            Host.Public,
            "Patient?_id=tok-pat-east",
            TopologyFixtures.Detached,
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
        Should.Throw<ArgumentException>(() => new TopologyCase(
            "outside", Host.Public, query, TopologyFixtures.Detached, new ExpectedAnswer([ResourceKey.Parse("east:Patient/tok-pat-east")], []), [], null));
    }
}
