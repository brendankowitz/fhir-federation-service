using System.Net;
using System.Text;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Authentication;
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
        first.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastFirst)]);
        issuer.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.PostSearch, shape.Criteria, 1, null)]);
        string next = first.Link("next").ShouldNotBeNull();

        // Same profile name, so the same registry revision and replanned streams; only how east redeems its POST cursors moves.
        using SearchHost redeemer = Start(ring, East(SearchWorld.PostCapable.MaxCount,
            policyChanged ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet));

        SearchResult followed = await redeemer.FollowAsync(next);

        if (policyChanged)
        {
            followed.StatusCode.ShouldBe(HttpStatusCode.Gone, followed.Body);
            followed.IssueCode.ShouldBe("not-found");
            redeemer.Shards.Views.ShouldBeEmpty();
            redeemer.Shards.Calls.ShouldBeEmpty();
            return;
        }

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastSecond)]);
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
        first.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastFirst)]);
        string next = first.Link("next").ShouldNotBeNull();

        // A GET stream's cursors are always followed with GET, so the changed POST policy leaves this cursor redeemable.
        using SearchHost redeemer = Start(ring, East(SearchWorld.PostCapable.MaxCount, NextLinkRedemption.RepostToSearch));

        SearchResult followed = await redeemer.FollowAsync(next);

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastSecond)]);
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
    public async Task ASavedOwnerSearchBeyondTheOwnersCurrentMaxCountIsGoneBeforeAnyClient(bool chained, int eastMaxCount)
    {
        Shape shape = Shape.For(chained);
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(ring);
        SearchResult first = await issuer.GetAsync($"/{shape.Type}?{shape.Criteria}&_count=2");
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);

        // The real page fills at an owner-page boundary. To replay from inside an owner page, keep the real token's query and
        // streams and sign a bookmark that replays east's sent first request past its first match.
        var protector = new ContinuationProtector(ring.CreateProvider(), new TokenOptions(), TimeProvider.System);
        SearchCapabilities view = Capabilities();
        RedeemedContinuation issued = protector.Redeem(Token(first.Link("next").ShouldNotBeNull()), Binding(),
            (group, key) => Revision(view, group, key)).Continuation.ShouldNotBeNull();
        SearchContinuationFrame.TryRead(issued.Snapshot.AsSpan(), out SearchContinuationFrame? frame).ShouldBe(UnsortedSnapshotOutcome.Success);
        var codec = new UnsortedSnapshotCodec(new TokenOptions().MaxInlineTokenBytes, view.Registry);
        codec.Decode(frame!.Snapshot, out UnsortedContinuationSnapshot? saved).ShouldBe(UnsortedSnapshotOutcome.Success);
        ShardSearchRequest sent = saved!.Streams.Single(stream => stream.Shard.Value == "east");
        sent.PageSize.ShouldBe(2);
        var resume = UnsortedContinuation.AtSearch(sent, new ResourceKey(sent.Shard, sent.Type, ResourceId.Parse(shape.EastFirst)));
        codec.Encode(new UnsortedContinuationSnapshot(saved.Streams, saved.PageSize, resume), out byte[]? encoded)
            .ShouldBe(UnsortedSnapshotOutcome.Success);
        string token = protector.IssueSuccessor(issued, new SearchContinuationFrame(frame.Post, frame.RawQuery, encoded!).ToArray())
            .InlineToken.ShouldNotBeNull();

        // Same profile name, so the same registry revision and replanned streams; only east's _count ceiling moves.
        using SearchHost redeemer = Start(ring, East(eastMaxCount, NextLinkRedemption.FollowGet));

        SearchResult replayed = await redeemer.GetAsync($"/{shape.Type}?ct={token}");

        if (eastMaxCount < sent.PageSize)
        {
            replayed.StatusCode.ShouldBe(HttpStatusCode.Gone, replayed.Body);
            replayed.IssueCode.ShouldBe("not-found");
            redeemer.Shards.Views.ShouldBeEmpty();
            redeemer.Shards.Calls.ShouldBeEmpty();
            return;
        }

        replayed.StatusCode.ShouldBe(HttpStatusCode.OK, replayed.Body);
        replayed.Entries.Select(e => e.FullUrl).ShouldBe([shape.East(shape.EastSecond), shape.West(shape.WestFirst)]);
        redeemer.Shards.Calls.ShouldBe(
        [
            new ShardCall("east", ShardSearchMethod.Get, shape.Criteria, 2, null),
            new ShardCall("west", ShardSearchMethod.Get, shape.Criteria, 1, null),
        ]);
    }

    /// <summary>
    /// A host with the forward chain listed as passthrough and a second east <c>Observation</c>, so both searches have two east
    /// matches; <paramref name="east"/> replaces east's profile in place under the same name.
    /// </summary>
    private static SearchHost Start(IsolatedKeyRing ring, BackendProfile? east = null) =>
        SearchHost.Start(setup =>
        {
            setup.Protection = ring.CreateProvider();
            setup.Settings[PassthroughKey] = Path;
            setup.Shards.Resources = CorpusWithSecondEastObservation();
            setup.Capabilities = Capabilities(east is null ? null : SearchWorld.ReverseRegistry(extraWitnessShard: false, east));
        });

    private static SearchCapabilities Capabilities(ShardRegistry? registry = null) =>
        SearchWorld.Capabilities(forwardChain: true, registry: registry);

    private static BackendProfile East(int maxCount, NextLinkRedemption redemption) =>
        new(SearchWorld.PostCapable.Name, SupportsPostSearch: true, maxCount, redemption, null);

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

    private static string Token(string next) => new Uri(next).Query["?ct=".Length..];

    private static ContinuationBinding Binding() =>
        ContinuationBinding.Create(SyntheticIdentityProvider.TrustedIssuer, "synthetic-subject",
            SearchWorld.CallerObjectId, null, [SearchWorld.ReaderRole]);

    private static string? Revision(SearchCapabilities view, ContinuationDependencyGroup group, string key) =>
        group == ContinuationDependencyGroup.Shard
            ? view.Registry.ComputeVersion([ShardId.Parse(key)])
            : key.Split('.', 2) is [string type, string code]
                ? view.GetResolvedDefinitionRevision(ResourceType.Parse(type), code)
                : null;

    /// <summary>An ordinary unsorted <c>Patient</c> search, or a passthrough forward chain on <c>Observation</c>, and its matches.</summary>
    private sealed record Shape(string Type, string Criteria, string EastFirst, string EastSecond, string WestFirst)
    {
        public static Shape For(bool chained) => chained
            ? new("Observation", "subject:Patient.name:exact=Orchid", "obs-dup", "obs-east-second", "obs-dup")
            : new("Patient", "name=Orchid", "dup", "east-only", "dup");

        public string East(string id) => $"https://fhir-east.example.org/{Type}/{id}";

        public string West(string id) => $"https://fhir-west.example.org/{Type}/{id}";
    }
}
