using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Shards.Diagnostics;

/// <summary>
/// Shard-call and circuit-breaker metrics on <see cref="FederationTelemetry.Meter"/> (design spec §14). Every tag value is
/// from a closed set: a configured shard alias, a stage, or an outcome, result, state or transition name below. Nothing
/// from a request, a resource or a caller is ever a tag.
/// </summary>
public static class ShardMetrics
{
    /// <summary>The shard-call counter, tagged <c>shard</c>, <c>stage</c> and <c>outcome</c>.</summary>
    public const string CallsName = "federation.shard.calls";

    /// <summary>The shard-call duration histogram in seconds, tagged <c>shard</c>, <c>stage</c> and <c>result</c> (<c>ok</c> or <c>failed</c>).</summary>
    public const string CallDurationName = "federation.shard.call.duration";

    /// <summary>The breaker-state gauge, tagged <c>shard</c>: 0 closed, 1 open, 2 half-open (the break has elapsed and the next attempt is the probe).</summary>
    public const string BreakerStateName = "federation.shard.breaker.state";

    /// <summary>The breaker-transition counter, tagged <c>shard</c> and <c>to</c> (<c>open</c>, <c>half_open</c> or <c>closed</c>).</summary>
    public const string BreakerTransitionsName = "federation.shard.breaker.transitions";

    private static readonly Counter<long> Calls = FederationTelemetry.Meter.CreateCounter<long>(
        CallsName, "{call}", "Calls to shards, by shard alias, stage and outcome.");

    private static readonly Histogram<double> CallDuration = FederationTelemetry.Meter.CreateHistogram(
        CallDurationName,
        "s",
        "Duration of shard calls that reached the network, by shard alias, stage and result.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30] });

    private static readonly Counter<long> BreakerTransitions = FederationTelemetry.Meter.CreateCounter<long>(
        BreakerTransitionsName, "{transition}", "Circuit-breaker transitions, by shard alias and target state.");

    private static readonly ConditionalWeakTable<ShardResilience, object?> Breakers = new();

    static ShardMetrics() => FederationTelemetry.Meter.CreateObservableGauge(
        BreakerStateName, ObserveBreakers, "{state}", "Circuit-breaker state by shard alias: 0 closed, 1 open, 2 half-open.");

    /// <summary>Records one shard call: its outcome and, when it reached the network, its duration.</summary>
    /// <param name="shard">The configured alias.</param>
    /// <param name="stage">The stage: <c>metadata</c>, <c>search</c> or <c>read</c>.</param>
    /// <param name="startTimestamp">The <see cref="Stopwatch.GetTimestamp"/> when the call began.</param>
    /// <param name="failure">What the call threw, or <see langword="null"/> when it succeeded.</param>
    internal static void RecordCall(string shard, string stage, long startTimestamp, Exception? failure)
    {
        string outcome = Outcome(failure);
        Calls.Add(1, new("shard", shard), new("stage", stage), new("outcome", outcome));

        // Refusals made before anything was sent, and cancellations, say nothing about the shard's latency.
        if (outcome is not ("circuit_open" or "rejected" or "cancelled"))
        {
            string result = outcome is "ok" or "not_found" ? "ok" : "failed";
            CallDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds, new("shard", shard), new("stage", stage), new("result", result));
        }
    }

    /// <summary>Records a breaker transition.</summary>
    internal static void RecordTransition(string shard, string to) =>
        BreakerTransitions.Add(1, new("shard", shard), new("to", to));

    /// <summary>Includes a breaker in the state gauge for as long as it is alive.</summary>
    internal static void Track(ShardResilience breaker) => Breakers.AddOrUpdate(breaker, null);

    /// <summary>Maps a call's failure to its closed outcome name.</summary>
    internal static string Outcome(Exception? failure) => failure switch
    {
        null => "ok",
        ShardCallException call => call.Failure switch
        {
            ShardCallFailure.Timeout => "timeout",
            ShardCallFailure.Authentication => "auth_failure",
            ShardCallFailure.CredentialUnavailable => "credential_unavailable",
            ShardCallFailure.UnexpectedStatus => call.StatusCode switch
            {
                429 => "throttled",
                408 or >= 500 => "server_error",
                _ => "client_error",
            },
            ShardCallFailure.Transport => "transport",
            ShardCallFailure.Redirect or ShardCallFailure.MalformedResponse or ShardCallFailure.SelfLinkMismatch
                or ShardCallFailure.InvalidNextLink or ShardCallFailure.ResponseTooLarge => "malformed",
            ShardCallFailure.ResourceNotFound or ShardCallFailure.ResourceGone => "not_found",
            ShardCallFailure.CircuitOpen => "circuit_open",
            ShardCallFailure.RequestTooLarge => "rejected",
            _ => "error",
        },
        OperationCanceledException => "cancelled",

        // The request meter's or another collaborator's own refusal: nothing reached the shard.
        _ => "rejected",
    };

    // Open is worse than half-open, which is worse than closed.
    private static int Severity(int state) => state switch
    {
        1 => 2,
        2 => 1,
        _ => 0,
    };

    private static IEnumerable<Measurement<int>> ObserveBreakers()
    {
        // Several breakers for one alias can be alive across a registry change; the worst state is reported.
        var states = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (KeyValuePair<ShardResilience, object?> entry in Breakers)
        {
            (string alias, int state) = entry.Key.Observe();
            if (!states.TryGetValue(alias, out int seen) || Severity(state) > Severity(seen))
            {
                states[alias] = state;
            }
        }

        foreach ((string alias, int state) in states)
        {
            yield return new Measurement<int>(state, new KeyValuePair<string, object?>("shard", alias));
        }
    }
}
