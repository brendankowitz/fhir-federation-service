using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Diagnostics;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Drills.DrillChecks;
using Operation = Ignixa.Federation.Tests.Integration.Continuations.ContractContinuationCache.Operation;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>
/// Drill A2: the continuation store (Redis) is lost and restored under two replicas that share one key ring and one store.
/// The store is the contract fixture, whose hooks make an operation fail before it takes effect or lose its response
/// after it did; the readiness check is the stock Redis one over it.
/// </summary>
[Collection(nameof(DrillIsolation))]
public sealed class RedisLossDrill
{
    private const string Drill = "A2 Redis loss";
    private const string StoreCheck = "continuation-redis";
    private const int InlineLimit = 2048;

    // A name long enough that every link of the chain is a cached reference; ten rows, three to a page: four pages.
    private static readonly string CachedQuery = "_count=3&name=" + new string('a', 1300);

    // The second caller's chain differs in page size, so a page of one chain can never pass for a page of the other.
    private static readonly string OtherCachedQuery = "_count=4&name=" + new string('a', 1300);

    // Small enough that the link is inline: it never touches the store.
    private const string InlineQuery = "_count=3&name=a";

    [Fact]
    public async Task StoreDown_ThenRestoredWithItsEntries_OldLinksRedeem()
    {
        var log = new DrillLog(Drill, "restore with persistence");
        using var rig = new Rig();
        using var recorder = new FederationMetricsTests.Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost first = rig.Start(exportMetrics: true);
        using SearchHost second = rig.Start(exportMetrics: true);
        IReadOnlyList<string> expected = await Rig.DrainAsync([first, second], CachedQuery, rig.Caller);
        SearchResult issued = await first.GetAsync("/Patient?" + CachedQuery, rig.Caller);
        string outstanding = issued.Link("next").ShouldNotBeNull();
        IsReference(outstanding).ShouldBeTrue();
        issued.Entries.Select(e => e.FullUrl).ShouldBe(expected.Take(3));

        await StoreDownAsync(log, rig, recorder, [first, second], outstanding);

        TimeSpan rto;
        using (log.Phase(DrillPhase.Recover, "the store comes back with its entries; the outstanding link is retried"))
        {
            rig.Faults.Restore();
            long restored = Stopwatch.GetTimestamp();
            SearchResult page = await second.FollowAsync(outstanding, rig.Caller);
            rto = Stopwatch.GetElapsedTime(restored);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
        }

        log.Measure("rto_store_restore_to_first_successful_page", rto);
        await VerifyRecoveredAsync(log, rig, recorder, [first, second], expected, outstanding);
    }

    [Fact]
    public async Task StoreDown_ThenRestoredEmpty_OldLinksAreGone_AndNewSearchesWork()
    {
        var log = new DrillLog(Drill, "restore empty");
        using var rig = new Rig();
        using var recorder = new FederationMetricsTests.Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost first = rig.Start(exportMetrics: true);
        using SearchHost second = rig.Start(exportMetrics: true);
        IReadOnlyList<string> expected = await Rig.DrainAsync([first, second], CachedQuery, rig.Caller);
        string outstanding = (await first.GetAsync("/Patient?" + CachedQuery, rig.Caller)).Link("next").ShouldNotBeNull();

        await StoreDownAsync(log, rig, recorder, [first, second], outstanding);

        TimeSpan rto;
        using (log.Phase(DrillPhase.Recover, "the store comes back empty; callers restart their searches"))
        {
            foreach (string key in rig.Store.Written)
            {
                rig.Store.Evict(key);
            }

            rig.Faults.Restore();
            long restored = Stopwatch.GetTimestamp();
            await UntilAsync(
                async () => await CheckAsync(first, StoreCheck) == HealthStatus.Healthy && await CheckAsync(second, StoreCheck) == HealthStatus.Healthy,
                "both replicas' store checks are healthy");
            SearchResult restarted = await first.GetAsync("/Patient?" + CachedQuery, rig.Caller);
            rto = Stopwatch.GetElapsedTime(restored);
            restarted.StatusCode.ShouldBe(HttpStatusCode.OK, restarted.Body);
        }

        log.Measure("rto_store_restore_to_first_successful_page", rto);
        using (log.Phase(DrillPhase.Verify, "old links are 410 Gone on both replicas; a restarted search drains completely"))
        {
            foreach (SearchHost replica in new[] { first, second })
            {
                ShouldBeOutcome(await replica.FollowAsync(outstanding, rig.Caller), HttpStatusCode.Gone, "not-found");
            }

            (await Rig.DrainAsync([second, first], CachedQuery, rig.Caller)).ShouldBe(expected);
            await PublishedAsync(recorder, HealthStatus.Healthy);
        }

        log.Note("RPO: the store is a cache. Outstanding cached links are lost (410 Gone); the caller restarts the search.");
    }

