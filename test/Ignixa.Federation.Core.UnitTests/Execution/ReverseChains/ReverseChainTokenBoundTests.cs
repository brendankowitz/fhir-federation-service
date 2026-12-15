using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Execution.Counts;
using Ignixa.Federation.Core.UnitTests.Search;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.Includes.IncludeFixture;
using static Ignixa.Federation.Core.UnitTests.Execution.ReverseChains.ReverseChainFixture;

namespace Ignixa.Federation.Core.UnitTests.Execution.ReverseChains;

/// <summary>
/// A distributed reverse chain answers each owner with an <c>_id</c> token list of its witnessed ids, so that list is held
/// to the owner's <see cref="SearchCertification.MaxTokenAlternatives"/>. Its length is known only once the source-side
/// sub-queries have run; a list over the bound refuses the search as too costly before any primary or count request is
/// prepared for sending, never split or truncated. The count executor checks a supplied reverse-chain list the same way.
/// </summary>
public sealed class ReverseChainTokenBoundTests
{
    [Theory]
    [InlineData(2, 2, true)]
    [InlineData(2, 3, false)]
    [InlineData(null, 5, true)]
    public async Task AnOwnersIdList_IsHeldToItsBound(int? bound, int witnesses, bool admitted)
    {
        var fixture = new ReverseChainFixture { Capabilities = Bounded(bound, null) };
        fixture.Client.OnSearch(East, Page(null, [.. Enumerable.Range(1, witnesses).Select(i => Obs($"o{i}", $"Patient/p{i}"))]));
        fixture.Client.OnSearch(West, Page(null));

        if (admitted)
        {
            ReverseChainResolution resolution = await fixture.ResolveAsync(fixture.Plan());
            resolution.Targets.ShouldHaveSingleItem().Replacements[0].Split(',').Length.ShouldBe(witnesses);
            return;
        }

        ReverseChainRefusedException refused = await Should.ThrowAsync<ReverseChainRefusedException>(() => fixture.ResolveAsync(fixture.Plan()));

        refused.Reason.ShouldBe(ReverseChainRefusal.TooCostly);
        fixture.Client.Calls.ShouldAllBe(c => c.Search != null && c.Search.Type == Observation, "only the source-side sub-queries were sent");
        fixture.Client.Calls.Count.ShouldBe(2);
    }

    /// <summary>Each owner's own bound decides its list: west's two ids are over its bound of one, east's two are within three.</summary>
    [Fact]
    public async Task EachOwnerIsHeldToItsOwnBound()
    {
        var fixture = new ReverseChainFixture { Capabilities = Bounded(3, 1) };
        fixture.Client.OnSearch(East, Page(null, Obs("o1", "Patient/a"), Obs("o2", "Patient/b"), Obs("o3", "https://west.example/fhir/Patient/c"),
            Obs("o4", "https://west.example/fhir/Patient/d")));
        fixture.Client.OnSearch(West, Page(null));

        (await Should.ThrowAsync<ReverseChainRefusedException>(() => fixture.ResolveAsync(fixture.Plan()))).Reason.ShouldBe(ReverseChainRefusal.TooCostly);
    }

    /// <summary>
    /// The count executor is given its targets, so a reverse-chain replacement over an owner's current bound is refused as too
    /// costly before any count is sent, as a forward replacement over its reference bound is.
    /// </summary>
    [Theory]
    [InlineData("a,b", false)]
    [InlineData("a", true)]
    public async Task ACountReplacementOverTheOwnersBound_IsTooCostly_WithNoShardCall(string ids, bool admitted)
    {
        SearchCapabilities capabilities = TestSearch.Capabilities(
            TestSearch.Certification(exactCountShapes: ["Patient?_id=,"], maxTokenAlternatives: 1),
            TestSearch.Certification(exactCountShapes: ["Patient?_id=,"], maxTokenAlternatives: 1));
        QueryPlan plan = CountFixture.Plan(capabilities, "Patient", Has + "=1&_summary=count");
        var client = new FakeShardClient();
        client.Answer(East, 2);
        client.Answer(West, 0);
        ShardCountTarget[] targets =
        [
            ShardCountTarget.Search(East, ShardSearchMethod.Get, new Dictionary<int, string> { [0] = ids }),
            ShardCountTarget.ProvenEmpty(West),
        ];

        if (admitted)
        {
            (await CountFixture.Executor(client, capabilities).ExecuteAsync(plan, targets, 2, CountFixture.Token)).ShouldBe(2);
            return;
        }

        await Should.ThrowAsync<FetchBudgetExhaustedException>(() => CountFixture.Executor(client, capabilities).ExecuteAsync(plan, targets, 2, CountFixture.Token));
        client.Calls.ShouldBeEmpty();
    }

    private static SearchCapabilities Bounded(int? east, int? west) =>
        TestSearch.Capabilities(TestSearch.Certification(maxTokenAlternatives: east), TestSearch.Certification(maxTokenAlternatives: west));
}
