namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The durable mutation ledger (vNext V4), store-agnostic: the verified read by ledger key L. Claims are written only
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
/// Provider failure, persisted data that does not verify (a tampered envelope, facts that do not rebuild L), or an unknown
/// commit outcome throw <see cref="Placement.PlacementUnavailableException"/>, which callers must never read as absent.
/// </para>
/// </remarks>
public interface IMutationLedger
{
    /// <summary>Reads and verifies the record for the ledger key L.</summary>
    /// <param name="ledgerKey">The ledger key L, 64 lowercase hex characters.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The verified record, or <see langword="null"/> when L has no record.</returns>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="Placement.PlacementUnavailableException">
    /// The store failed, the stored record does not verify (including a stored update or delete row carrying more than
    /// one identity, which no claim can write), or the attempt that wrote it is not yet settled (sealed): an
    /// unsealed record is never returned.
    /// </exception>
    Task<LedgerRecord?> ReadAsync(string ledgerKey, CancellationToken cancellationToken);
}
