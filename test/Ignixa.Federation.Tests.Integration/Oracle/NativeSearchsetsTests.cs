using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// The emulated Passthrough federation merges each shard's own pages. A page that is not a searchset must fail the merge,
/// or a bogus 200 from the shard expected to return nothing could pass the negative control as an empty answer.
/// </summary>
public sealed class NativeSearchsetsTests
{
    private static readonly OracleBases Bases = new(
        new Dictionary<string, string> { ["east"] = "https://127.0.0.1:5101/tenant/1", ["west"] = "https://127.0.0.1:5102/" },
        "https://127.0.0.1:5100/tenant/1");

    public static TheoryData<string> NotSearchsets => new()
    {
        """{"resourceType": "OperationOutcome", "issue": []}""",
        """{"resourceType": "Bundle", "type": "collection", "entry": []}""",
        """{"resourceType": "Bundle", "type": "searchset", "entry": {}}""",
        """{"resourceType": "Bundle", "type": "searchset", "entry": [42]}""",
        """{"resourceType": "Bundle", "type": "searchset", "entry": [{"resource": {"resourceType": "Observation", "id": "x"}, "search": {"mode": "match"}}]}""",
        """{"resourceType": "Bundle", "type": "searchset", "entry": [{"fullUrl": "Observation/x", "search": {"mode": "match"}}]}""",
        """{"resourceType": "Bundle", "type": "searchset", "entry": [{"fullUrl": "Observation/x", "resource": {"resourceType": "Observation", "id": "x"}}]}""",
        """[]""",
    };

    [Theory]
    [MemberData(nameof(NotSearchsets))]
    public void AShardPageThatIsNotASearchset_FailsTheMerge_EvenOnTheShardExpectedToReturnNothing(string bogus)
    {
        IReadOnlyList<JsonNode> east = [Searchset(("Observation/obs-orchid-1", "match"))];
        IReadOnlyList<JsonNode> west = [JsonNode.Parse(bogus)!];

        Should.Throw<InvalidDataException>(() => NativeSearchsets.Merge([("east", Bases.Shards["east"], east), ("west", Bases.Shards["west"], west)]))
            .Message.ShouldContain("west");
    }

    [Fact]
    public void ValidPages_MergeIntoOneSearchset_WithRelativeFullUrlsResolvedAgainstTheirOwnersBase()
    {
        JsonNode merged = NativeSearchsets.Merge(
        [
            ("east", Bases.Shards["east"], [Searchset(("Observation/obs-orchid-1", "match"))]),
            ("west", Bases.Shards["west"], [Searchset()]),
        ]);

        merged["type"]!.GetValue<string>().ShouldBe("searchset");
        ((JsonArray)merged["entry"]!).Select(entry => (string?)entry!["fullUrl"]).ShouldBe([Bases.Shards["east"] + "Observation/obs-orchid-1"]);
    }

    /// <summary>The negative control still fails with exactly the missed cross-shard match when both pages are valid.</summary>
    [Fact]
    public void TheCrossShardControl_OverValidPages_ReportsExactlyTheMissedMatch()
    {
        BoundCase distributed = OracleFixtures.Bind("chain.cross-shard.distributed", "cross-shard", Bases);
        JsonNode merged = NativeSearchsets.Merge(
        [
            ("east", Bases.Shards["east"], [Searchset(("Observation/obs-orchid-1", "match"))]),
            ("west", Bases.Shards["west"], [Searchset()]),
        ]);
        JsonNode oracle = NativeSearchsets.Resolve(Searchset(("Observation/obs-orchid-1", "match"), ("Observation/obs-orchid-2", "match")), Bases.Oracle!);

        OraclePageComparator.Compare(distributed, [merged], [oracle])
            .ShouldBe(["[chain.cross-shard.distributed] federation: missing match Observation/obs-orchid-2 (returned 0, expected 1)"]);
    }

    /// <summary>
    /// A native page's <c>next</c> links that can't be followed to the rest of the search on the same shard: no url, an
    /// empty url, a relative url, another host, another port, another tenant on the same server, and two <c>next</c> links.
    /// </summary>
    public static TheoryData<string> MalformedNextLinks => new()
    {
        """[{"relation": "next"}]""",
        """[{"relation": "next", "url": ""}]""",
        """[{"relation": "next", "url": "Observation?_count=1&ct=abc"}]""",
        """[{"relation": "next", "url": "https://other.example.org/tenant/1/Observation?_count=1&ct=abc"}]""",
        """[{"relation": "next", "url": "https://127.0.0.1:5199/tenant/1/Observation?_count=1&ct=abc"}]""",
        """[{"relation": "next", "url": "https://127.0.0.1:5102/tenant/2/Observation?_count=1&ct=abc"}]""",
        """[{"relation": "next", "url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"}, {"relation": "next", "url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=def"}]""",
    };

