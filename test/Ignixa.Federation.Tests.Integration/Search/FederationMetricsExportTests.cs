using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Ignixa.Federation.Api.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
            setup.Settings[FederationMetricsComposition.ResourceAttributesKey] = $"host.name=leak-host-{Marker},service.instance.id=pod-7";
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

        export.Resource.Keys.Order(StringComparer.Ordinal).ShouldBe(["service.instance.id", "service.name", "service.version"]);
        export.Resource["service.name"].ShouldBe(FederationMetricsComposition.ServiceName);
        export.Resource["service.instance.id"].ShouldBe("pod-7");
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

    // One decoded ExportMetricsServiceRequest: resource attributes, the tag keys of every data point by metric, and the
    // exemplar count.
    private sealed record Export(IReadOnlyDictionary<string, string> Resource, IReadOnlyDictionary<string, IReadOnlyList<string>> Metrics, int Exemplars)
    {
        // Field numbers from opentelemetry-proto: collector/metrics/v1, resource/v1, common/v1 and metrics/v1.
        public static Export Decode(byte[] body)
        {
            var resource = new Dictionary<string, string>(StringComparer.Ordinal);
            var metrics = new Dictionary<string, List<string>>(StringComparer.Ordinal);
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
                                exemplars += Metric(metric, metrics);
                            }
                        }
                    }
                }
            }

            return new Export(resource, metrics.ToDictionary(m => m.Key, IReadOnlyList<string> (m) => m.Value, StringComparer.Ordinal), exemplars);
        }

        // Metric: 1 name; 5 gauge, 7 sum, 9 histogram, 10 exponential histogram, 11 summary, each holding data points in field 1.
        // NumberDataPoint: 7 attributes, 5 exemplars. HistogramDataPoint: 9 attributes, 11 exemplars.
        // ExponentialHistogramDataPoint: 1 attributes, 11 exemplars. SummaryDataPoint: 7 attributes.
        private static int Metric(ReadOnlyMemory<byte> metric, Dictionary<string, List<string>> metrics)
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
                    9 => (9, 11),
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

                    keys.AddRange(Attributes(point, attributes).Select(a => a.Key));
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
