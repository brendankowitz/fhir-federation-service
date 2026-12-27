using System.Collections.Concurrent;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Diagnostics;
using Ignixa.Federation.Shards.Http;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using System.Net;
using System.Text;
using Ignixa.Federation.Api.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// What actually leaves the process (design spec §14): the OTLP export, captured by a collector on loopback and decoded
/// from its protobuf wire format. The resource is exactly the service identity, there are no exemplars whatever the
/// environment asks for, and every data point's tags are on the allowlist with no caller, resource, query or token data.
/// </summary>
[Collection(nameof(FederationMetricsTests))]
public sealed class FederationMetricsExportTests
{
    private const string Marker = "7731";

    [Fact]
    public async Task TheDecodedExport_CarriesOnlyTheServiceIdentity_NoExemplars_AndOnlyAllowedTags()
    {
        await using Collector collector = await Collector.StartAsync();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
            setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "200";
            setup.Settings["OTEL_METRICS_EXEMPLAR_FILTER"] = "always_on";
            setup.Settings["OTEL_SERVICE_NAME"] = $"leak-service-{Marker}";
            setup.Settings[FederationMetricsComposition.ResourceAttributesKey] = $"host.name=leak-host-{Marker},service.instance.id=pod-7,service.namespace=team-a";
        });
        string caller = host.Token(new Authentication.SyntheticTokenRequest
        {
            Roles = [SearchWorld.ReaderRole], ObjectId = $"oid-marker-{Marker}", Subject = $"sub-marker-{Marker}",
        });
        SearchResult first = await host.GetAsync("/Patient?name=Orchid&_count=1", caller);
        await host.FollowAsync(first.Link("next").ShouldNotBeNull(), caller);
        await host.GetAsync($"/Patient?ct=junk-token-marker-{Marker}", caller);
        await host.GetAsync("/shards/k7q2/Patient/p1", caller);

        Export export = await collector.WaitForAsync(e => e.Metrics.ContainsKey(FederationMetrics.RequestsName) && e.Metrics.ContainsKey(FederationMetrics.RequestDurationName));

        export.Resource.Keys.Order(StringComparer.Ordinal).ShouldBe(["service.instance.id", "service.name", "service.namespace", "service.version"]);
        export.Resource["service.name"].ShouldBe(FederationMetricsComposition.ServiceName);
        export.Resource["service.instance.id"].ShouldBe("pod-7");
        export.Resource["service.namespace"].ShouldBe("team-a");
        export.Exemplars.ShouldBe(0, "exemplars are off whatever OTEL_METRICS_EXEMPLAR_FILTER says");
        foreach ((string metric, IReadOnlyList<string> keys) in export.Metrics)
        {
            string[] allowed = FederationMetricsTests.AllowedTags(metric);
            foreach (string key in keys)
            {
                allowed.ShouldContain(key, metric);
            }
        }

        string raw = Encoding.UTF8.GetString(collector.AllBytes());
        foreach (string leak in new[] { Marker, "Orchid", "Bearer", "ct=", "/Patient/p1" })
        {
            raw.ShouldNotContain(leak, Case.Sensitive);
        }
    }

    // Every zero baseline reaches the collector in an export at startup, before any traffic and long before the periodic
    // reader's first export, so a burst right after start is counted by increase() rather than becoming the series' first
    // sample: each shard's credential failures, breaker opens and every call outcome the error-ratio alert counts, and every
    // request result and continuation outcome the other ratio alerts count.
    [Fact]
    public async Task TheStartupExport_CarriesEveryShardsZeroBaselines_BeforeAnyTraffic()
    {
        await using Collector collector = await Collector.StartAsync();
        await using var rig = new CatalogBackendRig();

        // Every owner request (startup metadata and admission probes) is held until the zero export is captured, so no
        // call has moved a counter off zero by then.
        using var owners = new ManualResetEventSlim();
        rig.Owners.Override = (_, _) =>
        {
            owners.Wait();
            return null;
        };
        Export export;
        try
        {
            using SearchHost host = rig.Start(setup =>
            {
                setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
                setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";

                // An hour: only the startup export can arrive within the wait below.
                setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
                setup.WaitForReadiness = false;
            });
            string[] held = [.. rig.Registry.Shards.Select(s => s.Alias.Value)];
            export = await collector.WaitForAsync(e => held.All(alias => Zero(e, Ignixa.Federation.Shards.Diagnostics.ShardMetrics.UnsentCallsName, alias, ("reason", "credential_unavailable"))));
        }
        finally
        {
            owners.Set();
        }

        string[] aliases = [.. rig.Registry.Shards.Select(s => s.Alias.Value)];

        foreach (string alias in aliases)
        {
            Zero(export, Ignixa.Federation.Shards.Diagnostics.ShardMetrics.BreakerTransitionsName, alias, ("to", "open")).ShouldBeTrue(alias);
            foreach (string stage in new[] { "metadata", "search", "read" })
            {
                foreach (string outcome in new[] { "ok", "client_error", "not_found", "timeout", "throttled", "server_error", "transport", "malformed", "auth_failure", "rejected", "error" })
                {
                    Zero(export, Ignixa.Federation.Shards.Diagnostics.ShardMetrics.CallsName, ("shard", alias), ("stage", stage), ("outcome", outcome))
                        .ShouldBeTrue($"{alias}/{stage}/{outcome}");
                }
            }
        }

        foreach (string route in new[] { "search", "read", "unqualified_read", "metadata", "write", "health", "other" })
        {
            foreach (string result in new[] { "ok", "server_error", "client_caused" })
            {
                Zero(export, FederationMetrics.RequestResultsName, ("route", route), ("result", result)).ShouldBeTrue($"{route}/{result}");
            }
        }

        foreach (string store in new[] { "inline", "cache" })
        {
            foreach (string outcome in new[] { "redeemed", "gone", "unavailable", "failed", "timeout" })
            {
                Zero(export, FederationMetrics.ContinuationsName, ("store", store), ("outcome", outcome)).ShouldBeTrue($"{store}/{outcome}");
            }
        }
    }

    // The startup zeros make a deployment expected by FederationNoReadyReplicas, so its first readiness must reach the
    // collector at once, not at the next periodic export (an hour here), or a healthy new deployment could page.
    [Fact]
    public async Task TheFirstReadiness_IsExportedAtOnce_NotAtTheNextPeriodicExport()
    {
        // Readiness is kept process-wide, so only a check named for this test proves this host's report was exported.
        string check = "this-host-" + Guid.NewGuid().ToString("N");
        await using Collector collector = await Collector.StartAsync();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
            setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
            setup.ConfigureServices = services => services.AddHealthChecks().AddCheck(check, () => HealthCheckResult.Healthy(), tags: ["ready"]);
        });

        await collector.WaitForAsync(e => CheckReading(e, check) == 2);
    }

    // Every change of readiness reaches the collector at once, not only the first report: a host whose first report is
    // unhealthy (capabilities still loading) and second healthy delivers both, long before the next periodic export.
    [Fact]
    public async Task EachChangeOfReadiness_IsExportedAtOnce_TheFirstUnhealthyAndTheHealthyAfterIt()
    {
        await using Collector collector = await Collector.StartAsync();
        int reports = 0;
        string check = "first-report-unhealthy-" + Guid.NewGuid().ToString("N");
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
            setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
            setup.WaitForReadiness = false;
            setup.ConfigureServices = services =>
            {
                services.AddHealthChecks().AddCheck(
                    check,
                    () => Interlocked.Increment(ref reports) == 1 ? HealthCheckResult.Unhealthy() : HealthCheckResult.Healthy(),
                    tags: ["ready"]);
                services.Configure<HealthCheckPublisherOptions>(options =>
                {
                    options.Delay = TimeSpan.FromMilliseconds(200);
                    options.Period = TimeSpan.FromSeconds(1);
                });
            };
        });

        // This host's own check, in both payloads: a stale reading another host left in the process can't satisfy it.
        await collector.WaitForAsync(e => CheckReading(e, check) == 0 && Readiness(e) == 0);
        await collector.WaitForAsync(e => CheckReading(e, check) == 2 && Readiness(e) == 2);
    }

    private static long? Readiness(Export export) =>
        export.Points.FirstOrDefault(p => p.Metric == FederationMetrics.HealthStatusName)?.Value;

    private static long? CheckReading(Export export, string check) =>
        export.Points.FirstOrDefault(p => p.Metric == FederationMetrics.HealthCheckStatusName && p.Tags.GetValueOrDefault("check") == check)?.Value;

    // The same for a host with no readiness checks, whose healthy readiness is published once at start.
    [Fact]
    public async Task TheFirstReadiness_OfAHostWithNoReadinessChecks_IsExportedAtOnce()
    {
        // An unhealthy reading left in the process first, so only this host's own healthy report can satisfy the wait.
        FederationMetrics.PublishHealth(new HealthReport(
            new Dictionary<string, HealthReportEntry> { ["earlier-host"] = new(HealthStatus.Unhealthy, null, TimeSpan.Zero, null, null) },
            TimeSpan.Zero));
        await using Collector collector = await Collector.StartAsync();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
        builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        builder.Configuration["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
        builder.AddFederationMetrics();
        await using WebApplication host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        await collector.WaitForAsync(e => Readiness(e) == 2);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // A host repeats the zero baselines only for its own shards: breakers that an earlier host left alive in the same process
    // (here 80) must neither appear in this host's startup export nor push its default series limit into overflow.
    [Fact]
    public async Task AHostRepeatsOnlyItsOwnShardsBaselines_NotThoseAnEarlierHostLeftInTheProcess()
    {
        ShardRegistry earlier = ManyShards(80);
        List<ShardResilience> breakers = [.. earlier.Shards.Select(shard => new ShardResilience(shard))];
        HashSet<string> earlierAliases = [.. earlier.Shards.Select(shard => shard.Alias.Value)];
        await using Collector collector = await Collector.StartAsync();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
            setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
        });

        Export export = await collector.WaitForAsync(e => e.Metrics.ContainsKey(FederationMetrics.RequestResultsName));

        export.Points.ShouldNotContain(p => p.Tags.ContainsKey("otel.metric.overflow"), "no series folded into the overflow series");
        // The breaker-state gauge observes every breaker alive in the process, which these are; the repeated zero baselines
        // are this host's own only.
        string[] repeated = [ShardMetrics.CallsName, ShardMetrics.UnsentCallsName, ShardMetrics.BreakerTransitionsName];
        export.Points.ShouldNotContain(
            p => repeated.Contains(p.Metric) && p.Tags.ContainsKey("shard") && earlierAliases.Contains(p.Tags["shard"]),
            "an earlier host's shards in this host's repeated baselines");
        GC.KeepAlive(breakers);
    }

    // Through the real composition: a read host with 80 shard rows in its configuration sizes its shard series limits from
    // the captured rows when its provider is built, so 80 shards' zeros keep their tags past the SDK's default limit.
    [Fact]
    public async Task AReadHostWithManyShardRows_SizesItsSeriesLimitsFromThem()
    {
        const int Shards = 80;
        ShardRegistry many = ManyShards(Shards);
        await using Collector collector = await Collector.StartAsync();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Settings[FederationMetricsComposition.EndpointKey] = collector.Endpoint;
            setup.Settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
            setup.Settings["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000";
            setup.Capabilities = SearchWorld.Capabilities(registry: many);
            int row = 0;
            foreach (ShardDescriptor shard in many.Shards)
            {
                string prefix = $"Federation:Shards:{row++}:";
                setup.Settings[prefix + "Id"] = shard.Id.Value;
                setup.Settings[prefix + "Alias"] = shard.Alias.Value;
                setup.Settings[prefix + "BaseUrl"] = shard.BaseUrl.ToString();
                setup.Settings[prefix + "Profile"] = SearchWorld.PostCapable.Name;
                setup.Settings[prefix + "Auth:Type"] = "ManagedIdentity";
                setup.Settings[prefix + "Auth:Resource"] = "https://fhir.example";
            }
        });

        // Created after the host started, so their zeros are recorded live into its provider.
        List<ShardResilience> breakers = [.. many.Shards.Select(shard => new ShardResilience(shard))];
        host.Services.GetRequiredService<MeterProvider>().ForceFlush(10_000).ShouldBeTrue();
        string[] aliases = [.. many.Shards.Select(shard => shard.Alias.Value)];

        Export export = await collector.WaitForAsync(e => aliases.All(alias => Zero(e, ShardMetrics.CallsName, ("shard", alias), ("stage", "read"), ("outcome", "error"))));

        export.Points.ShouldNotContain(p => p.Tags.ContainsKey("otel.metric.overflow"), "no series folded into the overflow series");
        GC.KeepAlive(breakers);
    }

    // Past the SDK's default of 2,000 series per instrument, a shard's series lose their tags and fold into one overflow
    // series, where the per-shard alerts can't see them. The limits are sized from the configured shards.
    [Fact]
    public async Task ManyShards_KeepEveryShardsLabelledZeros_PastTheSdksDefaultSeriesLimit()
    {
        const int Shards = 80;
        await using Collector collector = await Collector.StartAsync();
        MeterProviderBuilder builder = Sdk.CreateMeterProviderBuilder()
            .AddMeter(FederationTelemetry.Name)
            .AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = new Uri(collector.Endpoint + "/v1/metrics");
                otlp.Protocol = OtlpExportProtocol.HttpProtobuf;
            });
        FederationMetricsComposition.AddShardViews(builder, Shards);
        using MeterProvider provider = builder.Build();
        ShardRegistry registry = ManyShards(Shards);
        List<ShardResilience> breakers = [.. registry.Shards.Select(shard => new ShardResilience(shard))];
        provider.ForceFlush(10_000).ShouldBeTrue();

        Export export = await collector.WaitForAsync(e => e.Metrics.ContainsKey(ShardMetrics.CallsName));
        export.Points.ShouldNotContain(p => p.Tags.ContainsKey("otel.metric.overflow"), "no series folded into the overflow series");
        foreach (string alias in registry.Shards.Select(shard => shard.Alias.Value))
        {
            foreach (string stage in new[] { "metadata", "search", "read" })
            {
                foreach (string outcome in new[] { "ok", "client_error", "not_found", "timeout", "throttled", "server_error", "transport", "malformed", "auth_failure", "rejected", "error" })
                {
                    Zero(export, ShardMetrics.CallsName, ("shard", alias), ("stage", stage), ("outcome", outcome)).ShouldBeTrue($"{alias}/{stage}/{outcome}");
                }
            }
        }

        GC.KeepAlive(breakers);
    }

    private static ShardRegistry ManyShards(int count) => ShardRegistry.Create(
        [.. Enumerable.Range(0, count).Select(i => new ShardOptions
        {
            Id = $"s{i:D3}",
            Alias = $"s{i:D3}",
            BaseUrl = $"https://s{i:D3}.synthetic.example/fhir/",
            Profile = SearchWorld.PostCapable.Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
        })],
        [SearchWorld.PostCapable]);

    private static bool Zero(Export export, string metric, string shard, (string Key, string Value) tag) =>
        Zero(export, metric, ("shard", shard), tag);

    private static bool Zero(Export export, string metric, params (string Key, string Value)[] tags) =>
        export.Points.Any(p => p.Metric == metric && tags.All(t => p.Tags.GetValueOrDefault(t.Key) == t.Value) && p.Value == 0);

    // The decoder finds an exemplar wherever OTLP puts one, so a zero count is a real absence: one exemplar in a histogram
    // data point and one in a sum's data point, each built by hand from the protobuf field numbers.
    [Fact]
    public void TheDecoder_FindsExemplarsInHistogramAndNumberDataPoints()
    {
        byte[] exemplar = Proto.Fixed64Field(3, 1);
        byte[] histogramPoint = [.. Proto.Field(9, Proto.Field(1, "k"u8.ToArray())), .. Proto.Field(8, exemplar), .. Proto.Fixed64Field(11, 1)];
        byte[] numberPoint = [.. Proto.Field(7, Proto.Field(1, "k"u8.ToArray())), .. Proto.Field(5, exemplar)];
        byte[] histogram = Proto.Field(9, Proto.Field(1, histogramPoint));
        byte[] sum = Proto.Field(7, Proto.Field(1, numberPoint));
        byte[] metrics = [.. Proto.Field(2, [.. Proto.Field(1, "h"u8.ToArray()), .. histogram]), .. Proto.Field(2, [.. Proto.Field(1, "s"u8.ToArray()), .. sum])];
        byte[] request = Proto.Field(1, Proto.Field(2, metrics));

        Export export = Export.Decode(request);

        export.Exemplars.ShouldBe(2);
        export.Metrics["h"].ShouldBe(["k"]);
        export.Metrics["s"].ShouldBe(["k"]);
    }

    // One decoded ExportMetricsServiceRequest: resource attributes, the tag keys of every data point by metric, and the
    // exemplar count.
    private sealed record Export(
        IReadOnlyDictionary<string, string> Resource,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Metrics,
        int Exemplars,
        IReadOnlyList<Point> Points)
    {
        // Field numbers from opentelemetry-proto: collector/metrics/v1, resource/v1, common/v1 and metrics/v1.
        public static Export Decode(byte[] body)
        {
            var resource = new Dictionary<string, string>(StringComparer.Ordinal);
            var metrics = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var points = new List<Point>();
            int exemplars = 0;
            foreach ((int field, ReadOnlyMemory<byte> resourceMetrics) in Proto.Messages(body))
            {
                if (field != 1)
                {
                    continue;
                }

                foreach ((int part, ReadOnlyMemory<byte> value) in Proto.Messages(resourceMetrics))
                {
                    if (part == 1)
                    {
                        foreach ((string key, string text) in Attributes(value, 1))
                        {
                            resource[key] = text;
                        }
                    }
                    else if (part == 2)
                    {
                        foreach ((int scopePart, ReadOnlyMemory<byte> metric) in Proto.Messages(value))
                        {
                            if (scopePart == 2)
                            {
                                exemplars += Metric(metric, metrics, points);
                            }
                        }
                    }
                }
            }

            return new Export(resource, metrics.ToDictionary(m => m.Key, IReadOnlyList<string> (m) => m.Value, StringComparer.Ordinal), exemplars, points);
        }

        // Metric: 1 name; 5 gauge, 7 sum, 9 histogram, 10 exponential histogram, 11 summary, each holding data points in field 1.
        // NumberDataPoint: 7 attributes, 5 exemplars. HistogramDataPoint: 9 attributes, 8 exemplars (11 is min).
        // ExponentialHistogramDataPoint: 1 attributes, 11 exemplars. SummaryDataPoint: 7 attributes.
        private static int Metric(ReadOnlyMemory<byte> metric, Dictionary<string, List<string>> metrics, List<Point> points)
        {
            string name = string.Empty;
            int exemplars = 0;
            var keys = new List<string>();
            foreach ((int field, ReadOnlyMemory<byte> value) in Proto.Messages(metric))
            {
                if (field == 1)
                {
                    name = Encoding.UTF8.GetString(value.Span);
                    continue;
                }

                (int attributes, int exemplar) = field switch
                {
                    5 or 7 => (7, 5),
                    9 => (9, 8),
                    10 => (1, 11),
                    11 => (7, -1),
                    _ => (-1, -1),
                };
                if (attributes < 0)
                {
                    continue;
                }

                foreach ((int dataField, ReadOnlyMemory<byte> point) in Proto.Messages(value))
                {
                    if (dataField != 1)
                    {
                        continue;
                    }

                    var tags = Attributes(point, attributes).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
                    keys.AddRange(tags.Keys);

                    // A sum's or gauge's integer value is NumberDataPoint field 6, as_int (sfixed64).
                    long? number = field is 5 or 7 && Proto.Fixed(point).Where(f => f.Field == 6).Select(f => (long?)f.Value).FirstOrDefault() is { } raw ? raw : null;
                    points.Add(new Point(name, tags, number));
                    exemplars += Proto.Messages(point).Count(p => p.Field == exemplar);
                }
            }

            if (!metrics.TryGetValue(name, out List<string>? known))
            {
                metrics[name] = known = [];
            }

            known.AddRange(keys.Distinct(StringComparer.Ordinal).Except(known, StringComparer.Ordinal));
            return exemplars;
        }

        // KeyValue: 1 key, 2 AnyValue (1 string, 2 bool, 3 int, 4 double).
        private static IEnumerable<(string Key, string Value)> Attributes(ReadOnlyMemory<byte> message, int field)
        {
            foreach ((int f, ReadOnlyMemory<byte> pair) in Proto.Messages(message))
            {
                if (f != field)
                {
                    continue;
                }

                string key = string.Empty;
                string text = string.Empty;
                foreach ((int part, ReadOnlyMemory<byte> value) in Proto.Messages(pair))
                {
                    if (part == 1)
                    {
                        key = Encoding.UTF8.GetString(value.Span);
                    }
                    else if (part == 2)
                    {
                        text = Proto.Messages(value).Where(v => v.Field == 1).Select(v => Encoding.UTF8.GetString(v.Value.Span)).FirstOrDefault() ?? string.Empty;
                    }
                }

                yield return (key, text);
            }
        }
    }

    /// <summary>One data point: its metric, attributes and, for a sum or gauge, its integer value.</summary>
    private sealed record Point(string Metric, IReadOnlyDictionary<string, string> Tags, long? Value);

    // The protobuf wire format, just enough to walk messages: varint, 64-bit, length-delimited and 32-bit fields.
    private static class Proto
    {
        /// <summary>The length-delimited fields of a message, by field number; other wire types are skipped.</summary>
        public static List<(int Field, ReadOnlyMemory<byte> Value)> Messages(ReadOnlyMemory<byte> message)
        {
            var fields = new List<(int, ReadOnlyMemory<byte>)>();
            ReadOnlySpan<byte> span = message.Span;
            int at = 0;
            while (at < span.Length)
            {
                ulong tag = Varint(span, ref at);
                int field = (int)(tag >> 3);
                switch ((int)(tag & 7))
                {
                    case 0:
                        Varint(span, ref at);
                        break;
                    case 1:
                        at += 8;
                        break;
                    case 2:
                        int length = (int)Varint(span, ref at);
                        fields.Add((field, message.Slice(at, length)));
                        at += length;
                        break;
                    case 5:
                        at += 4;
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported wire type {tag & 7}.");
                }
            }

            return fields;
        }

        /// <summary>The 64-bit fields of a message, by field number, as their raw bits.</summary>
        public static List<(int Field, long Value)> Fixed(ReadOnlyMemory<byte> message)
        {
            var fields = new List<(int, long)>();
            ReadOnlySpan<byte> span = message.Span;
            int at = 0;
            while (at < span.Length)
            {
                ulong tag = Varint(span, ref at);
                switch ((int)(tag & 7))
                {
                    case 0:
                        Varint(span, ref at);
                        break;
                    case 1:
                        fields.Add(((int)(tag >> 3), BitConverter.ToInt64(span.Slice(at, 8))));
                        at += 8;
                        break;
                    case 2:
                        int skip = (int)Varint(span, ref at);
                        at += skip;
                        break;
                    case 5:
                        at += 4;
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported wire type {tag & 7}.");
                }
            }

            return fields;
        }

        /// <summary>A length-delimited field: tag, length, bytes.</summary>
        public static byte[] Field(int number, byte[] value) => [.. Varint((ulong)((number << 3) | 2)), .. Varint((ulong)value.Length), .. value];

        /// <summary>A 64-bit field: tag, eight bytes.</summary>
        public static byte[] Fixed64Field(int number, ulong value) => [.. Varint((ulong)((number << 3) | 1)), .. Fixed64(value)];

        /// <summary>Eight little-endian bytes.</summary>
        public static byte[] Fixed64(ulong value) => BitConverter.GetBytes(value);

        private static byte[] Varint(ulong value)
        {
            var bytes = new List<byte>();
            do
            {
                byte next = (byte)(value & 0x7F);
                value >>= 7;
                bytes.Add(value == 0 ? next : (byte)(next | 0x80));
            }
            while (value != 0);
            return [.. bytes];
        }

        private static ulong Varint(ReadOnlySpan<byte> span, ref int at)
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = span[at++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }
        }
    }

    // An OTLP/HTTP collector on loopback that keeps every metrics request body.
    private sealed class Collector : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<byte[]> _bodies = new();

        private Collector(WebApplication app) => _app = app;

        public string Endpoint { get; private set; } = string.Empty;

        public static async Task<Collector> StartAsync()
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            WebApplication app = builder.Build();
            var collector = new Collector(app);
            app.MapPost("/v1/metrics", async (HttpContext http) =>
            {
                using var body = new MemoryStream();
                await http.Request.Body.CopyToAsync(body);
                collector._bodies.Enqueue(body.ToArray());
                return Results.Ok();
            });
            await app.StartAsync(TestContext.Current.CancellationToken);
            collector.Endpoint = app.Urls.Single();
            return collector;
        }

        public byte[] AllBytes() => [.. _bodies.SelectMany(b => b)];

        public async Task<Export> WaitForAsync(Func<Export, bool> complete)
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            guard.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                foreach (byte[] body in _bodies)
                {
                    Export export = Export.Decode(body);
                    if (complete(export))
                    {
                        return export;
                    }
                }

                await Task.Delay(100, guard.Token);
            }
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
