namespace Ignixa.Federation.Api.Continuations;

/// <summary>How often the shared key ring cycle runs (design §7.4.1); tests replace it to avoid waiting.</summary>
/// <param name="Check">The interval while the ring has a usable key.</param>
/// <param name="Retry">The interval while it has none.</param>
internal sealed record ContinuationKeyRingTiming(TimeSpan Check, TimeSpan Retry)
{
    /// <summary>Gets the stock timing: every 60 seconds with a usable key, every 2 seconds without.</summary>
    public static ContinuationKeyRingTiming Default { get; } = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2));
}