    [Fact]
    public async Task StoreDropsMidRedemption_RetriesDrainEveryChainWithoutDuplicatesOrGaps()
    {
        var log = new DrillLog(Drill, "drops mid-redemption");
        using var rig = new Rig();
        using var recorder = new FederationMetricsTests.Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost first = rig.Start(exportMetrics: false);
        using SearchHost second = rig.Start(exportMetrics: false);
        SearchHost[] replicas = [first, second];
        IReadOnlyList<string> expected = await Rig.DrainAsync(replicas, CachedQuery, rig.Caller);
        IReadOnlyList<string> otherExpected = await Rig.DrainAsync(replicas, OtherCachedQuery, rig.OtherCaller);
        expected.Count.ShouldBe(10);
        expected.Distinct(StringComparer.Ordinal).Count().ShouldBe(10);
        int failures = 0;
        var worstRetry = TimeSpan.Zero;
        var retrying = TimeSpan.Zero;

        using (log.Phase(DrillPhase.Detect, "one redemption's store read fails: the caller gets 503 transient, counted as an unavailable page"))
        {
            string link = (await first.GetAsync("/Patient?" + CachedQuery, rig.Caller)).Link("next").ShouldNotBeNull();
            rig.Faults.Arm(Operation.Get, lostResponse: false);
            ShouldBeOutcome(await second.FollowAsync(link, rig.Caller), HttpStatusCode.ServiceUnavailable, "transient");
            rig.Faults.Disarm().ShouldBeTrue();

            // The series FederationPagingFailures reads.
            recorder.Sum(FederationMetrics.ContinuationsName, ("store", "cache"), ("outcome", "unavailable")).ShouldBe(1);
        }

        var matrix = Stopwatch.StartNew();
        foreach (Operation operation in new[] { Operation.Get, Operation.Set, Operation.Shorten })
        {
            foreach (bool lostResponse in new[] { false, true })
            {
                (int failed, TimeSpan worst, TimeSpan total) = await DrainWithFaultAsync(rig, replicas, operation, lostResponse, expected, otherExpected);
                failures += failed;
                worstRetry = worst > worstRetry ? worst : worstRetry;
                retrying += total;

                // Every redemption reads; only the two that have a successor write it and shorten their predecessor.
                failed.ShouldBe(operation == Operation.Get ? 3 : 2, $"{operation}, lost response: {lostResponse}");
            }
        }

        matrix.Stop();
        log.Phase(DrillPhase.Impact, matrix.Elapsed - retrying,
            "each store step (read, successor write, predecessor shorten) of every redemption fails once, before it takes effect or with its response lost; each attempt is 503 transient");
        log.Phase(DrillPhase.Recover, retrying,
            "the client retries the same link on the other replica; both callers' chains drain to the end, the other caller's interleaved");
        using (log.Phase(DrillPhase.Verify, "no request failed with 500; every failure was a counted, retryable 503"))
        {
            recorder.Count(FederationMetrics.RequestsName, ("status", 500)).ShouldBe(0);
            recorder.Sum(FederationMetrics.ContinuationsName, ("store", "cache"), ("outcome", "unavailable")).ShouldBe(1 + failures);
            recorder.Sum(FederationMetrics.ContinuationsName, ("outcome", "failed")).ShouldBe(0);
        }

        log.Measure("worst_retry_after_a_503_to_its_page", worstRetry);
        log.Note($"{failures} injected store failures across 6 fault shapes; each was one 503 transient, then a retry of the same link served the page.");
    }

