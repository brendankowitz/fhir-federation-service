using Ignixa.Federation.Api.Metadata;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Shards.Configuration;
using Ignixa.Federation.Shards.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Ignixa.Federation.Api.Diagnostics;

/// <summary>
/// Composes the host's metrics export: only when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured, an OTLP metrics
/// exporter and the readiness publisher behind <see cref="FederationMetrics.HealthCheckStatusName"/> and
/// <see cref="FederationMetrics.HealthStatusName"/>. Without it, neither exists.
/// </summary>
/// <remarks>
/// <para>
/// The exporter sends metrics only, from exactly <see cref="ExportedMeters"/>: the federation meter, ASP.NET Core hosting
/// and Kestrel, and the .NET runtime. Traces are not exported: ASP.NET Core and HttpClient spans carry URL attributes that
/// can hold search values and resource ids. Exemplars are off whatever <c>OTEL_METRICS_EXEMPLAR_FILTER</c> says, and the
/// resource carries exactly <c>service.name</c>, <c>service.version</c>, <c>service.instance.id</c> and, when set, a
/// <c>service.namespace</c>; of <c>OTEL_RESOURCE_ATTRIBUTES</c>, only a valid <c>service.instance.id</c> and
/// <c>service.namespace</c> are used. A Prometheus OTLP receiver makes the namespace part of <c>job</c>, which is how the
/// shipped alerts tell deployments that share one Prometheus apart. Export runs on the reader's own
/// background schedule, so an unreachable or slow collector delays neither startup, readiness nor a request.
/// </para>
/// <para>
/// The publisher runs the <c>ready</c>-tagged checks every <see cref="HealthPublishPeriod"/>, after a
/// <see cref="HealthPublishDelay"/> at start, so the gauges lag <c>/health/ready</c> by at most one period plus a check's
/// own duration. Each run adds the checks' own work once per period per replica: the stock Redis check's four store
/// operations, and nothing for the capability, signing and probe checks, which read state already held in memory.
/// </para>
/// </remarks>
internal static class FederationMetricsComposition
{
    /// <summary>The configuration key that enables the exporter, as the OpenTelemetry SDK reads it.</summary>
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>The configuration key whose <c>service.instance.id</c> may name this replica and <c>service.namespace</c> its deployment.</summary>
    public const string ResourceAttributesKey = "OTEL_RESOURCE_ATTRIBUTES";

    /// <summary>The <c>service.name</c> the exporter reports.</summary>
    public const string ServiceName = "ignixa-federation";

    // The configured shard rows, in the search composition's security capture, whose count sizes the shard instruments'
    // series limits.
    private const string ShardsKey = "Federation:Shards";

    // The SDK's series limit per instrument, kept as the floor.
    private const int DefaultSeriesLimit = 2000;

    /// <summary>The longest operator-set <c>service.instance.id</c> or <c>service.namespace</c>.</summary>
    public const int MaxInstanceIdLength = 64;

    /// <summary>The delay before the first readiness publication.</summary>
    public static readonly TimeSpan HealthPublishDelay = TimeSpan.FromSeconds(5);

    /// <summary>The period between readiness publications.</summary>
    public static readonly TimeSpan HealthPublishPeriod = TimeSpan.FromSeconds(30);

    /// <summary>The meters the exporter sends, and no others.</summary>
    public static readonly string[] ExportedMeters =
        [FederationTelemetry.Name, "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "System.Runtime"];

    // One per process, so every replica process reports its own.
    private static readonly string GeneratedInstanceId = Guid.NewGuid().ToString();

    /// <summary>Registers the OTLP metrics exporter and the readiness publisher, when an endpoint is configured.</summary>
    /// <param name="builder">The host builder.</param>
    /// <exception cref="InvalidOperationException"><c>OTEL_RESOURCE_ATTRIBUTES</c> sets an invalid <c>service.instance.id</c>.</exception>
    public static void AddFederationMetrics(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration[EndpointKey]))
        {
            return;
        }

        string? attributes = builder.Configuration[ResourceAttributesKey];
        string instanceId = InstanceId(attributes) ?? GeneratedInstanceId;
        string? deployment = ResourceAttribute(attributes, "service.namespace");
        builder.Services.AddSingleton<IHealthCheckPublisher, ReadinessPublisher>();
        builder.Services.AddHostedService<ReadinessWithoutChecks>();
        builder.Services.Configure<HealthCheckPublisherOptions>(options =>
        {
            options.Delay = HealthPublishDelay;
            options.Period = HealthPublishPeriod;
            options.Predicate = check => check.Tags.Contains("ready");
        });

