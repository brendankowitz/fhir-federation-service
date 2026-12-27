using System.Diagnostics;
using System.Diagnostics.Metrics;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ignixa.Federation.Api.Diagnostics;

/// <summary>
/// The host's request, paging, budget and readiness metrics on <see cref="FederationTelemetry.Meter"/> (design spec §14).
/// Every tag value comes from a closed set: a route name, an HTTP status code, a FHIR issue code the host itself chose, a
/// configured shard alias, a registered health-check name, or a fixed outcome, store or kind name. No caller identity,
/// resource id, query text, continuation token or payload is ever a tag.
/// </summary>
internal static class FederationMetrics
{
    /// <summary>The request counter, tagged <c>route</c>, <c>status</c>, <c>issue</c> and <c>cause</c>.</summary>
    public const string RequestsName = "federation.requests";

    /// <summary>
    /// The bounded request-result counter the error-ratio alert reads, tagged <c>route</c> and <c>result</c>: <c>ok</c>,
    /// <c>server_error</c> (any 5xx the server caused, a request deadline's 504 included) or <c>client_caused</c> (the client
    /// ended the request, or was too slow to take it). Every route and result exists at zero from the first export.
    /// </summary>
    public const string RequestResultsName = "federation.requests.results";

    /// <summary>The request duration histogram in seconds, tagged <c>route</c>, <c>status</c> and <c>cause</c>.</summary>
    public const string RequestDurationName = "federation.request.duration";

    /// <summary>The per-request shard-call histogram, tagged <c>route</c>.</summary>
    public const string RequestShardCallsName = "federation.request.shard_calls";

    /// <summary>The budget-exhaustion counter, tagged <c>kind</c> (<c>calls</c>, <c>bytes</c>, <c>fetches</c> or <c>deadline</c>).</summary>
    public const string BudgetExhaustedName = "federation.request.budget_exhausted";

    /// <summary>The counter of searches and reads failed by a shard, tagged <c>shard</c> and <c>reason</c> (<c>failed</c>, <c>timeout</c> or <c>contract_violation</c>).</summary>
    public const string ShardFailuresName = "federation.search.shard_failures";

    /// <summary>The counter of pages whose included resources were truncated.</summary>
    public const string IncludesTruncatedName = "federation.search.includes_truncated";

    /// <summary>
    /// The continuation-redemption counter, tagged <c>store</c> (<c>inline</c> or <c>cache</c>, from the token's own kind)
    /// and <c>outcome</c>.
    /// </summary>
    public const string ContinuationsName = "federation.continuations";

    /// <summary>The readiness gauge, tagged <c>check</c>: 2 healthy, 1 degraded, 0 unhealthy.</summary>
    public const string HealthCheckStatusName = "federation.health.check.status";

    /// <summary>
    /// The replica's overall readiness, untagged: 2 healthy, 1 degraded, 0 unhealthy. Healthy when no readiness check is
    /// registered, as <c>/health/ready</c> is.
    /// </summary>
    public const string HealthStatusName = "federation.health.status";

    /// <summary>The status recorded for a request the client left before any response was sent.</summary>
    public const int ClientClosedStatus = 499;

    private static readonly Counter<long> Requests = FederationTelemetry.Meter.CreateCounter<long>(
        RequestsName, "{request}", "Requests by route, HTTP status, OperationOutcome issue code and how the request ended.");

    private static readonly Counter<long> RequestResults = FederationTelemetry.Meter.CreateCounter<long>(
        RequestResultsName, "{request}", "Requests by route and result: ok, server_error or client_caused.");

    // Every value the request and continuation counters behind the shipped ratio alerts can take, so each exists at zero
    // before traffic: a series first exported at 3 has no earlier sample for increase() to count from.
    private static readonly string[] Routes = ["search", "read", "unqualified_read", "metadata", "write", "health", "other"];
    private static readonly string[] Results = ["ok", "server_error", "client_caused"];
    private static readonly string[] Stores = ["inline", "cache"];
    private static readonly string[] AlertedContinuationOutcomes = ["redeemed", "gone", "unavailable", "failed", "timeout"];

    private static readonly Histogram<double> RequestDuration = FederationTelemetry.Meter.CreateHistogram(
        RequestDurationName,
        "s",
        "Request duration, to the end of the response, by route, HTTP status and how the request ended.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30] });

    private static readonly Histogram<long> RequestShardCalls = FederationTelemetry.Meter.CreateHistogram(
        RequestShardCallsName,
        "{call}",
        "Shard calls charged to one request, by route.",
        advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [0, 1, 2, 4, 8, 16, 32, 64, 128, 256, 640] });

    private static readonly Counter<long> BudgetExhausted = FederationTelemetry.Meter.CreateCounter<long>(
        BudgetExhaustedName, "{request}", "Requests stopped by their budget, by the exhausted resource.");

    private static readonly Counter<long> ShardFailures = FederationTelemetry.Meter.CreateCounter<long>(
        ShardFailuresName, "{request}", "Searches and reads failed by a shard, by shard alias and reason.");