    // The store refuses every operation: the store's check is Degraded and both replicas stay ready (#132), the alert's
    // series reads 1, cached links are 503 transient, and inline searches and their links keep working.
    private static async Task StoreDownAsync(
        DrillLog log, Rig rig, FederationMetricsTests.Recorder recorder, SearchHost[] replicas, string outstanding)
    {
        using (log.Phase(DrillPhase.Detect, "every store operation fails; the continuation-redis check and series report Degraded, and readiness stays 200"))
        {
            await PublishedAsync(recorder, HealthStatus.Healthy);
            rig.Faults.Down();
            long down = Stopwatch.GetTimestamp();
            foreach (SearchHost replica in replicas)
            {
                (await CheckAsync(replica, StoreCheck)).ShouldBe(HealthStatus.Degraded);
                (await ReadyAsync(replica)).ShouldBe(HttpStatusCode.OK);
            }

            log.Measure("detect_check_degraded_on_both_replicas", Stopwatch.GetElapsedTime(down));
            await PublishedAsync(recorder, HealthStatus.Degraded);
            log.Measure("detect_series_continuation_redis_1", Stopwatch.GetElapsedTime(down));
        }

        using (log.Phase(DrillPhase.Impact, "cached links and searches that need the store are 503 transient; the replicas stay in rotation and inline searches are unaffected"))
        {
            foreach (SearchHost replica in replicas)
            {
                ShouldBeOutcome(await replica.FollowAsync(outstanding, rig.Caller), HttpStatusCode.ServiceUnavailable, "transient");
                ShouldBeOutcome(await replica.GetAsync("/Patient?" + CachedQuery, rig.Caller), HttpStatusCode.ServiceUnavailable, "transient");

                // The binding is decided from the reference alone, so another caller is refused before the store is asked.
                ShouldBeOutcome(await replica.FollowAsync(outstanding, rig.OtherCaller), HttpStatusCode.Forbidden, "forbidden");

                SearchResult inline = await replica.GetAsync("/Patient?" + InlineQuery, rig.Caller);
                inline.StatusCode.ShouldBe(HttpStatusCode.OK, inline.Body);
                string next = inline.Link("next").ShouldNotBeNull();
                IsReference(next).ShouldBeFalse();
                SearchResult redeemed = await replicas[^1].FollowAsync(next, rig.Caller);
                redeemed.StatusCode.ShouldBe(HttpStatusCode.OK, redeemed.Body);
                redeemed.Entries.ShouldNotBeEmpty();
            }
        }
    }

    private static async Task VerifyRecoveredAsync(
        DrillLog log, Rig rig, FederationMetricsTests.Recorder recorder, SearchHost[] replicas, IReadOnlyList<string> expected, string outstanding)
    {
        using (log.Phase(DrillPhase.Verify, "the check is healthy again without a restart, the series reads healthy, the outstanding chain drains completely"))
        {
            foreach (SearchHost replica in replicas)
            {
                await UntilAsync(async () => await CheckAsync(replica, StoreCheck) == HealthStatus.Healthy, "the store check is healthy");
                (await ReadyAsync(replica)).ShouldBe(HttpStatusCode.OK);
            }

            var drained = new List<string>();
            string? link = outstanding;
            for (int hop = 0; link is not null; hop++)
            {
                SearchResult page = await replicas[hop % replicas.Length].FollowAsync(link, rig.Caller);
                page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
                drained.AddRange(page.Entries.Select(e => e.FullUrl));
                link = page.Link("next");
            }

            // The outstanding link was the first page's next, so the drain is exactly the fault-free drain after its first
            // page, in order: nothing lost, repeated or reordered by the outage.
            drained.ShouldBe(expected.Skip(3));
            await PublishedAsync(recorder, HealthStatus.Healthy);
        }

        log.Note("RPO: none lost while the store kept its entries; outstanding links redeemed after the restore.");
    }

    // The readiness publisher's continuation-redis series, which FederationContinuationStoreDown reads (anything below 2):
    // 2 healthy, 1 degraded.
    private static Task<TimeSpan> PublishedAsync(FederationMetricsTests.Recorder recorder, HealthStatus status)
    {
        int expected = status == HealthStatus.Healthy ? 2 : status == HealthStatus.Degraded ? 1 : 0;
        return UntilAsync(
            () =>
            {
                recorder.Observe();
                return Task.FromResult(recorder.Count(FederationMetrics.HealthCheckStatusName, ("check", StoreCheck)) > 0
                    && recorder.Last(FederationMetrics.HealthCheckStatusName, ("check", StoreCheck)) == expected);
            },
            $"the published {StoreCheck} series reads {status} ({expected})");
    }

