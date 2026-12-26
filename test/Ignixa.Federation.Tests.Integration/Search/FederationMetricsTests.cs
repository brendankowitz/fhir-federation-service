using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Api.Diagnostics;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Tests.Integration.Reads;
using Ignixa.Federation.Tests.Integration.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

[CollectionDefinition(nameof(FederationMetricsTests), DisableParallelization = true)]
public sealed class FederationMetricsIsolation;

/// <summary>
/// What the metrics exporter would send (design spec §14): bounded tags with no caller, resource, query or token data, and
/// the request, paging and readiness signals the alert rules read. Runs alone so the process-wide listener sees only it.
/// </summary>
[Collection(nameof(FederationMetricsTests))]
public sealed class FederationMetricsTests
{
    private const string Query = "/Patient?name=Orchid";

    // Every tag key each exported instrument of ours may carry; anything else is a leak or an unbounded series.
    private static readonly Dictionary<string, string[]> OurTags = new(StringComparer.Ordinal)
    {
        [FederationMetrics.RequestsName] = ["route", "status", "issue"],
        [FederationMetrics.RequestDurationName] = ["route", "status"],
        [FederationMetrics.RequestShardCallsName] = ["route"],
        [FederationMetrics.BudgetExhaustedName] = ["kind"],
        [FederationMetrics.ShardFailuresName] = ["shard", "reason"],
        [FederationMetrics.IncludesTruncatedName] = [],
        [FederationMetrics.ContinuationsName] = ["store", "outcome"],
        [FederationMetrics.HealthCheckStatusName] = ["check"],
        ["federation.shard.calls"] = ["shard", "stage", "outcome"],
        ["federation.shard.call.duration"] = ["shard", "stage", "result"],
        ["federation.shard.breaker.state"] = ["shard"],
        ["federation.shard.breaker.transitions"] = ["shard", "to"],
        ["federation.caller.rejections"] = ["reason"],
        ["federation.request.deadline_callback_faults"] = [],
    };

    // .NET runtime tag keys: generations, CPU modes and exception type names, all fixed by the runtime.
    private static readonly string[] RuntimeTags = ["gc.heap.generation", "cpu.mode", "error.type"];

    // ASP.NET Core and Kestrel tag keys: route templates, methods, status codes, protocol and endpoint facts only.
    private static readonly string[] PlatformTags =
    [
        "http.request.method", "http.response.status_code", "http.route", "url.scheme", "network.protocol.name",
        "network.protocol.version", "network.transport", "network.type", "server.address", "server.port", "error.type",
        "tls.protocol.version", "aspnetcore.routing.is_fallback", "aspnetcore.rate_limiting.result",
    ];