    private static readonly Counter<long> IncludesTruncated = FederationTelemetry.Meter.CreateCounter<long>(
        IncludesTruncatedName, "{page}", "Search pages whose included resources were truncated at the configured limit.");

    private static readonly Counter<long> Continuations = FederationTelemetry.Meter.CreateCounter<long>(
        ContinuationsName, "{redemption}", "Continuation redemptions by store and outcome.");

    private static readonly Lock HealthGate = new();
    private static Dictionary<string, int> _health = [];
    private static int? _overall;

    static FederationMetrics()
    {
        FederationTelemetry.Meter.CreateObservableGauge(
            HealthCheckStatusName, ObserveHealth, "{status}", "Latest published readiness by check: 2 healthy, 1 degraded, 0 unhealthy.");
        FederationTelemetry.Meter.CreateObservableGauge(
            HealthStatusName, ObserveOverall, "{status}", "Latest published overall readiness: 2 healthy, 1 degraded, 0 unhealthy.");
    }

    /// <summary>
    /// Creates, at zero, every request-result and alerted continuation series, so a first burst after start is counted by
    /// <c>increase()</c> once the zero has been exported. Adding zero changes no count, so it is safe to repeat.
    /// </summary>
    public static void RecordBaselines()
    {
        foreach (string route in Routes)
        {
            foreach (string result in Results)
            {
                RequestResults.Add(0, new("route", route), new("result", result));
            }
        }

        foreach (string store in Stores)
        {
            foreach (string outcome in AlertedContinuationOutcomes)
            {
                Continuations.Add(0, new KeyValuePair<string, object?>("store", store), new KeyValuePair<string, object?>("outcome", outcome));
            }
        }
    }

    /// <summary>Records the issue code of the OperationOutcome a request answers with.</summary>
    public static void SetIssue(HttpContext http, string code)
    {
        if (http.Features.Get<RequestEnd>() is { } end)
        {
            end.Issue = code;
        }
    }

    /// <summary>Notes that the request deadline had passed when the request's handling ended.</summary>
    public static void SetRequestDeadline(HttpContext http)
    {
        if (http.Features.Get<RequestEnd>() is { } end)
        {
            end.RequestDeadline = true;
        }
    }

    /// <summary>Notes that the transmission deadline aborted the response.</summary>
    public static void SetTransmissionDeadline(HttpContext http)
    {
        if (http.Features.Get<RequestEnd>() is { } end)
        {
            end.TransmissionDeadline = true;
        }
    }

    /// <summary>
    /// Notes the request's continuation redemption: the store its token names and the outcome of the page it produced. It
    /// is counted once, when the request ends, where a request deadline makes it <c>timeout</c> and a client that left
    /// (with neither deadline passed) makes it <c>cancelled</c>.
    /// </summary>
    public static void SetContinuation(HttpContext http, string store, string outcome)
    {
        if (http.Features.Get<RequestEnd>() is { } end)
        {
            end.Continuation = (store, outcome);
        }
    }

    /// <summary>Counts a request stopped by its budget.</summary>
    public static void RecordBudgetExhausted(string kind) => BudgetExhausted.Add(1, new KeyValuePair<string, object?>("kind", kind));

    /// <summary>Counts a request stopped by its budget, by the exhausted resource.</summary>
    public static void RecordBudgetExhausted(BudgetResource resource) =>
        RecordBudgetExhausted(resource == BudgetResource.ResponseBytes ? "bytes" : "calls");

    /// <summary>Counts a search or read failed by a shard.</summary>
    public static void RecordShardFailure(string shard, string reason) =>
        ShardFailures.Add(1, new KeyValuePair<string, object?>("shard", shard), new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Counts a page whose included resources were truncated.</summary>
    public static void RecordIncludesTruncated() => IncludesTruncated.Add(1);

    /// <summary>Records the charged shard calls of a request that had a budget.</summary>
    public static void RecordShardCalls(HttpContext http, long calls) =>
        RequestShardCalls.Record(calls, new KeyValuePair<string, object?>("route", RouteOf(http)));

    /// <summary>Replaces the readiness the gauge reports with a newly published report.</summary>
    public static void PublishHealth(HealthReport report)
    {
        var latest = report.Entries.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.Status switch
            {
                HealthStatus.Healthy => 2,
                HealthStatus.Degraded => 1,
                _ => 0,
            },
            StringComparer.Ordinal);
        int overall = report.Status switch
        {
            HealthStatus.Healthy => 2,
            HealthStatus.Degraded => 1,
            _ => 0,
        };
        lock (HealthGate)
        {
            _health = latest;
            _overall = overall;
        }
    }

