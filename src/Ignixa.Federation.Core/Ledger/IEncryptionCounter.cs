namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The durable per-key-version count of replay-fact encryptions (key custody §2): every encryption is counted before it
/// happens, in a reservation committed on its own, so a nonce use is counted even when the transaction that would have
/// stored its ciphertext rolls back. Only <see cref="ReplayFactSealing"/> calls it.
/// </summary>
/// <remarks>
/// A reservation is atomic across hosts and never takes the count past <see cref="ReplayFactSealing.Limit"/>; the count
/// never decreases. It runs outside every placement unit and lock. An outcome it cannot confirm (a timeout, a lost reply)
/// throws: the caller treats the block as used and never hands it out.
/// <para>
/// <see cref="ReserveAsync"/> returns its task promptly and never blocks before its first await: no synchronous I/O, lock
/// wait or retry delay before the task is returned. The refill bounds a reservation by its deadline, which runs from
/// before the call; a call that blocks before returning its task is outside what the deadline can abandon, and a grant it
/// completes after the deadline is refused (the block stays counted and nothing is credited).
/// </para>
/// </remarks>
public interface IEncryptionCounter
{
    /// <summary>Reserves <paramref name="count"/> encryptions under <paramref name="keyVersion"/>.</summary>
    /// <param name="keyVersion">The positive key version.</param>
    /// <param name="count">The positive block size.</param>
    /// <param name="cancellationToken">Cancels the call; a cancelled reservation may still have been counted.</param>
    /// <returns>The definite outcome.</returns>
    /// <exception cref="Placement.PlacementUnavailableException">The store failed or the outcome is unknown.</exception>
    Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken);
}