    [Fact]
    public async Task EveryExportedMeasurement_CarriesOnlyAllowedTags_AndNoCallerResourceQueryOrTokenData()
    {
        using var recorder = new Recorder(FederationMetricsComposition.ExportedMeters);
        using SearchHost host = SearchHost.Start(setup => setup.Shards.Hang = false);
        string caller = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "oid-marker-7731", Subject = "sub-marker-7731" });

        SearchResult first = await host.GetAsync(Query + "&_count=1", caller);
        string next = first.Link("next").ShouldNotBeNull();
        await host.FollowAsync(next, caller);
        await host.GetAsync("/Patient?ct=junk-token-marker-7731", caller);
        await host.GetAsync("/shards/k7q2/Patient/p1", caller);
        await host.GetAsync("/Encounter?status=planned", caller);
        await host.GetAsync("/metadata", token: null);
        await host.GetAsync(Query, token: null);
        host.Shards.FailingShard = "west";
        await host.GetAsync(Query, caller);
        recorder.Observe();

        string[] markers = ["oid-marker-7731", "sub-marker-7731", "Orchid", "junk-token-marker-7731", "p1", "ct=", "Bearer", next];
        recorder.Measurements.ShouldNotBeEmpty();
        foreach ((string meter, string instrument, KeyValuePair<string, object?>[] tags) in recorder.Measurements)
        {
            string[] allowed = meter == FederationMetricsComposition.ExportedMeters[0]
                ? OurTags.TryGetValue(instrument, out string[]? ours) ? ours : throw new ShouldAssertException($"Unlisted instrument {instrument}.")
                : meter == "System.Runtime" ? RuntimeTags : PlatformTags;
            foreach ((string key, object? value) in tags)
            {
                allowed.ShouldContain(key, $"{meter}/{instrument}");
                string text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                foreach (string marker in markers)
                {
                    text.ShouldNotContain(marker, Case.Sensitive, $"{meter}/{instrument}:{key}");
                }
            }
        }
    }

    [Fact]
    public async Task RequestsAndRedemptions_AreCountedByRouteStatusIssueAndOutcome()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost host = SearchHost.Start();
        SearchResult first = await host.GetAsync(Query + "&_count=1");
        await host.FollowAsync(first.Link("next").ShouldNotBeNull());
        await host.GetAsync("/Patient?ct=not-a-token");
        string forbidden = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ObservationRole], ObjectId = "oid-f" });
        await host.GetAsync(Query, forbidden);

        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 200), ("issue", "none")).ShouldBe(2);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 400), ("issue", "invalid")).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 403), ("issue", "forbidden")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", "redeemed")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", "invalid")).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestShardCallsName, ("route", "search")).ShouldBe(4);
    }

    // The server sets 500 for an unhandled exception only after the metrics middleware has returned, so the middleware
    // records it itself: never as the 200 the response still holds.
    [Fact]
    public async Task ARequestThatThrows_IsCountedAs500_NotAsTheDefault200()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        var binding = new ScriptedReadBinding { Script = _ => throw new InvalidOperationException("unexpected") };
        using SearchHost host = SearchHost.Start(setup => setup.ConfigureServices = services => services.AddSingleton<IShardReadBinding>(binding));

        try
        {
            await host.GetAsync("/shards/k7q2/Patient/p1");
        }
        catch (InvalidOperationException)
        {
            // The in-memory server may hand the exception to the client instead of a 500.
        }

        recorder.Count(FederationMetrics.RequestsName, ("route", "read"), ("status", 500)).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestsName, ("route", "read"), ("status", 200)).ShouldBe(0);
    }

    // A client that goes away is recorded as 499, which no error-ratio alert counts, and a redemption it abandons is
    // "cancelled", which the paging alert does not count: neither is a server failure, and a caller can cause both at will.
    [Fact]
    public async Task AnAbandonedSearchAndRedemption_AreCountedAsClientClosedAndCancelled()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost host = SearchHost.Start();
        string token = host.Token();
        SearchResult first = await host.GetAsync(Query + "&_count=1", token);
        string next = SearchHost.ToLocal(first.Link("next").ShouldNotBeNull());
        host.Shards.Hang = true;

        await AbandonAsync(host, Query, token);
        await AbandonAsync(host, next, token);

        await WaitForAsync(() => recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", FederationMetrics.ClientClosedStatus)) == 2);
        recorder.Count(FederationMetrics.ContinuationsName, ("outcome", "cancelled")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("outcome", "failed")).ShouldBe(0);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 500)).ShouldBe(0);
    }

    // Each replica process exports under its own generated service.instance.id, the label a Prometheus OTLP receiver
    // makes `instance` (the SDK generates one per process); an operator can set it instead.
    [Fact]
    public void AnExportingReplica_HasAServiceInstance_ThatAnOperatorCanSet()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        string endpoint = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";

        using SearchHost generated = SearchHost.Start(setup => setup.Settings[FederationMetricsComposition.EndpointKey] = endpoint);
        using SearchHost named = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = endpoint;
            setup.Settings["OTEL_RESOURCE_ATTRIBUTES"] = "service.instance.id=pod-7";
        });

        Dictionary<string, object> attributes = Attributes(generated);
        attributes["service.name"].ShouldBe(FederationMetricsComposition.ServiceName);
        Guid.TryParse(attributes["service.instance.id"].ShouldBeOfType<string>(), out _).ShouldBeTrue();
        Attributes(named)["service.instance.id"].ShouldBe("pod-7");
    }

    [Fact]
    public void Readiness_IsPublishedAsHealthyDegradedOrUnhealthy_PerCheck()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        FederationMetrics.PublishHealth(new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["search-capabilities"] = new(HealthStatus.Healthy, null, TimeSpan.Zero, null, null),
                ["write-ledger"] = new(HealthStatus.Degraded, null, TimeSpan.Zero, null, null),
                ["continuation-redis"] = new(HealthStatus.Unhealthy, null, TimeSpan.Zero, null, null),
            },
            TimeSpan.Zero));

        recorder.Observe();

        recorder.Last(FederationMetrics.HealthCheckStatusName, ("check", "search-capabilities")).ShouldBe(2);
        recorder.Last(FederationMetrics.HealthCheckStatusName, ("check", "write-ledger")).ShouldBe(1);
        recorder.Last(FederationMetrics.HealthCheckStatusName, ("check", "continuation-redis")).ShouldBe(0);
    }

    [Fact]
    public void WithoutAnOtlpEndpoint_NothingIsExported()
    {
        using SearchHost host = SearchHost.Start();

        host.Services.GetService<MeterProvider>().ShouldBeNull();
    }

    [Fact]
    public async Task AnUnreachableCollector_NeverDelaysStartupReadinessOrARequest()
    {
        // A collector that accepts connections and never answers: the worst case for a synchronous exporter.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        int port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var started = System.Diagnostics.Stopwatch.StartNew();

        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = $"http://127.0.0.1:{port}";
            setup.Settings["OTEL_EXPORTER_OTLP_TIMEOUT"] = "60000";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "50";
        });
        host.Services.GetService<MeterProvider>().ShouldNotBeNull();
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Query)).StatusCode.ShouldBe(HttpStatusCode.OK);
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the collector's 60 s timeout must not be on any of these paths");
    }

    private static Dictionary<string, object> Attributes(SearchHost host) =>
        host.Services.GetRequiredService<MeterProvider>().GetResource().Attributes.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);

    private static async Task AbandonAsync(SearchHost host, string pathAndQuery, string token)
    {
        int parked = host.Shards.Calls.Count;
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<SearchResult> request = host.GetCancellableAsync(pathAndQuery, token, abandon.Token);
        await WaitForAsync(() => host.Shards.Calls.Count > parked);
        await abandon.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(request);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(20, guard.Token);
        }
    }

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Meter, string Instrument, KeyValuePair<string, object?>[] Tags, double Value)> _all = new();

        public Recorder(IEnumerable<string> meters)
        {
            var names = meters.ToHashSet(StringComparer.Ordinal);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (names.Contains(instrument.Meter.Name))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
            _listener.SetMeasurementEventCallback<int>((i, v, t, _) => Add(i, v, t));
            _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
            _listener.Start();
        }

        public IEnumerable<(string Meter, string Instrument, KeyValuePair<string, object?>[] Tags)> Measurements =>
            _all.Select(m => (m.Meter, m.Instrument, m.Tags));

        public void Observe() => _listener.RecordObservableInstruments();

        public int Count(string instrument, params (string Key, object Value)[] tags) => Matching(instrument, tags).Count();

        public double Last(string instrument, params (string Key, object Value)[] tags) => Matching(instrument, tags).Last().Value;

        public void Dispose() => _listener.Dispose();

        private IEnumerable<(string Meter, string Instrument, KeyValuePair<string, object?>[] Tags, double Value)> Matching(
            string instrument, (string Key, object Value)[] tags) =>
            _all.Where(m => m.Instrument == instrument
                && tags.All(tag => m.Tags.Any(t => t.Key == tag.Key && Equals(t.Value, tag.Value))));

        private void Add<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            where T : struct =>
            _all.Enqueue((instrument.Meter.Name, instrument.Name, tags.ToArray(), Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)));
    }
}
