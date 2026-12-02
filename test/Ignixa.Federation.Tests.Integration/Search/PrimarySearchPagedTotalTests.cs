using System.Globalization;
using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Continuations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Exercises a requested total (<c>_total=accurate</c> or <c>_total=estimate</c>) on an ordinary paged search through the
/// authenticated HTTP routes: the total is the sum of every owner's exact count and travels with every page, and a count that
/// cannot be had fails the whole request instead of returning a page without it.
/// </summary>
public sealed class PrimarySearchPagedTotalTests
{
    private const int ExpectedTotal = 5;

    [Theory]
    [InlineData(false, "accurate")]
    [InlineData(true, "estimate")]
    public async Task RequestedTotal_AccompaniesTheLinkedFirstPageAndTheTerminalPage(bool post, string total)
    {
        using var host = StartHost();
        string query = $"name=Orchid&_count=1&_total={total}";

        SearchResult first = post
            ? await host.PostFormAsync("/Patient/_search", query)
            : await host.GetAsync($"/Patient?{query}");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Json.GetProperty("resourceType").GetString().ShouldBe("Bundle");
        first.Json.GetProperty("type").GetString().ShouldBe("searchset");
        first.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        first.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        string next = first.Link("next").ShouldNotBeNull();
        host.Shards.Calls.ShouldContain(c => c.Shard == "east" && c.PageSize == 0 && c.Target == null);
        host.Shards.Calls.ShouldContain(c => c.Shard == "west" && c.PageSize == 0 && c.Target == null);

        SearchResult last = await host.FollowAsync(next);

        last.StatusCode.ShouldBe(HttpStatusCode.OK, last.Body);
        last.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.WestDupUrl]);
        last.Link("next").ShouldBeNull();
        last.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
    }

    [Fact]
    public async Task RequestedTotal_WithAnOwnerWithoutExactCountProof_IsRefusedBeforeAnyShardCall()
    {
        using var host = StartHost(setup => setup.Capabilities = CertifiedView(withoutProof: "west"));

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        AssertFailure(result, HttpStatusCode.BadRequest, "not-supported");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestedTotal_WhenAnOwnersCountReportsNoTotal_FailsTheWholeRequest()
    {
        bool westAnsweredWithoutATotal = false;
        using var host = StartHost(setup => setup.Shards.CountAnswer = request =>
        {
            if (request.Shard.Value == "east")
            {
                return new ShardPage([], null, 2);
            }

            westAnsweredWithoutATotal = true;
            return new ShardPage([], null, null);
        });

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        AssertFailure(result, HttpStatusCode.BadGateway, "exception");
        westAnsweredWithoutATotal.ShouldBeTrue("the west owner's count, which carries no total, must be what fails the request");
    }

    [Fact]
    public async Task TotalNone_ReturnsThePageWithoutATotalAndWithoutCounting()
    {
        using var host = StartHost();

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=none");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        result.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        string next = result.Link("next").ShouldNotBeNull();
        result.Json.TryGetProperty("total", out _).ShouldBeFalse();

        SearchResult last = await host.FollowAsync(next);

        last.StatusCode.ShouldBe(HttpStatusCode.OK, last.Body);
        last.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.WestDupUrl]);
        last.Link("next").ShouldBeNull();
        last.Json.TryGetProperty("total", out _).ShouldBeFalse();
        host.Shards.Calls.ShouldNotContain(c => c.PageSize == 0 && c.Target == null);
    }

    [Fact]
    public async Task CountOnly_OnTheSameHost_ReturnsTheSummedTotalWithoutEntries()
    {
        using var host = StartHost();

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=0");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        result.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        result.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestedTotal_TravelsWithACachedReferenceAndIsReestablishedOnAnotherReplica(bool post)
    {
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        Action<SearchHostSetup> cached = CachedContinuations(ring, cache);

        using var issuer = StartHost(cached);
        using var peer = StartHost(cached);
        const string query = "name=Orchid&_count=1&_total=accurate";

        SearchResult first = post
            ? await issuer.PostFormAsync("/Patient/_search", query)
            : await issuer.GetAsync($"/Patient?{query}");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        first.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        string next = first.Link("next").ShouldNotBeNull();
        new Uri(next).Query.StartsWith("?ct=" + ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal)
            .ShouldBeTrue("the first page must issue a cached reference");

        SearchResult followed = await issuer.FollowAsync(next);
        SearchResult replayed = await peer.FollowAsync(next);

        foreach (SearchResult page in new[] { followed, replayed })
        {
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            page.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
            page.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.WestDupUrl]);
            page.Link("next").ShouldBeNull();
        }

        peer.Shards.Calls.ShouldContain(c => c.Shard == "east" && c.PageSize == 0 && c.Target == null);
        peer.Shards.Calls.ShouldContain(c => c.Shard == "west" && c.PageSize == 0 && c.Target == null);
        cache.Written.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuedPage_CarriesATotalCountedAgainForThatRequest(bool cached)
    {
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        using var host = cached ? StartHost(CachedContinuations(ring, cache)) : StartHost();

        SearchResult first = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Json.GetProperty("total").GetInt32().ShouldBe(5);
        first.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        string next = first.Link("next").ShouldNotBeNull();
        new Uri(next).Query.StartsWith("?ct=" + ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal)
            .ShouldBe(cached, "only the cached setup issues a cached reference");

        // East's page is already exhausted, and the page fixture (Matches) is unchanged; only the owners' counts move.
        host.Shards.CountAnswer = request => new ShardPage([], null,
            request.Parameters.Any(p => p.Key == "name" && p.Value == "Orchid")
                ? (request.Shard.Value == "east" ? 7 : 3)
                : 0);

        SearchResult last = await host.FollowAsync(next);

        last.StatusCode.ShouldBe(HttpStatusCode.OK, last.Body);
        last.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.WestDupUrl]);
        last.Link("next").ShouldBeNull();
        last.Json.GetProperty("total").GetInt32().ShouldBe(10);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostOriginContinuation_WhoseOwnerNoLongerRedeemsItsSavedCursor_IsGoneBeforeAnyCount(bool ownerProfileDrifted)
    {
        using var ring = new IsolatedKeyRing();

        // Every Patient matches, so east still has a second match after a one-entry page: its page leaves a real saved cursor.
        Action<SearchHostSetup> everyPatientMatches = setup =>
        {
            setup.Protection = ring.CreateProvider();
            setup.Shards.Matches = (_, _) => true;
        };
        using var issuer = StartHost(everyPatientMatches);

        SearchResult first = await issuer.PostFormAsync("/Patient/_search", "name=Orchid&_count=1&_total=accurate");

        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        first.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
        string next = first.Link("next").ShouldNotBeNull();
        issuer.Shards.Calls.ShouldContain(c => c.Shard == "east" && c.Method == ShardSearchMethod.PostSearch && c.PageSize > 0);

        // The same profile name and registry revision, still POST-capable, still certified; only how east redeems the cursors
        // of its POST streams changed in place, so the FollowGet cursor saved above is no longer one east accepts.
        using var redeemer = StartHost(setup =>
        {
            everyPatientMatches(setup);
            if (ownerProfileDrifted)
            {
                var drifted = new BackendProfile(SearchWorld.PostCapable.Name, SupportsPostSearch: true, 100, NextLinkRedemption.RepostToSearch, null);
                setup.Capabilities = SearchWorld.Capabilities(
                    exactCountShapes: ["Patient?name"], registry: SearchWorld.ReverseRegistry(extraWitnessShard: false, drifted));
            }
        });

        SearchResult followed = await redeemer.FollowAsync(next);

        if (ownerProfileDrifted)
        {
            AssertFailure(followed, HttpStatusCode.Gone, "not-found");
            redeemer.Shards.Views.ShouldBeEmpty();
            redeemer.Shards.Calls.ShouldBeEmpty();
            return;
        }

        followed.StatusCode.ShouldBe(HttpStatusCode.OK, followed.Body);
        followed.Entries.Select(e => e.FullUrl).ShouldBe(["https://fhir-east.example.org/Patient/east-only"]);
        followed.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        redeemer.Shards.Calls.Count(c => c.PageSize == 0 && c.Target == null).ShouldBe(2, "one fresh count per owner");
        redeemer.Shards.Calls.ShouldContain(c => c.Shard == "east" && c.Target != null);
    }

    [Fact]
    public async Task RequestedTotal_OnASearchWithoutMatches_IsZero()
    {
        using var host = StartHost(setup => setup.Shards.Matches = (request, resource) =>
            resource.Id == "dup" && request.Parameters.Any(p => p.Key == "name" && p.Value == "Orchid"));

        SearchResult result = await host.GetAsync("/Patient?name=Absent&_count=1&_total=accurate");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        result.Json.GetProperty("resourceType").GetString().ShouldBe("Bundle");
        result.Json.GetProperty("total").GetInt32().ShouldBe(0);
        result.Entries.ShouldBeEmpty();
        result.Link("next").ShouldBeNull();
    }

    [Fact]
    public async Task RequestedTotal_ThatCannotBeRepresented_FailsTheWholeRequest()
    {
        using var host = StartHost(setup => setup.Shards.CountAnswer = _ => new ShardPage([], null, int.MaxValue));

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        AssertFailure(result, HttpStatusCode.BadGateway, "exception");
    }

    [Fact]
    public async Task RequestedTotal_WhenAnOwnersCountFails_FailsTheWholeRequest()
    {
        using var host = StartHost(setup => setup.Shards.FailingShard = "west");

        // The first page needs only east, so without a total the same search succeeds on this host.
        SearchResult control = await host.GetAsync("/Patient?name=Orchid&_count=1");
        control.StatusCode.ShouldBe(HttpStatusCode.OK, control.Body);

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        AssertFailure(result, HttpStatusCode.BadGateway, "exception");
        result.Body.ShouldNotContain("secret-path");
    }

    [Fact]
    public async Task RequestedTotal_ChargesTheCountsResponseBytesToTheRequestsBudget()
    {
        const long countBytes = 1000;
        long pageBytes = SearchWorld.Resources["east"].Single(r => r.Type == "Patient" && r.Id == "dup").Json.Length;
        long exact = pageBytes + (2 * countBytes);
        const string query = "/Patient?name=Orchid&_count=1&_total=accurate";

        using var fits = StartHost(setup =>
        {
            setup.Shards.CountResponseBytes = countBytes;
            setup.Settings["Federation:Limits:MaxResponseBytes"] = exact.ToString(CultureInfo.InvariantCulture);
        });
        using var tight = StartHost(setup =>
        {
            setup.Shards.CountResponseBytes = countBytes;
            setup.Settings["Federation:Limits:MaxResponseBytes"] = (exact - 1).ToString(CultureInfo.InvariantCulture);
        });

        SearchResult served = await fits.GetAsync(query);
        SearchResult withoutTotal = await tight.GetAsync("/Patient?name=Orchid&_count=1");
        SearchResult refused = await tight.GetAsync(query);

        served.StatusCode.ShouldBe(HttpStatusCode.OK, served.Body);
        served.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        withoutTotal.StatusCode.ShouldBe(HttpStatusCode.OK, withoutTotal.Body);
        AssertFailure(refused, HttpStatusCode.BadRequest, "too-costly");
    }

    [Fact]
    public async Task RequestedTotal_ChargesTheCountsCallsToTheRequestsBudget()
    {
        // One call per shard is two calls for the request: the first page alone needs one, the page and its two counts need three.
        using var host = StartHost(setup => setup.Settings["Federation:Limits:BackendCallsPerShard"] = "1");

        SearchResult withoutTotal = await host.GetAsync("/Patient?name=Orchid&_count=1");
        SearchResult refused = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        withoutTotal.StatusCode.ShouldBe(HttpStatusCode.OK, withoutTotal.Body);
        AssertFailure(refused, HttpStatusCode.BadRequest, "too-costly");
    }

    // The request's call allowance is Federation:Limits:BackendCallsPerShard times the two shards, one pool for the request,
    // and every physical send is charged (ScriptedShards.SendAsync makes SendsPerCall sends per call). _count=2 over the
    // collision pair needs both owners' first pages, so a requested total costs two counts plus two page calls: four calls,
    // 4 * sendsPerCall sends. perShard * 2 equals that exactly, so the request fits with nothing to spare; one lower
    // perShard is two sends short, the closest the per-shard granularity allows (the allowance is always even, so a limit
    // of exactly one send fewer cannot be configured). The pair proves the page shares the counts' physical budget and is
    // not given a fresh or zero allowance, and that a refusal at the lower limit returns no page. With sendsPerCall 2 each
    // call is a retried call and every charge is a multiple of two, so the lower limit is the next one below the exact fit
    // and the request's cost is pinned to the exact limit.
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    public async Task RequestedTotal_CountsAndPageCallsFitTheRequestsBudgetExactly(int sendsPerCall, int perShard)
    {
        const string query = "/Patient?name=Orchid&_count=2&_total=accurate";

        using var exact = StartHost(setup =>
        {
            setup.Shards.SendsPerCall = sendsPerCall;
            setup.Settings["Federation:Limits:BackendCallsPerShard"] = perShard.ToString(CultureInfo.InvariantCulture);
        });
        using var oneShardCallLower = StartHost(setup =>
        {
            setup.Shards.SendsPerCall = sendsPerCall;
            setup.Settings["Federation:Limits:BackendCallsPerShard"] = (perShard - 1).ToString(CultureInfo.InvariantCulture);
        });

        SearchResult served = await exact.GetAsync(query);
        SearchResult refused = await oneShardCallLower.GetAsync(query);

        served.StatusCode.ShouldBe(HttpStatusCode.OK, served.Body);
        served.Json.GetProperty("total").GetInt32().ShouldBe(ExpectedTotal);
        served.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl, SearchWorld.WestDupUrl], ignoreOrder: true);
        served.Link("next").ShouldBeNull();
        exact.Shards.Calls.Count(c => c.PageSize == 0 && c.Target == null).ShouldBe(2, "one count per owner");
        exact.Shards.Calls.Count(c => c.PageSize > 0).ShouldBe(2, "one page call per owner");
        AssertFailure(refused, HttpStatusCode.BadRequest, "too-costly");
    }

    [Fact]
    public async Task RequestedTotal_OnAHostWithoutCountDialects_IsRefusedBeforeAnyShardCall()
    {
        using var host = StartHost(setup => setup.ConfigureServices = null);

        SearchResult result = await host.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");

        AssertFailure(result, HttpStatusCode.BadRequest, "not-supported");
        host.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// A host whose shards certify exact <c>Patient?name</c> counts with a dialect each. Both shards serve only their
    /// <c>Patient/dup</c> for <c>name=Orchid</c>. The scripted counts are deliberately different from each other and from
    /// the number of entries served: a count request for <c>name=Orchid</c> is answered 2 by east and 3 by west, and any
    /// other count request is answered 0, so only the sum of the owners' own answers gives <see cref="ExpectedTotal"/>.
    /// </summary>
    private static SearchHost StartHost(Action<SearchHostSetup>? configure = null) =>
        SearchHost.Start(setup =>
        {
            setup.Capabilities = CertifiedView();
            setup.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(Dialects());
            setup.Shards.Matches = (_, resource) => resource.Id == "dup";
            setup.Shards.CountAnswer = request => new ShardPage([], null,
                request.Parameters.Any(p => p.Key == "name" && p.Value == "Orchid")
                    ? (request.Shard.Value == "east" ? 2 : 3)
                    : 0);
            configure?.Invoke(setup);
        });

    private static SearchCapabilities CertifiedView(string? withoutProof = null) =>
        SearchWorld.Capabilities(exactCountShapes: ["Patient?name"], withoutExactCountProof: withoutProof);

    private static Dictionary<ShardId, CountDialect> Dialects() => new()
    {
        [ShardId.Parse("east")] = CountDialect.CountZeroWithSummaryCount,
        [ShardId.Parse("west")] = CountDialect.CountZero,
    };

    private static Action<SearchHostSetup> CachedContinuations(IsolatedKeyRing ring, IContinuationCache cache) => setup =>
    {
        setup.Protection = ring.CreateProvider();
        setup.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
        setup.ConfigureServices = services => services
            .AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(Dialects())
            .AddSingleton<IContinuationCache>(cache);
    };

    private static void AssertFailure(SearchResult result, HttpStatusCode status, string issue)
    {
        result.StatusCode.ShouldBe(status, result.Body);
        result.IssueCode.ShouldBe(issue);
        AssertNoPartialPage(result);
    }

    private static void AssertNoPartialPage(SearchResult result)
    {
        result.MediaType.ShouldBe("application/fhir+json");
        result.Json.GetProperty("resourceType").GetString().ShouldBe("OperationOutcome");
        result.Json.TryGetProperty("total", out _).ShouldBeFalse();
        result.Entries.ShouldBeEmpty();
        result.Link("next").ShouldBeNull();
    }
}
