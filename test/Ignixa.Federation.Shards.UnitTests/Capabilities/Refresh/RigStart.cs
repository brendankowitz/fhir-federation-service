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
}
