using System.Runtime.CompilerServices;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The one bound on every timeout the placement store takes: lock waits, evidence store calls and encryption-counter
/// refills. A timeout must be more than zero and at most <see cref="Max"/>.
/// </summary>
/// <remarks>
/// Checked at construction, never at first use: <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> and
/// <see cref="Task.WaitAsync(TimeSpan)"/> throw for a value above about 49.7 days, which would surface mid-request as an
/// <see cref="ArgumentOutOfRangeException"/> instead of the payload-free 503. Every new timeout uses this check.
/// </remarks>
public static class PlacementTimeouts
{
    /// <summary>Gets the longest timeout the placement store accepts: ten minutes.</summary>
    public static TimeSpan Max { get; } = TimeSpan.FromMinutes(10);

    /// <summary>Returns <paramref name="timeout"/> when it is within the bound.</summary>
    /// <param name="timeout">The timeout.</param>
    /// <param name="paramName">The parameter it came from.</param>
    /// <returns><paramref name="timeout"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, or is longer than <see cref="Max"/>.</exception>
    public static TimeSpan Require(TimeSpan timeout, [CallerArgumentExpression(nameof(timeout))] string? paramName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, Max, paramName);
        return timeout;
    }
}