        // Clear drops every default detector (SDK, environment, service-name variable), so the resource is exactly these.
        // Each replica's distinct service.instance.id becomes a Prometheus OTLP receiver's instance label.
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .Clear()
                .AddService(
                    ServiceName,
                    serviceNamespace: deployment,
                    serviceVersion: MetadataEndpoints.SoftwareVersion,
                    autoGenerateServiceInstanceId: false,
                    serviceInstanceId: instanceId))
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(ExportedMeters)
                    .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                    .AddOtlpExporter();

                // When the provider is built, after the search composition captured its configuration.
                ((IDeferredMeterProviderBuilder)metrics).Configure((_, deferred) => AddShardViews(deferred, CapturedShards(builder)));
            });

        // Registered after the OpenTelemetry host service, so it starts once the meter provider listens. Breakers tracked
        // before this host was composed belong to another host in the process.
        long composedAt = ShardMetrics.BreakersTracked;
        builder.Services.AddSingleton(sp => new BaselineExport(timeout => sp.GetRequiredService<MeterProvider>().ForceFlush(timeout), composedAt));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BaselineExport>());
    }

    /// <summary>
    /// The shard rows the read host's security capture holds, never read from live configuration; 0 on a host with no read
    /// host, whose startup skips shard rows, so its limits stay at the SDK's default.
    /// </summary>
    private static int CapturedShards(IHostApplicationBuilder builder) =>
        builder.Properties.TryGetValue(typeof(ConfigurationCapture), out object? value)
            && value is ConfigurationCapture capture
            && SearchHostSettings.IsReadHost(capture.Configuration)
                ? capture.GetSection(ShardsKey).GetChildren().Count()
                : 0;

    /// <summary>
    /// Sizes the series limit of every instrument tagged with <c>shard</c> for twice the configured shards, so a registry
    /// that replaces every shard still fits: a cumulative exporter keeps a removed shard's series. Past the SDK's limit of
    /// 2,000 series per instrument, new series lose their tags and fold into one overflow series, where a per-shard alert
    /// can't see them.
    /// </summary>
    /// <param name="metrics">The meter provider builder.</param>
    /// <param name="shards">The number of configured shards.</param>
    internal static void AddShardViews(MeterProviderBuilder metrics, int shards)
    {
        // federation.search.shard_failures has 3 reasons per shard: timeout, contract_violation and failed.
        var seriesPerShard = new Dictionary<string, int>(ShardMetrics.SeriesPerShard, StringComparer.Ordinal)
        {
            [FederationMetrics.ShardFailuresName] = 3,
        };
        foreach ((string instrument, int series) in seriesPerShard)
        {
            metrics.AddView(instrument, new MetricStreamConfiguration { CardinalityLimit = Math.Max(DefaultSeriesLimit, 2 * shards * series) });
        }
    }

    /// <summary>
    /// The <c>service.instance.id</c> an operator set in <c>OTEL_RESOURCE_ATTRIBUTES</c>, or <see langword="null"/> when
    /// none is set. Every other attribute is ignored.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is empty, longer than <see cref="MaxInstanceIdLength"/>, or not
    /// ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>. The value is not echoed.</exception>
    internal static string? InstanceId(string? attributes) => ResourceAttribute(attributes, "service.instance.id");

    /// <summary>
    /// One attribute an operator set in <c>OTEL_RESOURCE_ATTRIBUTES</c>, or <see langword="null"/> when it isn't set.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is empty, longer than <see cref="MaxInstanceIdLength"/>, or not
    /// ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>. The value is not echoed.</exception>
    internal static string? ResourceAttribute(string? attributes, string name)
    {
        if (string.IsNullOrWhiteSpace(attributes))
        {
            return null;
        }

        string? found = null;
        foreach (string pair in attributes.Split(','))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && pair[..equals].Trim() == name)
            {
                found = pair[(equals + 1)..].Trim();
            }
        }

        if (found is null)
        {
            return null;
        }

        if (found.Length is 0 or > MaxInstanceIdLength || !found.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw new InvalidOperationException(
                $"{ResourceAttributesKey}: {name} must be 1 to {MaxInstanceIdLength} ASCII letters, digits, '.', '_' or '-'.");
        }

        return found;
    }

    // The publisher schedules each registration, so with no ready-tagged check it never runs. Such a host is ready
    // (/health/ready answers 200), and must not look like a dead replica, so its healthy readiness is published once here.
    private sealed class ReadinessWithoutChecks(IOptions<HealthCheckServiceOptions> checks, BaselineExport export) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!checks.Value.Registrations.Any(check => check.Tags.Contains("ready")))
            {
                FederationMetrics.PublishHealth(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));
                export.ReadinessPublished(ready: true);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Sends the shards' zero series (ShardMetrics.Baseline) in one export as soon as they exist, ahead of the periodic
    // reader, so a failure burst before the first periodic export is still counted by increase(). The export runs in the
    // background, never awaited by startup, readiness or a request, and is best effort: a collector that is down only
    // loses this early zero, as it would any export. Requests that arrive while one runs are coalesced into one more.
    /// <param name="flush">Exports what the provider holds now, within the given milliseconds.</param>
    /// <param name="trackedAfter">The breakers this host owns are those tracked after it (<see cref="ShardMetrics.BreakersTracked"/>).</param>
    internal sealed class BaselineExport(Func<int, bool> flush, long trackedAfter = long.MaxValue) : IHostedService
    {
        // How long the worker, and so shutdown, waits for one flush. The export itself carries on to its own OTLP timeout;
        // only the wait is bounded, so a collector that never answers adds at most this to shutdown.
        private const int FlushTimeoutMilliseconds = 2_000;

        // One lock admits a worker, publishes its task and takes the shutdown snapshot, so shutdown always sees the
        // running worker and nothing starts after it; flushing and awaiting happen outside it.
        private readonly Lock _gate = new();
        private bool _running;
        private bool _stopped;
        private int _pending;
        private const int ReadyState = 1;
        private const int NotReadyState = 2;

        // The last readiness published: 0 before any report, then ReadyState or NotReadyState.
        private int _readiness;
        private Task _export = Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            ShardMetrics.BaselinesAdded += OnBaselinesAdded;

            // Shards baselined before the provider listened are recorded again now that it does, with the request and
            // continuation series the ratio alerts read.
            ShardMetrics.RepeatBaselines(trackedAfter);
            FederationMetrics.RecordBaselines();
            Request();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            ShardMetrics.BaselinesAdded -= OnBaselinesAdded;

            // An export in progress finishes before the provider is disposed under it, but never past the host's shutdown
            // token, so a collector that hangs can't hold shutdown. No export starts after this.
            Task export;
            lock (_gate)
            {
                _stopped = true;
                export = _export;
            }

            try
            {
                await export.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private void OnBaselinesAdded(object? sender, EventArgs e) => Request();

        /// <summary>
        /// Asks for an export whenever overall readiness changes between ready (healthy or degraded) and not ready, the
        /// first report included: the startup zeros make a deployment expected by the no-ready-replicas alert, so a change
        /// in its readiness must reach the collector without waiting for the periodic export. An unchanged report asks
        /// for nothing; overlapping requests are coalesced.
        /// </summary>
        /// <param name="ready">Whether the report is ready (healthy or degraded).</param>
        internal void ReadinessPublished(bool ready)
        {
            int state = ready ? ReadyState : NotReadyState;
            if (Interlocked.Exchange(ref _readiness, state) != state)
            {
                Request();
            }
        }

        /// <summary>Asks for one more export, coalesced with any that is running.</summary>
        internal void Request()
        {
            lock (_gate)
            {
                _pending = 1;
                if (_stopped || _running)
                {
                    return;
                }

                _running = true;
                _export = Task.Run(Export);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Best effort: a flush that fails loses only this early export, as a failed periodic export would.")]
        private void Export()
        {
            while (true)
            {
                lock (_gate)
                {
                    // A request that arrived during the last flush saw this worker running and is served here; after
                    // shutdown nothing more is flushed.
                    if (_pending == 0 || _stopped)
                    {
                        _running = false;
                        return;
                    }

                    _pending = 0;
                }

                try
                {
                    flush(FlushTimeoutMilliseconds);
                }
                catch (Exception)
                {
                    // The periodic reader exports the same series at its next interval.
                }
            }
        }
    }

    private sealed class ReadinessPublisher(BaselineExport export) : IHealthCheckPublisher
    {
        public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
        {
            FederationMetrics.PublishHealth(report);
            export.ReadinessPublished(ready: report.Status != HealthStatus.Unhealthy);
            return Task.CompletedTask;
        }
    }
}
