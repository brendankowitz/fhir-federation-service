using System.Net;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Continuations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A depth-one <c>_has</c> whose path the operator lists under <c>Federation:ChainResolution:Passthrough</c> and every shard
/// proves natively (design spec §7.5): each owner evaluates the raw reverse chain against its own data, so the page is the
/// ordinary unsorted pager over the unchanged occurrences, with no witness discovery. The scripted owners model that local
/// join: a <c>Patient</c> search carrying the <c>_has</c> keeps only patients a same-shard <c>Observation</c> references
/// relatively.
/// </summary>
public sealed class PrimarySearchReverseChainPassthroughTests
{
    private const string PassthroughKey = "Federation:ChainResolution:Passthrough:0";
    private const string Path = "Observation.subject:Patient";
    private const string Has = "_has:Observation:subject:code=oracle-code";
    private const string Paged = Has + "&_count=1";
    private const string EastOnlyUrl = "https://fhir-east.example.org/Patient/east-only";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothMethodsSendTheRawReverseChainToEveryOwnerAndPageCollisionsByOwner(bool post)
    {
        using SearchHost host = Start();

        SearchResult first = await SendAsync(host, post, Paged);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        first.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + Paged);
        first.Json.TryGetProperty("total", out _).ShouldBeFalse();
        string next = first.Link("next").ShouldNotBeNull();
        next.ShouldStartWith(SearchWorld.PublicBase + "/Patient?ct=");
        host.Shards.Views.Count.ShouldBe(1);
        host.Shards.Calls.ShouldBe([new ShardCall("east", post ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get, Has, 1, null)]);

        SearchResult second = await host.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        second.Link("next").ShouldBeNull();
        host.Shards.Calls[^1].ShouldBe(new ShardCall("west", ShardSearchMethod.Get, Has, 1, null));

        // The same bookmark replays the same page from the same owner request, and the self link restarts the search.
        SearchResult replayed = await host.FollowAsync(next);

