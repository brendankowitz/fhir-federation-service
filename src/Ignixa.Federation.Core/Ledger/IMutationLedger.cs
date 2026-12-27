namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The durable mutation ledger (vNext V4), store-agnostic. A3.1 defines only the claim and the read; the transitions,
/// and running both inside the placement unit of work under F+K, arrive with A3.2 onward.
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
    /// <summary>
    /// Persists <paramref name="intent"/> as a <c>Claimed</c> record with its operation identities, atomically, unless a
    /// record with the same L exists.
    /// </summary>
    /// <param name="intent">The admission to claim.</param>
    /// <param name="cancellationToken">Cancels the claim; nothing is persisted then.</param>
    /// <returns>
    /// <see langword="true"/> when the record was created; <see langword="false"/> when L already had a record, in which
    /// case nothing was written. The existing record is read with <see cref="ReadAsync"/>.
    /// </returns>
    /// <exception cref="Placement.PlacementUnavailableException">The store failed or the outcome is unknown.</exception>
    Task<bool> TryClaimAsync(LedgerIntent intent, CancellationToken cancellationToken);

    /// <summary>Reads and verifies the record for the ledger key L.</summary>
    /// <param name="ledgerKey">The ledger key L, 64 lowercase hex characters.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The verified record, or <see langword="null"/> when L has no record.</returns>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="Placement.PlacementUnavailableException">The store failed, or the stored record does not verify.</exception>
    Task<LedgerRecord?> ReadAsync(string ledgerKey, CancellationToken cancellationToken);
}
