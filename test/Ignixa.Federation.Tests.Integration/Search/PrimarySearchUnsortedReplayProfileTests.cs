using System.Net;
using System.Text;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Continuations;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A continuation of an ordinary unsorted search, or of a shard-local forward chain the operator lists as passthrough, whose
/// resume owner's profile changed in place: the profile keeps its name, so the registry revision and the replanned streams are
/// unchanged, but the owner may no longer accept the saved page size or redeem the saved cursor the way it was issued. Such a
/// continuation is 410 before any owner client is constructed; a continuation the owner still accepts pages on.
/// </summary>
public sealed class PrimarySearchUnsortedReplayProfileTests
{
    private const string PassthroughKey = "Federation:ChainResolution:Passthrough:0";
    private const string Path = "Observation.subject:Patient";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task APostOriginCursorWhoseOwnerNowRedeemsItAnotherWayIsGoneBeforeAnyClient(bool chained, bool policyChanged)
    {
        Shape shape = Shape.For(chained);
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(ring);

        // East holds two matches, so its one-entry page leaves a saved cursor of its POST stream, followed with GET.
        SearchResult first = await issuer.PostFormAsync($"/{shape.Type}/_search", shape.Criteria + "&_count=1");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.Dup)]);
        issuer.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.PostSearch, shape.Criteria, 1, null)]);
        string next = first.Link("next").ShouldNotBeNull();

        // Same profile name, so the same registry revision and replanned streams; only how east redeems its POST cursors moves.
        using SearchHost redeemer = Start(ring, East(SearchWorld.PostCapable.MaxCount,
            policyChanged ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet));

        SearchResult followed = await redeemer.FollowAsync(next);

        if (policyChanged)
        {
            ShouldBeGoneBeforeAnyClient(redeemer, followed);
            return;
        }

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastOnly)]);
        ShardCall follow = redeemer.Shards.Calls.ShouldHaveSingleItem();
        (follow.Shard, follow.Method, follow.Parameters).ShouldBe(("east", (ShardSearchMethod?)null, (string?)null));
        follow.Target.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGetOriginCursorStillPagesWhenItsOwnerNowRepostsPostCursors(bool chained)
    {
        Shape shape = Shape.For(chained);
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(ring);
        SearchResult first = await issuer.GetAsync($"/{shape.Type}?{shape.Criteria}&_count=1");
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.Dup)]);
        string next = first.Link("next").ShouldNotBeNull();

        // A GET stream's cursors are always followed with GET, so the changed POST policy leaves this cursor redeemable.
        using SearchHost redeemer = Start(ring, East(SearchWorld.PostCapable.MaxCount, NextLinkRedemption.RepostToSearch));

        SearchResult followed = await redeemer.FollowAsync(next);

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastOnly)]);
        ShardCall follow = redeemer.Shards.Calls.ShouldHaveSingleItem();
        (follow.Shard, follow.Method, follow.Parameters).ShouldBe(("east", (ShardSearchMethod?)null, (string?)null));
        follow.Target.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false, 100)]
    [InlineData(false, 2)]
    [InlineData(false, 1)]
    [InlineData(true, 100)]
    [InlineData(true, 2)]
    [InlineData(true, 1)]
    public async Task AReplayedOwnerSearchBeyondTheOwnersCurrentMaxCountIsGoneBeforeAnyClient(bool chained, int westMaxCount)
    {
        Shape shape = Shape.For(chained);
        using var ring = new IsolatedKeyRing();

        // East serves its two matches one per page, so a page of three is still short after east's first page and west's
        // speculative first page asks for the two the page then needs. Only one of them fits, so the gateway's own next link
        // replays west's sent request of 2 from inside that page, while every stream's template asks for 3.
        BackendProfile east = East(maxCount: 1, NextLinkRedemption.FollowGet);
        using SearchHost issuer = Start(ring, east);
        SearchResult first = await issuer.GetAsync($"/{shape.Type}?{shape.Criteria}&_count=3");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.Dup), shape.East(shape.EastOnly), shape.West(shape.Dup)]);
        issuer.Shards.Calls.ShouldBe(
            [
                new ShardCall("east", ShardSearchMethod.Get, shape.Criteria, 1, null),
                new ShardCall("east", null, null, 0, $"https://fhir-east.example.org/{shape.Type}?_getpages=opaque-east&_offset=1&_count=1"),
                new ShardCall("west", ShardSearchMethod.Get, shape.Criteria, 2, null),
            ],
            ignoreOrder: true);
        string next = first.Link("next").ShouldNotBeNull();

        // Same profile name, so the same registry revision and replanned streams; only west's _count ceiling moves.
        using SearchHost redeemer = Start(ring, east, West(westMaxCount));

        SearchResult followed = await redeemer.FollowAsync(next);

        if (westMaxCount < 2)
        {
            ShouldBeGoneBeforeAnyClient(redeemer, followed);
            return;
        }

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe([shape.West(shape.WestOnly)]);
        followed.Link("next").ShouldBeNull();
        redeemer.Shards.Calls.ShouldBe([new ShardCall("west", ShardSearchMethod.Get, shape.Criteria, 2, null)]);
    }

    private static void ShouldBeGoneBeforeAnyClient(SearchHost redeemer, SearchResult refused)
    {
        refused.StatusCode.ShouldBe(HttpStatusCode.Gone, refused.Body);
        refused.IssueCode.ShouldBe("not-found");
        redeemer.Shards.Views.ShouldBeEmpty();
        redeemer.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// A host with the forward chain listed as passthrough and a second east <c>Observation</c>, so both searches have two east
    /// matches; <paramref name="east"/> and <paramref name="west"/> replace a shard's profile in place under the same name.
    /// </summary>
    private static SearchHost Start(IsolatedKeyRing ring, BackendProfile? east = null, BackendProfile? west = null) =>
        SearchHost.Start(setup =>
        {
            setup.Protection = ring.CreateProvider();
            setup.Settings[PassthroughKey] = Path;
            setup.Shards.Resources = CorpusWithSecondEastObservation();
            setup.Capabilities = SearchWorld.Capabilities(
                forwardChain: true, registry: SearchWorld.ReverseRegistry(extraWitnessShard: false, east, west));
        });

    private static BackendProfile East(int maxCount, NextLinkRedemption redemption) =>
        new(SearchWorld.PostCapable.Name, SupportsPostSearch: true, maxCount, redemption, null);

    private static BackendProfile West(int maxCount) =>
        new(SearchWorld.GetOnly.Name, SupportsPostSearch: false, maxCount, SearchWorld.GetOnly.NextLinkRedemption, null);

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> CorpusWithSecondEastObservation()
    {
        var resources = SearchWorld.Resources.ToDictionary(StringComparer.Ordinal);
        const string second = """
            {"resourceType":"Observation","id":"obs-east-second","code":{"coding":[{"code":"oracle-code"}]},
            "subject":{"reference":"Patient/east-only"}}
            """;
        resources["east"] = [.. resources["east"], new("Observation", "obs-east-second", Encoding.UTF8.GetBytes(second))];
        return resources;
    }

    /// <summary>
    /// An ordinary unsorted <c>Patient</c> search, or a passthrough forward chain on <c>Observation</c>, and its matches: one id
    /// both owners hold, then each owner's other match. The scripted owners answer every search with all their resources of the type.
    /// </summary>
    private sealed record Shape(string Type, string Criteria, string Dup, string EastOnly, string WestOnly)
    {
        public static Shape For(bool chained) => chained
            ? new("Observation", "subject:Patient.name:exact=Orchid", "obs-dup", "obs-east-second", "obs-dup-xref")
            : new("Patient", "name=Orchid", "dup", "east-only", "west-only");

        public string East(string id) => $"https://fhir-east.example.org/{Type}/{id}";

        public string West(string id) => $"https://fhir-west.example.org/{Type}/{id}";
    }
}
