using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Search;
using Ignixa.Federation.Core.UnitTests.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.Includes.IncludeFixture;

namespace Ignixa.Federation.Core.UnitTests.Execution.Includes;

/// <summary>
/// A forward include's <c>_id</c> fetch is a token OR list, so it is held to the owner's
/// <see cref="SearchCertification.MaxTokenAlternatives"/> as the hop recorded it: a group of more ids is fetched as lists of
/// at most the bound, in discovery order, each its own initial request with its own <c>next</c> chain. Ids are distinct,
/// so the lists select disjoint resources: fully drained, they hold exactly the unsplit includes, emitted in list order and
/// then each backend's order. A federation continuation never carries include state, so nothing about paging changes.
/// </summary>
public sealed class ForwardIncludeTokenBoundTests
{
    [Theory]
    [InlineData(3, new[] { "p1,p2,p3" })]
    [InlineData(4, new[] { "p1,p2,p3", "p4" })]
    [InlineData(7, new[] { "p1,p2,p3", "p4,p5,p6", "p7" })]
    public async Task AGroup_IsFetchedInListsOfAtMostTheOwnersBound(int targets, string[] lists)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var client = new FakeShardClient();
        ShardEntry[] patients = [.. Ids(targets).Select(id => Pat(East, id))];
        client.ServeIds(East, patients);

        IncludeResult result = await Resolver(client).ResolveAsync([.. Ids(targets).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(3, 3));

        client.Searches().ShouldBe([.. lists.Select(list => "east Patient?_id=" + list)]);
        result.Rendered().ShouldBe([.. Ids(targets).Select(id => $"east/Patient/{id}@1")]);
        result.Fetches.ShouldBe(lists.Length);
        client.Calls.Select(c => c.Search!.PageSize).ShouldBe([.. lists.Select(list => list.Split(',').Length)]);
    }

    [Fact]
    public async Task EachOwnerIsHeldToItsOwnBound_InGroupOrder()
    {
        var client = new FakeShardClient();
        client.ServeIds(East, [.. Ids(4).Select(id => Pat(East, id))]);
        client.ServeIds(West, [.. Ids(4).Select(id => Pat(West, id))]);

        await Resolver(client).ResolveAsync(
            [.. Ids(4).Select(id => Obs("o-" + id, "Patient/" + id)), .. Ids(4).Select(id => Obs(West, "w-" + id, "Patient/" + id))],
            Subject(2, 3));

        client.Searches().ShouldBe(["east Patient?_id=p1,p2", "east Patient?_id=p3,p4", "west Patient?_id=p1,p2,p3", "west Patient?_id=p4"]);
    }

