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
