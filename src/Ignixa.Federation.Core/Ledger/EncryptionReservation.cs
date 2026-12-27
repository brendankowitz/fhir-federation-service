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
}

/// <summary>The definite outcome of one counter reservation. An uncertain outcome is never one of these: it throws.</summary>
public sealed record EncryptionReservation
{
    private EncryptionReservation(EncryptionReservationStatus status, long count)
    {
        Status = status;
        Count = count;
    }

    /// <summary>Gets the outcome when the key version has no counter.</summary>
    public static EncryptionReservation Missing { get; } = new(EncryptionReservationStatus.Missing, 0);

    /// <summary>Gets what happened.</summary>
    public EncryptionReservationStatus Status { get; }

    /// <summary>Gets the key version's reserved count after the call; 0 when <see cref="EncryptionReservationStatus.Missing"/>.</summary>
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