    [Fact]
    public async Task WithoutABound_TheWholeGroupIsOneList()
    {
        var client = new FakeShardClient();
        client.ServeIds(East, [.. Ids(7).Select(id => Pat(East, id))]);

        await Resolver(client).ResolveAsync([.. Ids(7).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(null, null));

        client.Searches().ShouldBe(["east Patient?_id=p1,p2,p3,p4,p5,p6,p7"]);
    }

    /// <summary>A row for an id another list asks for was not requested by this one: it breaks the shard contract.</summary>
    [Fact]
    public async Task ARowForAnIdOfAnotherList_BreaksTheContract()
    {
        var client = new FakeShardClient();
        client.OnSearch(East, Page(null, Pat(East, "p4")));

        ShardFailureException failure = await Should.ThrowAsync<ShardFailureException>(() =>
            Resolver(client).ResolveAsync([.. Ids(4).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(3, 3)));

        failure.Reason.ShouldBe(ShardFailureReason.ContractViolation);
        client.Calls.Count.ShouldBe(1);
    }

    /// <summary>
    /// Overflow is proved across lists as within one: the second list asks only for the free slots plus one, and once a further
    /// distinct resource proves overflow no later list is measured or sent.
    /// </summary>
    [Fact]
    public async Task OverflowInALaterList_StopsBeforeAnyFurtherList()
    {
        var client = new FakeShardClient();
        client.ServeIds(East, [.. Ids(7).Select(id => Pat(East, id))]);
        var measured = new List<ShardSearchRequest>();

        IncludeResult result = await Resolver(client, maxIncludesPerPage: 4, fits: r => { measured.Add(r); return true; })
            .ResolveAsync([.. Ids(7).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(3, 3));

        client.Searches().ShouldBe(["east Patient?_id=p1,p2,p3", "east Patient?_id=p4,p5,p6"]);
        client.Calls[1].Search!.PageSize.ShouldBe(2);
        measured.Count.ShouldBe(2);
        result.Rendered().ShouldBe(["east/Patient/p1@1", "east/Patient/p2@1", "east/Patient/p3@1", "east/Patient/p4@1"]);
        result.Outcomes.ShouldContain(o => o.Kind == IncludeOutcomeKind.Truncated);
    }

    /// <summary>Each list is measured just before it is sent; one that does not fit refuses the search, the earlier lists sent.</summary>
    [Fact]
    public async Task EachListIsMeasuredBeforeItIsSent()
    {
        var client = new FakeShardClient();
        client.ServeIds(East, [.. Ids(4).Select(id => Pat(East, id))]);

        await Should.ThrowAsync<ForwardIncludeRequestTooLargeException>(() =>
            Resolver(client, fits: r => r.Parameters.Single().Value != "p4")
                .ResolveAsync([.. Ids(4).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(3, 3)));

        client.Searches().ShouldBe(["east Patient?_id=p1,p2,p3"]);
    }

    /// <summary>A list still follows its backend's next links to the end before the next list is sent.</summary>
    [Fact]
    public async Task EachListFollowsItsOwnNextLinks()
    {
        var client = new FakeShardClient();
        client.OnSearch(East, (request, _) =>
        {
            string[] ids = RequestedIds(request);
            if (ids.Length == 1)
            {
                return Task.FromResult(Page(null, Pat(East, ids[0])));
            }

            ShardCursor next = Cursor(request, TestShards.MicrosoftFhirServer, "rest-" + ids[0]);
            client.OnContinue(next, Page(null, [.. ids.Skip(1).Select(id => Pat(East, id))]));
            return Task.FromResult(Page(next, Pat(East, ids[0])));
        });

        IncludeResult result = await Resolver(client).ResolveAsync([.. Ids(4).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(3, 3));

        client.Calls.Select(c => c.Search is null ? "next" : string.Join(",", RequestedIds(c.Search))).ShouldBe(["p1,p2,p3", "next", "p4"]);
        result.Rendered().ShouldBe(["east/Patient/p1@1", "east/Patient/p2@1", "east/Patient/p3@1", "east/Patient/p4@1"]);
    }

    /// <summary>
    /// Lists are emitted in list order, each in its backend's order, which is not the order one unsplit search would return:
    /// a backend that answers in reverse yields p2, p1, p3 split and p3, p2, p1 unsplit. Under overflow the retained includes
    /// are therefore the first ones in that chunk order, not the unsplit search's.
    /// </summary>
    [Theory]
    [InlineData(2, 1000, new[] { "p2", "p1", "p3" })]
    [InlineData(null, 1000, new[] { "p3", "p2", "p1" })]
    [InlineData(2, 2, new[] { "p2", "p1" })]
    [InlineData(null, 2, new[] { "p3", "p2" })]
    public async Task IncludesFollowListOrder_ThenEachBackendsOrder(int? bound, int maxIncludes, string[] retained)
    {
        ArgumentNullException.ThrowIfNull(retained);
        var client = new FakeShardClient();
        client.OnSearch(East, (request, _) => Task.FromResult(Page(null, [.. RequestedIds(request).Reverse().Select(id => Pat(East, id))])));

        IncludeResult result = await Resolver(client, maxIncludesPerPage: maxIncludes)
            .ResolveAsync([.. Ids(3).Select(id => Obs("o-" + id, "Patient/" + id))], Subject(bound, bound));

        result.Rendered().ShouldBe([.. retained.Select(id => $"east/Patient/{id}@1")]);
    }

    private static IEnumerable<string> Ids(int count) => Enumerable.Range(1, count).Select(i => "p" + i);

    // The Observation:subject:Patient include, planned over east and west certifying the given token bounds.
    private static PlannedOccurrence Subject(int? east, int? west) =>
        TestSearch.PlanOk(
                "Observation",
                "_include=Observation:subject:Patient",
                TestSearch.Planner(TestSearch.Capabilities(
                    TestSearch.Certification(maxTokenAlternatives: east), TestSearch.Certification(maxTokenAlternatives: west))))
            .Occurrences.Single(o => o.Kind == OccurrenceKind.Include);
}
