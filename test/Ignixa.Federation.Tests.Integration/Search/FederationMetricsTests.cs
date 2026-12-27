using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Api.Diagnostics;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Shards.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Tests.Integration.Reads;
using Ignixa.Federation.Tests.Integration.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        [FederationMetrics.RequestsName] = ["route", "status", "issue", "cause"],
        [FederationMetrics.RequestResultsName] = ["route", "result"],
        [FederationMetrics.RequestDurationName] = ["route", "status", "cause"],
        [FederationMetrics.RequestShardCallsName] = ["route"],
        [FederationMetrics.BudgetExhaustedName] = ["kind"],
        [FederationMetrics.ShardFailuresName] = ["shard", "reason"],
        [FederationMetrics.IncludesTruncatedName] = [],
        [FederationMetrics.ContinuationsName] = ["store", "outcome"],
        [FederationMetrics.HealthCheckStatusName] = ["check"],
        [FederationMetrics.HealthStatusName] = [],
        [ShardMetrics.UnsentCallsName] = ["shard", "stage", "reason"],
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

    /// <summary>The tag keys an exported metric may carry: ours by name, the runtime's, or ASP.NET Core's and Kestrel's.</summary>
    internal static string[] AllowedTags(string metric) =>
        OurTags.TryGetValue(metric, out string[]? ours) ? ours
        : metric.StartsWith("federation.", StringComparison.Ordinal) ? throw new ShouldAssertException($"Unlisted instrument {metric}.")
        : metric.StartsWith("dotnet.", StringComparison.Ordinal) ? RuntimeTags
        : PlatformTags;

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
        await host.GetAsync("/Patient?ct=" + Api.Continuations.ContinuationTokenService.ReferencePrefix + "AAAA");
        string forbidden = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ObservationRole], ObjectId = "oid-f" });
        await host.GetAsync(Query, forbidden);

        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 200), ("issue", "none"), ("cause", "completed")).ShouldBe(2);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 400), ("issue", "invalid")).ShouldBe(2);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 403), ("issue", "forbidden")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", "redeemed")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", "invalid")).ShouldBe(1);

        // The store is the one the token names, not the host's: this host has no store, and still counts a reference there.
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "cache"), ("outcome", "invalid")).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestShardCallsName, ("route", "search")).ShouldBe(5);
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

        recorder.Count(FederationMetrics.RequestsName, ("route", "read"), ("status", 500), ("cause", "failed")).ShouldBe(1);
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

        await WaitForAsync(() => recorder.Count(
            FederationMetrics.RequestsName, ("route", "search"), ("status", FederationMetrics.ClientClosedStatus), ("cause", "client_closed")) == 2);
        recorder.Count(FederationMetrics.ContinuationsName, ("outcome", "cancelled")).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("outcome", "failed")).ShouldBe(0);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", 500)).ShouldBe(0);
    }

    // The resource is exactly service.name, service.version, service.instance.id and, when set, service.namespace. Each
    // replica process generates its own instance id (the label a Prometheus OTLP receiver makes `instance`); of
    // OTEL_RESOURCE_ATTRIBUTES, only a valid service.instance.id and service.namespace are used, and an invalid one stops
    // startup without echoing it.
    [Fact]
    public void AnExportingReplica_ReportsOnlyItsServiceIdentity_AndOnlyTheInstanceIdCanBeSet()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        string endpoint = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";

        using SearchHost generated = SearchHost.Start(setup => setup.Settings[FederationMetricsComposition.EndpointKey] = endpoint);
        using SearchHost named = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = endpoint;
            setup.Settings["OTEL_SERVICE_NAME"] = "leak-service-7731";
            setup.Settings[FederationMetricsComposition.ResourceAttributesKey] = "host.name=leak-host-7731,service.instance.id=pod-7,service.name=leak-7731,service.namespace=team-a";
        });

        Dictionary<string, object> attributes = Attributes(generated);
        attributes.Keys.Order(StringComparer.Ordinal).ShouldBe(["service.instance.id", "service.name", "service.version"]);
        attributes["service.name"].ShouldBe(FederationMetricsComposition.ServiceName);
        Guid.TryParse(attributes["service.instance.id"].ShouldBeOfType<string>(), out _).ShouldBeTrue();
        Dictionary<string, object> set = Attributes(named);
        set.Keys.Order(StringComparer.Ordinal).ShouldBe(["service.instance.id", "service.name", "service.namespace", "service.version"]);
        set["service.instance.id"].ShouldBe("pod-7");
        set["service.namespace"].ShouldBe("team-a");
        set["service.name"].ShouldBe(FederationMetricsComposition.ServiceName);
    }

    [Theory]
    [InlineData("service.instance.id=")]
    [InlineData("service.instance.id=pod 7")]
    [InlineData("service.instance.id=pod/7")]
    [InlineData("service.instance.id=pod-7-0123456789-0123456789-0123456789-0123456789-0123456789-01234")]
    public void AnInvalidInstanceId_IsRefused_WithoutEchoingIt(string attributes)
    {
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(() => FederationMetricsComposition.InstanceId(attributes));
        refused.Message.ShouldNotContain("pod");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("deployment.environment=prod", null)]
    [InlineData(" service.instance.id = pod-7 ,host.name=x", "pod-7")]
    public void TheInstanceId_IsTheOnlyAttributeRead(string? attributes, string? expected) =>
        FederationMetricsComposition.InstanceId(attributes).ShouldBe(expected);

    // service.namespace names the deployment; a Prometheus OTLP receiver puts it in `job`, which is how the shipped alerts
    // keep deployments sharing one Prometheus apart. It is validated like the instance id, and never echoed.
    [Theory]
    [InlineData("service.namespace=")]
    [InlineData("service.namespace=team a")]
    [InlineData("service.namespace=team/a")]
    [InlineData("service.namespace=team-a-0123456789-0123456789-0123456789-0123456789-0123456789-01234")]
    public void AnInvalidServiceNamespace_IsRefused_WithoutEchoingIt(string attributes)
    {
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(
            () => FederationMetricsComposition.ResourceAttribute(attributes, "service.namespace"));
        refused.Message.ShouldContain("service.namespace");
        refused.Message.ShouldNotContain("team");
    }

    // Without export the readiness publisher does not exist, so a default host runs no extra readiness cycle (the stock
    // Redis check writes the store on each run).
    [Fact]
    public void WithoutExport_NoReadinessPublisherRuns()
    {
        using SearchHost host = SearchHost.Start();

        host.Services.GetServices<IHealthCheckPublisher>().ShouldBeEmpty();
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
        recorder.Last(FederationMetrics.HealthStatusName).ShouldBe(0);
    }

    // The overall gauge is what /health/ready answers: healthy with no readiness checks at all, degraded still ready.
    [Theory]
    [InlineData(null, 2)]
    [InlineData(HealthStatus.Healthy, 2)]
    [InlineData(HealthStatus.Degraded, 1)]
    [InlineData(HealthStatus.Unhealthy, 0)]
    public void OverallReadiness_IsPublished_HealthyWhenNoCheckIsRegistered(HealthStatus? only, int expected)
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        var entries = new Dictionary<string, HealthReportEntry>();
        if (only is { } status)
        {
            entries["search-capabilities"] = new(status, null, TimeSpan.Zero, null, null);
        }

        FederationMetrics.PublishHealth(new HealthReport(entries, TimeSpan.Zero));
        recorder.Observe();

        recorder.Last(FederationMetrics.HealthStatusName).ShouldBe(expected);
    }

    // A host with no readiness checks at all (no Federation:Host) answers /health/ready with 200; with export on, its
    // publisher still runs and reports it healthy, so it is never mistaken for a dead replica.
    [Fact]
    public async Task AnExportingHostWithNoReadinessChecks_PublishesItselfHealthy()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        FederationMetrics.PublishHealth(new HealthReport(
            new Dictionary<string, HealthReportEntry> { ["stale"] = new(HealthStatus.Unhealthy, null, TimeSpan.Zero, null, null) }, TimeSpan.Zero));
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();

        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Unconfigure();
            setup.Settings[FederationMetricsComposition.EndpointKey] = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
        });

        await WaitForAsync(() =>
        {
            recorder.Observe();
            return recorder.Count(FederationMetrics.HealthStatusName) > 0 && recorder.Last(FederationMetrics.HealthStatusName) == 2;
        });
    }

    // Each request is recorded once, when its response has been written or aborted, by the final cause; the response is
    // never changed. A handler that returns normally after its client left is still client_closed.
    [Theory]
    [InlineData("ok", 200, "completed", "redeemed", "ok")]
    [InlineData("left", 499, "client_closed", "cancelled", "client_caused")]
    [InlineData("left-after-start", 200, "client_closed", "cancelled", "client_caused")]
    [InlineData("threw", 500, "failed", "failed", "server_error")]
    [InlineData("left-then-threw", 499, "client_closed", "cancelled", "client_caused")]
    [InlineData("request-deadline", 504, "request_deadline", "timeout", "server_error")]
    [InlineData("request-deadline-and-left", 504, "request_deadline", "timeout", "server_error")]
    [InlineData("transmission-deadline", 200, "transmission_deadline", "redeemed", "client_caused")]
    public async Task EachRequestIsRecordedOnce_AtTheEnd_ByItsFinalCause(string scenario, int status, string cause, string redemption, string result)
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        var response = new CapturedResponse();
        using var left = new CancellationTokenSource();
        var context = new DefaultHttpContext(Features(response, left.Token));
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new FederationRoute("search")), "search"));
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseFederationRequestMetrics();
        app.Run(async http =>
        {
            FederationMetrics.SetContinuation(http, "inline", "redeemed");
            if (scenario is "left-after-start" or "transmission-deadline")
            {
                response.HasStarted = true;
            }

            if (scenario.StartsWith("request-deadline", StringComparison.Ordinal))
            {
                FederationMetrics.SetRequestDeadline(http);
            }

            if (scenario == "transmission-deadline")
            {
                FederationMetrics.SetTransmissionDeadline(http);
            }

            if (scenario.Contains("left", StringComparison.Ordinal) || scenario == "transmission-deadline")
            {
                await left.CancelAsync();
            }

            if (scenario.EndsWith("threw", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("unexpected");
            }
        });

        try
        {
            await app.Build()(context);
        }
        catch (InvalidOperationException)
        {
            // Rethrown unchanged for the server to answer.
        }

        recorder.Count(FederationMetrics.RequestsName).ShouldBe(0, "nothing is recorded before the response ends");
        await response.CompleteAsync();
        await response.CompleteAsync();

        recorder.Count(FederationMetrics.RequestsName).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestsName, ("route", "search"), ("status", status), ("cause", cause)).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestResultsName).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestResultsName, ("route", "search"), ("result", result)).ShouldBe(1);
        recorder.Count(FederationMetrics.RequestDurationName, ("status", status), ("cause", cause)).ShouldBe(1);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", redemption)).ShouldBe(1);
        context.Response.StatusCode.ShouldBe(200, "the response itself is never changed");
    }

    // A real request deadline: the 504 the host sends, and a redemption it stopped, both count as the deadline's.
    [Fact]
    public async Task ARequestDeadline_IsRecordedAsATimeout_ForTheRequestAndItsRedemption()
    {
        using var recorder = new Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings["Federation:Timeouts:Request"] = "00:00:01";
            setup.Settings["Federation:Timeouts:BackendCall"] = "00:00:01";
            setup.Settings["Federation:Timeouts:ChainSubquery"] = "00:00:01";
        });
        string token = host.Token();
        SearchResult first = await host.GetAsync(Query + "&_count=1", token);
        string next = SearchHost.ToLocal(first.Link("next").ShouldNotBeNull());
        host.Shards.Hang = true;

        (await host.GetAsync(Query, token)).StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        (await host.GetAsync(next, token)).StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);

        await WaitForAsync(() => recorder.Count(FederationMetrics.RequestsName, ("status", 504), ("cause", "request_deadline")) == 2);
        recorder.Count(FederationMetrics.ContinuationsName, ("store", "inline"), ("outcome", "timeout")).ShouldBe(1);
    }

    // The early export is best effort: a flush that throws loses only that export, and a later request still exports.
    [Fact]
    public void TheBaselineExport_AfterAFlushThrows_StillExportsTheNextRequest()
    {
        int calls = 0;
        using var second = new ManualResetEventSlim();
        var export = new FederationMetricsComposition.BaselineExport(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("The collector refused the export.");
            }

            second.Set();
            return true;
        });

        export.Request();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(10)).ShouldBeTrue();
        export.Request();

        second.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ShouldBeTrue("the request after a failed flush is exported");
    }

    // Shutdown waits for an export in progress, so the provider isn't disposed under it, but never past the host's
    // shutdown token: a collector that hangs can't hold shutdown.
    [Fact]
    public async Task TheBaselineExport_StopJoinsAnExportInProgress_OnlyWithinTheShutdownToken()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var export = new FederationMetricsComposition.BaselineExport(_ =>
        {
            entered.Set();
            release.Wait();
            return true;
        });
        export.Request();
        entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ShouldBeTrue();

        Task stop = export.StopAsync(CancellationToken.None);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        stop.IsCompleted.ShouldBeFalse("shutdown waits for the export in progress");
        release.Set();
        await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        using var hang = new ManualResetEventSlim();
        using var hungEntered = new ManualResetEventSlim();
        try
        {
            var hung = new FederationMetricsComposition.BaselineExport(_ =>
            {
                hungEntered.Set();
                hang.Wait();
                return true;
            });
            hung.Request();
            hungEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ShouldBeTrue("the flush that hangs is running");
            using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await hung.StopAsync(shutdown.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            hang.Set();
        }
    }

    // Only a change of readiness asks for an export: the first report, then each move between ready and not ready, never
    // a repeated report.
    [Fact]
    public void TheBaselineExport_IsRequestedOnlyWhenReadinessChanges()
    {
        int flushes = 0;
        var export = new FederationMetricsComposition.BaselineExport(_ =>
        {
            Interlocked.Increment(ref flushes);
            return true;
        });
        void Settle(int expected) =>
            SpinWait.SpinUntil(() => Volatile.Read(ref flushes) >= expected, TimeSpan.FromSeconds(10)).ShouldBeTrue($"flush {expected}");

        export.ReadinessPublished(ready: false);
        Settle(1);
        export.ReadinessPublished(ready: false);
        export.ReadinessPublished(ready: true);
        Settle(2);
        export.ReadinessPublished(ready: true);
        export.ReadinessPublished(ready: true);
        Thread.Sleep(200);

        Volatile.Read(ref flushes).ShouldBe(2, "a repeated report asks for nothing");
    }

    // However requests and shutdown interleave, shutdown never returns while a flush runs, and nothing flushes after it:
    // the provider is disposed next.
    [Fact]
    public async Task TheBaselineExport_NeverFlushesPastShutdown_UnderConcurrentRequests()
    {
        for (int round = 0; round < 100; round++)
        {
            int active = 0;
            int afterStop = 0;
            int stopped = 0;
            var export = new FederationMetricsComposition.BaselineExport(_ =>
            {
                if (Volatile.Read(ref stopped) == 1)
                {
                    Interlocked.Increment(ref afterStop);
                }

                Interlocked.Increment(ref active);
                Thread.SpinWait(5_000);
                Interlocked.Decrement(ref active);
                return true;
            });
            Task[] requesters = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(
                () =>
                {
                    for (int i = 0; i < 50; i++)
                    {
                        export.Request();
                    }
                },
                TestContext.Current.CancellationToken))];

            await export.StopAsync(CancellationToken.None);
            Volatile.Write(ref stopped, 1);
            Volatile.Read(ref active).ShouldBe(0, $"round {round}: a flush was running when shutdown returned");
            await Task.WhenAll(requesters);
            await Task.Delay(5, TestContext.Current.CancellationToken);
            Volatile.Read(ref afterStop).ShouldBe(0, $"round {round}: a flush started after shutdown");
        }
    }

    // The real provider and OTLP exporter against a collector that accepts and never answers: a host whose shutdown token
    // has already expired stops the baseline export at once, so the provider is disposed while its flush still runs. A
    // flush may outlive StopAsync only on an expired token. Nothing throws, into the host or as an unobserved task
    // exception, and disposal stays bounded.
    [Fact]
    public async Task DisposingTheProviderUnderAFlush_AfterAnExpiredShutdownToken_NeverThrows_AndIsBounded()
    {
        const int Runs = 3;

        // The event is process-wide: another test's leftover task can surface here. Only a fault from the export path (the
        // OpenTelemetry SDK or exporter, or the host's export composition) fails this test; any other is printed in full.
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved.Enqueue(e.Exception);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        var disposals = new List<TimeSpan>();
        try
        {
            for (int run = 0; run < Runs; run++)
            {
                using var silent = new TcpListener(IPAddress.Loopback, 0);
                silent.Start();
                var held = new System.Collections.Concurrent.ConcurrentBag<TcpClient>();
                using var accepting = new CancellationTokenSource();
                Task acceptor = Task.Run(
                    async () =>
                    {
                        try
                        {
                            while (true)
                            {
                                held.Add(await silent.AcceptTcpClientAsync(accepting.Token));
                            }
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    },
                    TestContext.Current.CancellationToken);

                // Disposed below, where the disposal is what's timed.
#pragma warning disable CA2000
                SearchHost host = SearchHost.Start(setup =>
                {
                    setup.Settings[FederationMetricsComposition.EndpointKey] = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
                    setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
                    setup.Settings["OTEL_EXPORTER_OTLP_TIMEOUT"] = "60000";
                    setup.ConfigureServices = services => services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.Zero);
                });
#pragma warning restore CA2000
                SpinWait.SpinUntil(() => !held.IsEmpty, TimeSpan.FromSeconds(10)).ShouldBeTrue($"run {run}: the startup flush reached the collector");

                var disposing = System.Diagnostics.Stopwatch.StartNew();
                Should.NotThrow(host.Dispose);
                disposals.Add(disposing.Elapsed);

                await accepting.CancelAsync();
                foreach (TcpClient client in held)
                {
                    client.Dispose();
                }

                await acceptor;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        TestContext.Current.SendDiagnosticMessage(
            $"Disposal under a flush (s): {string.Join(", ", disposals.Select(d => d.TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))}");
        static bool FromTheExportPath(Exception fault) =>
            fault.ToString() is var text
            && (text.Contains("OpenTelemetry", StringComparison.Ordinal)
                || text.Contains(nameof(FederationMetricsComposition), StringComparison.Ordinal));
        Exception[] faults = [.. unobserved];
        foreach (Exception other in faults.Where(f => !FromTheExportPath(f)))
        {
            TestContext.Current.SendDiagnosticMessage($"Unobserved task exception from outside the export path (not failing this test):{Environment.NewLine}{other}");
            TestContext.Current.TestOutputHelper?.WriteLine($"Unobserved task exception from outside the export path:{Environment.NewLine}{other}");
        }

        faults.Where(FromTheExportPath).Select(f => f.ToString()).ShouldBeEmpty();
        disposals.Max().ShouldBeLessThan(TimeSpan.FromSeconds(10), "the SDK waits about 5 s per provider, not the 60 s export timeout");
    }

    // A host with no read host never reads shard rows, export on or not: the shard series limits are sized from the search
    // composition's capture, never from live configuration, so a configuration that refuses the shard subtree can't stop
    // a health-only host from starting.
    [Fact]
    public async Task AHealthOnlyHostWithExportOn_NeverReadsShardRows()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ((IConfigurationBuilder)builder.Configuration).Add(new RefusingShardRows($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}"));
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.AddFederationMetrics();
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetService<MeterProvider>().ShouldNotBeNull("export is on");
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // Shutdown with a collector that never answers is bounded by the SDK's own shutdown wait, not the export timeout.
    [Fact]
    public void ShutdownWithAnUnreachableCollector_IsBounded()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
            setup.Settings["OTEL_EXPORTER_OTLP_TIMEOUT"] = "60000";
        });

        var stopping = System.Diagnostics.Stopwatch.StartNew();
        host.Dispose();
        stopping.Stop();

        TestContext.Current.SendDiagnosticMessage($"Shutdown with an unreachable collector took {stopping.Elapsed.TotalSeconds:0.0} s.");
        stopping.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "the SDK waits at most about 5 s per provider, not the 60 s export timeout");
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

    private static FeatureCollection Features(CapturedResponse response, CancellationToken left)
    {
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature());
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(Stream.Null));
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = left });
        return features;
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

    // A response whose start is set by the test and whose OnCompleted callbacks the test runs, as a server does.
    private sealed class CapturedResponse : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _completed = [];

        public int StatusCode { get; set; } = 200;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted { get; set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
        }

        public void OnCompleted(Func<object, Task> callback, object state) => _completed.Add((callback, state));

        public async Task CompleteAsync()
        {
            foreach ((Func<object, Task> callback, object state) in _completed)
            {
                await callback(state);
            }
        }
    }

    /// <summary>Records every measurement of the named meters; the high-availability drills reuse it.</summary>
    internal sealed class Recorder : IDisposable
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

        /// <summary>Gets the sum of a counter's recorded increments, as <c>increase()</c> over the recording would see it.</summary>
        public double Sum(string instrument, params (string Key, object Value)[] tags) => Matching(instrument, tags).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();

        private IEnumerable<(string Meter, string Instrument, KeyValuePair<string, object?>[] Tags, double Value)> Matching(
            string instrument, (string Key, object Value)[] tags) =>
            _all.Where(m => m.Instrument == instrument
                && tags.All(tag => m.Tags.Any(t => t.Key == tag.Key && Equals(t.Value, tag.Value))));

        private void Add<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            where T : struct =>
            _all.Enqueue((instrument.Meter.Name, instrument.Name, tags.ToArray(), Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)));
    }

    // Export on, a shard row present, and any listing of the shard subtree refused.
    private sealed class RefusingShardRows : ConfigurationProvider, IConfigurationSource
    {
        public RefusingShardRows(string endpoint)
        {
            Data[FederationMetricsComposition.EndpointKey] = endpoint;
            Data["Federation:Shards:0:Alias"] = "k7q2";
        }

        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) =>
            parentPath?.StartsWith("Federation:Shards", StringComparison.OrdinalIgnoreCase) == true
                ? throw new InvalidOperationException("The shard rows can't be listed.")
                : base.GetChildKeys(earlierKeys, parentPath);
    }
}
