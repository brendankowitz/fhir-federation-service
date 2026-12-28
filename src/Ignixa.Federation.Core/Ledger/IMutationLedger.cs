namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The durable mutation ledger (vNext V4), store-agnostic: the verified read of a ledger frame's record. Claims are written only
/// inside a placement unit of work under F+K and sealed with it, through the provider's enlisted claim; there is no
/// standalone claim, which would commit outside any unit, lock or seal.
/// </summary>
/// <remarks>
/// <para>
/// A record is keyed by the ledger lookup L and holds its state, its pinned target, its admission ID, its replay facts
/// (persisted only sealed, through an <see cref="IReplayFactProtector"/>) and one operation identity key per exact
/// identity. No raw <c>Idempotency-Key</c>, caller, resource id or body is persisted.
/// </para>
/// <para>
/// The read takes the ledger frame's inputs, never L: the store derives L and the frame's ledger lock from them with its
/// own configured federation and key protector, as a claim does, so a read can wait on that lock for a claim in flight.
/// The read never decides an admission: that lookup happens inside the claim's unit, under F and K.
/// </para>
/// <para>
/// Provider failure, persisted data that does not verify (a tampered envelope, facts that do not rebuild L), or an unknown
/// commit outcome throw <see cref="Placement.PlacementUnavailableException"/>, which callers must never read as absent.
/// </para>
/// </remarks>
public interface IMutationLedger
{
    /// <summary>Reads and verifies the record of the ledger frame named by its inputs.</summary>
    /// <param name="stableCaller">The nonempty stable caller identity.</param>
    /// <param name="interactionKind">The nonempty interaction kind.</param>
    /// <param name="idempotencyToken">The idempotency token (<see cref="Placement.IPlacementKeyProtector.ProtectIdempotencyKey"/>), 64 lowercase hex characters.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The verified record, or <see langword="null"/> when the frame's L has no record.</returns>
    /// <remarks>
    /// The read waits for a claim of the same frame still in flight (it shares that claim's ledger lock), so it returns
    /// the record, or 503 while the claim's attempt is unsettled, never <see langword="null"/> for an operation in flight.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A text input is empty or not valid UTF-8, or <paramref name="idempotencyToken"/> is not a token.</exception>
    /// <exception cref="Placement.PlacementUnavailableException">
    /// The store failed or its lock wait timed out, the stored record does not verify (including a stored update or delete
    /// row carrying more than one identity, which no claim can write), or the attempt that wrote it is not yet settled
    /// (sealed): an unsealed record is never returned.
    /// </exception>
    Task<LedgerRecord?> ReadAsync(string stableCaller, string interactionKind, string idempotencyToken, CancellationToken cancellationToken);
}
