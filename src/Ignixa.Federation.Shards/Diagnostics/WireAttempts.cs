using System.Diagnostics;

namespace Ignixa.Federation.Shards.Diagnostics;

/// <summary>
/// Records one shard call's attempts at the send boundary: each attempt handed to the HTTP handler counts once, with its
/// own outcome and its duration from its own send, so a GET retried after a 503 counts the 503 and the answer. A call none
/// of whose attempts was sent (an open circuit, a credential that could not be acquired, an oversized request, or a caller
/// or deadline that gave up first) counts once as unsent, by reason. Attempts of one call run one after another.
/// </summary>
/// <param name="shard">The configured alias.</param>
/// <param name="stage">The stage: <c>metadata</c>, <c>search</c> or <c>read</c>.</param>
internal sealed class WireAttempts(string shard, string stage)
{
    private long? _sending;
    private bool _anySent;

    /// <summary>Notes that an attempt is being sent now.</summary>
    public void Sending()
    {
        _sending = Stopwatch.GetTimestamp();
        _anySent = true;
    }

    /// <summary>Records the attempt in flight, if one was sent, with what it ended in.</summary>
    /// <param name="failure">What the attempt threw, or <see langword="null"/> when it was answered and read.</param>
    public void Attempted(Exception? failure)
    {
        if (_sending is { } sent)
        {
            _sending = null;
            ShardMetrics.RecordAttempt(shard, stage, sent, failure);
        }
    }

    /// <summary>Records the call as unsent if none of its attempts was sent.</summary>
    /// <param name="failure">What the call threw.</param>
    public void Finish(Exception? failure)
    {
        if (!_anySent)
        {
            ShardMetrics.RecordUnsent(shard, stage, failure);
        }
    }
}
