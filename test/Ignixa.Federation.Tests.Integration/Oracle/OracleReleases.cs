using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Releases what a container-oracle run owns: every release is attempted, in order, whatever an earlier one did, and a
/// release failure is reported with the failure that caused the release (first), never instead of it.
/// </summary>
internal static class OracleReleases
{
    /// <param name="cause">The failure that made the caller release early, or null for an ordinary disposal.</param>
    /// <exception cref="AggregateException">
    /// A release failed: the cause, when there is one, then every release failure. With a cause and no release failure this
    /// returns, and the caller rethrows its own failure.
    /// </exception>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Every release failure is collected and rethrown with the cause.")]
    public static async Task ReleaseAllAsync(Exception? cause, params Func<ValueTask>[] releases)
    {
        var failures = new List<Exception>();
        foreach (Func<ValueTask> release in releases)
        {
            try
            {
                await release();
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        Report(cause, failures);
    }

    /// <summary>The synchronous form, for <see cref="IDisposable.Dispose"/> and constructors.</summary>
    /// <exception cref="AggregateException">As for <see cref="ReleaseAllAsync"/>.</exception>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Every release failure is collected and rethrown with the cause.")]
    public static void ReleaseAll(Exception? cause, params Action[] releases)
    {
        var failures = new List<Exception>();
        foreach (Action release in releases)
        {
            try
            {
                release();
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        Report(cause, failures);
    }

    private static void Report(Exception? cause, List<Exception> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }

        throw cause is null
            ? new AggregateException("Releasing the run's resources failed.", failures)
            : new AggregateException("The run failed, and then releasing its resources failed.", [cause, .. failures]);
    }
}