    /// <summary>
    /// Measures every request once, when its response has been written or aborted: its route, final status, issue code,
    /// how it ended (<c>cause</c>) and its duration. The response itself is never changed.
    /// </summary>
    /// <remarks>
    /// The cause, in order: <c>request_deadline</c> when the request deadline had passed (status 504 unless another was
    /// sent); <c>transmission_deadline</c> when the transmission deadline aborted the response; <c>client_closed</c> when
    /// the client left and neither deadline fired, whether or not the handler then returned normally (status 499 unless
    /// one was sent); <c>failed</c> for an unhandled exception (status 500 unless one was sent); otherwise
    /// <c>completed</c>. A continuation redemption the request made is counted at the same moment: <c>timeout</c> for a
    /// request deadline, <c>cancelled</c> for a client that left, <c>failed</c> for a failed request, otherwise the outcome
    /// of the page it produced.
    /// </remarks>
    /// <param name="app">The host.</param>
    public static void UseFederationRequestMetrics(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        var end = new RequestEnd(Stopwatch.GetTimestamp());
        http.Features.Set(end);
        http.Response.OnCompleted(static state =>
        {
            var context = (HttpContext)state;
            Record(context, context.Features.Get<RequestEnd>()!);
            return Task.CompletedTask;
        }, http);
        try
        {
            await next(http);
        }
        catch
        {
            end.Threw = true;
            throw;
        }
    });

    /// <summary>The route name: from the endpoint's <see cref="FederationRoute"/>, or a fixed name for everything else.</summary>
    internal static string RouteOf(HttpContext http)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<FederationRoute>() is { } named)
        {
            return named.Name;
        }

        PathString path = http.Request.Path;
        return path.Equals(HealthPaths.Live, StringComparison.OrdinalIgnoreCase) || path.Equals(HealthPaths.Ready, StringComparison.OrdinalIgnoreCase)
            ? "health"
            : "other";
    }

    private static void Record(HttpContext http, RequestEnd end)
    {
        if (Interlocked.Exchange(ref end.Recorded, 1) != 0)
        {
            return;
        }

        bool started = http.Response.HasStarted;
        (string cause, int status) = true switch
        {
            _ when end.RequestDeadline => ("request_deadline", started ? http.Response.StatusCode : StatusCodes.Status504GatewayTimeout),
            _ when end.TransmissionDeadline => ("transmission_deadline", http.Response.StatusCode),
            _ when http.RequestAborted.IsCancellationRequested => ("client_closed", started ? http.Response.StatusCode : ClientClosedStatus),
            _ when end.Threw => ("failed", started ? http.Response.StatusCode : StatusCodes.Status500InternalServerError),
            _ => ("completed", http.Response.StatusCode),
        };
        string route = RouteOf(http);
        Requests.Add(1, new("route", route), new("status", status), new("issue", end.Issue ?? "none"), new("cause", cause));
        string result = cause is "client_closed" or "transmission_deadline" ? "client_caused" : status >= 500 ? "server_error" : "ok";
        RequestResults.Add(1, new("route", route), new("result", result));
        RequestDuration.Record(
            Stopwatch.GetElapsedTime(end.Started).TotalSeconds, new("route", route), new("status", status), new("cause", cause));

        if (end.Continuation is (string store, string outcome))
        {
            string final = cause switch
            {
                "request_deadline" => "timeout",
                "client_closed" => "cancelled",

                // The page was produced but could not be delivered, such as a response body that failed to write.
                "failed" => "failed",
                _ => outcome,
            };
            Continuations.Add(1, new KeyValuePair<string, object?>("store", store), new KeyValuePair<string, object?>("outcome", final));
        }
    }

    private static IEnumerable<Measurement<int>> ObserveOverall()
    {
        int? overall;
        lock (HealthGate)
        {
            overall = _overall;
        }

        if (overall is { } value)
        {
            yield return new Measurement<int>(value);
        }
    }

    private static IEnumerable<Measurement<int>> ObserveHealth()
    {
        Dictionary<string, int> latest;
        lock (HealthGate)
        {
            latest = _health;
        }

        foreach ((string check, int status) in latest)
        {
            yield return new Measurement<int>(status, new KeyValuePair<string, object?>("check", check));
        }
    }
}

/// <summary>What the request metrics learn about one request before it is recorded, as a request feature.</summary>
/// <param name="Started">The <see cref="Stopwatch.GetTimestamp"/> when the request entered the pipeline.</param>
internal sealed record RequestEnd(long Started)
{
    /// <summary>Set once the request has been recorded.</summary>
    public int Recorded;

    /// <summary>Gets or sets the issue code of the OperationOutcome the request answered with.</summary>
    public string? Issue { get; set; }

    /// <summary>Gets or sets a value indicating whether the pipeline threw.</summary>
    public bool Threw { get; set; }

    /// <summary>Gets or sets a value indicating whether the request deadline had passed when handling ended.</summary>
    public bool RequestDeadline { get; set; }

    /// <summary>Gets or sets a value indicating whether the transmission deadline aborted the response.</summary>
    public bool TransmissionDeadline { get; set; }

    /// <summary>Gets or sets the redemption the request made: its store and provisional outcome.</summary>
    public (string Store, string Outcome)? Continuation { get; set; }
}

/// <summary>Endpoint metadata naming a route for metrics; the name is a fixed literal, never a path.</summary>
/// <param name="Name">The route name.</param>
internal sealed record FederationRoute(string Name);