        replayed.StatusCode.ShouldBe(HttpStatusCode.OK);
        replayed.Entries.ShouldBe(second.Entries);
        host.Shards.Calls[^1].ShouldBe(new ShardCall("west", ShardSearchMethod.Get, Has, 1, null));
        SearchResult restarted = await host.FollowAsync(first.Link("self").ShouldNotBeNull());
        restarted.Entries.ShouldBe(first.Entries);
        restarted.Link("next").ShouldNotBeNull();
        host.Shards.Calls.Count.ShouldBe(4);
        host.Shards.Calls.ShouldAllBe(c => c.Parameters == Has);
    }

    [Fact]
    public async Task FormPostJoinsUrlThenBodyOccurrencesInOrderAndContinuesWithGet()
    {
        using SearchHost host = Start();

        SearchResult first = await host.PostFormAsync("/Patient/_search?_id=dup", Paged);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        first.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?_id=dup&" + Paged);
        host.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.PostSearch, "_id=dup&" + Has, 1, null)]);

        SearchResult second = await host.FollowAsync(first.Link("next").ShouldNotBeNull());

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        host.Shards.Calls[^1].ShouldBe(new ShardCall("west", ShardSearchMethod.Get, "_id=dup&" + Has, 1, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceTypeGrantIsRequiredBeforeAnyClientOrShardWork(bool post)
    {
        using SearchHost host = Start(RestrictSource);

        SearchResult refused = await SendAsync(host, post, Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        refused.IssueCode.ShouldBe("forbidden");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RedemptionRechecksTheSourceTypeGrantBeforeAnyClient()
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s => s.Protection = ring.CreateProvider());
        using SearchHost narrowed = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            RestrictSource(s);
        });
        SearchResult first = await issuer.GetAsync("/Patient?" + Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);

        SearchResult refused = await narrowed.FollowAsync(first.Link("next").ShouldNotBeNull());

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        refused.IssueCode.ShouldBe("forbidden");
        narrowed.Shards.Views.ShouldBeEmpty();
        narrowed.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFalseLocalityPromiseMissesACrossOwnerWitnessThatDistributedResolutionFinds()
    {
        // West holds the only witness of east's east-only patient, by canonical absolute reference: no owner joins it locally.
        using SearchHost passthrough = Start(s => s.Shards.Resources = CorpusWithForeignWitness());
        using SearchHost distributed = Start(s =>
        {
            s.Settings.Remove(PassthroughKey);
            s.Shards.Resources = CorpusWithForeignWitness();
            s.Shards.FilterGeneratedIds = true;
        });

        SearchResult missed = await passthrough.GetAsync("/Patient?" + Has + "&_count=10");
        SearchResult found = await distributed.GetAsync("/Patient?" + Has + "&_count=10");

        missed.StatusCode.ShouldBe(HttpStatusCode.OK);
        missed.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        passthrough.Shards.Calls.ShouldAllBe(c => c.Parameters == Has);
        found.StatusCode.ShouldBe(HttpStatusCode.OK);
        found.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl, EastOnlyUrl]);
        distributed.Shards.Calls.ShouldNotContain(c => c.Parameters!.Contains("_has", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneOwnerWithoutNativeProofRefusesTheListedPathBeforeAnyClient()
    {
        using SearchHost host = Start(s => s.Capabilities = Capabilities(withoutNativeReverse: "west"));

        SearchResult refused = await host.GetAsync("/Patient?" + Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnrelatedListedPathLeavesTheReverseChainDistributed()
    {
        using SearchHost host = Start(s =>
        {
            s.Capabilities = SearchWorld.Capabilities(reverseChain: true, organizationForward: true,
                exactCountShapes: ["Patient?", "Patient?_id=,"]);
            s.Settings[PassthroughKey] = "Patient.organization:Organization";
            s.Shards.FilterGeneratedIds = true;
        });

        SearchResult first = await host.GetAsync("/Patient?" + Paged);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        host.Shards.Calls.Where(c => c.Parameters == "code=oracle-code").Select(c => c.Shard)
            .Order(StringComparer.Ordinal).ShouldBe(["east", "west"]);
        host.Shards.Calls.Single(c => c.Parameters == "_id=dup").Shard.ShouldBe("east");
        host.Shards.Calls.ShouldNotContain(c => c.Parameters!.Contains("_has", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("&_total=accurate", HttpStatusCode.NotImplemented)]
    [InlineData("&_count=0", HttpStatusCode.NotImplemented)]
    [InlineData("&_summary=count", HttpStatusCode.NotImplemented)]
    [InlineData("&_sort=_lastUpdated", HttpStatusCode.BadRequest)]
    [InlineData("&_has:Observation:subject:_id=obs-dup", HttpStatusCode.NotImplemented)]
    public async Task CountTotalSortAndSecondChainShapesAreStillRefusedWithoutAClient(string controls, HttpStatusCode status)
    {
        using SearchHost host = Start(s => s.Capabilities = Capabilities(countShapes: ["Patient?_has:Observation:subject:code"]));

        SearchResult refused = await host.GetAsync("/Patient?" + Has + controls);

        refused.StatusCode.ShouldBe(status);
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReverseIncludeNextToThePassthroughChainIsStillRefusedWithoutAClient()
    {
        using SearchHost host = Start(s => s.Capabilities = SearchWorld.Capabilities(reverseChain: true, revInclude: true));

        SearchResult refused = await host.GetAsync("/Patient?" + Paged + "&_revinclude=Observation:subject");

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task APassthroughForwardChainNextToThePassthroughReverseChainIsStillRefusedWithoutAClient()
    {
        using SearchHost host = Start(s =>
        {
            s.Capabilities = SearchWorld.Capabilities(reverseChain: true, organizationForward: true);
            s.Settings["Federation:ChainResolution:Passthrough:1"] = "Patient.organization:Organization";
            s.Settings[$"Federation:Host:Roles:{SearchWorld.ReaderRole}:2"] = "Organization";
        });

        SearchResult refused = await host.GetAsync("/Patient?organization.name=Acme&" + Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRequestBudgetStillBoundsOwnerWork()
    {
        using SearchHost host = Start(s =>
        {
            s.Settings["Federation:Limits:BackendCallsPerShard"] = "2";
            s.Shards.SendsPerCall = 5;
        });

        SearchResult result = await host.GetAsync("/Patient?" + Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("too-costly");
        host.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.Get, Has, 1, null)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATokenRedeemedWhereThePathNowResolvesInTheOtherModeRestartsBeforeAnyClient(bool issuedPassthrough)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s => Mode(s, issuedPassthrough));
        using SearchHost redeemer = Start(s => Mode(s, !issuedPassthrough));
        SearchResult first = await issuer.GetAsync("/Patient?" + Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);

        SearchResult refused = await redeemer.FollowAsync(first.Link("next").ShouldNotBeNull());

        refused.StatusCode.ShouldBe(HttpStatusCode.Gone);
        refused.IssueCode.ShouldBe("not-found");
        redeemer.Shards.Views.ShouldBeEmpty();
        redeemer.Shards.Calls.ShouldBeEmpty();

        void Mode(SearchHostSetup setup, bool passthrough)
        {
            setup.Protection = ring.CreateProvider();
            setup.Shards.FilterGeneratedIds = true;
            if (!passthrough)
            {
                setup.Settings.Remove(PassthroughKey);
            }
        }
    }

    [Fact]
    public async Task APassthroughTokenOnADistributedHostWithoutADialectMapRestartsBeforeAnyClient()
    {
        // The saved owner streams carry the raw _has, which no distributed replay produces: that mismatch is a restart, decided
        // before the host's missing dialect map could make the replay merely unsupported. A valid distributed token on such a
        // host stays 501 (PrimarySearchReverseChainTests.RedemptionWithoutAnExplicitDialectMapRefusesBeforeClientCreation).
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s => s.Protection = ring.CreateProvider());
        using SearchHost redeemer = Start(dialects: false, configure: s =>
        {
            s.Protection = ring.CreateProvider();
            s.Settings.Remove(PassthroughKey);
        });
        SearchResult first = await issuer.GetAsync("/Patient?" + Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);

        SearchResult refused = await redeemer.FollowAsync(first.Link("next").ShouldNotBeNull());

        refused.StatusCode.ShouldBe(HttpStatusCode.Gone);
        refused.IssueCode.ShouldBe("not-found");
        redeemer.Shards.Views.ShouldBeEmpty();
        redeemer.Shards.Calls.ShouldBeEmpty();
    }

    private static SearchHost Start(Action<SearchHostSetup>? configure = null, bool dialects = true) =>
        SearchHost.Start(setup =>
        {
            setup.Capabilities = Capabilities();
            setup.Settings[PassthroughKey] = Path;
            JoinLocally(setup.Shards);
            configure?.Invoke(setup);
            if (dialects)
            {
                setup.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(
                    setup.Capabilities!.Registry.Shards.ToDictionary(s => s.Id, _ => CountDialect.CountZero));
            }
        });

    private static SearchCapabilities Capabilities(IEnumerable<string>? countShapes = null, string? withoutNativeReverse = null) =>
        SearchWorld.Capabilities(exactCountShapes: ["Patient?", "Patient?_id=,", .. countShapes ?? []], reverseChain: true,
            withoutNativeReverse: withoutNativeReverse);

    /// <summary>
    /// Models a native reverse-chain owner: a <c>Patient</c> search carrying the <c>_has</c> keeps only the patients that an
    /// <c>oracle-code</c> <c>Observation</c> on the same shard references relatively. Every other search is unaffected.
    /// </summary>
    private static void JoinLocally(ScriptedShards shards)
    {
        shards.MatchFollows = true;
        shards.Matches = (request, resource) =>
            request.Type.Value != "Patient"
            || !request.Parameters.Any(p => p.Key == "_has:Observation:subject:code" && p.Value == "oracle-code")
            || shards.Resources[request.Shard.Value].Any(o => o.Type == "Observation" && Witnesses(o, resource.Id));
    }

    private static bool Witnesses(SearchWorld.SeedResource observation, string patient)
    {
        using JsonDocument document = JsonDocument.Parse(observation.Json);
        JsonElement root = document.RootElement;
        return root.TryGetProperty("subject", out JsonElement subject)
            && subject.TryGetProperty("reference", out JsonElement reference)
            && reference.GetString() == "Patient/" + patient
            && root.GetProperty("code").GetProperty("coding").EnumerateArray()
                .Any(c => c.TryGetProperty("code", out JsonElement code) && code.GetString() == "oracle-code");
    }

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> CorpusWithForeignWitness()
    {
        var resources = SearchWorld.Resources.ToDictionary(StringComparer.Ordinal);
        const string witness = """
            {"resourceType":"Observation","id":"east-witness","code":{"coding":[{"code":"oracle-code"}]},
            "subject":{"reference":"https://fhir-east.example.org/Patient/east-only"}}
            """;
        resources["west"] = [.. resources["west"].Where(r => r.Id != "obs-dup"), new("Observation", "east-witness", Encoding.UTF8.GetBytes(witness))];
        return resources;
    }

    private static void RestrictSource(SearchHostSetup setup) => setup.Settings.Remove($"Federation:Host:Roles:{SearchWorld.ReaderRole}:1");

    private static Task<SearchResult> SendAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static string Body(string shard) => Encoding.UTF8.GetString(SearchWorld.Slice(shard, "Patient", "dup"));
}
