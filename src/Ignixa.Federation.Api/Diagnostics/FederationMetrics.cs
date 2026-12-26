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
    /// <summary>The request counter, tagged <c>route</c>, <c>status</c> and <c>issue</c>.</summary>
    public const string RequestsName = "federation.requests";

    /// <summary>The request duration histogram in seconds, tagged <c>route</c> and <c>status</c>.</summary>
    public const string RequestDurationName = "federation.request.duration";

    /// <summary>The per-request shard-call histogram, tagged <c>route</c>.</summary>
    public const string RequestShardCallsName = "federation.request.shard_calls";

    /// <summary>The budget-exhaustion counter, tagged <c>kind</c> (<c>calls</c>, <c>bytes</c>, <c>fetches</c> or <c>deadline</c>).</summary>
    public const string BudgetExhaustedName = "federation.request.budget_exhausted";

    /// <summary>The counter of searches and reads failed by a shard, tagged <c>shard</c> and <c>reason</c> (<c>failed</c>, <c>timeout</c> or <c>contract_violation</c>).</summary>
    public const string ShardFailuresName = "federation.search.shard_failures";

    /// <summary>The counter of pages whose included resources were truncated.</summary>
    public const string IncludesTruncatedName = "federation.search.includes_truncated";

    /// <summary>The continuation-redemption counter, tagged <c>store</c> (<c>inline</c> or <c>cache</c>) and <c>outcome</c>.</summary>
    public const string ContinuationsName = "federation.continuations";

    /// <summary>The readiness gauge, tagged <c>check</c>: 2 healthy, 1 degraded, 0 unhealthy.</summary>
    public const string HealthCheckStatusName = "federation.health.check.status";

    private const string IssueItem = "Ignixa.Federation.Issue";

    private static readonly Counter<long> Requests = FederationTelemetry.Meter.CreateCounter<long>(
        RequestsName, "{request}", "Requests by route, HTTP status and OperationOutcome issue code.");

    private static readonly Histogram<double> RequestDuration = FederationTelemetry.Meter.CreateHistogram(
        RequestDurationName,
        "s",
        "Request duration by route and HTTP status.",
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

    static FederationMetrics() => FederationTelemetry.Meter.CreateObservableGauge(
        HealthCheckStatusName, ObserveHealth, "{status}", "Latest published readiness by check: 2 healthy, 1 degraded, 0 unhealthy.");

    /// <summary>Records the issue code of the OperationOutcome a request answers with.</summary>
    public static void SetIssue(HttpContext http, string code) => http.Items[IssueItem] = code;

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

    /// <summary>Counts a continuation redemption.</summary>
    public static void RecordContinuation(string store, string outcome) =>
        Continuations.Add(1, new KeyValuePair<string, object?>("store", store), new KeyValuePair<string, object?>("outcome", outcome));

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
        lock (HealthGate)
        {
            _health = latest;
        }
    }

    /// <summary>The status recorded for a request the client abandoned, which got no complete answer.</summary>
    public const int ClientClosedStatus = 499;

    /// <summary>
    /// Measures every request: its route, status, issue code and duration. A request that ends in an exception is recorded
    /// as 500, or as <see cref="ClientClosedStatus"/> when the client abandoned it: the server sets the real status only
    /// after this middleware has returned.
    /// </summary>
    /// <param name="app">The host.</param>
    public static void UseFederationRequestMetrics(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        long started = Stopwatch.GetTimestamp();
        bool threw = true;
        try
        {
            await next(http);
            threw = false;
        }
        finally
        {
            string route = RouteOf(http);
            int status = !threw
                ? http.Response.StatusCode
                : http.RequestAborted.IsCancellationRequested ? ClientClosedStatus : StatusCodes.Status500InternalServerError;
            string issue = http.Items.TryGetValue(IssueItem, out object? code) && code is string text ? text : "none";
            Requests.Add(1, new("route", route), new("status", status), new("issue", issue));
            RequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new("route", route), new("status", status));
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

/// <summary>Endpoint metadata naming a route for metrics; the name is a fixed literal, never a path.</summary>
/// <param name="Name">The route name.</param>
internal sealed record FederationRoute(string Name);