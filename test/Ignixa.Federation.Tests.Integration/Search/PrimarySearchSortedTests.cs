using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Budgets;
using Ignixa.Federation.Tests.Integration.Continuations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Certified <c>_sort=_lastUpdated</c> and <c>_sort=-_lastUpdated</c> pages over HTTP: the federation merges the owners'
/// sorted streams into one global order (instant, then registry ordinal), cuts it into the requested pages and resumes
/// each page from an opaque token on any host that shares the keys.
/// </summary>
public sealed class PrimarySearchSortedTests
{
    private const string Ascending = "_lastUpdated";
    private const string Descending = "-_lastUpdated";

    public static TheoryData<bool, string> Shapes => new()
    {
        { false, Ascending },
        { false, Descending },
        { true, Ascending },
        { true, Descending },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task SortedSearch_PagesToExhaustion_InTheUninterruptedGlobalOrder(bool post, string sort)
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);

        SearchResult first = await FirstAsync(host, post, sort, count: 3);
        List<SearchResult> pages = await PagesAsync(host, first);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Link("self").ShouldBe($"{SearchWorld.PublicBase}/Patient?_sort={sort}&_count=3");
        pages.Select(p => p.Entries.Count).ShouldBe([3, 3, 3, 1]);
        pages.Take(3).ShouldAllBe(p => p.Link("next") != null);
        pages[^1].Link("next").ShouldBeNull();
        string[] served = [.. pages.SelectMany(p => p.Entries).Select(e => e.FullUrl)];
        served.ShouldBe(shards.GlobalOrder(Direction(sort)));
        served.ShouldContain(SearchWorld.EastDupUrl);
        served.ShouldContain(SearchWorld.WestDupUrl);
        foreach ((string fullUrl, string resource) in pages.SelectMany(p => p.Entries))
        {
            (string shard, string id) = SortedShards.Parse(fullUrl);
            resource.ShouldBe(shards.Json(shard, id));
        }

        ShardCall[] searches = [.. shards.Calls.Where(c => c.Method is not null)];
        searches.ShouldNotBeEmpty();
        searches.ShouldAllBe(c => c.Parameters!.Contains($"_sort={sort}"));
        searches.Where(c => c.Shard == "east").ShouldAllBe(c => c.Method == (post ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get));
        searches.Where(c => c.Shard == "west").ShouldAllBe(c => c.Method == ShardSearchMethod.Get);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task SameToken_ReplaysTheSamePage_OnTheIssuerAndOnAnotherHostSharingTheKeys(bool post, string sort)
    {
        using var ring = new IsolatedKeyRing();
        using var issuer = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        using var other = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        string next = (await FirstAsync(issuer, post, sort, count: 3)).Link("next").ShouldNotBeNull();

        SearchResult once = await issuer.FollowAsync(next);
        SearchResult again = await issuer.FollowAsync(next);
        SearchResult elsewhere = await other.FollowAsync(next);

        once.StatusCode.ShouldBe(HttpStatusCode.OK);
        once.Entries.Count.ShouldBe(3);
        again.Entries.ShouldBe(once.Entries);
        elsewhere.Entries.ShouldBe(once.Entries);
        once.Link("self").ShouldBe(again.Link("self"));
        once.Link("self").ShouldBe(elsewhere.Link("self"));

        // Each replay issued its own successor; all of them lead to the same next page.
        SearchResult successor = await issuer.FollowAsync(once.Link("next").ShouldNotBeNull());
        (await issuer.FollowAsync(again.Link("next").ShouldNotBeNull())).Entries.ShouldBe(successor.Entries);
        (await other.FollowAsync(elsewhere.Link("next").ShouldNotBeNull())).Entries.ShouldBe(successor.Entries);
        successor.Entries.Count.ShouldBe(3);
    }

