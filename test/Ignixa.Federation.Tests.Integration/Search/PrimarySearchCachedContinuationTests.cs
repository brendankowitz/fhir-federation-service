using System.Net;
using System.Text;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Continuations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

public sealed class PrimarySearchCachedContinuationTests
{
    private const int InlineLimit = 2048;
    private const int EnvelopeOnly = 600;
    private const int LargeSnapshot = 1300;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, true, EnvelopeOnly)]
    [InlineData(true, true, EnvelopeOnly)]
    [InlineData(false, true, LargeSnapshot)]
    [InlineData(true, true, LargeSnapshot)]
    [InlineData(false, false, LargeSnapshot)]
    [InlineData(true, false, LargeSnapshot)]
    public async Task CachedPages_WalkAcrossPeers_WithPhysicalOwnersAndReplay(bool post, bool sorted, int padding)
    {
        using var rig = new Rig();
        string query = Query(sorted, padding);
        RedeemedContinuation measured = await rig.MeasureAsync(post, query);
        SearchContinuationFrame.TryRead(measured.Snapshot.AsSpan(), out SearchContinuationFrame? frame)
            .ShouldBe(UnsortedSnapshotOutcome.Success);
        (frame!.Snapshot.Length > InlineLimit).ShouldBe(padding == LargeSnapshot, $"codec bytes: {frame.Snapshot.Length}");
        EnvelopeBytes(measured).ShouldBeGreaterThan(InlineLimit);
        using var issuer = rig.Start();
        using var peer = rig.Start();
        SearchResult first = await InitialAsync(issuer, post, query);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();
        IsReference(next).ShouldBeTrue();
        string firstKey = rig.Store.Written.Single();
        rig.Store.ExpiryOf(firstKey).ShouldBe(rig.Clock.Now.AddMinutes(15));

        SearchResult second = await peer.FollowAsync(next);
        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        rig.Store.ExpiryOf(firstKey).ShouldBe(rig.Clock.Now.AddMinutes(1));
        SearchResult replay = await issuer.FollowAsync(next);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, replay.Body);
        replay.Entries.ShouldBe(second.Entries);

        var pages = new List<SearchResult> { first, second };
        for (int i = 0; i < 2; i++)
        {
            SearchHost host = i == 0 ? issuer : peer;
            SearchResult page = await host.FollowAsync(pages[^1].Link("next").ShouldNotBeNull());
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            pages.Add(page);
        }

        pages.Select(p => p.Entries.Count).ShouldBe([3, 3, 3, 1]);
        pages.ShouldAllBe(p => p.Link("self") == $"{SearchWorld.PublicBase}/Patient?{query}");
        pages[^1].Link("next").ShouldBeNull();
        pages.SelectMany(p => p.Entries).Select(e => e.FullUrl)
            .ShouldBe(rig.Shards.GlobalOrder(LastUpdatedSort.Ascending), ignoreOrder: !sorted);
        foreach ((string fullUrl, string resource) in pages.SelectMany(p => p.Entries))
        {
            (string shard, string id) = SortedShards.Parse(fullUrl);
            resource.ShouldBe(rig.Shards.Json(shard, id));
        }

        rig.Shards.Calls.Where(c => c.Method is not null).ShouldAllBe(c =>
            c.Method == (post && c.Shard == "east" ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get));
        rig.Store.Shortens.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task InlineEnvelopeCutoff_IsInclusive_WithoutChangingNoStoreBehavior(int bytesOver)
    {
        using var rig = new Rig();
        string query = Query(sorted: false, padding: 160);
        int limit = EnvelopeBytes(await rig.MeasureAsync(false, query)) - bytesOver;
        using var cached = rig.Start(inline: limit);
        using var legacy = rig.Start(inline: limit, registerCache: false);

        SearchResult withoutStore = await InitialAsync(legacy, false, query);
        SearchResult withStore = await InitialAsync(cached, false, query);

        withStore.StatusCode.ShouldBe(HttpStatusCode.OK, withStore.Body);
        string next = withStore.Link("next").ShouldNotBeNull();
        IsReference(next).ShouldBe(bytesOver == 1);
        rig.Store.Sets.ShouldBe(bytesOver);
        if (bytesOver == 0)
        {
            withoutStore.StatusCode.ShouldBe(HttpStatusCode.OK, withoutStore.Body);
            (await legacy.FollowAsync(next)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await cached.FollowAsync(withoutStore.Link("next").ShouldNotBeNull())).StatusCode.ShouldBe(HttpStatusCode.OK);
            rig.Store.Gets.ShouldBe(0);
        }
        else
        {
            AssertOutcome(withoutStore, HttpStatusCode.ServiceUnavailable, "transient");
            AssertOutcome(await legacy.FollowAsync(next), HttpStatusCode.BadRequest, "invalid");
        }
    }

    [Theory]
    [InlineData("live", HttpStatusCode.OK, null, 1)]
    [InlineData("wrong-caller", HttpStatusCode.Forbidden, "forbidden", 0)]
    [InlineData("tampered", HttpStatusCode.BadRequest, "invalid", 0)]
    [InlineData("mixed", HttpStatusCode.BadRequest, "invalid", 0)]
    [InlineData("post", HttpStatusCode.BadRequest, "invalid", 0)]
    [InlineData("wrong-type", HttpStatusCode.BadRequest, "invalid", 1)]
    [InlineData("definition-drift", HttpStatusCode.Gone, "not-found", 1)]
    [InlineData("expired", HttpStatusCode.Gone, "not-found", 0)]
    [InlineData("missing", HttpStatusCode.Gone, "not-found", 1)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable, "transient", 1)]
    public async Task ComponentIssuedReference_IsClassifiedBeforeAnyUnadmittedShardWork(
        string condition, HttpStatusCode expected, string? issue, int reads)
    {
        using var rig = new Rig();
        string next = await rig.ComponentLinkAsync();
        using var peer = rig.Start(definitionAvailable: condition != "definition-drift");
        string caller = peer.Token();
        string local = SearchHost.ToLocal(next);
        switch (condition)
        {
            case "wrong-caller":
                caller = peer.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "different-oid" });
                break;
            case "tampered":
                int start = "/Patient?ct=r1.".Length;
                local = local[..start] + (local[start] == 'A' ? "B" : "A") + local[(start + 1)..];
                break;
            case "mixed":
                local += "&_count=3";
                break;
            case "wrong-type":
                local = "/Observation" + local["/Patient".Length..];
                break;
            case "expired":
                rig.Clock.Now += TimeSpan.FromMinutes(15);
                break;
            case "missing":
                rig.Store.Evict(rig.Store.Written.Single());
                break;
            case "unavailable":
                rig.Store.BeforeApply = (op, _) => op == ContractContinuationCache.Operation.Get
                    ? throw new ContinuationCacheUnavailableException() : Task.CompletedTask;
                break;
        }

        int clients = rig.Shards.ClientsCreated;
        SearchResult result = condition == "post"
            ? await peer.PostFormAsync("/Patient/_search", local["/Patient?".Length..], caller)
            : await peer.GetAsync(local, caller);
        if (issue is not null)
        {
            AssertOutcome(result, expected, issue);
            rig.Shards.ClientsCreated.ShouldBe(clients);
            rig.Store.Sets.ShouldBe(1);
            rig.Store.Shortens.ShouldBe(0);
        }
        else
        {
            result.StatusCode.ShouldBe(expected, result.Body);
            result.Entries.Count.ShouldBe(3);
        }

        rig.Store.Gets.ShouldBe(reads);
    }

    [Theory]
    [InlineData("set", HttpStatusCode.ServiceUnavailable, "transient")]
    [InlineData("shorten", HttpStatusCode.ServiceUnavailable, "transient")]
    [InlineData("evicted-during-shorten", HttpStatusCode.Gone, "not-found")]
    public async Task IssuanceFailure_WithholdsTheWholePage(string stage, HttpStatusCode status, string issue)
    {
        using var rig = new Rig();
        using var host = rig.Start();
        if (stage == "set")
        {
            rig.Store.BeforeApply = (op, _) => op == ContractContinuationCache.Operation.Set
                ? throw new ContinuationCacheUnavailableException() : Task.CompletedTask;
            AssertOutcome(await InitialAsync(host, false, Query(false, LargeSnapshot)), status, issue);
            rig.Store.Sets.ShouldBe(1);
            rig.Store.Written.ShouldBeEmpty();
        }
        else
        {
            string next = await rig.ComponentLinkAsync();
            string key = rig.Store.Written.Single();
            rig.Store.BeforeApply = (op, _) =>
            {
                if (op == ContractContinuationCache.Operation.Shorten)
                {
                    if (stage == "shorten")
                    {
                        throw new ContinuationCacheUnavailableException();
                    }

                    rig.Store.Evict(key);
                }

                return Task.CompletedTask;
            };
            AssertOutcome(await host.FollowAsync(next), status, issue);
            rig.Store.Shortens.ShouldBe(1);
        }
    }

    [Fact]
    public async Task UnlinkableReference_DoesNotWriteToTheStore()
    {
        using var rig = new Rig();
        using var host = rig.Start(maxRequestLine: 128);

        SearchResult result = await InitialAsync(host, true, Query(true, LargeSnapshot));

        AssertOutcome(result, HttpStatusCode.ServiceUnavailable, "transient");
        rig.Store.Sets.ShouldBe(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CachedReference_UsesItsActualRequestLineSizeBeforeWriting(int bytesOver)
    {
        using var rig = new Rig();
        int lineLimit = RequestLineBytes(await rig.ComponentLinkAsync()) - bytesOver;
        using var host = rig.Start(maxRequestLine: lineLimit);

        SearchResult result = await InitialAsync(host, true, Query(false, LargeSnapshot));

        if (bytesOver == 0)
        {
            result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
            string next = result.Link("next").ShouldNotBeNull();
            IsReference(next).ShouldBeTrue();
            RequestLineBytes(next).ShouldBe(lineLimit);
            rig.Store.Sets.ShouldBe(2); // measurement and actual issue
            using var peer = rig.Start(maxRequestLine: lineLimit);
            (await peer.FollowAsync(next)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        else
        {
            AssertOutcome(result, HttpStatusCode.ServiceUnavailable, "transient");
            rig.Store.Sets.ShouldBe(1); // measurement only
        }
    }

    [Fact]
    public async Task UnlinkableInlineSuccessor_DoesNotShortenCachedPredecessorOrFallBackToCache()
    {
        using var rig = new Rig();
        const int inline = 5800;
        int lineBytes;
        using (var measure = rig.Start(inline: inline, registerCache: false))
        {
            SearchResult initial = await InitialAsync(measure, false, Query(false, LargeSnapshot));
            initial.StatusCode.ShouldBe(HttpStatusCode.OK, initial.Body);
            SearchResult second = await measure.FollowAsync(initial.Link("next").ShouldNotBeNull());
            second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
            lineBytes = RequestLineBytes(second.Link("next").ShouldNotBeNull());
        }

        string original = await rig.ComponentLinkAsync();
        string key = rig.Store.Written.Single();
        DateTimeOffset? originalExpiry = rig.Store.ExpiryOf(key);
        using var tooShort = rig.Start(inline: inline, maxRequestLine: lineBytes - 1);
        using var exact = rig.Start(inline: inline, maxRequestLine: lineBytes);

        AssertOutcome(await tooShort.FollowAsync(original), HttpStatusCode.ServiceUnavailable, "transient");
        rig.Store.Sets.ShouldBe(1);
        rig.Store.Shortens.ShouldBe(0);
        rig.Store.ExpiryOf(key).ShouldBe(originalExpiry);

        rig.Clock.Now += TimeSpan.FromSeconds(61);
        SearchResult retry = await exact.FollowAsync(original);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK, retry.Body);
        string next = retry.Link("next").ShouldNotBeNull();
        IsReference(next).ShouldBeFalse();
        RequestLineBytes(next).ShouldBe(lineBytes);
        rig.Store.Sets.ShouldBe(1);
        rig.Store.Shortens.ShouldBe(1);
        rig.Store.ExpiryOf(key).ShouldBe(rig.Clock.Now.AddMinutes(1));
    }

    [Fact]
    public async Task UnservablePage_DoesNotWriteASuccessorOrShortenItsCachedPredecessor()
    {
        using var rig = new Rig();
        string next = await rig.ComponentLinkAsync();
        string key = rig.Store.Written.Single();
        DateTimeOffset? originalExpiry = rig.Store.ExpiryOf(key);
        using var host = rig.Start();
        rig.Shards.UnservableShard = "east";

        SearchResult result = await host.FollowAsync(next);

        AssertOutcome(result, HttpStatusCode.BadGateway, "exception");
        result.Body.ShouldContain("Shard k7q2 returned a resource the federation cannot serve.");
        rig.Store.Shortens.ShouldBe(0);
        rig.Store.Sets.ShouldBe(1);
        rig.Store.Written.ShouldBe([key]);
        rig.Store.ExpiryOf(key).ShouldBe(originalExpiry);
    }

    [Fact]
    public async Task EnvelopeOverTheCachedLimit_WithFittingSnapshot_Is500WithCacheAnd503WithoutIt()
    {
        using var rig = new Rig();
        const string query = "_count=3";
        const int cap = ContinuationTokenService.DefaultMaxCachedPlaintextBytes;
        rig.Shards.CursorSuffix = "&pad=";
        RedeemedContinuation measured = await rig.MeasureAsync(false, query);
        SearchContinuationFrame.TryRead(measured.Snapshot.AsSpan(), out SearchContinuationFrame? frame)
            .ShouldBe(UnsortedSnapshotOutcome.Success);
        // The suffix appears once in the saved replay cursor. ASCII padding adds one byte per character to its
        // length-prefixed field, without changing the frame header or dependency bytes.
        int padding = cap - 1 - frame!.Snapshot.Length;
        (frame.Snapshot.Length + padding).ShouldBe(cap - 1);
        (EnvelopeBytes(measured) + padding).ShouldBeGreaterThan(cap);
        rig.Shards.CursorSuffix += new string('a', padding);
        using var cached = rig.Start();
        using var legacy = rig.Start(registerCache: false);

        SearchResult withCache = await InitialAsync(cached, false, query);
        SearchResult withoutCache = await InitialAsync(legacy, false, query);

        AssertOutcome(withCache, HttpStatusCode.InternalServerError, "exception");
        AssertOutcome(withoutCache, HttpStatusCode.ServiceUnavailable, "transient");
        rig.Store.Sets.ShouldBe(0);
    }

    [Fact]
    public async Task SnapshotOverTheCachedLimit_WithholdsTheWholePageWithoutAStoreWrite()
    {
        using var rig = new Rig();
        rig.Shards.CursorSuffix = "&pad=" + new string('a', ContinuationTokenService.DefaultMaxCachedPlaintextBytes);
        using var host = rig.Start();

        SearchResult result = await host.GetAsync("/Patient?_count=3");

        AssertOutcome(result, HttpStatusCode.InternalServerError, "exception");
        rig.Store.Sets.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellation_ReachesThePendingStoreOperation(bool issuing)
    {
        using var rig = new Rig();
        string path = issuing ? $"/Patient?{Query(false, LargeSnapshot)}" : SearchHost.ToLocal(await rig.ComponentLinkAsync());
        using var host = rig.Start();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.BeforeApply = async (op, token) =>
        {
            if (op == (issuing ? ContractContinuationCache.Operation.Set : ContractContinuationCache.Operation.Get))
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                }
                finally
                {
                    if (token.IsCancellationRequested)
                    {
                        canceled.SetResult();
                    }
                }
            }
        };
        int clients = rig.Shards.ClientsCreated;
        Task<SearchResult> response = host.GetCancellableAsync(path, host.Token(), cancellation.Token);
        Task first = await Task.WhenAny(entered.Task, response).WaitAsync(Guard, TestContext.Current.CancellationToken);
        first.ShouldBeSameAs(entered.Task, first == response ? (await response).Body : null);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(response);
        await canceled.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
        rig.Shards.ClientsCreated.ShouldBe(clients + (issuing ? 1 : 0));
    }

    private static int EnvelopeBytes(RedeemedContinuation measured) =>
        checked((int)ContinuationEnvelope.Measure(measured.Dependencies, measured.Snapshot.Length));

    private static bool IsReference(string link) =>
        new Uri(link).Query.StartsWith("?ct=r1.", StringComparison.Ordinal);

    private static int RequestLineBytes(string link) =>
        Encoding.UTF8.GetByteCount($"GET {new Uri(link).PathAndQuery} HTTP/1.1\r\n");

    // Caller admission (blocking group 4): every redemption of a next link spends a token, including a replay of the same
    // link, inline or by cached reference, on a sorted search across both owners.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryRedemption_IncludingASortedMultiOwnerReplay_SpendsOneCallerToken(bool cached)
    {
        using var rig = new Rig();
        string query = Query(true, cached ? LargeSnapshot : EnvelopeOnly);
        using SearchHost host = rig.Start(
            inline: cached ? InlineLimit : 5800,
            registerCache: cached,
            configure: setup =>
            {
                setup.Settings["Federation:Limits:Callers:RequestsPerMinute"] = "1";
                setup.Settings["Federation:Limits:Callers:Burst"] = "4";
            });
        SearchResult first = await InitialAsync(host, false, query);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();
        IsReference(next).ShouldBe(cached);

        SearchResult second = await host.FollowAsync(next);
        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        for (int replay = 0; replay < 2; replay++)
        {
            SearchResult again = await host.FollowAsync(next);
            again.StatusCode.ShouldBe(HttpStatusCode.OK, again.Body);
            again.Entries.ShouldBe(second.Entries);
        }

        SearchResult refused = await host.FollowAsync(next);
        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.IssueCode.ShouldBe("throttled");
    }

    private static string Query(bool sorted, int padding) =>
        (sorted ? "_sort=_lastUpdated&" : string.Empty) + "_count=3&name=" + new string('a', padding);

    private static Task<SearchResult> InitialAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static void AssertOutcome(SearchResult result, HttpStatusCode status, string issue)
    {
        result.StatusCode.ShouldBe(status, result.Body);
        result.MediaType.ShouldBe("application/fhir+json");
        result.IssueCode.ShouldBe(issue);
        result.Entries.ShouldBeEmpty();
        result.Link("next").ShouldBeNull();
    }

    private sealed class Rig : IDisposable
    {
        private readonly IsolatedKeyRing _ring = new();
        private readonly SearchCapabilities _view = SearchWorld.Capabilities(registry: SearchWorld.SortableRegistry);
        private readonly ContinuationBinding _caller = ContinuationBinding.Create(
            SyntheticIdentityProvider.TrustedIssuer, "synthetic-subject", SearchWorld.CallerObjectId, null, [SearchWorld.ReaderRole]);

        public Rig() => Store = new ContractContinuationCache(Clock);

        public SettableClock Clock { get; } = new(DateTimeOffset.UtcNow);

        public SortedShards Shards { get; } = new();

        public ContractContinuationCache Store { get; }

        public SearchHost Start(
            int inline = InlineLimit,
            bool registerCache = true,
            bool definitionAvailable = true,
            int? maxRequestLine = null,
            Action<SearchHostSetup>? configure = null) =>
            SearchHost.Start(setup =>
            {
                configure?.Invoke(setup);
                setup.Settings["Federation:Tokens:MaxInlineTokenBytes"] = inline.ToString(System.Globalization.CultureInfo.InvariantCulture);
                setup.MaxRequestLineSize = maxRequestLine;
                setup.RegisterTransport = false;
                setup.Capabilities = definitionAvailable ? _view : SearchWorld.Capabilities(patientName: false, registry: _view.Registry);
                setup.Protection = _ring.CreateProvider();
                setup.Time = Clock;
                setup.ConfigureServices = services =>
                {
                    services.AddSingleton<IShardClientFactory>(Shards);
                    if (registerCache)
                    {
                        services.AddSingleton<IContinuationCache>(Store);
                    }
                };
            });

        public async Task<RedeemedContinuation> MeasureAsync(bool post, string query)
        {
            const int measurementLimit = 5800; // Intentionally wider, but still linkable at the public ingress.
            using var measure = Start(inline: measurementLimit, registerCache: false);
            SearchResult first = await InitialAsync(measure, post, query).ConfigureAwait(false);
            first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
            string token = new Uri(first.Link("next").ShouldNotBeNull()).Query["?ct=".Length..];
            var protector = new ContinuationProtector(_ring.CreateProvider(), new TokenOptions { MaxInlineTokenBytes = measurementLimit }, Clock);
            return protector.Redeem(token, _caller, Revision).Continuation.ShouldNotBeNull();
        }

        public async Task<string> ComponentLinkAsync()
        {
            RedeemedContinuation measured = await MeasureAsync(false, Query(false, LargeSnapshot)).ConfigureAwait(false);
            var component = new ContinuationTokenService(_ring.CreateProvider(), new TokenOptions(), Clock, Store);
            ContinuationIssuance result = await component.IssueAsync(
                _caller, measured.Dependencies, measured.Snapshot.ToArray(), TestContext.Current.CancellationToken).ConfigureAwait(false);
            result.Outcome.ShouldBe(ContinuationIssuanceOutcome.Issued);
            string link = $"{SearchWorld.PublicBase}/Patient?ct={result.Token}";
            IsReference(link).ShouldBeTrue();
            return link;
        }

        public void Dispose() => _ring.Dispose();

        private string? Revision(ContinuationDependencyGroup group, string key) =>
            group == ContinuationDependencyGroup.Shard
                ? _view.Registry.ComputeVersion([ShardId.Parse(key)])
                : key.Split('.', 2) is [string type, string code] ? _view.GetResolvedDefinitionRevision(ResourceType.Parse(type), code) : null;
    }
}
