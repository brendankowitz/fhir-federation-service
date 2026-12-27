using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard's dispatch epoch: the per-shard counter a dispatch fence advances, so an authorization bound to an older
/// epoch on that shard is fenced. Epochs of different shards have no order.
/// </summary>
/// <remarks>
/// Constructing an epoch proves nothing; only the shard's persisted fence record makes one current. Comparison is
/// defined only within one shard: <see cref="CompareTo"/> and the comparison operators throw when given epochs of
/// different shards or a <see langword="null"/> epoch, rather than ordering them, so a fence decision taken from an
/// incomparable or missing epoch fails closed. Fence decisions must use them, not <see cref="Comparer{T}.Default"/>:
/// that comparer, and sorting, <c>Order</c> or <c>Max</c> built on it, orders <see langword="null"/> without calling
/// <see cref="CompareTo"/>.
/// </remarks>
public sealed record DispatchEpoch : IComparable<DispatchEpoch>
{
    /// <summary>Creates an epoch value.</summary>
    /// <param name="shard">The shard the epoch belongs to.</param>
    /// <param name="value">The epoch, from 1.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is below 1.</exception>
    public DispatchEpoch(ShardAlias shard, long value)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
        Shard = shard;
        Value = value;
    }

    /// <summary>Gets the shard the epoch belongs to.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets the epoch within <see cref="Shard"/>, from 1.</summary>
    public long Value { get; }

    /// <summary>Returns the epoch one above this one on the same shard.</summary>
    /// <returns>The next epoch.</returns>
    /// <exception cref="OverflowException">This epoch is <see cref="long.MaxValue"/>.</exception>
    public DispatchEpoch Next() => new(Shard, checked(Value + 1));

    /// <summary>Orders two epochs of the same shard.</summary>
    /// <param name="other">An epoch of the same shard.</param>
    /// <returns>The relative order of <see cref="Value"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="other"/> belongs to another shard.</exception>
    public int CompareTo(DispatchEpoch? other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.Shard == Shard
            ? Value.CompareTo(other.Value)
            : throw new ArgumentException("Epochs of another shard are incomparable.", nameof(other));
    }

    /// <summary>Whether <paramref name="left"/> is older than <paramref name="right"/> on the same shard.</summary>
    /// <exception cref="ArgumentNullException">An operand is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The operands belong to different shards.</exception>
    public static bool operator <(DispatchEpoch left, DispatchEpoch right) => Compare(left, right) < 0;

    /// <summary>Whether <paramref name="left"/> is older than or equal to <paramref name="right"/> on the same shard.</summary>
    /// <exception cref="ArgumentNullException">An operand is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The operands belong to different shards.</exception>
    public static bool operator <=(DispatchEpoch left, DispatchEpoch right) => Compare(left, right) <= 0;

    /// <summary>Whether <paramref name="left"/> is newer than <paramref name="right"/> on the same shard.</summary>
    /// <exception cref="ArgumentNullException">An operand is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The operands belong to different shards.</exception>
    public static bool operator >(DispatchEpoch left, DispatchEpoch right) => Compare(left, right) > 0;

    /// <summary>Whether <paramref name="left"/> is newer than or equal to <paramref name="right"/> on the same shard.</summary>
    /// <exception cref="ArgumentNullException">An operand is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The operands belong to different shards.</exception>
    public static bool operator >=(DispatchEpoch left, DispatchEpoch right) => Compare(left, right) >= 0;

    private static int Compare(DispatchEpoch left, DispatchEpoch right)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.CompareTo(right);
    }
}
