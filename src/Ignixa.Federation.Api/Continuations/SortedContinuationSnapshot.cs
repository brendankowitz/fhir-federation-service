using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The ordered primary-search templates of a sorted search and the continuation the sorted executor issued for them: the
/// whole input a sorted redemption needs (design spec §7.4).
/// </summary>
/// <remarks>
/// Construction admits only a continuation the plan could have produced, so the codec can store each owner relative to
/// its planned template. Whether the plan still matches the current registry and profiles is the executor's check on
/// redemption, and whether the owners are in registry order is the codec's, since both need the registry.
/// </remarks>
internal sealed class SortedContinuationSnapshot
{
    // The global v1 ceiling (§7.3), not a particular instance's current configured limit.
    private const int MaxPageSize = 100;

    /// <summary>Initializes a new instance of the <see cref="SortedContinuationSnapshot"/> class.</summary>
    /// <param name="streams">One primary-search template per participating shard, in planned order; copied.</param>
    /// <param name="continuation">The continuation the sorted executor issued for <paramref name="streams"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The page size exceeds 100, or <paramref name="continuation"/> is not one <paramref name="streams"/> could produce:
    /// the owners and planned shards differ, a template or replay searches another type, a replay differs from its
    /// template in anything but its count or asks for more than a page, or a GET stream holds a repost cursor. Messages
    /// never include input values.
    /// </exception>
    internal SortedContinuationSnapshot(IReadOnlyList<ShardSearchRequest> streams, SortedContinuation continuation)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(continuation);
        if (continuation.PageSize > MaxPageSize)
        {
            throw new ArgumentException("The page size must be from 1 to 100.", nameof(continuation));
        }

        ShardSearchRequest[] copy = [.. streams];
        if (copy.Any(stream => stream is null || stream.Type != continuation.Type))
        {
            throw new ArgumentException("Streams must search the continuation's type.", nameof(streams));
        }

        // Core admits at least one owner and each owner shard once, so equal counts also reject an empty plan. With one
        // planned stream per owner and as many streams as owners, the pigeonhole principle makes the planned shards
        // unique too, so no separate uniqueness check is needed.
        if (copy.Length != continuation.Streams.Count)
        {
            throw new ArgumentException("The continuation needs exactly one owner per planned stream.", nameof(continuation));
        }

        foreach (SortedStreamContinuation owner in continuation.Streams)
        {
            ShardSearchRequest? stream = Array.Find(copy, stream => stream.Shard == owner.Shard);
            if (stream is null || !Matches(stream, continuation.PageSize, owner))
            {
                throw new ArgumentException("The continuation does not match the planned streams.", nameof(continuation));
            }
        }

        Streams = Array.AsReadOnly(copy);
        Continuation = continuation;
    }

    /// <summary>Gets one primary-search template per participating shard, in planned order.</summary>
    internal IReadOnlyList<ShardSearchRequest> Streams { get; }

    /// <summary>Gets the continuation the sorted executor issued for <see cref="Streams"/>.</summary>
    internal SortedContinuation Continuation { get; }

    private static bool Matches(ShardSearchRequest stream, int pageSize, SortedStreamContinuation owner)
    {
        // Core already qualifies shard and type and requires a positive replay count. The executor's first request asks
        // for at most a page, and later inputs are cursors, so a replay never asks for more.
        if (owner.Search is { } replay)
        {
            return replay.Method == stream.Method && replay.PageSize <= pageSize && replay.Parameters.SequenceEqual(stream.Parameters);
        }

        // A POST stream can use either policy; the executor checks the current profile on redemption.
        return owner.Cursor is not { } cursor
            || stream.Method == ShardSearchMethod.PostSearch
            || cursor.Redemption == NextLinkRedemption.FollowGet;
    }
}
