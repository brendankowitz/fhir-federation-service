using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Shards.Capabilities.Refresh;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// What every rig that starts a refresh loop shares: when its first sweep counts as published, and how a start that fails
/// gives back what it started. A rig owns everything it starts until its start returns it; a start that throws, for any
/// reason (a shard publishing a failure, the refresh loop ending, a bound, or cancellation), disposes the rig first.
/// </summary>
internal static class RigStart
{
    /// <summary>
    /// Whether every shard's first fetch is published: as evidence, or also as a failure when <paramref name="failuresCount"/>.
    /// A start that cannot succeed fails at once rather than at the end of a bound.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The refresh loop <paramref name="run"/> has ended, or a shard published a failure that does not count.
    /// </exception>
    public static bool Published(ShardCapabilityRefresher refresher, Task? run, bool failuresCount)
    {
        if (run is { IsCompleted: true })
        {
            throw new InvalidOperationException("The refresh loop ended before every shard's first fetch was published.", run.Exception?.GetBaseException());
        }

        foreach ((Core.Shards.ShardId shard, ShardCapabilityEntry entry) in refresher.Current.Shards)
        {
            if (!failuresCount && entry is { Evidence: null, Failure: { } failure })
            {
                throw new InvalidOperationException($"Shard '{shard.Value}' published a capability failure ({failure}) instead of evidence.");
            }
        }

        return refresher.Current.Shards.Values.All(entry => entry.Evidence is not null || (failuresCount && entry.Failure is not null));
    }

    /// <summary>
    /// Disposes <paramref name="rig"/> after its start failed with <paramref name="startup"/>; the caller then rethrows that
    /// failure. A disposal that fails too is reported with it, never instead of it.
    /// </summary>
    /// <exception cref="AggregateException">The disposal failed: both failures.</exception>
    public static async Task DisposeAfterFailedStartAsync(IAsyncDisposable rig, Exception startup)
    {
        try
        {
            await rig.DisposeAsync();
        }
        catch (Exception disposal)
        {
            throw new AggregateException("The rig failed to start, and then to dispose.", startup, disposal);
        }
    }

    /// <summary>
    /// Releases what a constructor or factory acquired before its setup failed with <paramref name="setup"/>; the caller then
    /// rethrows that failure. Each of <paramref name="acquired"/> is released in the order given, newest first: an
    /// <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/> is disposed, a <see cref="DirectoryInfo"/> is deleted with
    /// its contents, and <see langword="null"/> (not acquired yet) is skipped. Every release is attempted; a release that
    /// fails is reported with the setup's failure, never instead of it.
    /// </summary>
    /// <exception cref="AggregateException">A release failed: the setup's failure and every release's.</exception>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every release failure is collected and rethrown with the setup's failure.")]
    public static void ReleaseAfterFailedSetup(Exception setup, params object?[] acquired)
    {
        List<Exception> failures = [setup];
        foreach (object? resource in acquired)
        {
            try
            {
                switch (resource)
                {
                    case null:
                        break;
                    case IAsyncDisposable disposable:
                        // A constructor cannot await, so this thread blocks until the disposal completes. The disposal runs on
                        // the thread pool, where no synchronization context is current, so a disposal that suspends never needs
                        // this blocked thread to resume, whatever context the caller has.
                        Task.Run(() => disposable.DisposeAsync().AsTask()).GetAwaiter().GetResult();
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                    case DirectoryInfo directory:
                        directory.Delete(recursive: true);
                        break;
                    default:
                        throw new ArgumentException($"A {resource.GetType().Name} cannot be released.", nameof(acquired));
                }
            }
            catch (Exception release)
            {
                failures.Add(release);
            }
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("The rig failed to set up, and then to release what it had acquired.", failures);
        }
    }
}