    // Drains the first caller's chain from a fresh search, failing the named step of every redemption once; each 503 is
    // retried with the same link on the other replica. The second caller's chain advances between the first caller's
    // pages, with no fault armed, and presenting the first caller's link as the second caller is refused.
    private static async Task<(int Failed, TimeSpan WorstRetry, TimeSpan Retrying)> DrainWithFaultAsync(
        Rig rig, SearchHost[] replicas, Operation operation, bool lostResponse, IReadOnlyList<string> expected, IReadOnlyList<string> otherExpected)
    {
        SearchResult start = await replicas[0].GetAsync("/Patient?" + CachedQuery, rig.Caller);
        SearchResult otherStart = await replicas[1].GetAsync("/Patient?" + OtherCachedQuery, rig.OtherCaller);
        var drained = new List<string>(start.Entries.Select(e => e.FullUrl));
        var otherDrained = new List<string>(otherStart.Entries.Select(e => e.FullUrl));
        string? link = start.Link("next");
        string? otherLink = otherStart.Link("next");
        int failed = 0;
        var worstRetry = TimeSpan.Zero;
        var retrying = TimeSpan.Zero;
        for (int hop = 0; link is not null; hop++)
        {
            rig.Faults.Arm(operation, lostResponse);
            SearchResult page = await replicas[hop % 2].FollowAsync(link, rig.Caller);
            if (rig.Faults.Disarm())
            {
                failed++;
                ShouldBeOutcome(page, HttpStatusCode.ServiceUnavailable, "transient");
                long retried = Stopwatch.GetTimestamp();
                page = await replicas[(hop + 1) % 2].FollowAsync(link, rig.Caller);
                TimeSpan retry = Stopwatch.GetElapsedTime(retried);
                worstRetry = retry > worstRetry ? retry : worstRetry;
                retrying += retry;
            }

            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            page.Link("self").ShouldBe($"{SearchWorld.PublicBase}/Patient?{CachedQuery}");
            drained.AddRange(page.Entries.Select(e => e.FullUrl));

            // The other caller presenting this caller's link gets no page of it.
            if (page.Link("next") is { } current)
            {
                ShouldBeOutcome(await replicas[(hop + 1) % 2].FollowAsync(current, rig.OtherCaller), HttpStatusCode.Forbidden, "forbidden");
            }

            if (otherLink is not null)
            {
                SearchResult otherPage = await replicas[(hop + 1) % 2].FollowAsync(otherLink, rig.OtherCaller);
                otherPage.StatusCode.ShouldBe(HttpStatusCode.OK, otherPage.Body);
                otherPage.Link("self").ShouldBe($"{SearchWorld.PublicBase}/Patient?{OtherCachedQuery}");
                otherDrained.AddRange(otherPage.Entries.Select(e => e.FullUrl));
                otherLink = otherPage.Link("next");
            }

            link = page.Link("next");
        }

        while (otherLink is not null)
        {
            SearchResult otherPage = await replicas[0].FollowAsync(otherLink, rig.OtherCaller);
            otherPage.StatusCode.ShouldBe(HttpStatusCode.OK, otherPage.Body);
            otherDrained.AddRange(otherPage.Entries.Select(e => e.FullUrl));
            otherLink = otherPage.Link("next");
        }

        // The same entries as the drain without faults: none twice, none skipped.
        drained.ShouldBe(expected, $"{operation}, lost response: {lostResponse}");
        otherDrained.ShouldBe(otherExpected);
        return (failed, worstRetry, retrying);
    }

    private static bool IsReference(string link) =>
        new Uri(link).Query.StartsWith("?ct=" + ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal);

    /// <summary>Two replicas' shared world: one key ring, one store, one scripted pair of shards, two callers.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly IsolatedKeyRing _ring = new();
        private readonly SearchCapabilities _view = SearchWorld.Capabilities(registry: SearchWorld.SortableRegistry);
        private readonly SortedShards _shards = new();
        private readonly TcpListener _collector = new(IPAddress.Loopback, 0);
        private readonly SyntheticIdentityProvider _issuer = new();

        public Rig()
        {
            Store = new ContractContinuationCache(TimeProvider.System);
            Faults = new StoreFaults(Store);
            _collector.Start();
        }

        public ContractContinuationCache Store { get; }

        public StoreFaults Faults { get; }

