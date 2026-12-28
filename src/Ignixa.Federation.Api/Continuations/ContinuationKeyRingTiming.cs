namespace Ignixa.Federation.Api.Continuations;

/// <summary>How often the shared key ring cycle runs (design §7.4.1); tests replace it to avoid waiting.</summary>
/// <param name="Check">The interval while the ring has a usable key.</param>
/// <param name="Retry">The interval while it has none.</param>
internal sealed record ContinuationKeyRingTiming(TimeSpan Check, TimeSpan Retry)
{
    /// <summary>Gets the stock timing: every 60 seconds with a usable key, every 2 seconds without.</summary>
    public static ContinuationKeyRingTiming Default { get; } = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2));

    /// <summary>
    /// Gets how long one read or write of the revocation record may take before the check treats the record as
    /// unavailable and carries on with the ring. A call that overruns is abandoned, and no other record call starts until
    /// it returns, so a hung mount never piles up calls.
    /// </summary>
    public TimeSpan RecordTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets how long a record call may stay stuck before one replacement call is allowed. A call that never returns would
    /// otherwise keep the record unavailable until a restart; each stuck call is replaced at most once.
    /// </summary>
    public TimeSpan RecordStuckCeiling { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets how long one cycle waits for Data Protection to load the current key after its cache is expired. The framework
    /// refreshes in the background and serves its old ring meanwhile, so without this wait every replica would report not
    /// ready at once at each rotation.
    /// </summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the clock the wait between cycles runs on. Only that wait: key decisions use the wall clock, as Data Protection
    /// does. A test replaces it to see when the loop is between cycles.
    /// </summary>
    public TimeProvider Waits { get; init; } = TimeProvider.System;
}
