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
/// Caller order, inside one placement unit of work: gate, decision, append, COMMIT, act. Evidence for every change is
/// durable before the single SQL commit, and nothing is dispatched until that commit is confirmed. A failed or
/// uncertain append dooms the unit: the caller rolls back and fails the write with 503 before any dispatch, and never
/// chooses another owner.
/// </para>
/// <para>
/// When the store reports the sequence already exists (a create-only conflict, 412), an implementation reads the
/// existing record and adopts it only if it is the identical decision: same stream, key, sequence, predecessor,
/// transition, full target, activation and facts. For the ledger stream the fingerprint, caller-scope hash and
/// interaction kind must also be identical; a missing or different one never adopts. An adopted append returns the
/// existing record's receipt. Adoption proves durability only, not that SQL committed or that a resend is permitted.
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
