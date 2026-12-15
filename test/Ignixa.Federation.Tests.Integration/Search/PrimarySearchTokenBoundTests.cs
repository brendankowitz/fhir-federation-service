using System.Net;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A caller's token list, or a chain terminal's, longer than a shard's certified token bound is refused by the planner, so
/// the host answers 400 <c>too-costly</c> before any shard is called; the list is never split or truncated. A list at the
/// bound, and any list on an unbounded view, is searched as before.
/// </summary>
public sealed class PrimarySearchTokenBoundTests
{
    [Theory]
    [InlineData("/Observation?code=a,b,c")]
    [InlineData("/Patient?_id=a,b,c")]
    [InlineData("/Patient?_has:Observation:subject:code=a,b,c")]
    [InlineData("/Observation?code=a,b,c&_summary=count")]
    public async Task AListOverTheBound_IsTooCostly_WithNoShardCall(string search)
    {
        using SearchHost host = Start(maxTokenAlternatives: 2);

        SearchResult refused = await host.GetAsync(search);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.IssueCode.ShouldBe("too-costly");
        refused.Body.ShouldNotContain("a,b");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(2, "/Observation?code=a,b")]
    [InlineData(null, "/Observation?code=a,b,c,d,e")]
    public async Task AListAtTheBoundOrWithoutOne_IsSearched(int? bound, string search)
    {
        using SearchHost host = Start(maxTokenAlternatives: bound);

        SearchResult result = await host.GetAsync(search);

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        host.Shards.Calls.ShouldNotBeEmpty();
    }

    private static SearchHost Start(int? maxTokenAlternatives) =>
        SearchHost.Start(setup => setup.Capabilities = SearchWorld.Capabilities(
            reverseChain: true, exactCountShapes: ["Observation?code=,"], maxTokenAlternatives: maxTokenAlternatives));
}
