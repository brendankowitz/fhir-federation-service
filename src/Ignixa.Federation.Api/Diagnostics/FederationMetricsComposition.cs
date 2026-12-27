using Ignixa.Federation.Api.Metadata;
using Ignixa.Federation.Core.Diagnostics;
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
            .WithMetrics(metrics => metrics
                .AddMeter(ExportedMeters)
                .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                .AddOtlpExporter());

        // Registered after the OpenTelemetry host service, so it starts once the meter provider listens.
        builder.Services.AddHostedService(sp => new BaselineExport(timeout => sp.GetRequiredService<MeterProvider>().ForceFlush(timeout)));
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
    private sealed class ReadinessWithoutChecks(IOptions<HealthCheckServiceOptions> checks) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!checks.Value.Registrations.Any(check => check.Tags.Contains("ready")))
            {
                FederationMetrics.PublishHealth(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));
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
    internal sealed class BaselineExport(Func<int, bool> flush) : IHostedService
    {
        private const int FlushTimeoutMilliseconds = 10_000;

        private int _running;
        private int _pending;
        private Task _export = Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            ShardMetrics.BaselinesAdded += OnBaselinesAdded;

            // Shards baselined before the provider listened are recorded again now that it does, with the request and
            // continuation series the ratio alerts read.
            ShardMetrics.RepeatBaselines();
            FederationMetrics.RecordBaselines();
            Request();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            ShardMetrics.BaselinesAdded -= OnBaselinesAdded;

            // An export in progress finishes before the provider is disposed under it, but never past the host's shutdown
            // token, so a collector that hangs can't hold shutdown.
            try
            {
                await Volatile.Read(ref _export).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private void OnBaselinesAdded(object? sender, EventArgs e) => Request();

        /// <summary>Asks for one more export, coalesced with any that is running.</summary>
        internal void Request()
        {
            Volatile.Write(ref _pending, 1);
            if (Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                Volatile.Write(ref _export, Task.Run(Export));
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
                try
                {
                    while (Interlocked.Exchange(ref _pending, 0) == 1)
                    {
                        flush(FlushTimeoutMilliseconds);
                    }
                }
                catch (Exception)
                {
                    // The periodic reader exports the same series at its next interval.
                }
                finally
                {
                    // A full fence, so the read of _pending below can't move ahead of this reset: a request at the hand-off
                    // either sees this export running and is served by it, or starts the next one.
                    Interlocked.Exchange(ref _running, 0);
                }

                // A request that arrived after the last flush, but saw this export still running, is served here.
                if (Volatile.Read(ref _pending) == 0 || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                {
                    return;
                }
            }
        }
    }

    private sealed class ReadinessPublisher : IHealthCheckPublisher
    {
        public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
        {
            FederationMetrics.PublishHealth(report);
            return Task.CompletedTask;
        }
    }
}