    [Theory]
    [MemberData(nameof(MalformedNextLinks))]
    public void AMalformedNextLink_IsRejected_BeforeTheNativeSearchIsTreatedAsComplete(string links)
    {
        const string WestBase = "https://127.0.0.1:5102/tenant/1";
        JsonObject page = Searchset();
        page["link"] = JsonNode.Parse(links);

        Should.Throw<InvalidDataException>(() => NativeSearchsets.NextLink(page, WestBase, "west page 1")).Message.ShouldContain("west page 1");
        Should.Throw<InvalidDataException>(() => NativeSearchsets.Merge(
        [
            ("east", Bases.Shards["east"], [Searchset(("Observation/obs-orchid-1", "match"))]),
            ("west", WestBase, [page]),
        ])).Message.ShouldContain("west");
    }

    /// <summary>
    /// Malformed <c>link</c> containers and members: an explicit null, a lone link object instead of an array (here a <c>next</c>, which would
    /// otherwise be dropped as if the page were the last), and members that are a string, null, an array, lack a
    /// <c>relation</c>, or have a numeric one. None of them may pass as "no next link".
    /// </summary>
    public static TheoryData<string> MalformedLinks => new()
    {
        """null""",
        """{"relation": "next", "url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"}""",
        """["https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"]""",
        """[null]""",
        """[[{"relation": "next", "url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"}]]""",
        """[{"url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"}]""",
        """[{"relation": 1, "url": "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc"}]""",
    };

    [Theory]
    [MemberData(nameof(MalformedLinks))]
    public void AMalformedLinkContainerOrMember_IsRejected_OnTheLastMergedPage(string links)
    {
        const string WestBase = "https://127.0.0.1:5102/tenant/1";
        JsonObject page = Searchset();
        page["link"] = JsonNode.Parse(links);

        Should.Throw<InvalidDataException>(() => NativeSearchsets.Merge(
        [
            ("east", Bases.Shards["east"], [Searchset(("Observation/obs-orchid-1", "match"))]),
            ("west", WestBase, [page]),
        ])).Message.ShouldContain("west page 1");
    }

    /// <summary>A page with no <c>next</c> relation ends the search; other relations don't count as one.</summary>
    [Fact]
    public void APageWithoutANextRelation_IsComplete()
    {
        JsonObject page = Searchset();
        page["link"] = JsonNode.Parse("""[{"relation": "self", "url": "https://127.0.0.1:5102/Observation?_count=1"}]""");

        NativeSearchsets.NextLink(page, "https://127.0.0.1:5102", "west page 1").ShouldBeNull();
        NativeSearchsets.NextLink(Searchset(), "https://127.0.0.1:5102", "west page 1").ShouldBeNull();
    }

    /// <summary>A well-formed <c>next</c> on the shard's own base is followed; on the last merged page it means the pages are incomplete.</summary>
    [Fact]
    public void AWellFormedNextLink_IsFollowed_AndMayNotEndTheMergedPages()
    {
        const string WestBase = "https://127.0.0.1:5102/tenant/1";
        const string Next = "https://127.0.0.1:5102/tenant/1/Observation?_count=1&ct=abc";
        JsonObject first = Searchset(("Observation/obs-1", "match"));
        first["link"] = JsonNode.Parse($$"""[{"relation": "self", "url": "{{WestBase}}/Observation?_count=1"}, {"relation": "next", "url": "{{Next}}"}]""");

        NativeSearchsets.NextLink(first, WestBase, "west page 1").ShouldBe(Next);
        ((JsonArray)NativeSearchsets.Merge([("west", WestBase, [first, Searchset(("Observation/obs-2", "match"))])])["entry"]!).Count.ShouldBe(2);
        Should.Throw<InvalidDataException>(() => NativeSearchsets.Merge([("west", WestBase, [first])])).Message.ShouldContain("west page 1");
    }

    private static JsonObject Searchset(params (string FullUrl, string Mode)[] entries) => new JsonObject
    {
        ["resourceType"] = "Bundle",
        ["type"] = "searchset",
        ["entry"] = new JsonArray([.. entries.Select(entry => (JsonNode)new JsonObject
        {
            ["fullUrl"] = entry.FullUrl,
            ["resource"] = new JsonObject { ["resourceType"] = entry.FullUrl.Split('/')[0], ["id"] = entry.FullUrl.Split('/')[1] },
            ["search"] = new JsonObject { ["mode"] = entry.Mode },
        })]),
    };
}