        /// <summary>Gets a fresh token for the first caller; one issuer serves every replica, as in a deployment.</summary>
        public string Caller => _issuer.IssueToken(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = SearchWorld.CallerObjectId });

        /// <summary>Gets a fresh token for a second caller with the same role.</summary>
        public string OtherCaller => _issuer.IssueToken(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "drill-other-caller" });

        /// <summary>Starts a replica; with metrics export on, its readiness publisher runs every second instead of every 30.</summary>
        public SearchHost Start(bool exportMetrics) =>
            SearchHost.Start(setup =>
            {
                setup.Settings["Federation:Tokens:MaxInlineTokenBytes"] = InlineLimit.ToString(CultureInfo.InvariantCulture);
                setup.RegisterTransport = false;
                setup.Capabilities = _view;
                setup.Protection = _ring.CreateProvider();
                setup.IdentityProvider = _issuer;
                if (exportMetrics)
                {
                    // A collector that accepts and never answers, as FederationMetricsTests uses; export stays in the
                    // background, and a short export timeout keeps the host's shutdown flush from waiting the default 10 s.
                    setup.Settings[FederationMetricsComposition.EndpointKey] = $"http://127.0.0.1:{((IPEndPoint)_collector.LocalEndpoint).Port}";
                    setup.Settings["OTEL_EXPORTER_OTLP_TIMEOUT"] = "200";
                }

                setup.ConfigureServices = services =>
                {
                    services.AddSingleton<IShardClientFactory>(_shards);
                    services.AddSingleton<IContinuationCache>(Store);
                    services.AddHealthChecks().AddCheck<StockRedisReadiness>(StoreCheck, failureStatus: HealthStatus.Degraded, tags: ["ready"]);
                    services.Configure<HealthCheckPublisherOptions>(options =>
                    {
                        options.Delay = TimeSpan.Zero;
                        options.Period = TimeSpan.FromSeconds(1);
                    });
                };
            });

        /// <summary>Drains one chain from a fresh search, alternating replicas, and returns every entry's full URL in order.</summary>
        public static async Task<IReadOnlyList<string>> DrainAsync(SearchHost[] replicas, string query, string caller)
        {
            SearchResult page = await replicas[0].GetAsync("/Patient?" + query, caller);
            var drained = new List<string>();
            for (int hop = 1; ; hop++)
            {
                page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
                drained.AddRange(page.Entries.Select(e => e.FullUrl));
                if (page.Link("next") is not { } next)
                {
                    return drained;
                }

                IsReference(next).ShouldBeTrue();
                page = await replicas[hop % replicas.Length].FollowAsync(next, caller);
            }
        }

        public void Dispose()
        {
            _collector.Dispose();
            _issuer.Dispose();
            _ring.Dispose();
        }
    }

    /// <summary>
    /// The store's fault switch. <see cref="Down"/> fails every operation before it takes effect. <see cref="Arm"/> fails
    /// the next operation of one kind once: before it takes effect, or after it did (its response is lost).
    /// </summary>
    private sealed class StoreFaults
    {
        private volatile bool _down;
        private Armed? _armed;
        private int _fired;

        public StoreFaults(ContractContinuationCache store)
        {
            store.BeforeApply = (operation, _) => _down || Fires(operation, lostResponse: false)
                ? throw new ContinuationCacheUnavailableException()
                : Task.CompletedTask;
            store.AfterApply = operation => Fires(operation, lostResponse: true)
                ? throw new ContinuationCacheUnavailableException()
                : Task.CompletedTask;
        }

        public void Down() => _down = true;

        public void Restore() => _down = false;

        public void Arm(Operation operation, bool lostResponse)
        {
            Volatile.Write(ref _fired, 0);
            Volatile.Write(ref _armed, new Armed(operation, lostResponse));
        }

        /// <summary>Disarms the switch and returns whether the armed fault fired.</summary>
        public bool Disarm()
        {
            Volatile.Write(ref _armed, null);
            return Volatile.Read(ref _fired) == 1;
        }

        private bool Fires(Operation operation, bool lostResponse) =>
            Volatile.Read(ref _armed) is { } armed && armed.Operation == operation && armed.LostResponse == lostResponse
            && Interlocked.CompareExchange(ref _fired, 1, 0) == 0;

        private sealed record Armed(Operation Operation, bool LostResponse);
    }
}
