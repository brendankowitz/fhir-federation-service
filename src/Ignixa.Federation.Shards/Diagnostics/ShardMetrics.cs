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
    /// <summary>
    /// The counter of shard call attempts sent over the network, tagged <c>shard</c>, <c>stage</c> and <c>outcome</c>: each
    /// attempt once, so a retried call counts every attempt it sent.
    /// </summary>
    public const string CallsName = "federation.shard.calls";

    /// <summary>
    /// The counter of shard calls refused before anything was sent, tagged <c>shard</c>, <c>stage</c> and <c>reason</c>
    /// (<c>circuit_open</c>, <c>credential_unavailable</c>, <c>rejected</c>, <c>timeout</c>, <c>cancelled</c> or <c>error</c>).
    /// </summary>
    public const string UnsentCallsName = "federation.shard.calls.unsent";

    /// <summary>
    /// The duration of each attempt sent over the network, from its own send, in seconds, tagged <c>shard</c>, <c>stage</c>
    /// and <c>result</c> (<c>ok</c> or <c>failed</c>). Cancelled attempts are left out.
    /// </summary>
    public const string CallDurationName = "federation.shard.call.duration";

    /// <summary>The breaker-state gauge, tagged <c>shard</c>: 0 closed, 1 open, 2 half-open (the break has elapsed and the next attempt is the probe).</summary>
    public const string BreakerStateName = "federation.shard.breaker.state";

    /// <summary>The breaker-transition counter, tagged <c>shard</c> and <c>to</c> (<c>open</c>, <c>half_open</c> or <c>closed</c>).</summary>
    public const string BreakerTransitionsName = "federation.shard.breaker.transitions";

    /// <summary>
    /// Gets, for each instrument tagged with <c>shard</c>, the most series one shard can have: every stage with every
    /// outcome, reason, result or target state. An exporter sizes each instrument's series limit from it.
    /// </summary>
    public static IReadOnlyDictionary<string, int> SeriesPerShard => new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [CallsName] = Stages.Length * OutcomeNames.Length,
        [UnsentCallsName] = Stages.Length * OutcomeNames.Length,
        [CallDurationName] = Stages.Length * 2,
        [BreakerTransitionsName] = 3,
        [BreakerStateName] = 1,
    };

    private static readonly Counter<long> Calls = FederationTelemetry.Meter.CreateCounter<long>(
        CallsName, "{attempt}", "Call attempts sent to a shard over the network, by shard alias, stage and outcome.");

    private static readonly Counter<long> UnsentCalls = FederationTelemetry.Meter.CreateCounter<long>(
        UnsentCallsName, "{call}", "Shard calls refused before anything was sent, by shard alias, stage and reason.");

    private static readonly Histogram<double> CallDuration = FederationTelemetry.Meter.CreateHistogram(
        CallDurationName,
        "s",
        "Duration of each call attempt sent to a shard, from its send, by shard alias, stage and result.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30] });

    private static readonly Counter<long> BreakerTransitions = FederationTelemetry.Meter.CreateCounter<long>(
        BreakerTransitionsName, "{transition}", "Circuit-breaker transitions, by shard alias and target state.");

    // Each live breaker with the sequence number it was tracked under, so a host can tell its own breakers from those of
    // hosts composed before it in the same process.
    private static readonly ConditionalWeakTable<ShardResilience, StrongBox<long>> Breakers = new();

    private static long _tracked;

    private static readonly string[] Stages = ["metadata", "search", "read"];

    // Every outcome the shipped error-ratio and auth alerts count, failures and their denominator alike: all but
    // cancelled, which neither side counts.
    private static readonly string[] AlertedOutcomes =
        ["ok", "client_error", "not_found", "timeout", "throttled", "server_error", "transport", "malformed", "auth_failure", "rejected", "error"];

    // Every name Outcome can return, which bounds the outcome and reason tags of the call counters.
    private static readonly string[] OutcomeNames =
        ["ok", "timeout", "auth_failure", "credential_unavailable", "throttled", "server_error", "client_error", "malformed", "transport", "not_found", "circuit_open", "rejected", "error", "cancelled"];

    static ShardMetrics() => FederationTelemetry.Meter.CreateObservableGauge(
        BreakerStateName, ObserveBreakers, "{state}", "Circuit-breaker state by shard alias: 0 closed, 1 open, 2 half-open.");

    /// <summary>Records one attempt sent over the network: its outcome and, unless cancelled, its duration from its send.</summary>
    /// <param name="shard">The configured alias.</param>
    /// <param name="stage">The stage: <c>metadata</c>, <c>search</c> or <c>read</c>.</param>
    /// <param name="sent">The <see cref="Stopwatch.GetTimestamp"/> when the attempt was sent.</param>
    /// <param name="failure">What the attempt threw, or <see langword="null"/> when it was answered and read.</param>
    internal static void RecordAttempt(string shard, string stage, long sent, Exception? failure)
    {
        string outcome = Outcome(failure);
        Calls.Add(1, new("shard", shard), new("stage", stage), new("outcome", outcome));
        if (outcome != "cancelled")
        {
            string result = outcome is "ok" or "not_found" ? "ok" : "failed";
            CallDuration.Record(Stopwatch.GetElapsedTime(sent).TotalSeconds, new("shard", shard), new("stage", stage), new("result", result));
        }
    }

    /// <summary>Records a call none of whose attempts was sent, by the reason it ended: it moves neither the shard's error ratio nor its latency.</summary>
    /// <param name="shard">The configured alias.</param>
    /// <param name="stage">The stage: <c>metadata</c>, <c>search</c> or <c>read</c>.</param>
    /// <param name="failure">What the call threw.</param>
    internal static void RecordUnsent(string shard, string stage, Exception? failure) =>
        UnsentCalls.Add(1, new("shard", shard), new("stage", stage), new("reason", UnsentReason(failure)));

    // An unsent call has no answer that could be malformed: the only failure that maps to malformed here is an oversized
    // backend continuation, refused before any send exactly like an oversized search, so it is rejected too.
    private static string UnsentReason(Exception? failure) => Outcome(failure) is var reason && reason == "malformed" ? "rejected" : reason;

    /// <summary>
    /// Raised after a shard's zero series are created, so an exporter can send them before any traffic does: a counter
    /// Prometheus first observes at 3 has no earlier sample for <c>increase()</c> to count from. Handlers must be cheap;
    /// they run on the thread that built the shard client.
    /// </summary>
    public static event EventHandler? BaselinesAdded;

    /// <summary>Gets the sequence number of the last breaker tracked; a host composed now owns only breakers after it.</summary>
    public static long BreakersTracked => Interlocked.Read(ref _tracked);

    /// <summary>
    /// Records the zero series again, for a meter listener that started after they were first recorded, for the shard of
    /// every breaker still alive that was tracked after <paramref name="trackedAfter"/>: a host's own, not those of a host
    /// composed earlier in the same process. Adding zero changes no count.
    /// </summary>
    /// <param name="trackedAfter">The <see cref="BreakersTracked"/> value when the host was composed.</param>
    public static void RepeatBaselines(long trackedAfter)
    {
        foreach (string shard in Breakers.Where(b => b.Value.Value > trackedAfter).Select(b => b.Key.Observe().Alias).Distinct(StringComparer.Ordinal))
        {
            Record(shard);
        }
    }

    /// <summary>
    /// Creates, at zero, the series the shipped alerts count with <c>increase()</c> for one shard, so a first burst is
    /// counted once the zero has been exported: a series that first appears at 3 has no earlier sample to increase from.
    /// </summary>
    /// <param name="shard">The configured alias.</param>
    internal static void Baseline(string shard)
    {
        Record(shard);
        BaselinesAdded?.Invoke(null, EventArgs.Empty);
    }

    private static void Record(string shard)
    {
        BreakerTransitions.Add(0, new("shard", shard), new("to", "open"));
        foreach (string stage in Stages)
        {
            foreach (string outcome in AlertedOutcomes)
            {
                Calls.Add(0, new("shard", shard), new("stage", stage), new("outcome", outcome));
            }

            UnsentCalls.Add(0, new("shard", shard), new("stage", stage), new("reason", "credential_unavailable"));
        }
    }

    /// <summary>Records a breaker transition.</summary>
    internal static void RecordTransition(string shard, string to) =>
        BreakerTransitions.Add(1, new("shard", shard), new("to", to));

    /// <summary>Includes a breaker in the state gauge for as long as it is alive, and baselines its shard's alerted series.</summary>
    internal static void Track(ShardResilience breaker)
    {
        Breakers.AddOrUpdate(breaker, new StrongBox<long>(Interlocked.Increment(ref _tracked)));
        Baseline(breaker.Observe().Alias);
    }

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
                >= 400 => "client_error",

                // A success or redirect status that cannot carry the required answer is the backend's malformed reply.
                _ => "malformed",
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

        // A search or read whose credential could not be acquired: the provider's failure, passed through unchanged.
        Credentials.ShardCredentialException => "credential_unavailable",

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
        foreach (KeyValuePair<ShardResilience, StrongBox<long>> entry in Breakers)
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
