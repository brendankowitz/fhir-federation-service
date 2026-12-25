namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// Appends evidence records to the independent, immutable evidence store.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AppendAsync"/> completes only after the record is durably committed; a returned receipt is proof of
/// durability. Appends are create-only: a record at an existing (stream, key, sequence) is never overwritten.
/// </para>
/// <para>
/// For catalog and ledger state held in a <see cref="Placement.IPlacementUnitOfWork"/>, the order is gate, decision,
/// durable append, SQL commit, then act, and <see cref="Placement.IPlacementUnitOfWork.CommitAsync"/> owns the append
/// and the commit: it freezes the unit, appends the unit's evidence through this writer in dependency order, and only
/// then commits. Evidence for every change is durable before the single SQL commit, and nothing is dispatched until
/// that commit is confirmed. A caller never appends a unit-owned decision itself; it passes the records to
/// <see cref="Placement.IPlacementUnitOfWork.CommitAsync"/>. Except for the audit receipt described below, the unit
/// fills omitted derived facts and validates supplied facts against the frozen changes before the first append.
/// The unit checks the caller's required create or delete proof reference for <c>Committed</c> or
/// <c>Retired</c>, sanitized outcome and attributed ledger receipt for
/// <c>Completed</c>, and sanitized outcome and attributable proof reference for <c>Resolved</c>. The record carries
/// the current writing activation. Each proof reference and attributed ledger receipt must carry its origin
/// activation, either the current activation or a predecessor in its verified activation lineage.
/// Missing or mismatched required caller evidence or conflicting derived values doom the unit with
/// <see cref="ArgumentException"/>. All such errors are rejected before this writer is called except a conflict
/// with the audit receipt bound into an attestation-backed <c>Resolved</c>. The unit checks the proof reference
/// against the audit record's ledger key and ledger-stream sequence before the first append, but compares any
/// caller-supplied receipt with the returned receipt only after this writer appends or adopts the audit record.
/// On a receipt conflict, the unit rolls back without appending <c>Resolved</c> or sending COMMIT.
/// </para>
/// <para>
/// The unit binds each record's predecessor hash to the durable receipt this writer returned for its predecessor
/// and records every receipt in the same SQL transaction. A failed or uncertain append dooms the unit: the commit
/// rolls back and throws <see cref="Placement.PlacementUnavailableException"/>, the write fails with 503 before any
/// dispatch, and no other owner is chosen.
/// </para>
/// <para>
/// When the store reports the sequence already exists (a create-only conflict, 412), an implementation reads the
/// existing record and adopts it only if it is the same decision: same stream, key, sequence, predecessor, transition,
/// full target and writing activation, the same unit binding, and equal decoded, allowlisted semantic facts
/// including any proof origin. The writer never adopts or fills in a record missing a required fact. Adoption does not
/// require equal <see cref="EvidenceRecord.Utc"/> or equal raw fact strings, so a retry whose timestamp or randomized
/// ciphertext differs is still the same decision. For the ledger stream the fingerprint, caller-scope hash and
/// interaction kind must also be identical; a missing or different one never adopts. Adoption keeps the original
/// UTC and bytes and returns the existing record's receipt, not the candidate's. It proves durability only, not that
/// SQL committed or that a resend is permitted. Because the adopted record's time can differ from the candidate's, its
/// content hash can too, so a successor's predecessor hash is never fixed before its predecessor is durable: the next
/// record names the returned receipt's content hash, which a placement unit binds at commit.
/// </para>
/// </remarks>
public interface IEvidenceWriter
{
    /// <summary>Durably appends one record.</summary>
    /// <param name="record">The record to append.</param>
    /// <param name="cancellationToken">Cancels the append. Cancellation is not proof that nothing was written.</param>
    /// <returns>The receipt of the durable record.</returns>
    /// <exception cref="Placement.PlacementUnavailableException">
    /// The append failed or its outcome is uncertain, or a different record already holds the sequence.
    /// </exception>
    Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default);
}