    [Fact]
    public async Task UnsortedSearch_OnTheSameHost_KeepsPagingAndRedeemingItsOwnTokens()
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);

        List<SearchResult> pages = await PagesAsync(host, await host.GetAsync("/Patient?_count=3"));

        pages.Select(p => p.Entries.Count).ShouldBe([3, 3, 3, 1]);
        pages.SelectMany(p => p.Entries).Select(e => e.FullUrl).ShouldBe(shards.GlobalOrder(LastUpdatedSort.Ascending), ignoreOrder: true);
        shards.Calls.Where(c => c.Method is not null).ShouldAllBe(c => !c.Parameters!.Contains("_sort"));
    }

    [Fact]
    public async Task SortedToken_ForAnotherType_IsInvalid_WithoutAnyShardCall()
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);
        string next = (await FirstAsync(host, post: false, Ascending, count: 3)).Link("next").ShouldNotBeNull();
        int calls = shards.Calls.Count;

        SearchResult result = await host.GetAsync("/Observation" + SearchHost.ToLocal(next)["/Patient".Length..]);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        shards.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task SortedToken_FromAnotherCaller_IsForbidden_WithoutAnyShardCall()
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);
        string next = (await FirstAsync(host, post: false, Descending, count: 3)).Link("next").ShouldNotBeNull();
        int calls = shards.Calls.Count;

        SearchResult result = await host.FollowAsync(next, host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "another-oid" }));

        result.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        shards.Calls.Count.ShouldBe(calls);
    }

    [Theory]
    [InlineData(Ascending)]
    [InlineData(Descending)]
    public async Task SavedAnchorThatChanged_IsGone_WithNoPartialPage(string sort)
    {
        // The first page ends on east's Patient/dup; updating it moves it away from the instant the token saved.
        var shards = new SortedShards();
        using var host = Sortable(shards);
        SearchResult first = await FirstAsync(host, post: false, sort, count: 3);
        (string shard, string id) = SortedShards.Parse(first.Entries[^1].FullUrl);
        shards.Touch(shard, id, 10);

        SearchResult result = await host.FollowAsync(first.Link("next").ShouldNotBeNull());

        result.StatusCode.ShouldBe(HttpStatusCode.Gone);
        result.Body.ShouldNotContain("Bundle");
    }

    public static TheoryData<bool, bool, HttpStatusCode> OwnerOutcomeOrder => new()
    {
        { false, true, HttpStatusCode.Gone },
        { false, false, HttpStatusCode.BadGateway },
        { true, true, HttpStatusCode.Gone },
        { true, false, HttpStatusCode.BadGateway },
    };

    [Theory]
    [MemberData(nameof(OwnerOutcomeOrder))]
    public async Task OwnersFailingDifferentlyOnRedemption_ReportTheLowestRegistryOrdinalOutcome_NeverAPartialPage(
        bool post,
        bool lowerOwnerAnchorMissing,
        HttpStatusCode expected)
    {
        // Ascending with three rows, the first page is a (east), b (west), east/dup: both owners emit an anchor, and the
        // second page replays and awaits both again. East is the lower registry ordinal.
        var shards = new SortedShards();
        using var host = Sortable(shards);
        SearchResult first = await FirstAsync(host, post, Ascending, count: 3);
        // The exact page proves the rows touched below are each owner's saved anchor: east's dup and west's b.
        first.Entries.Select(e => e.FullUrl).ShouldBe([SortedShards.Url("east", "a"), SortedShards.Url("west", "b"), SearchWorld.EastDupUrl]);
        string next = first.Link("next").ShouldNotBeNull();
        if (lowerOwnerAnchorMissing)
        {
            shards.Touch("east", "dup", 10);
            shards.FailingShard = "west";
        }
        else
        {
            shards.Touch("west", "b", 10);
            shards.FailingShard = "east";
        }

        int before = shards.Calls.Count;
        SearchResult result = await host.FollowAsync(next);

        result.StatusCode.ShouldBe(expected);
        result.Body.ShouldNotContain("Bundle");
        result.Body.ShouldNotContain("secret-path");
        shards.Calls.Skip(before).Select(c => c.Shard).Distinct().Order().ShouldBe(["east", "west"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingNeededOwner_IsItsClassifiedFailure_NeverAPartialPage(bool redeemed)
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);
        string? next = redeemed ? (await FirstAsync(host, post: false, Ascending, count: 3)).Link("next") : null;
        shards.FailingShard = "west";

        SearchResult result = next is null
            ? await FirstAsync(host, post: false, Ascending, count: 3)
            : await host.FollowAsync(next);

        result.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        result.Body.ShouldContain("p9xm");
        result.Body.ShouldNotContain("fhir-west.example.org");
        result.Body.ShouldNotContain("Bundle");
        result.Body.ShouldNotContain("secret-path");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SortWithoutOrderProof_IsRefused_BeforeAnyOwnerIo(bool post)
    {
        var shards = new SortedShards();
        using var host = Sortable(shards, registry: SearchWorld.Registry);

        SearchResult result = await FirstAsync(host, post, Ascending, count: 3);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.Body.ShouldNotContain("Bundle");
        shards.ClientsCreated.ShouldBe(0);
        shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, Ascending)]
    [InlineData(true, Descending)]
    public async Task SortedToken_OnAHostThatNoLongerProvesTheOrder_IsGone_BeforeAnyOwnerIo(bool post, string sort)
    {
        // Same shards, aliases and profile names, so the token's registry revision still matches; only the order proof is gone.
        using var ring = new IsolatedKeyRing();
        using var issuer = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        var unproven = new SortedShards();
        using var redeemer = Sortable(unproven, s => s.Protection = ring.CreateProvider(), SearchWorld.Registry);
        string next = (await FirstAsync(issuer, post, sort, count: 3)).Link("next").ShouldNotBeNull();

        SearchResult result = await redeemer.FollowAsync(next);

        result.StatusCode.ShouldBe(HttpStatusCode.Gone);
        result.Body.ShouldNotContain("Bundle");
        unproven.ClientsCreated.ShouldBe(0);
        unproven.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, Ascending)]
    [InlineData(true, Descending)]
    public async Task SortedTokenWhoseDependencyManifestDoesNotMatchTheReplay_IsInvalid_WithoutAnyShardCall(bool post, string sort)
    {
        // Every carried revision is current, so this is not drift: the sorted replay simply does not depend on the extra
        // definition, and the same token genuinely issued still redeems.
        using var ring = new IsolatedKeyRing();
        using var issuer = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        var shards = new SortedShards();
        using var redeemer = Sortable(shards, s => s.Protection = ring.CreateProvider());
        string next = (await FirstAsync(issuer, post, sort, count: 3)).Link("next").ShouldNotBeNull();

        SearchCapabilities view = SearchWorld.Capabilities(registry: SearchWorld.SortableRegistry);
        Dictionary<string, string> revisions = view.Registry.Shards.ToDictionary(s => s.Id.Value, s => view.Registry.ComputeVersion([s.Id]), StringComparer.Ordinal);
        var protector = new ContinuationProtector(ring.CreateProvider(), new TokenOptions(), TimeProvider.System);
        var caller = ContinuationBinding.Create(SyntheticIdentityProvider.TrustedIssuer, "synthetic-subject",
            SearchWorld.CallerObjectId, null, [SearchWorld.ReaderRole]);
        RedeemedContinuation issued = protector.Redeem(new Uri(next).Query["?ct=".Length..], caller, (group, key) =>
            group == ContinuationDependencyGroup.Shard ? revisions.GetValueOrDefault(key) : null)
            .Continuation.ShouldNotBeNull();
        string nameRevision = view.GetResolvedDefinitionRevision(ResourceType.Parse("Patient"), "name").ShouldNotBeNull();
        var manifest = ContinuationDependencySet.Create(revisions, [KeyValuePair.Create("Patient.name", nameRevision)]);

        ContinuationIssue reissued = protector.Issue(issued.Binding, manifest, issued.Snapshot.AsSpan());
        SearchResult result = await redeemer.GetAsync("/Patient?ct=" + reissued.InlineToken.ShouldNotBeNull());

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("invalid");
        result.Body.ShouldNotContain("Bundle");
        shards.ClientsCreated.ShouldBe(0);
        shards.Calls.ShouldBeEmpty();
        (await redeemer.FollowAsync(next)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("lower max count")]
    [InlineData("other next-link redemption")]
    public async Task OwnerProfileChangedInPlace_IsGone_BeforeAnyOwnerIo(string drift)
    {
        // The registry revision covers profile names only, so the token still decodes; the redeeming host must notice that
        // a saved first request now asks for more than the owner accepts, or a saved cursor is now redeemed another way.
        bool post = drift == "other next-link redemption";
        ShardRegistry changed = post
            ? SearchWorld.SortableRegistryWith(eastRedemption: NextLinkRedemption.RepostToSearch)
            : SearchWorld.SortableRegistryWith(eastMaxCount: 2);
        using var ring = new IsolatedKeyRing();
        using var issuer = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        using var unchanged = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        var drifted = new SortedShards();
        using var redeemer = Sortable(drifted, s => s.Protection = ring.CreateProvider(), changed);

        // A GET first page of three leaves east's first request (count 3) as its saved input. Three POST pages of one end
        // on east's Patient/dup, which came from east's first cursor, so that cursor is the saved input.
        SearchResult page = await FirstAsync(issuer, post, Ascending, count: post ? 1 : 3);
        for (int i = 0; post && i < 2; i++)
        {
            page = await issuer.FollowAsync(page.Link("next").ShouldNotBeNull());
        }

        page.Entries[^1].FullUrl.ShouldBe(SearchWorld.EastDupUrl);
        string next = page.Link("next").ShouldNotBeNull();

        SearchResult result = await redeemer.FollowAsync(next);
        SearchResult control = await unchanged.FollowAsync(next);

        result.StatusCode.ShouldBe(HttpStatusCode.Gone);
        result.IssueCode.ShouldNotBe("invalid");
        result.Body.ShouldNotContain("Bundle");
        drifted.ClientsCreated.ShouldBe(0);
        drifted.Calls.ShouldBeEmpty();
        control.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false, Ascending)]
    [InlineData(true, Descending)]
    public async Task SortedToken_OnAHostWithALowerPageSizeLimit_IsGone_BeforeAnyOwnerIo(bool post, string sort)
    {
        using var ring = new IsolatedKeyRing();
        using var issuer = Sortable(new SortedShards(), s => s.Protection = ring.CreateProvider());
        var drifted = new SortedShards();
        using var redeemer = Sortable(drifted, s =>
        {
            s.Protection = ring.CreateProvider();
            s.Settings["Federation:Limits:DefaultPageSize"] = "2";
            s.Settings["Federation:Limits:MaxPageSize"] = "2";
        });
        string next = (await FirstAsync(issuer, post, sort, count: 3)).Link("next").ShouldNotBeNull();

        SearchResult result = await redeemer.FollowAsync(next);

        result.StatusCode.ShouldBe(HttpStatusCode.Gone);
        result.Body.ShouldNotContain("Bundle");
        drifted.ClientsCreated.ShouldBe(0);
        drifted.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task SortedSuccessor_KeepsTheFirstTokensAbsoluteDeadline()
    {
        // A successor's sliding deadline is fresh, but the chain's absolute deadline is fixed by the first token issued.
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var clock = new SettableClock(start);
        using var host = Sortable(new SortedShards(), s =>
        {
            s.Time = clock;
            s.Settings["Federation:Tokens:SlidingLifetime"] = "00:01:00";
            s.Settings["Federation:Tokens:AbsoluteLifetime"] = "00:01:30";
        });
        string first = (await FirstAsync(host, post: false, Ascending, count: 3)).Link("next").ShouldNotBeNull();

        clock.Now = start + TimeSpan.FromSeconds(50);
        SearchResult second = await host.FollowAsync(first);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        clock.Now = start + TimeSpan.FromSeconds(100);
        SearchResult result = await host.FollowAsync(second.Link("next").ShouldNotBeNull());

        result.StatusCode.ShouldBe(HttpStatusCode.Gone);
        result.Body.ShouldNotContain("Bundle");
    }

    [Fact]
    public async Task RequestDeadline_PassingBeforeASortedPageRuns_IsATimeout_BeforeAnyOwnerIo()
    {
        // The deadline passes while the token is unprotected, unseen by any timer; the page must not reach an owner.
        var time = new ManualTimeProvider { TimersEnabled = false };
        using var ring = new IsolatedKeyRing();
        var protection = new AfterUnprotectProvider(ring.CreateProvider());
        var shards = new SortedShards();
        using var host = Sortable(shards, s =>
        {
            s.Time = time;
            s.Protection = protection;
            s.Settings["Federation:Timeouts:Request"] = "00:00:17";
        });
        string next = (await FirstAsync(host, post: false, Ascending, count: 3)).Link("next").ShouldNotBeNull();
        int clients = shards.ClientsCreated;
        int calls = shards.Calls.Count;
        protection.AfterUnprotect = () => time.Advance(TimeSpan.FromMinutes(1));

        SearchResult result = await host.FollowAsync(next);

        result.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        result.IssueCode.ShouldBe("timeout");
        result.Body.ShouldNotContain("Bundle");
        shards.ClientsCreated.ShouldBe(clients);
        shards.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task UnrelatedInternalError_DuringSortedRedemption_IsNotRelabelledAsGone()
    {
        var shards = new SortedShards();
        using var host = Sortable(shards);
        string next = (await FirstAsync(host, post: false, Ascending, count: 3)).Link("next").ShouldNotBeNull();
        shards.CreateFault = () => new ArgumentException("An unrelated internal fault.");

        HttpStatusCode status = await StatusOrInternalErrorAsync(() => host.FollowAsync(next));

        status.ShouldBe(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task SortedPage_WhoseNextLinkWouldNotFit_IsUnavailableRatherThanTruncated()
    {
        using var host = Sortable(new SortedShards());

        SearchResult result = await host.GetAsync($"/Patient?_sort={Ascending}&_count=1&name=" + new string('a', 3000));

        result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        result.Body.ShouldNotContain("aaaa");
        result.Body.ShouldNotContain("Bundle");
    }

    [Fact]
    public async Task SortedPage_NeedingCallsBeyondTheBackendCallBudget_IsTooCostly()
    {
        // East answers one row per call, so a page of three needs a third call within an allowance of two.
        var shards = new SortedShards();
        using var host = Sortable(
            shards,
            s => s.Settings["Federation:Limits:BackendCallsPerShard"] = "1",
            SearchWorld.SortableRegistryWith(eastMaxCount: 1));

        SearchResult result = await FirstAsync(host, post: false, Ascending, count: 3);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("too-costly");
        result.Body.ShouldNotContain("Bundle");
    }

    public static TheoryData<string, string> RefusedCombinations => new()
    {
        { "total", "/Patient?_sort=_lastUpdated&_total=accurate" },
        { "zero count", "/Patient?_sort=_lastUpdated&_count=0" },
        { "count only", "/Patient?_sort=_lastUpdated&_summary=count" },
        { "include", "/Patient?_sort=_lastUpdated&_include=Patient:organization" },
        { "revinclude", "/Patient?_sort=_lastUpdated&_revinclude=Observation:subject" },
        { "forward chain", "/Patient?_sort=_lastUpdated&organization.name=Acme" },
        { "reverse chain", "/Patient?_sort=_lastUpdated&_has:Observation:subject:code=1234" },
        { "distributed forward", "/Observation?_sort=_lastUpdated&subject:Patient.name=Orchid" },
    };

    [Theory]
    [MemberData(nameof(RefusedCombinations))]
    public async Task SortCombinedWithTotalsCountsOrJoins_KeepsItsRefusal_WithoutAnyOwnerIo(string combination, string query)
    {
        var shards = new SortedShards();
        using var host = Sortable(shards, s =>
        {
            s.Capabilities = SearchWorld.Capabilities(
                registry: SearchWorld.SortableRegistry,
                exactCountShapes: ["Patient?"],
                reverseChain: combination == "reverse chain",
                organizationInclude: combination == "include",
                revInclude: combination == "revinclude",
                organizationForward: combination == "forward chain",
                distributedForward: combination == "distributed forward");
            s.ConfigureServices += services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(
                SearchWorld.SortableRegistry.Shards.ToDictionary(shard => shard.Id, _ => CountDialect.CountZero));
        });

        SearchResult result = await host.GetAsync(query, host.Token(new SyntheticTokenRequest
        {
            Roles = [SearchWorld.ReaderRole, SearchWorld.ObservationRole],
            ObjectId = SearchWorld.CallerObjectId,
        }));

        result.StatusCode.ShouldBe(ExpectedRefusal(combination));
        result.Body.ShouldNotContain("Bundle");
        shards.ClientsCreated.ShouldBe(0);
    }

    private static HttpStatusCode ExpectedRefusal(string combination) => combination switch
    {
        // The planner refuses a sort beside a forward chain itself; the route refuses the rest as unsupported shapes.
        "forward chain" or "distributed forward" => HttpStatusCode.BadRequest,
        _ => HttpStatusCode.NotImplemented,
    };

    private static async Task<HttpStatusCode> StatusOrInternalErrorAsync(Func<Task<SearchResult>> send)
    {
        try
        {
            return (await send()).StatusCode;
        }
        catch (ArgumentException)
        {
            // The in-memory server rethrows an unhandled application exception to the client, as a real host answers 500.
            return HttpStatusCode.InternalServerError;
        }
    }

    private static SearchHost Sortable(SortedShards shards, Action<SearchHostSetup>? configure = null, ShardRegistry? registry = null) =>
        SearchHost.Start(s =>
        {
            s.RegisterTransport = false;
            s.Capabilities = SearchWorld.Capabilities(registry: registry ?? SearchWorld.SortableRegistry);
            s.ConfigureServices = services => services.AddSingleton<IShardClientFactory>(shards);
            configure?.Invoke(s);
        });

    private static Task<SearchResult> FirstAsync(SearchHost host, bool post, string sort, int count) =>
        post
            ? host.PostFormAsync("/Patient/_search", $"_sort={sort}&_count={count}")
            : host.GetAsync($"/Patient?_sort={sort}&_count={count}");

    private static async Task<List<SearchResult>> PagesAsync(SearchHost host, SearchResult first)
    {
        var pages = new List<SearchResult> { first };
        while (pages[^1].Link("next") is { } next && pages.Count < 20)
        {
            SearchResult page = await host.FollowAsync(next);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            pages.Add(page);
        }

        return pages;
    }

    private static LastUpdatedSort Direction(string sort) => sort == Descending ? LastUpdatedSort.Descending : LastUpdatedSort.Ascending;

    /// <summary>Runs a test action after each successful unprotect, as the route redeems a token.</summary>
    private sealed class AfterUnprotectProvider(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public Action? AfterUnprotect { get; set; }

        public IDataProtector CreateProtector(string purpose) => new Protector(inner.CreateProtector(purpose), this);

        private sealed class Protector(IDataProtector inner, AfterUnprotectProvider owner) : IDataProtector
        {
            public IDataProtector CreateProtector(string purpose) => new Protector(inner.CreateProtector(purpose), owner);

            public byte[] Protect(byte[] plaintext) => inner.Protect(plaintext);

            public byte[] Unprotect(byte[] protectedData)
            {
                byte[] plaintext = inner.Unprotect(protectedData);
                owner.AfterUnprotect?.Invoke();
                return plaintext;
            }
        }
    }
}
