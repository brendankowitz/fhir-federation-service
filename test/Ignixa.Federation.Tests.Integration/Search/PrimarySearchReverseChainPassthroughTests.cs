using System.Net;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Authentication;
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
    private const string AlphaCode = "alpha-code";
    private const string BetaCode = "beta-code";
    private const string Alpha = "_has:Observation:subject:code=" + AlphaCode;
    private const string RepeatedPaged = Alpha + "&_has%3AObservation%3Asubject%3Acode=beta-code&_count=1";
    private const string EastOnlyUrl = "https://fhir-east.example.org/Patient/east-only";
    private static readonly string[] BothOwners = ["east", "west"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatsOfTheSameHasAreIndependentExistentialsSentUnchangedInOrderToEveryOwner(bool post)
    {
        // The second occurrence keeps its encoded key (and, in a form body, an encoded unreserved hyphen in its value); each owner
        // must get both occurrences, in order and uncombined. A GET URL keeps only the colons, because the client's Uri
        // unescapes unreserved characters before sending.
        string beta = "_has%3AObservation%3Asubject%3Acode=beta" + (post ? "%2D" : "-") + "code";
        string raw = Alpha + "&" + beta;
        using SearchHost host = StartRepeated(s => s.Shards.Resources = CorpusWithTwoWitnesses());

        SearchResult first = await SendAsync(host, post, raw + "&_count=1");

        // east/dup is witnessed by two different observations, one per occurrence; east-only has only the alpha witness.
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        first.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + raw + "&_count=1");
        host.Shards.Views.Count.ShouldBe(1);
        host.Shards.Calls.ShouldBe([new ShardCall("east", post ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get, raw, 1, null)]);
        string next = first.Link("next").ShouldNotBeNull();
        next.ShouldStartWith(SearchWorld.PublicBase + "/Patient?ct=");

        // west's same-id patient is a separate resource; west-only has only the beta witness and is not returned.
        SearchResult second = await host.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        second.Link("next").ShouldBeNull();
        host.Shards.Calls.ShouldBe(
        [
            new ShardCall("east", post ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get, raw, 1, null),
            new ShardCall("west", ShardSearchMethod.Get, raw, 1, null),
        ]);
    }

    [Fact]
    public async Task FormPostKeepsAHasInTheUrlAndAHasInTheBodyInThatOrderAndContinuesWithGet()
    {
        const string urlHas = "_has%3AObservation%3Asubject%3Acode=alpha-code";
        const string bodyHas = "_has:Observation:subject:code=beta-code";
        using SearchHost host = StartRepeated(s => s.Shards.Resources = CorpusWithTwoWitnesses());

        SearchResult first = await host.PostFormAsync("/Patient/_search?" + urlHas, bodyHas + "&_count=1");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        first.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + urlHas + "&" + bodyHas + "&_count=1");
        host.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.PostSearch, urlHas + "&" + bodyHas, 1, null)]);

        SearchResult second = await host.FollowAsync(first.Link("next").ShouldNotBeNull());

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        host.Shards.Calls.ShouldBe(
        [
            new ShardCall("east", ShardSearchMethod.PostSearch, urlHas + "&" + bodyHas, 1, null),
            new ShardCall("west", ShardSearchMethod.Get, urlHas + "&" + bodyHas, 1, null),
        ]);
    }

    [Fact]
    public async Task ARepeatedHasContinuationReplaysOnAPeerHostWithTheSameOrderedOccurrences()
    {
        const string raw = Alpha + "&_has%3AObservation%3Asubject%3Acode=beta-code";
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = StartRepeated(s => Peer(s, ring));
        using SearchHost peer = StartRepeated(s => Peer(s, ring));
        SearchResult first = await issuer.GetAsync("/Patient?" + raw + "&_count=1");
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();

        SearchResult second = await peer.FollowAsync(next);
        SearchResult replayed = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        replayed.StatusCode.ShouldBe(HttpStatusCode.OK, replayed.Body);
        replayed.Entries.ShouldBe(second.Entries);
        peer.Shards.Calls.ShouldBe(
        [
            new ShardCall("west", ShardSearchMethod.Get, raw, 1, null),
            new ShardCall("west", ShardSearchMethod.Get, raw, 1, null),
        ]);

        static void Peer(SearchHostSetup setup, IsolatedKeyRing keys)
        {
            setup.Protection = keys.CreateProvider();
            setup.Shards.Resources = CorpusWithTwoWitnesses();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARepeatedHasNeedsEveryOwnersRepetitionProofBeforeAnyClient(bool post, bool oneOwnerProves)
    {
        using SearchHost host = Start(s => s.Capabilities = Capabilities(repeatProof: oneOwnerProves ? ["east"] : []));

        SearchResult refused = await SendAsync(host, post, RepeatedPaged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldContain("repeating", Case.Insensitive);
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedHasNeedsTheSourceTypeGrantBeforeAnyClient(bool post)
    {
        using SearchHost host = StartRepeated(RestrictSource);

        SearchResult denied = await SendAsync(host, post, RepeatedPaged);

        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        denied.IssueCode.ShouldBe("forbidden");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepeatedHasWhereOneOwnerLacksNativeReverseProofIsRefusedBeforeAnyClient()
    {
        using SearchHost host = Start(s => s.Capabilities = Capabilities(withoutNativeReverse: "west", repeatProof: BothOwners));

        SearchResult refused = await host.GetAsync("/Patient?" + RepeatedPaged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.IssueCode.ShouldBe("not-supported");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("repetition proof lost", HttpStatusCode.Gone, "not-found")]
    [InlineData("native proof lost", HttpStatusCode.Gone, "not-found")]
    [InlineData("source grant lost", HttpStatusCode.Forbidden, "forbidden")]
    public async Task ARepeatedHasContinuationRedeemedWhereAProofOrGrantWasLostIsRefusedBeforeAnyClient(
        string lost, HttpStatusCode status, string issueCode)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = StartRepeated(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Shards.Resources = CorpusWithTwoWitnesses();
        });
        using SearchHost peer = StartRepeated(s =>
        {
            s.Protection = ring.CreateProvider();
            switch (lost)
            {
                case "repetition proof lost":
                    s.Capabilities = Capabilities(repeatProof: ["east"]);
                    break;
                case "native proof lost":
                    s.Capabilities = Capabilities(withoutNativeReverse: "west", repeatProof: BothOwners);
                    break;
                default:
                    RestrictSource(s);
                    break;
            }
        });
        SearchResult first = await issuer.GetAsync("/Patient?" + RepeatedPaged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);

        SearchResult refused = await peer.FollowAsync(first.Link("next").ShouldNotBeNull());

        refused.StatusCode.ShouldBe(status, lost + ": " + refused.Body);
        refused.IssueCode.ShouldBe(issueCode, lost);
        peer.Shards.Views.ShouldBeEmpty();
        peer.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(RepeatedPaged + "&_has:Observation:subject:_id=obs-dup")]
    [InlineData(RepeatedPaged + "&_has:Observation:subject:code:text=alpha-code")]
    [InlineData(Alpha + "&_has:Observation:subject:_id=obs-dup&_has%3AObservation%3Asubject%3Acode=beta-code&_count=1")]
    [InlineData(RepeatedPaged + "&_total=accurate")]
    [InlineData(RepeatedPaged + "&_sort=_lastUpdated")]
    public async Task ARepeatedHasBesideAnotherChainATotalOrASortIsStillRefusedWithoutAClient(string search)
    {
        const string shape = "Patient?_has:Observation:subject:code&_has:Observation:subject:code";
        using SearchHost host = Start(s => s.Capabilities = Capabilities(
            countShapes: [shape, shape + "&_has:Observation:subject:_id", shape + "&_has:Observation:subject:code:text"],
            tokenModifier: "text",
            registry: search.Contains("_sort", StringComparison.Ordinal) ? SearchWorld.SortableRegistry : null,
            repeatProof: BothOwners));

        SearchResult refused = await host.GetAsync("/Patient?" + search);

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented, refused.Body);
        refused.IssueCode.ShouldBe("not-supported");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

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
        Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus = CorpusWithForeignWitness();
        using SearchHost passthrough = Start(s => s.Shards.Resources = corpus);
        using SearchHost distributed = Start(s =>
        {
            s.Settings.Remove(PassthroughKey);
            s.Shards.Resources = corpus;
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
    [InlineData("&_has:Observation:subject:_id=obs-dup", HttpStatusCode.NotImplemented)]
    public async Task CountTotalAndSecondChainShapesAreStillRefusedWithoutAClient(string controls, HttpStatusCode status)
    {
        using SearchHost host = Start(s => s.Capabilities = Capabilities(countShapes: ["Patient?_has:Observation:subject:code"]));

        SearchResult refused = await host.GetAsync("/Patient?" + Has + controls);

        refused.StatusCode.ShouldBe(status);
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// Each combination carries the proof the planner needs to admit it, so the refusal is the route's own 501 for an
    /// unsupported shape, not the planner's 400 for a missing proof.
    /// </summary>
    [Theory]
    [InlineData("sort")]
    [InlineData("include")]
    [InlineData("revinclude")]
    [InlineData("distributed _has")]
    public async Task APlannableSortIncludeOrDistributedReverseChainBesideThePassthroughChainIsRefusedWithoutAClient(string combination)
    {
        using SearchHost host = Start(s =>
        {
            s.Capabilities = SearchWorld.Capabilities(
                exactCountShapes: ["Patient?", "Patient?_id=,"],
                reverseChain: true,
                registry: combination == "sort" ? SearchWorld.SortableRegistry : null,
                organizationInclude: combination == "include",
                revInclude: combination == "revinclude",
                conditionReverseChain: combination == "distributed _has");
            s.Settings[$"Federation:Host:Roles:{SearchWorld.ReaderRole}:2"] = "Condition";
        });
        string query = combination switch
        {
            "sort" => "&_sort=_lastUpdated",
            "include" => "&_include=Patient:organization",
            "revinclude" => "&_revinclude=Observation:subject",
            _ => "&_has:Condition:subject:_id=condition-1",
        };

        SearchResult refused = await host.GetAsync("/Patient?" + Paged + query);

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented, combination);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertifiedModifierKeepsItsNoncanonicalRawSpellingOnEveryOwnerRequestAndReplay(bool post)
    {
        // Encoded colons in the key, and in a form body an encoded unreserved hyphen in the value: each owner must get these
        // exact bytes. A GET URL keeps only the colons, because the client's Uri unescapes unreserved characters before sending.
        string raw = "_has%3AObservation%3Asubject%3Acode%3Atext=" + (post ? "oracle%2Dcode" : "oracle-code");
        using SearchHost host = Start(s => s.Capabilities = Capabilities(tokenModifier: "text"));

        SearchResult first = await SendAsync(host, post, raw + "&_count=1");

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        first.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + raw + "&_count=1");
        host.Shards.Calls.ShouldBe([new ShardCall("east", post ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get, raw, 1, null)]);
        string next = first.Link("next").ShouldNotBeNull();

        SearchResult second = await host.FollowAsync(next);
        SearchResult replayed = await host.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        replayed.StatusCode.ShouldBe(HttpStatusCode.OK);
        replayed.Entries.ShouldBe(second.Entries);
        host.Shards.Calls.Skip(1).ShouldBe(
        [
            new ShardCall("west", ShardSearchMethod.Get, raw, 1, null),
            new ShardCall("west", ShardSearchMethod.Get, raw, 1, null),
        ]);
    }

    [Fact]
    public async Task TheTokenPinsTheSourceReferenceAndTheTerminalDefinitionUnderAModifier()
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost host = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Capabilities = Capabilities(tokenModifier: "text");
        });
        SearchResult first = await host.GetAsync("/Patient?_has:Observation:subject:code:text=oracle-code&_count=1");
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        var consulted = new HashSet<(ContinuationDependencyGroup, string)>();
        SearchCapabilities view = Capabilities(tokenModifier: "text");

        Protector(ring).Redeem(Token(first.Link("next").ShouldNotBeNull()), Binding(), (group, key) =>
        {
            consulted.Add((group, key));
            return Revision(view, group, key);
        }).Outcome.ShouldBe(ContinuationRedemptionOutcome.Redeemed);

        // Owners join locally, so the primary _id the distributed mode pins is not consulted.
        consulted.ShouldBe(new HashSet<(ContinuationDependencyGroup, string)>
        {
            (ContinuationDependencyGroup.Shard, "east"), (ContinuationDependencyGroup.Shard, "west"),
            (ContinuationDependencyGroup.Definition, "Observation.subject"), (ContinuationDependencyGroup.Definition, "Observation.code"),
        }, ignoreOrder: true);
    }

    [Theory]
    [InlineData("Observation.subject", true)]
    [InlineData("Observation.code", true)]
    [InlineData("Observation.subject", false)]
    [InlineData("Observation.code", false)]
    public async Task EachPinnedDefinitionIsComparedBeforeAnyClient(string definition, bool stale)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s => s.Protection = ring.CreateProvider());
        using SearchHost redeemer = Start(s => s.Protection = ring.CreateProvider());
        SearchResult first = await issuer.GetAsync("/Patient?" + Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        string next = first.Link("next").ShouldNotBeNull();
        ContinuationProtector protector = Protector(ring);
        SearchCapabilities view = Capabilities();
        RedeemedContinuation issued = protector.Redeem(Token(next), Binding(), (group, key) => Revision(view, group, key))
            .Continuation.ShouldNotBeNull();
        var shards = view.Registry.Shards.ToDictionary(s => s.Id.Value, s => view.Registry.ComputeVersion([s.Id]), StringComparer.Ordinal);
        List<KeyValuePair<string, string>> definitions = [];
        foreach (string key in new[] { "Observation.subject", "Observation.code" })
        {
            string[] parts = key.Split('.');
            string revision = view.GetResolvedDefinitionRevision(ResourceType.Parse(parts[0]), parts[1]).ShouldNotBeNull();
            if (key != definition)
            {
                definitions.Add(KeyValuePair.Create(key, revision));
            }
            else if (stale)
            {
                definitions.Add(KeyValuePair.Create(key, "prior-expression-revision"));
            }
        }

        ContinuationIssue forged = protector.Issue(Binding(), ContinuationDependencySet.Create(shards, definitions), issued.Snapshot.AsSpan());
        SearchResult refused = await redeemer.GetAsync("/Patient?ct=" + forged.InlineToken.ShouldNotBeNull());

        // The query still plans here, so only the pinned revision decides: drift restarts the search, and a manifest that
        // omits a pin is not one this plan produces.
        refused.StatusCode.ShouldBe(stale ? HttpStatusCode.Gone : HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe(stale ? "not-found" : "invalid");
        redeemer.Shards.Views.ShouldBeEmpty();
        redeemer.Shards.Calls.ShouldBeEmpty();
        (await redeemer.FollowAsync(next)).StatusCode.ShouldBe(HttpStatusCode.OK);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APostOriginLinkWhoseOwnerNowRedeemsItsSavedCursorAnotherWayRestartsBeforeAnyClient(bool policyChanged)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Shards.Resources = CorpusWithSecondEastMatch();

            // A cursor's follow filter would be registered in this host's script only; every east patient is a local match
            // here, so an unfiltered cursor pages the same patients in the redeeming host.
            s.Shards.MatchFollows = false;
        });

        // East joins two local matches, so its one-entry page leaves a saved cursor of its POST stream, followed with GET.
        SearchResult first =         await SendAsync(issuer, post: true, Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldBe([(SearchWorld.EastDupUrl, Body("east"))]);
        issuer.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.PostSearch, Has, 1, null)]);
        string next = first.Link("next").ShouldNotBeNull();

        // The same profile name, so the same registry revision and the same replanned streams; only how east redeems the
        // cursors of its POST streams may have changed in place.
        var east = new BackendProfile(SearchWorld.PostCapable.Name, SupportsPostSearch: true, SearchWorld.PostCapable.MaxCount,
            policyChanged ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet, null);
        using SearchHost redeemer = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Shards.Resources = CorpusWithSecondEastMatch();
            s.Capabilities = Capabilities(registry: SearchWorld.ReverseRegistry(extraWitnessShard: false, east));
        });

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
        followed.Entries.ShouldBe([(EastOnlyUrl, Body("east", "east-only"))]);
        ShardCall follow = redeemer.Shards.Calls.ShouldHaveSingleItem();
        (follow.Shard, follow.Method, follow.Parameters).ShouldBe(("east", (ShardSearchMethod?)null, (string?)null));
        follow.Target.ShouldNotBeNull();

        SearchResult last = await redeemer.FollowAsync(followed.Link("next").ShouldNotBeNull());

        last.StatusCode.ShouldBe(HttpStatusCode.OK, last.Body);
        last.Entries.ShouldBe([(SearchWorld.WestDupUrl, Body("west"))]);
        last.Link("next").ShouldBeNull();
        redeemer.Shards.Calls[^1].ShouldBe(new ShardCall("west", ShardSearchMethod.Get, Has, 1, null));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(2)]
    [InlineData(1)]
    public async Task ASavedOwnerSearchBeyondTheOwnersCurrentMaxCountRestartsBeforeAnyClient(int eastMaxCount)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Shards.Resources = CorpusWithSecondEastMatch();
        });
        SearchResult first = await SendAsync(issuer, post: false, Has + "&_count=2");
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        issuer.Shards.Calls.ShouldBe([new ShardCall("east", ShardSearchMethod.Get, Has, 2, null)]);

        // This fixture fills the page at an owner-page boundary. To test replay from inside an owner page, keep
        // the real token's query and streams and sign a bookmark that replays east's first request past dup.
        ContinuationProtector protector = Protector(ring);
        SearchCapabilities view = Capabilities();
        RedeemedContinuation issued = protector.Redeem(Token(first.Link("next").ShouldNotBeNull()), Binding(),
            (group, key) => Revision(view, group, key)).Continuation.ShouldNotBeNull();
        SearchContinuationFrame.TryRead(issued.Snapshot.AsSpan(), out SearchContinuationFrame? frame).ShouldBe(UnsortedSnapshotOutcome.Success);
        var codec = new UnsortedSnapshotCodec(new TokenOptions().MaxInlineTokenBytes, view.Registry);
        codec.Decode(frame!.Snapshot, out UnsortedContinuationSnapshot? saved).ShouldBe(UnsortedSnapshotOutcome.Success);
        ShardSearchRequest sent = saved!.Streams.Single(stream => stream.Shard.Value == "east");
        sent.PageSize.ShouldBe(2);
        var resume = UnsortedContinuation.AtSearch(sent, new ResourceKey(sent.Shard, sent.Type, ResourceId.Parse("dup")));
        codec.Encode(new UnsortedContinuationSnapshot(saved.Streams, saved.PageSize, resume), out byte[]? encoded)
            .ShouldBe(UnsortedSnapshotOutcome.Success);
        string token = protector.IssueSuccessor(issued, new SearchContinuationFrame(frame.Post, frame.RawQuery, encoded!).ToArray())
            .InlineToken.ShouldNotBeNull();

        // The same profile name, so the same registry revision and the same replanned streams; only east's _count ceiling moves.
        var east = new BackendProfile(SearchWorld.PostCapable.Name, SupportsPostSearch: true, eastMaxCount,
            NextLinkRedemption.FollowGet, null);
        using SearchHost redeemer = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.Shards.Resources = CorpusWithSecondEastMatch();
            s.Capabilities = Capabilities(registry: SearchWorld.ReverseRegistry(extraWitnessShard: false, east));
        });

        SearchResult replayed = await redeemer.GetAsync("/Patient?ct=" + token);

        if (eastMaxCount < sent.PageSize)
        {
            replayed.StatusCode.ShouldBe(HttpStatusCode.Gone, replayed.Body);
            replayed.IssueCode.ShouldBe("not-found");
            redeemer.Shards.Views.ShouldBeEmpty();
            redeemer.Shards.Calls.ShouldBeEmpty();
            return;
        }

        replayed.StatusCode.ShouldBe(HttpStatusCode.OK, replayed.Body);
        replayed.Entries.ShouldBe([(EastOnlyUrl, Body("east", "east-only")), (SearchWorld.WestDupUrl, Body("west"))]);
        replayed.Link("next").ShouldBeNull();
        redeemer.Shards.Calls.ShouldBe(
        [
            new ShardCall("east", ShardSearchMethod.Get, Has, 2, null),
            new ShardCall("west", ShardSearchMethod.Get, Has, 1, null),
        ]);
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

    private static SearchHost StartRepeated(Action<SearchHostSetup>? configure = null) =>
        Start(setup =>
        {
            setup.Capabilities = Capabilities(repeatProof: BothOwners);
            configure?.Invoke(setup);
        });

    private static SearchCapabilities Capabilities(
        IEnumerable<string>? countShapes = null, string? withoutNativeReverse = null, string? tokenModifier = null,
        ShardRegistry? registry = null, IReadOnlyCollection<string>? repeatProof = null) =>
        SearchWorld.Capabilities(exactCountShapes: ["Patient?", "Patient?_id=,", .. countShapes ?? []], reverseChain: true,
            withoutNativeReverse: withoutNativeReverse, tokenModifier: tokenModifier, registry: registry,
            referenceRepetition: repeatProof);

    /// <summary>
    /// Models a native reverse-chain owner: a <c>Patient</c> search carrying <c>_has</c> occurrences, however a key is spelled and
    /// whatever terminal modifier it has, keeps only the patients for which every occurrence is its own existential over the
    /// <c>Observation</c>s on the same shard that reference the patient relatively and carry that occurrence's code. Two
    /// occurrences may be satisfied by two different witnesses. Every other search is unaffected.
    /// </summary>
    private static void JoinLocally(ScriptedShards shards)
    {
        shards.MatchFollows = true;
        shards.Matches = (request, resource) =>
            request.Type.Value != "Patient"
            || request.Parameters
                .Where(p => WebUtility.UrlDecode(p.Key).Split(':') is ["_has", "Observation", "subject", "code", ..])
                .All(p => shards.Resources[request.Shard.Value]
                    .Any(o => o.Type == "Observation" && Witnesses(o, resource.Id, WebUtility.UrlDecode(p.Value))));
    }

    private static bool Witnesses(SearchWorld.SeedResource observation, string patient, string wanted)
    {
        using JsonDocument document = JsonDocument.Parse(observation.Json);
        JsonElement root = document.RootElement;
        return root.TryGetProperty("subject", out JsonElement subject)
            && subject.TryGetProperty("reference", out JsonElement reference)
            && reference.GetString() == "Patient/" + patient
            && root.GetProperty("code").GetProperty("coding").EnumerateArray()
                .Any(c => c.TryGetProperty("code", out JsonElement code) && code.GetString() == wanted);
    }

    /// <summary>
    /// East and west each hold a <c>dup</c> patient witnessed by two different <c>Observation</c>s, one per code, plus a patient
    /// witnessed by only one of the two codes (<c>east-only</c> by alpha, <c>west-only</c> by beta).
    /// </summary>
    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> CorpusWithTwoWitnesses()
    {
        return new(StringComparer.Ordinal)
        {
            ["east"] =
            [
                .. SearchWorld.Resources["east"].Where(r => r.Type != "Observation"),
                Witness("obs-alpha-dup", AlphaCode, "dup"),
                Witness("obs-beta-dup", BetaCode, "dup"),
                Witness("obs-alpha-east-only", AlphaCode, "east-only"),
            ],
            ["west"] =
            [
                .. SearchWorld.Resources["west"].Where(r => r.Type != "Observation"),
                Witness("obs-beta-dup", BetaCode, "dup"),
                Witness("obs-alpha-dup", AlphaCode, "dup"),
                Witness("obs-beta-west-only", BetaCode, "west-only"),
            ],
        };

        static SearchWorld.SeedResource Witness(string id, string code, string patient) => new("Observation", id,
            Encoding.UTF8.GetBytes(
                $$$"""{"resourceType":"Observation","id":"{{{id}}}","code":{"coding":[{"code":"{{{code}}}"}]},"subject":{"reference":"Patient/{{{patient}}}"}}"""));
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

    /// <summary>The collision corpus with a local witness of east's <c>east-only</c> patient, so east joins two matches.</summary>
    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> CorpusWithSecondEastMatch()
    {
        var resources = SearchWorld.Resources.ToDictionary(StringComparer.Ordinal);
        const string witness = """
            {"resourceType":"Observation","id":"east-only-witness","code":{"coding":[{"code":"oracle-code"}]},
            "subject":{"reference":"Patient/east-only"}}
            """;
        resources["east"] = [.. resources["east"], new("Observation", "east-only-witness", Encoding.UTF8.GetBytes(witness))];
        return resources;
    }

    private static void RestrictSource(SearchHostSetup setup) => setup.Settings.Remove($"Federation:Host:Roles:{SearchWorld.ReaderRole}:1");

    private static Task<SearchResult> SendAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static string Body(string shard, string id = "dup") => Encoding.UTF8.GetString(SearchWorld.Slice(shard, "Patient", id));

    private static ContinuationProtector Protector(IsolatedKeyRing ring) =>
        new(ring.CreateProvider(), new TokenOptions(), TimeProvider.System);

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
}
