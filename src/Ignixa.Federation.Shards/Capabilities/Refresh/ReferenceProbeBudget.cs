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
    /// <summary>The most rows one search is read for; a search with more is truncated, never followed further.</summary>
    public const int MaxRowsPerSearch = 64;

    /// <summary>The most codings one owner's code-pair search indexes before it is over budget.</summary>
    public const int MaxCodings = 256;

    /// <summary>The most response bytes one run reads; also the ceiling a single forward-chain resolution may read.</summary>
    public const long MaxBytes = 32L << 20;

    private const int MaxSends = 2048;
    private const int MaxRows = 4096;

    private int _sends;
    private long _bytes;
    private int _rows;

    /// <summary>
    /// Gets the elapsed ceiling of one run, which the run's own token enforces: about 117 ms per send at the send ceiling, as
    /// the run's probes send mostly one request at a time, and well within the refresher's ten-minute interval.
    /// </summary>
    public static TimeSpan MaxElapsed { get; } = TimeSpan.FromMinutes(4);

    /// <summary>Creates the budget of one run with the fixed aggregate ceilings.</summary>
    public static ReferenceProbeBudget ForOneRun() => new(MaxSends, MaxBytes, MaxRows);

    /// <summary>
    /// Whether <paramref name="exception"/> is this run running out: a ceiling exhausted anywhere in its chain, or an
    /// exchange cancelled once the run's elapsed token <paramref name="elapsed"/> has passed its deadline. Any other failure,
    /// such as a contract violation, stays itself even after the deadline. The caller decides first whether its own
    /// cancellation applies.
    /// </summary>
    public static bool IsExhaustion(Exception exception, CancellationToken elapsed)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is FetchBudgetExhaustedException || (current is OperationCanceledException && elapsed.IsCancellationRequested))
            {
                return true;
            }
        }

        return false;
    }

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
