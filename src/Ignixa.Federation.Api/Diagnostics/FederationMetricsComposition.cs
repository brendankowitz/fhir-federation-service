using Ignixa.Federation.Api.Metadata;
using Ignixa.Federation.Core.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Ignixa.Federation.Api.Diagnostics;

/// <summary>
/// Composes the host's metrics: the readiness publisher behind <see cref="FederationMetrics.HealthCheckStatusName"/>, and,
/// only when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured, an OTLP metrics exporter.
/// </summary>
/// <remarks>
/// <para>
/// The exporter sends metrics only, from exactly <see cref="ExportedMeters"/>: the federation meter, ASP.NET Core hosting
/// and Kestrel, and the .NET runtime. Traces are not exported: ASP.NET Core and HttpClient spans carry URL attributes that
/// can hold search values and resource ids. Export runs on the reader's own background schedule, so an unreachable or slow
/// collector delays nothing the host does: startup, readiness and requests never wait for it.
/// </para>
/// <para>
/// The publisher runs the <c>ready</c>-tagged checks every <see cref="HealthPublishPeriod"/>, after a
/// <see cref="HealthPublishDelay"/> at start, so the gauge lags <c>/health/ready</c> by at most one period plus a check's
/// own duration. Each run adds the checks' own work once per period per replica: the stock Redis check's four store
/// operations, and nothing for the capability, signing and probe checks, which read state already held in memory.
/// </para>
/// </remarks>
internal static class FederationMetricsComposition
{
    /// <summary>The configuration key that enables the exporter, as the OpenTelemetry SDK reads it.</summary>
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>The delay before the first readiness publication.</summary>
    public static readonly TimeSpan HealthPublishDelay = TimeSpan.FromSeconds(5);

    /// <summary>The period between readiness publications.</summary>
    public static readonly TimeSpan HealthPublishPeriod = TimeSpan.FromSeconds(30);

    /// <summary>The <c>service.name</c> the exporter reports, unless <c>OTEL_RESOURCE_ATTRIBUTES</c> sets one.</summary>
    public const string ServiceName = "ignixa-federation";

    /// <summary>The meters the exporter sends, and no others.</summary>
    public static readonly string[] ExportedMeters =
        [FederationTelemetry.Name, "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "System.Runtime"];

    /// <summary>Registers the readiness publisher and, when configured, the OTLP metrics exporter.</summary>
    /// <param name="builder">The host builder.</param>
    public static void AddFederationMetrics(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IHealthCheckPublisher, ReadinessPublisher>();
        builder.Services.Configure<HealthCheckPublisherOptions>(options =>
        {
            options.Delay = HealthPublishDelay;
            options.Period = HealthPublishPeriod;
            options.Predicate = check => check.Tags.Contains("ready");
        });

        if (string.IsNullOrWhiteSpace(builder.Configuration[EndpointKey]))
        {
            return;
        }

        // Each replica reports a distinct service.instance.id (generated unless OTEL_RESOURCE_ATTRIBUTES sets one), which a
        // Prometheus OTLP receiver turns into the instance label; without it every replica would write the same series.
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(ServiceName, serviceVersion: MetadataEndpoints.SoftwareVersion)
                .AddEnvironmentVariableDetector())
            .WithMetrics(metrics => metrics.AddMeter(ExportedMeters).AddOtlpExporter());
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