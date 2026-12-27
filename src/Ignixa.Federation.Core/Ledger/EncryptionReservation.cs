namespace Ignixa.Federation.Core.Ledger;

/// <summary>What an <see cref="IEncryptionCounter"/> reservation did.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a valid outcome.")]
public enum EncryptionReservationStatus
{
    /// <summary>The block was reserved; <see cref="EncryptionReservation.Count"/> is the key version's new reserved count.</summary>
    Granted = 1,

    /// <summary>
    /// Nothing was reserved: the block would pass <see cref="ReplayFactSealing.Limit"/>. <see cref="EncryptionReservation.Count"/>
    /// is the key version's reserved count.
    /// </summary>
    LimitReached = 2,

    /// <summary>Nothing was reserved: the key version has no counter (it was never provisioned).</summary>
    Missing = 3,

    /// <summary>
    /// No block is handed out: the database acknowledges commits before they are durable (<c>DELAYED_DURABILITY = FORCED</c>),
    /// so a crash could lose a reservation already handed out (#141). It can follow a grant, when the batch's closing read
    /// finds the setting FORCED: that block may already be counted, and it must never be reclaimed or reused.
    /// <see cref="EncryptionReservation.Count"/> is 0, which is not the stored count.
    /// </summary>
    DurabilityForced = 4,
}

/// <summary>
/// The definite outcome of one counter reservation: a grant, or a definite refusal to hand out a block. A refusal says
/// nothing was handed out, not that nothing was counted (<see cref="EncryptionReservationStatus.DurabilityForced"/> can
/// follow a counted block). An uncertain outcome is never one of these: it throws.
/// </summary>
public sealed record EncryptionReservation
{
    private EncryptionReservation(EncryptionReservationStatus status, long count)
    {
        Status = status;
        Count = count;
    }

    /// <summary>Gets the outcome when the key version has no counter.</summary>
    public static EncryptionReservation Missing { get; } = new(EncryptionReservationStatus.Missing, 0);

    /// <summary>
    /// Gets the outcome when the database forces delayed durability: no block handed out, any block already counted never
    /// reclaimed, and a <see cref="Count"/> of 0 that is not the stored count.
    /// </summary>
    public static EncryptionReservation DurabilityForced { get; } = new(EncryptionReservationStatus.DurabilityForced, 0);

    /// <summary>Gets what happened.</summary>
    public EncryptionReservationStatus Status { get; }

    /// <summary>
    /// Gets the key version's reserved count after the call; 0 when <see cref="EncryptionReservationStatus.Missing"/> or
    /// <see cref="EncryptionReservationStatus.DurabilityForced"/>.
    /// </summary>
    public long Count { get; }

    /// <summary>A reservation that succeeded, leaving <paramref name="count"/> reserved.</summary>
    /// <param name="count">The new reserved count, 1 to <see cref="ReplayFactSealing.Limit"/>.</param>
    /// <returns>The outcome.</returns>
    public static EncryptionReservation Granted(long count) =>
        new(EncryptionReservationStatus.Granted, count is >= 1 and <= ReplayFactSealing.Limit ? count : throw new ArgumentOutOfRangeException(nameof(count)));

    /// <summary>A reservation refused at the limit, with <paramref name="count"/> already reserved.</summary>
    /// <param name="count">The reserved count, 0 to <see cref="ReplayFactSealing.Limit"/>.</param>
    /// <returns>The outcome.</returns>
    public static EncryptionReservation LimitReached(long count) =>
        new(EncryptionReservationStatus.LimitReached, count is >= 0 and <= ReplayFactSealing.Limit ? count : throw new ArgumentOutOfRangeException(nameof(count)));
}
