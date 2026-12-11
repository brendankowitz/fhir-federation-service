using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The aggregate ceilings of one reference certification run: backend sends and response bytes as the transport measures
/// them (every retry and continuation included), and the rows the probes read.
/// </summary>
/// <remarks>
/// Thread-safe. Exceeding a ceiling throws <see cref="FetchBudgetExhaustedException"/> from the transport's own meter hook, so
/// the send is not made or the body read stops; the run then refuses. Elapsed time is bounded separately by the run's token.
/// </remarks>
internal sealed class ReferenceProbeBudget(int maxSends, long maxBytes, int maxRows) : IShardTransferMeter
{
    private int _sends;
    private long _bytes;
    private int _rows;

    /// <summary>Gets the sends recorded so far; a run's calls are sequential, so a difference brackets one call's attempts.</summary>
    public int Sends => Volatile.Read(ref _sends);

    public void RecordSend(ShardId shard)
    {
        if (Interlocked.Increment(ref _sends) > maxSends)
        {
            throw new FetchBudgetExhaustedException(maxSends);
        }
    }

    public void RecordResponseBytes(ShardId shard, int count)
    {
        if (Interlocked.Add(ref _bytes, count) > maxBytes)
        {
            throw new FetchBudgetExhaustedException();
        }
    }

    /// <summary>Charges rows read by a probe.</summary>
    /// <param name="count">The rows on one page.</param>
    /// <exception cref="FetchBudgetExhaustedException">The run has read more rows than its ceiling.</exception>
    public void ChargeRows(int count)
    {
        if (Interlocked.Add(ref _rows, count) > maxRows)
        {
            throw new FetchBudgetExhaustedException();
        }
    }
}
