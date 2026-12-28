namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// Appends evidence records to the independent, immutable evidence store.
/// </summary>
/// <remarks>
/// <para>
/// All appends are durable, create-only (If-None-Match: *) under <c>attempts/{attemptId:D}/</c>. On conflict
/// verify primary bytes, canonical path and SHA-256. Adopt only within that attempt; never overwrite or adopt
/// another attempt at the same logical position. Invalid or unavailable evidence fails closed with
/// <see cref="Placement.PlacementUnavailableException"/>, never as absence. Cancellation proves no absence.
/// </para>
/// <para>
/// For catalog and ledger state held in a <see cref="Placement.IPlacementUnitOfWork"/>, the order is gate, decision,
/// durable members and manifest, SQL commit, verified seal, then act. <see cref="Placement.IPlacementUnitOfWork.CommitAsync"/> owns the append
/// and the commit: it freezes the unit, appends the unit's evidence through this writer in dependency order, and only
/// then commits. Evidence for every change is durable before the single SQL commit, and nothing is dispatched until
/// that commit is confirmed and sealed. A caller never appends a unit-owned decision itself; it passes drafts to
/// <see cref="Placement.IPlacementUnitOfWork.CommitAsync"/>. Except for the audit receipt described below, the unit
/// fills omitted derived facts and validates supplied facts against the frozen changes before the first append.
/// The unit checks the caller's required create or delete proof reference for <c>Committed</c> or
/// <c>Retired</c>, sanitized outcome and attributed ledger receipt for
/// <c>Completed</c>, and sanitized outcome and attributable proof reference for <c>Resolved</c>. The record carries
/// the current writing activation. Each proof reference and attributed ledger receipt must carry its origin
/// activation, either the current activation or a predecessor in its verified activation lineage. The unit also
/// checks that the frozen <see cref="EvidenceTransitions.Claimed"/> draft's <c>claimFactsHash</c> equals the frozen
/// <see cref="EvidenceTransitions.ClaimFacts"/> draft's <see cref="ProtectedPayload.ComputePayloadHash"/>.
/// Missing or mismatched required caller evidence or conflicting derived values doom the unit with
/// <see cref="ArgumentException"/>. All such errors are rejected before this writer is called except a conflict
/// with the audit receipt bound into an attestation-backed <c>Resolved</c>. The unit checks the proof reference
/// against the audit record's ledger key and ledger-stream sequence before the first append, but compares any
/// caller-supplied receipt with the returned receipt only after this writer appends or adopts the audit record.
/// On a receipt conflict, the unit rolls back without appending <c>Resolved</c> or sending COMMIT.
/// </para>
/// <para>
/// The unit binds each record's predecessor hash to the durable receipt this writer returned for its predecessor
/// and records every receipt in the same SQL transaction. A failed or uncertain precommit append dooms the unit:
/// roll back and throw <see cref="Placement.PlacementUnavailableException"/>. Failed sealing after COMMIT leaves
/// the original pending obligation for settlement. Neither failure authorizes a send or a change of owner.
/// </para>
/// <para>
/// When the store reports the attempt path already exists (a create-only conflict, 412), an implementation reads the
/// existing record and adopts it only if it is the same decision: same stream, key, sequence, predecessor, transition,
/// full target and writing activation, the same unit binding, and equal decoded, allowlisted semantic facts
/// including any proof origin. The writer never adopts or fills in a record missing a required fact. Adoption does not
/// require equal <see cref="EvidenceRecord.Utc"/> or equal raw fact strings, so a retry whose timestamp differs is
/// still the same decision; a <see cref="EvidenceTransitions.ClaimFacts"/> payload must be byte-identical (see below).
/// For the ledger stream the keyed fingerprint, the caller-scope HMAC under
/// <c>Ignixa.Federation/callerScope/v1</c>, the keyed grant digest under <c>Ignixa.Federation/grant/v1</c> and the
/// interaction kind must also be identical; a missing or different one never adopts. Adoption keeps the original
/// UTC and bytes and returns the existing record's receipt, not the candidate's. It proves durability only, not that
/// SQL committed or that a resend is permitted. Because the adopted record's time can differ from the candidate's, its
/// content hash can too, so a successor's predecessor hash is never fixed before its predecessor is durable: the next
/// record names the returned receipt's content hash, which a placement unit binds at commit.
/// </para>
/// <para>
/// A ledger <see cref="EvidenceTransitions.ClaimFacts"/> record's payload is ciphertext sealed once, before the freeze;
/// every retry within the attempt writes those frozen bytes, and resealing requires a new attempt. In addition to every
/// condition of the general adoption rule above, the payload adopts only when
/// <see cref="ProtectedPayload.CanAdoptClaimFacts"/> permits it: the stored payload must equal the candidate (the same
/// segments, key versions and byte-identical ciphertext) and the SHA-256 (lowercase hex) of the stored canonical
/// payload must equal the expected hash. Otherwise the conflict is refused; differing ciphertexts never adopt, whatever they decrypt to, and
/// adoption decrypts nothing. The writer receives only the record, so it takes the expected hash from the candidate it
/// is appending, <c>record.Payload.ComputePayloadHash()</c>. The candidate is the frozen
/// <see cref="EvidenceTransitions.ClaimFacts"/> draft, so that hash equals the frozen
/// <see cref="EvidenceTransitions.Claimed"/> draft's <c>claimFactsHash</c>, which the unit checked before the first
/// append. It is never computed from the stored blob and never read from a stored <c>Claimed</c> record, which a crash
/// between the two appends may leave unwritten. A resealed candidate therefore never adopts a frozen blob, and a stored
/// blob from a resealed draft never adopts. A resealed candidate that is created would break the binding to
/// <c>Claimed</c>, which is why resealing within an attempt is forbidden; replay refuses that mismatch. The writer
/// keeps the stored bytes and receipt and never re-encrypts.
/// </para>
/// <para>
/// Every method returns its task promptly and never blocks before its first await: no synchronous I/O, lock wait or
/// retry delay before the task is returned. Callers bound each call by its task (<see cref="Task.WaitAsync(CancellationToken)"/>
/// under a deadline), so they can abandon a call that ignores cancellation; a call that blocks before returning its task is
/// outside that bound, and while SQL locks are held it would hold them. Work that may block runs after the first await.
/// </para>
/// </remarks>
public interface IEvidenceWriter
{
    /// <summary>Durably appends one record.</summary>
    /// <param name="record">The record to append.</param>
    /// <param name="cancellationToken">Cancels the append. Cancellation is not proof that nothing was written.</param>
    /// <returns>The receipt of the durable record.</returns>
    /// <exception cref="Placement.PlacementUnavailableException">
    /// The append failed or its outcome is uncertain, or a different record already holds this attempt path.
    /// </exception>
    Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes manifest.json before COMMIT. Adoption requires identical attempt, activation, binding, ordered
    /// members and predecessors, affected keys and dependencies. Return the actual durable receipt.
    /// </summary>
    Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the complete primary manifest by attempt, even when the SQL receipt is missing. Verify path and
    /// bytes; compare the returned receipt to any surviving SQL or sealed binding before use. Only definitive
    /// primary absence returns null. Unreadable, invalid or unavailable manifests throw
    /// <see cref="Placement.PlacementUnavailableException"/>. Neither null nor failure proves rollback.
    /// </summary>
    Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default);

    /// <summary>Reads canonical bytes, verifies hash, attempt and logical position against the receipt, and decodes facts.</summary>
    Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default);

    /// <summary>
    /// After confirmed COMMIT only, creates seal.json or adopts an identical activation, attempt, manifest
    /// name/hash, range and ordered mutation map. Returns the verified durable seal receipt.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Precondition: the caller has already read <paramref name="seal"/>'s manifest back from the store and verified it.
    /// Commit reads the manifest back before sending COMMIT, and settlement reads and verifies it before it seals.
    /// </para>
    /// <para>
    /// The writer does not re-read the manifest, so a seal for a manifest that is missing or different is the caller's
    /// fault, not something this method detects. The precondition is enough because a <see cref="CommitSeal"/> cannot
    /// exist unless its manifest receipt is the hash of its manifest, and the store's WORM immutability keeps the manifest
    /// from changing afterwards.
    /// </para>
    /// </remarks>
    Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies seal.json and its manifest and mapping. Only definitive primary absence returns null;
    /// invalid or unavailable evidence throws <see cref="Placement.PlacementUnavailableException"/>.
    /// Settlement must additionally compare the receipt and allocation with surviving canonical SQL.
    /// </summary>
    Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default);
}
