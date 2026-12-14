using System.Net;
using System.Text;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Budgets;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Public paged forward <c>_include</c> on the unsorted search path, through the real planner, Core resolver and response
/// shaping: every page, initial or continued, carries exactly the includes of its own emitted matches, fetched from the
/// owner each reference resolves to under the caller's current grants, and every failure of the stage is a whole-request
/// outcome. The two owners hold distinct <c>Patient/dup</c>, <c>Patient/cross</c> and <c>Organization/shared</c>.
/// </summary>
public sealed class PrimarySearchForwardIncludeTests
{
    private const string Include = "_include=Patient:organization";
    private const string Paged = "family=Doe&" + Include + "&_count=1";
    private const string TypedPaged = "family=Doe&_include=Patient:organization:Organization&_count=1";
    private const string OrganizationGrant = $"Federation:Host:Roles:{SearchWorld.ReaderRole}:2";
    private const string East = "https://fhir-east.example.org/";
    private const string West = "https://fhir-west.example.org/";
    private const string MixedIncludes = "_include=Patient:link:Patient&_revinclude=Patient:link";

    // A relative reference resolves to the match's own owner; a registered absolute one to the owner it names.
    private static readonly Dictionary<string, string> TargetOf = new(StringComparer.Ordinal)
    {
        [East + "Patient/dup"] = East + "Organization/shared",
        [East + "Patient/cross"] = West + "Organization/shared",
        [West + "Patient/dup"] = West + "Organization/shared",
        [West + "Patient/cross"] = East + "Organization/shared",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryPageCarriesExactlyTheIncludesOfItsOwnMatchesFromTheOwnerEachReferenceNames(bool post)
    {
        using SearchHost host = Start(Owners());
        using SearchHost plain = Start(Owners());

        List<int> fetchesAfter = [];
        List<SearchResult> pages = await WalkAsync(host, post, Paged, fetchesAfter);
        List<SearchResult> without = await WalkAsync(plain, post, "family=Doe&_count=1");

        pages.Select(Matches).ShouldBe(without.Select(Matches));
        pages.SelectMany(Matches).ShouldBe(TargetOf.Keys, ignoreOrder: true);
        List<ShardCall> fetches = IncludeCalls(host);
        for (int i = 0; i < pages.Count; i++)
        {
            SearchResult page = pages[i];
            page.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + Paged);
            IReadOnlyList<Entry> entries = Parse(page);
            entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
            Entry include = entries[1];
            include.FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
            await ShouldNameOneOwnerAsync(host, include);

            // One target fetch per page, to the include's owner, sent while that page was served.
            fetchesAfter[i].ShouldBe(i + 1);
            fetches[i].Shard.ShouldBe(include.FullUrl.StartsWith(East, StringComparison.Ordinal) ? "east" : "west");
            fetches[i].Parameters.ShouldBe("_id=shared");
        }

        // Includes never consume _count: the match cursor is the one the same search without _include walks.
        pages.Count.ShouldBe(without.Count);
        pages[^1].Link("next").ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayingAPageOnAnotherGatewayYieldsTheSameMatchesAndIncludes(bool post)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(Owners(), s => s.Protection = ring.CreateProvider());
        using SearchHost peer = Start(Owners(), s => s.Protection = ring.CreateProvider());
        SearchResult first = await SendAsync(issuer, post, Paged);
        string next = first.Link("next").ShouldNotBeNull();

        SearchResult second = await issuer.FollowAsync(next);
        SearchResult replay = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, replay.Body);
        Parse(second).Select(e => e.Mode).ShouldBe(["match", "include"]);
        Parse(replay).ShouldBe(Parse(second));
        Matches(second).ShouldNotBe(Matches(first));
        IncludeCalls(peer).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheBackedContinuationsServeTheIncludesOfEachPage(bool post)
    {
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        void Cached(SearchHostSetup s)
        {
            s.Protection = ring.CreateProvider();
            s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
            s.ConfigureServices = services => services.AddSingleton<IContinuationCache>(cache);
        }

        using SearchHost issuer = Start(Owners(), Cached);
        using SearchHost peer = Start(Owners(), Cached);
        SearchResult first = await SendAsync(issuer, post, Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        List<SearchResult> pages = [first];
        for (int i = 0; pages[^1].Link("next") is { } next; i++)
        {
            new Uri(next).Query.ShouldStartWith("?ct=" + ContinuationTokenService.ReferencePrefix, caseSensitivity: Case.Sensitive);
            SearchResult page = await (i % 2 == 0 ? peer : issuer).FollowAsync(next);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            pages.Add(page);
        }

        pages.Count.ShouldBe(TargetOf.Count);
        pages.SelectMany(Matches).ShouldBe(TargetOf.Keys, ignoreOrder: true);
        foreach (SearchResult page in pages)
        {
            IReadOnlyList<Entry> entries = Parse(page);
            entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
            entries[1].FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
        }

        (IncludeCalls(issuer).Count + IncludeCalls(peer).Count).ShouldBe(TargetOf.Count);
        cache.Written.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeniedTargetTypeIsSuppressedWithoutAFetchOrItsName(bool post)
    {
        using SearchHost host = Start(Owners(), grantOrganization: false);

        List<SearchResult> pages = await WalkAsync(host, post, Paged);

        pages.Count.ShouldBe(TargetOf.Count);
        foreach (SearchResult page in pages)
        {
            ShouldBeSuppressed(page);
        }

        IncludeCalls(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task AGrantDowngradeBetweenPagesTakesEffectOnTheNextPage()
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost granted = Start(Owners(), s => s.Protection = ring.CreateProvider());
        using SearchHost downgraded = Start(Owners(), s => s.Protection = ring.CreateProvider(), grantOrganization: false);
        SearchResult first = await granted.GetAsync("/Patient?" + Paged);
        Parse(first).Select(e => e.Mode).ShouldBe(["match", "include"]);

        SearchResult second = await downgraded.FollowAsync(first.Link("next").ShouldNotBeNull());

        ShouldBeSuppressed(second);
        Matches(second).ShouldNotBe(Matches(first));
        IncludeCalls(downgraded).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APostOriginCursorWhoseOwnerNowRedeemsItAnotherWayIsGoneBeforeAnyClientOrInclude(bool policyChanged)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(Owners(), s => s.Protection = ring.CreateProvider());

        // East holds two matches, so its one-entry page leaves a saved cursor of its POST stream, followed with GET.
        SearchResult first = await issuer.PostFormAsync("/Patient/_search", Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        Parse(first).Select(e => (e.Mode, e.FullUrl)).ShouldBe([("match", East + "Patient/dup"), ("include", East + "Organization/shared")]);
        string next = first.Link("next").ShouldNotBeNull();

        // Same profile name, so the same registry revision and replanned streams; only how east redeems its POST cursors moves.
        var east = new BackendProfile(SearchWorld.PostCapable.Name, SupportsPostSearch: true, SearchWorld.PostCapable.MaxCount,
            policyChanged ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet, null);
        using SearchHost redeemer = Start(Owners(), s =>
        {
            s.Protection = ring.CreateProvider();
            s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, registry: SearchWorld.ReverseRegistry(extraWitnessShard: false, east));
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
        Parse(followed).Select(e => (e.Mode, e.FullUrl)).ShouldBe([("match", East + "Patient/cross"), ("include", West + "Organization/shared")]);
        Follows(redeemer).ShouldHaveSingleItem().Shard.ShouldBe("east");
        ShardCall fetch = IncludeCalls(redeemer).ShouldHaveSingleItem();
        (fetch.Shard, fetch.Parameters).ShouldBe(("west", "_id=shared"));
    }

    [Fact]
    public async Task AVersionedReferenceIncludesTheCurrentVersionWithThePolicyWarning()
    {
        var corpus = Corpus(east: [Patient("v1", "Organization/shared/_history/2"), Organization("east", "shared")]);
        using SearchHost host = Start(corpus);

        SearchResult result = await host.GetAsync("/Patient?family=Doe&" + Include);

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Select(e => (e.Mode, e.Code)).ShouldBe([("match", null), ("include", null), ("outcome", "not-supported")]);
        entries[1].FullUrl.ShouldBe(East + "Organization/shared");
        entries[1].Resource.ShouldBe(Encoding.UTF8.GetString(Organization("east", "shared").Json));
        IncludeCalls(host).ShouldHaveSingleItem().Parameters.ShouldBe("_id=shared");
    }

    [Theory]
    [InlineData(1, 1, "incomplete")]
    [InlineData(2, 2, null)]
    public async Task ThePerPageCapKeepsTheFirstIncludesAndOnlyAFurtherOneIsIncomplete(int cap, int kept, string? outcome)
    {
        var corpus = Corpus(east:
        [
            Patient("a", "Organization/o1"), Patient("b", "Organization/o2"), Organization("east", "o1"), Organization("east", "o2"),
        ]);
        using SearchHost host = Start(corpus, s => s.Settings["Federation:Limits:MaxIncludesPerPage"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture));

        SearchResult result = await host.GetAsync("/Patient?family=Doe&" + Include + "&_count=2");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Count(e => e.Mode == "match").ShouldBe(2);
        entries.Count(e => e.Mode == "include").ShouldBe(kept);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(outcome is null ? [] : [outcome]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIncludeRequestTheTransportCannotFitIsTooCostlyBeforeItIsSent(bool post)
    {
        using SearchHost host = Start(Owners(), s => s.Shards.RequestFits = r => r.Type.Value != "Organization");

        SearchResult refused = await SendAsync(host, post, Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("too-costly");
        refused.Body.ShouldNotContain("Bundle");
        IncludeCalls(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExhaustedFetchBudgetIsTooCostly()
    {
        // Two calls in all; the page spends at least one, so the include fetches from two owners cannot both be sent.
        var corpus = Corpus(
            east: [Patient("a", "Organization/o1"), Patient("b", West + "Organization/o2"), Organization("east", "o1")],
            west: [Organization("west", "o2")]);
        using SearchHost host = Start(corpus, s => s.Settings["Federation:Limits:BackendCallsPerShard"] = "1");

        SearchResult refused = await host.GetAsync("/Patient?family=Doe&" + Include + "&_count=2");

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.IssueCode.ShouldBe("too-costly");
        refused.Body.ShouldNotContain("Bundle");

        // The resolver fetches owner by owner, so the first owner's fetch is sent and the second is refused unsent.
        IncludeCalls(host).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedIncludeFetchFailsTheWholeRequest(bool post)
    {
        using SearchHost host = Start(Owners(), s =>
        {
            ScriptedShards shards = s.Shards;
            shards.Fault = _ => shards.Calls.Any(IsInclude) ? new HttpRequestException("include owner down") : null;
        });

        SearchResult failed = await SendAsync(host, post, Paged);

        failed.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        failed.IssueCode.ShouldBe("exception");
        failed.Body.ShouldNotContain("Bundle");
        failed.Link("next").ShouldBeNull();
        IncludeCalls(host).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("uncertified", false)]
    [InlineData("uncertified", true)]
    [InlineData("forward chain only", false)]
    [InlineData("forward chain only", true)]
    public async Task AnIncludeWithoutExtractionEvidenceIsStillRefusedByThePlanner(string certification, bool post)
    {
        using SearchHost host = Start(Owners(), s => s.Capabilities = certification == "uncertified"
            ? SearchWorld.Capabilities()
            : SearchWorld.Capabilities(organizationForward: true));

        SearchResult refused = await SendAsync(host, post, Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("total")]
    [InlineData("count zero")]
    [InlineData("summary count")]
    [InlineData("sort")]
    [InlineData("reverse chain")]
    [InlineData("forward chain")]
    public async Task OnlyTheOrdinaryUnsortedPagedShapeIsAdmitted(string shape)
    {
        string query = Paged;
        using SearchHost host = Start(Owners(), s =>
        {
            switch (shape)
            {
                case "total":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = Paged + "&_total=accurate";
                    break;
                case "count zero":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = "family=Doe&" + Include + "&_count=0";
                    break;
                case "summary count":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = Paged + "&_summary=count";
                    break;
                case "sort":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, registry: SearchWorld.SortableRegistry);
                    query = Paged + "&_sort=_lastUpdated";
                    break;
                case "reverse chain":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, reverseChain: true, exactCountShapes: ["Patient?", "Patient?_id=,"]);
                    s.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(
                        s.Capabilities!.Registry.Shards.ToDictionary(shard => shard.Id, _ => CountDialect.CountZero));
                    query = "_has:Observation:subject:code=oracle-code&" + Include + "&_count=1";
                    break;
                case "forward chain":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, organizationForward: true);
                    s.Settings["Federation:ChainResolution:Passthrough:0"] = "Patient.organization:Organization";
                    query = "organization.name=Acme&" + Include + "&_count=1";
                    break;
                default:
                    throw new InvalidOperationException("Unknown test case.");
            }
        });

        SearchResult refused = await host.GetAsync("/Patient?" + query);

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented, refused.Body);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, 1, false, false)]
    [InlineData(true, 1, false, false)]
    [InlineData(false, 1, true, true)]
    [InlineData(true, 1, true, true)]
    [InlineData(false, 2, true, false)]
    [InlineData(true, 2, true, false)]
    public async Task MixedIncludesKeepEachResourceOnceAndWarnOnlyForAFurtherDistinctOne(bool post, int cap, bool westPeer, bool incomplete)
    {
        // East root links to east peer, which links back, so east peer is both a forward and a reverse include of root.
        // A west peer that also links to root is a further distinct reverse include.
        var corpus = Corpus(
            east: [Linking("root", "Patient/peer"), Linking("peer", "Patient/root")],
            west: westPeer ? [Linking("peer", East + "Patient/root")] : []);
        using SearchHost host = StartMixed(corpus, cap);

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes);

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([East + "Patient/root"]);
        (string, string?)[] kept = cap == 2 ? [(East + "Patient/peer", "k7q2"), (West + "Patient/peer", "p9xm")] : [(East + "Patient/peer", "k7q2")];
        entries.Where(e => e.Mode == "include").Select(e => (e.FullUrl, e.Alias)).ShouldBe(kept);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(incomplete ? ["incomplete"] : []);

        // Both real stages ran: the forward fetch of the linked peer and the reverse lookups of what links to root.
        host.Shards.Calls.ShouldContain(c => c.Shard == "east" && c.Parameters == "_id=peer");
        host.Shards.Calls.Count(c => c.Parameters != null && c.Parameters.StartsWith("link=", StringComparison.Ordinal)).ShouldBe(2);
    }

    /// <summary>
    /// An include's <c>_id</c> fetch is a token list, so an owner whose token bound is two is sent its three targets as two
    /// lists, in discovery order, and the page carries exactly the includes one unbounded list returns.
    /// </summary>
    [Theory]
    [InlineData(false, 2, new[] { "_id=b1,b2", "_id=b3" })]
    [InlineData(true, 2, new[] { "_id=b1,b2", "_id=b3" })]
    [InlineData(false, null, new[] { "_id=b1,b2,b3" })]
    public async Task AnIncludeFetchIsSplitIntoListsOfAtMostTheOwnersTokenBound(bool post, int? bound, string[] fetches)
    {
        var corpus = Corpus(east: [Linking("root", "Patient/b1", "Patient/b2", "Patient/b3"),
            new("Patient", "b1", Linked("b1")), new("Patient", "b2", Linked("b2")), new("Patient", "b3", Linked("b3"))]);
        using SearchHost host = StartMixed(corpus, 10, s =>
            s.Capabilities = SearchWorld.Capabilities(selfRevInclude: true, patientLinkInclude: true, maxTokenAlternatives: bound));

        SearchResult result = await SendAsync(host, post, "_id=root&_include=Patient:link:Patient");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        Parse(result).Where(e => e.Mode == "include").Select(e => e.FullUrl)
            .ShouldBe([East + "Patient/b1", East + "Patient/b2", East + "Patient/b3"]);
        IncludeCalls(host).Where(c => c.Parameters != "_id=root").Select(c => c.Parameters).ShouldBe(fetches);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TheForwardPartOfAMixedSearchMeasuresAndFetchesExactlyAsTheForwardSearchAlone(bool overflowInFirstGroup, bool post)
    {
        // At cap 1 root links to east b1, maybe east b2, then west c, whose fetch the transport cannot fit. With b2, the first
        // group proves overflow, so c is never measured; without it, c must be measured, which is too costly. East a links to
        // root, so a mixed search also has a reverse include competing for the cap.
        string[] links = overflowInFirstGroup ? ["Patient/b1", "Patient/b2", West + "Patient/c"] : ["Patient/b1", West + "Patient/c"];
        var corpus = Corpus(
            east: [Linking("root", links), new("Patient", "b1", Linked("b1")), new("Patient", "b2", Linked("b2")), Linking("a", "Patient/root")],
            west: [new("Patient", "c", Linked("c"))]);
        static bool Fits(ShardSearchRequest request) =>
            !(request.Shard.Value == "west" && request.Parameters.Any(p => p.Key == "_id" && p.Value == "c"));
        using SearchHost alone = StartMixed(corpus, 1, s => s.Shards.RequestFits = Fits);
        using SearchHost mixed = StartMixed(corpus, 1, s => s.Shards.RequestFits = Fits);

        SearchResult forward = await SendAsync(alone, post, "_id=root&_include=Patient:link:Patient");
        SearchResult both = await SendAsync(mixed, post, "_id=root&" + MixedIncludes);

        if (overflowInFirstGroup)
        {
            foreach (SearchResult result in (SearchResult[])[forward, both])
            {
                result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
                IReadOnlyList<Entry> entries = Parse(result);
                entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/b1"]);
                entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
            }

            mixed.Shards.Calls.ShouldContain(c => c.Parameters != null && c.Parameters.StartsWith("link=", StringComparison.Ordinal));
        }
        else
        {
            foreach (SearchResult result in (SearchResult[])[forward, both])
            {
                result.StatusCode.ShouldBe(HttpStatusCode.BadRequest, result.Body);
                result.IssueCode.ShouldBe("too-costly");
                result.Body.ShouldNotContain("Bundle");
            }

            // The forward stage failed first, so the reverse stage was never asked.
            mixed.Shards.Calls.ShouldNotContain(c => c.Parameters != null && c.Parameters.StartsWith("link=", StringComparison.Ordinal));
        }

        // Each search sent the same forward fetches, and none to the owner of c.
        string[] Fetches(SearchHost host) => [.. IncludeCalls(host).Where(c => c.Parameters != "_id=root").Select(c => $"{c.Shard}?{c.Parameters}")];
        Fetches(mixed).ShouldBe(Fetches(alone));
        Fetches(alone).ShouldAllBe(f => f.StartsWith("east?", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReverseIncludeMetOnceAForwardIncludeFilledTheCapIsIncomplete(bool post)
    {
        // At cap 1 root links to east b alone and east a alone links to root, so neither stage exceeds the cap by itself: only
        // the merge meets a second distinct include.
        var corpus = Corpus(east: [Linking("root", "Patient/b"), new("Patient", "b", Linked("b")), Linking("a", "Patient/root")]);
        using SearchHost host = StartMixed(corpus, 1);

        SearchResult forward = await SendAsync(host, post, "_id=root&_include=Patient:link:Patient");
        SearchResult reverse = await SendAsync(host, post, "_id=root&_revinclude=Patient:link");
        SearchResult both = await SendAsync(host, post, "_id=root&" + MixedIncludes);

        foreach ((SearchResult alone, string kept) in ((SearchResult, string)[])[(forward, "b"), (reverse, "a")])
        {
            alone.StatusCode.ShouldBe(HttpStatusCode.OK, alone.Body);
            Parse(alone).Where(e => e.Mode != "match").Select(e => (e.Mode, e.FullUrl)).ShouldBe([("include", East + "Patient/" + kept)]);
        }

        both.StatusCode.ShouldBe(HttpStatusCode.OK, both.Body);
        IReadOnlyList<Entry> entries = Parse(both);
        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([East + "Patient/root"]);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/b"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReverseIncludeThatProvesTheSharedCapExceededFollowsNoCursorWhenOnlyTheRequiredCallsFit(bool post)
    {
        // At cap 1 root links to east a, which the forward stage keeps, so the primary page, the forward fetch and the two
        // reverse first pages spend all four calls. East b and c link to root, so the first east reverse page holds b and a
        // cursor. b is a further distinct include, which already proves the shared cap exceeded: the cursor is optional, and
        // following it would be too costly.
        var corpus = Corpus(east:
        [
            Linking("root", "Patient/a"), new("Patient", "a", Linked("a")), Linking("b", "Patient/root"), Linking("c", "Patient/root"),
        ]);
        using SearchHost host = StartMixed(corpus, 1, s => s.Settings["Federation:Limits:BackendCallsPerShard"] = "2");

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes + "&_count=1");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([East + "Patient/root"]);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/a"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
        Follows(host).ShouldBeEmpty();
        host.Shards.Calls.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task AFurtherDistinctIncludeOnALaterReverseFirstPageSettlesTheSharedCapWithoutAFollow(bool post, int? parallel)
    {
        // At cap 1 root links to east a, which the forward stage keeps, so the primary page, the forward fetch and the two
        // reverse first pages spend all four calls. East a and c link to root, so the east reverse first page holds only a,
        // already kept, and a cursor; west b links to root, so the west first page holds b. b already proves the shared cap
        // exceeded, so the east cursor is optional and following it would be too costly. That holds however many backend
        // calls run at once: with one, the west page is sent after the east one, and still before any follow.
        var corpus = Corpus(
            east: [Linking("root", "Patient/a"), Linking("a", "Patient/root"), Linking("c", "Patient/root")],
            west: [Linking("b", East + "Patient/root")]);
        using SearchHost host = StartMixed(corpus, 1, s =>
        {
            s.Settings["Federation:Limits:BackendCallsPerShard"] = "2";
            if (parallel is { } calls)
            {
                s.Settings["Federation:Limits:MaxParallelBackendCalls"] = calls.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        });

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes + "&_count=1");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([East + "Patient/root"]);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/a"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
        Follows(host).ShouldBeEmpty();
        ReverseLookups(host).Select(c => c.Shard).ShouldBe(["east", "west"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReverseIncludeFollowsNoCursorOnceTheForwardStageProvedTheSharedCapExceeded(bool post)
    {
        // At cap 1 root links to east a and a2: the forward stage keeps a and a2 proves overflow. East a and c link to root, so
        // the first east reverse page holds only a, already kept, and a cursor. Nothing the cursor leads to could be kept and
        // the page is already incomplete, so it is not followed, though the call budget would allow it.
        var corpus = Corpus(east:
        [
            Linking("root", "Patient/a", "Patient/a2"), Linking("a", "Patient/root"), new("Patient", "a2", Linked("a2")),
            Linking("c", "Patient/root"),
        ]);
        using SearchHost host = StartMixed(corpus, 1);

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes + "&_count=1");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/a"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
        Follows(host).ShouldBeEmpty();
        host.Shards.Calls.Count(c => c.Parameters != null && c.Parameters.StartsWith("link=", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Theory]
    [InlineData(false, 3, null)]
    [InlineData(true, 3, null)]
    [InlineData(false, 2, null)]
    [InlineData(true, 2, null)]
    [InlineData(false, 3, 1)]
    [InlineData(true, 3, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(true, 2, 1)]
    [InlineData(false, 3, 2)]
    [InlineData(true, 3, 2)]
    [InlineData(false, 2, 2)]
    [InlineData(true, 2, 2)]
    public async Task AReverseFirstPageHoldingOnlyAKeptIncludeStillFollowsItsCursor(bool post, int callsPerShard, int? parallel)
    {
        // At cap 1 root links to east a, which the forward stage keeps, so four calls are required. East a and c link to
        // root, so the first east reverse page holds only a, the very version already kept, and a cursor. A duplicate proves
        // nothing, and the empty west first page settles nothing either: the cursor must be followed to learn whether a
        // further distinct include exists. With a fifth call it is, after both first pages, and c makes the page incomplete;
        // with only four the search is too costly. However many backend calls run at once, both first pages are sent.
        var corpus = Corpus(east: [Linking("root", "Patient/a"), Linking("a", "Patient/root"), Linking("c", "Patient/root")]);
        using SearchHost host = StartMixed(corpus, 1, s =>
        {
            s.Settings["Federation:Limits:BackendCallsPerShard"] = callsPerShard.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (parallel is { } calls)
            {
                s.Settings["Federation:Limits:MaxParallelBackendCalls"] = calls.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        });

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes + "&_count=1");

        ReverseLookups(host).Select(c => c.Shard).ShouldBe(["east", "west"], ignoreOrder: true);
        if (callsPerShard == 2)
        {
            result.StatusCode.ShouldBe(HttpStatusCode.BadRequest, result.Body);
            result.IssueCode.ShouldBe("too-costly");
            result.Body.ShouldNotContain("Bundle");
            Follows(host).ShouldBeEmpty();
            return;
        }

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/a"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(["incomplete"]);
        Follows(host).ShouldHaveSingleItem().Shard.ShouldBe("east");
        host.Shards.Calls[^1].Target.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExactlyFillingTheSharedCapIsNotOverflowSoTheReverseCursorIsFollowed(bool post, bool further)
    {
        // At cap 2 root links to east a, which the forward stage keeps. East b, then a, then maybe c link to root, so the first
        // east reverse page holds b, which fills the cap exactly, and a cursor. Filling the cap proves nothing: the cursor is
        // followed, a adds nothing as it is already kept, and only c, a further distinct include, makes the page incomplete.
        SearchWorld.SeedResource[] sources = further
            ? [Linking("b", "Patient/root"), Linking("a", "Patient/root"), Linking("c", "Patient/root")]
            : [Linking("b", "Patient/root"), Linking("a", "Patient/root")];
        var corpus = Corpus(east: [Linking("root", "Patient/a"), .. sources]);
        using SearchHost host = StartMixed(corpus, 2);

        SearchResult result = await SendAsync(host, post, "_id=root&" + MixedIncludes + "&_count=1");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([East + "Patient/a", East + "Patient/b"]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(further ? ["incomplete"] : []);
        Follows(host).Count.ShouldBe(further ? 2 : 1);
    }

    [Fact]
    public async Task DeniedReverseAndForwardTargetsAreReportedByOneSuppressedOutcome()
    {
        var resolver = new ScriptedRevIncludeResolver();
        using SearchHost host = Start(Owners(), s =>
        {
            s.Capabilities = SearchWorld.Capabilities(revInclude: true, conditionRevInclude: true, organizationInclude: true);
            s.ConfigureServices = services =>
            {
                services.RemoveAll<IRevIncludePageResolver>();
                services.AddSingleton<IRevIncludePageResolver>(resolver);
            };
        }, grantOrganization: false);

        SearchResult result = await host.GetAsync("/Patient?" + Paged + "&_revinclude=Condition:subject");

        ShouldBeSuppressed(result);
        resolver.Calls.ShouldBeEmpty();
        IncludeCalls(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIncludeIsServedWhenItsSourceReferenceIsNotAnAdvertisedSearchParameter(bool post)
    {
        // The planner admits the include on the packaged Patient.organization definition; the shards need not search by it.
        using SearchHost host = Start(Owners(), s => s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, organizationParameter: false));

        List<SearchResult> pages = await WalkAsync(host, post, Paged);

        pages.Count.ShouldBe(TargetOf.Count);
        foreach (SearchResult page in pages)
        {
            IReadOnlyList<Entry> entries = Parse(page);
            entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
            entries[1].FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
        }

        IncludeCalls(host).Count.ShouldBe(TargetOf.Count);
        SearchResult unadvertised = await host.GetAsync("/Patient?organization=Organization/shared");
        unadvertised.StatusCode.ShouldBe(HttpStatusCode.BadRequest, unadvertised.Body);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task AnUntypedIncludeThatWouldBindToAnotherTargetOnRedemptionIsGone(bool post, bool advertised, bool cached)
    {
        // The upgraded host's package retargets Patient.organization to Practitioner, which it also certifies, so the same
        // stored untyped include would now fetch Practitioners. Organization._id and the reference's identity are unchanged.
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        void Tokens(SearchHostSetup s)
        {
            s.Protection = ring.CreateProvider();
            if (cached)
            {
                s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
            }
        }

        void Services(IServiceCollection services)
        {
            if (cached)
            {
                services.AddSingleton<IContinuationCache>(cache);
            }
        }

        using SearchHost issuer = Start(Owners(), s =>
        {
            Tokens(s);
            s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, organizationParameter: advertised);
            s.ConfigureServices = Services;
        });
        var retargeted = new RetargetedSpecification(TestSpecifications.R4, ResourceType.Parse("Patient"), "organization", "Practitioner");
        using SearchHost upgraded = Start(Owners(), s =>
        {
            Tokens(s);
            s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, organizationParameter: advertised, practitionerInclude: true,
                specification: retargeted);
            s.Settings[$"Federation:Host:Roles:{SearchWorld.ReaderRole}:3"] = "Practitioner";
            s.ConfigureServices = services =>
            {
                Services(services);
                services.AddSingleton<IFederationSearchSpecification>(retargeted);
            };
        });
        SearchResult first = await SendAsync(issuer, post, Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();
        new Uri(next).Query.StartsWith("?ct=" + ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal).ShouldBe(cached);

        SearchResult gone = await upgraded.FollowAsync(next);

        gone.StatusCode.ShouldBe(HttpStatusCode.Gone, gone.Body);
        gone.Body.ShouldNotContain("Bundle");
        upgraded.Shards.Calls.ShouldBeEmpty();

        // The upgraded host really plans the reference to the new target only.
        (await upgraded.GetAsync("/Patient?family=Doe&_include=Patient:organization:Organization")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReplayingAPageOnAGatewayWhosePackageListsTheSameTargetsInAnotherOrderYieldsTheSamePage(bool post, bool cached)
    {
        // The planner reads a reference's target list by membership, so the same typed include plans and executes the same
        // on both gateways; only the order of Patient.organization's targets differs between their packages.
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        SearchHost Gateway(params string[] targets)
        {
            var specification = new RetargetedSpecification(TestSpecifications.R4, ResourceType.Parse("Patient"), "organization", targets);
            return Start(Owners(), s =>
            {
                s.Protection = ring.CreateProvider();
                s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, specification: specification);
                if (cached)
                {
                    s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
                }

                s.ConfigureServices = services =>
                {
                    services.AddSingleton<IFederationSearchSpecification>(specification);
                    if (cached)
                    {
                        services.AddSingleton<IContinuationCache>(cache);
                    }
                };
            });
        }

        using SearchHost issuer = Gateway("Organization", "Practitioner");
        using SearchHost peer = Gateway("Practitioner", "Organization");
        SearchResult first = await SendAsync(issuer, post, TypedPaged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();
        new Uri(next).Query.StartsWith("?ct=" + ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal).ShouldBe(cached);

        SearchResult second = await issuer.FollowAsync(next);
        SearchResult replay = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, replay.Body);
        IReadOnlyList<Entry> entries = Parse(second);
        entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
        entries[1].FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
        Parse(replay).ShouldBe(entries);
        IncludeCalls(peer).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ADeadlineThatPassesDuringAnIncludeFetchIsATimeoutWithoutAPage()
    {
        var time = new ManualTimeProvider();
        using SearchHost host = Start(Owners(), s =>
        {
            s.Time = time;
            ParkIncludeFetches(s.Shards);
        });
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            Task<SearchResult> search = host.GetCancellableAsync("/Patient?" + Paged, host.Token(), guard.Token);
            await host.Shards.Hanging.Task.WaitAsync(guard.Token);
            time.Advance(TimeSpan.FromMinutes(5));
            SearchResult result = await search.WaitAsync(guard.Token);

            result.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout, result.Body);
            result.IssueCode.ShouldBe("timeout");
            result.Body.ShouldNotContain("Bundle");
            result.Link("next").ShouldBeNull();
            IncludeCalls(host).ShouldHaveSingleItem();
            await host.Shards.ObservedCancellation.Task.WaitAsync(guard.Token);
        }
        finally
        {
            host.Shards.ReleaseParked();
        }
    }

    [Fact]
    public async Task CallerCancellationReachesAParkedIncludeFetch()
    {
        // Server time is frozen, so the request deadline cannot fire: only the caller's abort can reach the parked fetch.
        using SearchHost host = Start(Owners(), s =>
        {
            s.Time = new ManualTimeProvider();
            ParkIncludeFetches(s.Shards);
        });
        TimeSpan bound = TimeSpan.FromSeconds(30);
        CancellationToken test = TestContext.Current.CancellationToken;
        using var caller = new CancellationTokenSource();
        try
        {
            Task<SearchResult> search = host.GetCancellableAsync("/Patient?" + Paged, host.Token(), caller.Token);
            await host.Shards.Hanging.Task.WaitAsync(bound, test);
            IncludeCalls(host).ShouldHaveSingleItem();
            await caller.CancelAsync();

            // Observe the shard first: the in-memory client answers only once the server has finished. A bound that elapses
            // throws TimeoutException, which no cancellation assertion accepts.
            await host.Shards.ObservedCancellation.Task.WaitAsync(bound, test);
            await Should.ThrowAsync<OperationCanceledException>(search.WaitAsync(bound, test));
        }
        finally
        {
            host.Shards.ReleaseParked();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeniedTargetTypeIsSuppressedOnAPageWithoutMatches(bool post)
    {
        using SearchHost host = Start(Corpus(), grantOrganization: false);

        SearchResult result = await SendAsync(host, post, Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        Parse(result).Select(e => (e.Mode, e.Code)).ShouldBe([("outcome", "suppressed")]);
        result.Body.ShouldNotContain("Organization", Case.Sensitive);
        result.Link("next").ShouldBeNull();
        IncludeCalls(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayingOneCacheBackedLinkOnTwoGatewaysYieldsTheSamePage(bool post)
    {
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        void Cached(SearchHostSetup s)
        {
            s.Protection = ring.CreateProvider();
            s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
            s.ConfigureServices = services => services.AddSingleton<IContinuationCache>(cache);
        }

        using SearchHost issuer = Start(Owners(), Cached);
        using SearchHost peer = Start(Owners(), Cached);
        SearchResult first = await SendAsync(issuer, post, Paged);
        string next = first.Link("next").ShouldNotBeNull();
        new Uri(next).Query.ShouldStartWith("?ct=" + ContinuationTokenService.ReferencePrefix, caseSensitivity: Case.Sensitive);

        SearchResult second = await issuer.FollowAsync(next);
        SearchResult replay = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, replay.Body);
        Parse(second).Select(e => e.Mode).ShouldBe(["match", "include"]);
        Parse(replay).ShouldBe(Parse(second));
        Matches(second).ShouldNotBe(Matches(first));
        IncludeCalls(peer).ShouldHaveSingleItem();

        // Each gateway issues its own token for the following page, so the links differ in bytes but not in what they resume.
        SearchResult third = await issuer.FollowAsync(second.Link("next").ShouldNotBeNull());
        SearchResult thirdViaPeer = await peer.FollowAsync(replay.Link("next").ShouldNotBeNull());
        third.StatusCode.ShouldBe(HttpStatusCode.OK, third.Body);
        Parse(thirdViaPeer).ShouldBe(Parse(third));
    }

    private sealed record Entry(string Mode, string FullUrl, string? Alias, string? Alternate, string? Code, string Resource);

    private static async Task ShouldNameOneOwnerAsync(SearchHost host, Entry include)
    {
        (string shard, string alias, string baseUrl) = include.FullUrl.StartsWith(East, StringComparison.Ordinal)
            ? ("east", "k7q2", East)
            : ("west", "p9xm", West);
        string id = include.FullUrl[(baseUrl + "Organization/").Length..];
        string bytes = Encoding.UTF8.GetString(Organization(shard, id).Json);
        include.Alias.ShouldBe(alias);
        include.Alternate.ShouldBe($"{SearchWorld.PublicBase}/shards/{alias}/Organization/{id}");
        include.Resource.ShouldBe(bytes);

        // The qualified read behind the alternate link resolves this owner's copy of the shared id.
        SearchResult read = await host.GetAsync(SearchHost.ToLocal(include.Alternate!));
        read.StatusCode.ShouldBe(HttpStatusCode.OK, read.Body);
        read.Body.ShouldBe(bytes);
    }

    private static void ShouldBeSuppressed(SearchResult page)
    {
        page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
        IReadOnlyList<Entry> entries = Parse(page);
        entries.Select(e => (e.Mode, e.Code)).ShouldBe([("match", null), ("outcome", "suppressed")]);
        entries[1].Resource.ShouldNotContain("Organization", caseSensitivity: Case.Sensitive);
        entries[1].Resource.ShouldNotContain("Condition", caseSensitivity: Case.Sensitive);
    }

    private static string[] Matches(SearchResult page) => [.. Parse(page).Where(e => e.Mode == "match").Select(e => e.FullUrl)];

    private static bool IsInclude(ShardCall call) => call.Parameters?.StartsWith("_id=", StringComparison.Ordinal) == true;

    private static List<ShardCall> IncludeCalls(SearchHost host) => [.. host.Shards.Calls.Where(IsInclude)];

    private static List<ShardCall> Follows(SearchHost host) => [.. host.Shards.Calls.Where(c => c.Target != null)];

    private static List<ShardCall> ReverseLookups(SearchHost host) =>
        [.. host.Shards.Calls.Where(c => c.Parameters?.StartsWith("link=", StringComparison.Ordinal) == true)];

    private static async Task<List<SearchResult>> WalkAsync(SearchHost host, bool post, string query, List<int>? fetchesAfter = null)
    {
        SearchResult first = await SendAsync(host, post, query);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        fetchesAfter?.Add(IncludeCalls(host).Count);
        List<SearchResult> pages = [first];
        while (pages[^1].Link("next") is { } next)
        {
            SearchResult page = await host.FollowAsync(next);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            fetchesAfter?.Add(IncludeCalls(host).Count);
            pages.Add(page);
        }

        return pages;
    }

    private static IReadOnlyList<Entry> Parse(SearchResult result) =>
        result.Json.TryGetProperty("entry", out System.Text.Json.JsonElement entries)
            ?
            [
                .. entries.EnumerateArray().Select(e => new Entry(
                    e.TryGetProperty("search", out System.Text.Json.JsonElement search) ? search.GetProperty("mode").GetString()! : "none",
                    e.GetProperty("fullUrl").GetString()!,
                    e.TryGetProperty("extension", out System.Text.Json.JsonElement extensions)
                        ? extensions.EnumerateArray().Where(x => x.GetProperty("url").GetString() == FederationExtensions.SourceShardUrl)
                            .Select(x => x.GetProperty("valueString").GetString()).SingleOrDefault()
                        : null,
                    e.TryGetProperty("link", out System.Text.Json.JsonElement links)
                        ? links.EnumerateArray().Where(l => l.GetProperty("relation").GetString() == "alternate")
                            .Select(l => l.GetProperty("url").GetString()).SingleOrDefault()
                        : null,
                    e.GetProperty("resource").TryGetProperty("issue", out System.Text.Json.JsonElement issues)
                        ? issues[0].GetProperty("code").GetString()
                        : null,
                    e.GetProperty("resource").GetRawText())),
            ]
            : [];

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> Owners() => Corpus(
        east: [Patient("dup", "Organization/shared"), Patient("cross", West + "Organization/shared"), Organization("east", "shared")],
        west: [Patient("dup", "Organization/shared"), Patient("cross", East + "Organization/shared"), Organization("west", "shared")]);

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> Corpus(
        IReadOnlyList<SearchWorld.SeedResource>? east = null, IReadOnlyList<SearchWorld.SeedResource>? west = null) =>
        new(StringComparer.Ordinal) { ["east"] = east ?? [], ["west"] = west ?? [] };

    private static SearchWorld.SeedResource Patient(string id, string organization) => new("Patient", id, Encoding.UTF8.GetBytes(
        $$$"""{"resourceType":"Patient","id":"{{{id}}}","name":[{"family":"Doe"}],"managingOrganization":{"reference":"{{{organization}}}"}}"""));

    private static SearchWorld.SeedResource Organization(string shard, string id) => new("Organization", id, Encoding.UTF8.GetBytes(
        $$"""{"resourceType":"Organization","id":"{{id}}","name":"{{shard}} {{id}}"}"""));

    private static byte[] Linked(string id) => Encoding.UTF8.GetBytes($$"""{"resourceType":"Patient","id":"{{id}}"}""");

    // Parks the first include fetch, and only it: the transport records a call before it decides whether to hang.
    private static void ParkIncludeFetches(ScriptedShards shards) => shards.DuringCall = () => shards.Hang = shards.Calls.Any(IsInclude);

    private static SearchHost StartMixed(
        IReadOnlyDictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus, int cap, Action<SearchHostSetup>? configure = null) =>
        Start(corpus, s =>
        {
            s.Capabilities = SearchWorld.Capabilities(selfRevInclude: true, patientLinkInclude: true);
            s.Settings["Federation:Limits:MaxIncludesPerPage"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
            s.Shards.Matches = LinksTo;
            s.Shards.MatchFollows = true;
            configure?.Invoke(s);
        });

    // A reverse lookup matches a source whose literal link is one of the requested spellings; any other search is filtered
    // by its _id alone.
    private static bool LinksTo(ShardSearchRequest request, SearchWorld.SeedResource seed)
    {
        if (request.Parameters.SingleOrDefault(p => p.Key == "link") is not { } link)
        {
            return true;
        }

        string[] spellings = Uri.UnescapeDataString(link.Value).Split(',');
        using var json = System.Text.Json.JsonDocument.Parse(seed.Json);
        return json.RootElement.TryGetProperty("link", out System.Text.Json.JsonElement links)
            && links.EnumerateArray().Any(l => spellings.Contains(l.GetProperty("other").GetProperty("reference").GetString(), StringComparer.Ordinal));
    }

    private static SearchWorld.SeedResource Linking(string id, params string[] references)
    {
        string links = string.Join(',', references.Select(r => $$"""{"other":{"reference":"{{r}}"},"type":"seealso"}"""));
        return new("Patient", id, Encoding.UTF8.GetBytes($$"""{"resourceType":"Patient","id":"{{id}}","link":[{{links}}]}"""));
    }

    private static Task<SearchResult> SendAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static SearchHost Start(
        IReadOnlyDictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus,
        Action<SearchHostSetup>? configure = null,
        bool grantOrganization = true) =>
        SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(organizationInclude: true);
            if (grantOrganization)
            {
                setup.Settings[OrganizationGrant] = "Organization";
            }

            setup.Shards.Resources = corpus;
            setup.Shards.FilterGeneratedIds = true;
            configure?.Invoke(setup);
            Action<IServiceCollection>? prior = setup.ConfigureServices;
            var reads = new ScriptedReadBinding { Script = call => Read(corpus, call) };
            setup.ConfigureServices = services =>
            {
                prior?.Invoke(services);
                services.AddSingleton<IShardReadBinding>(reads);
            };
        });

    private static ShardReadResult Read(IReadOnlyDictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus, ReadCall call)
    {
        call.Budget.BeforeBackendCall();
        SearchWorld.SeedResource? seed = corpus[call.Key.Shard.Value]
            .FirstOrDefault(r => r.Type == call.Key.Type.Value && r.Id == call.Key.Id.Value);
        if (seed is null)
        {
            return ShardReadResult.NotFound;
        }

        call.Budget.OnResponseBytesConsumed(seed.Json.Length);
        return ShardReadResult.Found(new ShardEntry(call.Key, null, null, seed.Json));
    }
}
