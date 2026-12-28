using System.Runtime.CompilerServices;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The one bound on the placement store's lock, evidence and refill timeouts: a unit's lock wait, its and the ledger's
/// evidence store calls, and an encryption-counter refill. Each must be more than zero and at most <see cref="Max"/>. The
/// migration runner's lock timeouts (<c>PlacementMigrationOptions</c>) are not among them and keep their own bound.
/// </summary>
/// <remarks>
/// Checked at construction, never at first use: <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> and
/// <see cref="Task.WaitAsync(TimeSpan)"/> throw for a value above about 49.7 days, which would surface mid-request as an
/// <see cref="ArgumentOutOfRangeException"/> instead of the payload-free 503. A new lock, evidence or refill timeout uses
/// this check.
/// </remarks>
public static class PlacementTimeouts
{
    /// <summary>Gets the longest lock, evidence or refill timeout the placement store accepts: ten minutes.</summary>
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
