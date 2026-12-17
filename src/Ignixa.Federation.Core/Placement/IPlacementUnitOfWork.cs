using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One catalog transaction that several <see cref="IPlacementCatalog"/> calls share, so a claim, a re-read and a
/// reservation commit or roll back together, after their evidence is durable.
/// </summary>
/// <remarks>
/// <para>
/// Created by <see cref="IPlacementCatalog.BeginAsync"/>, which takes the exclusive control-row lock and verifies the
/// provider's bound activation and database under it, inside the unit's transaction, before returning the unit; the
/// lock is held until the transaction ends (see the Activation remarks on <see cref="IPlacementCatalog"/>). A mismatch
/// or missing value fails closed with <see cref="PlacementUnavailableException"/> and yields no unit. Every call that
/// receives the unit borrows the same connection and transaction and never commits or disposes it. Reads inside the
/// unit see its own provisional changes.
/// </para>
/// <para>
/// Everything derived inside the unit is private to it until <see cref="CommitAsync"/> succeeds: mutation results,
/// read results, routing decisions and conflicts. No success is published before then. A conflict that arose after
/// the unit's first mutation call can come from the unit's own provisional rows, so after a rollback or failure the
/// caller publishes a <c>409</c> or <c>410</c> only for a conflict decided from committed rows, and otherwise re-checks
/// in a fresh gated transaction or returns <c>503</c> (see the Units remarks on <see cref="IPlacementCatalog"/>).
/// </para>
/// <para>
/// <see cref="CommitAsync"/> is the only place a unit's evidence is appended and its transaction committed, always in
/// this order: freeze the unit, validate the evidence against the unit's effective changes, durably append it through
/// the provider's <see cref="IEvidenceWriter"/> in the order given while binding each record to its predecessor's
/// durable receipt, record the receipts in the transaction, then send COMMIT. So evidence for every change is durable
/// before the change itself is, and nothing the unit did is visible outside it while evidence is missing.
/// </para>
/// <para>
/// <b>Commit phases.</b> Before COMMIT is sent, every failure, including cancellation, invalid evidence, a broken
/// chain and a failed or uncertain append, is cleaned up by rolling back without ever sending COMMIT. The rollback does
/// not observe the caller's token, so a cancelled caller never leaves the transaction open. The unit is then known not
/// to have committed. After COMMIT is sent, an outcome that is not confirmed is unknown, not a rollback. Recovery
/// reads the original ledger key and its receipts in a fresh gated transaction and never dispatches from the failed
/// attempt.
/// </para>
/// <para>
/// Disposing rolls back a transaction known not to have committed: one on which <see cref="CommitAsync"/> was never
/// called, or a doomed one. A <see cref="CommitAsync"/> that failed before sending COMMIT has already rolled back, so
/// disposal only releases the connection. After an unconfirmed COMMIT, disposal releases the connection and establishes
/// nothing about the outcome. <see cref="PlacementUnavailableException"/> is payload-free, so a caller cannot tell the
/// two failed-commit phases apart and treats either as possibly committed: it does not dispatch and recovers as above.
/// </para>
/// <para>
/// The unit has a single sequential caller: no concurrent use, no nesting, no ambient enlistment, and no network calls
/// to shards while it is open. A failed operation dooms the unit; later operations and commit are rejected.
/// </para>
/// </remarks>
public interface IPlacementUnitOfWork : IAsyncDisposable
{
    /// <summary>Gets the activation this unit's transaction verified; every record it commits must carry it.</summary>
    /// <remarks>
    /// The provider's externally configured expectation, never read from the store and never <see cref="Guid.Empty"/>.
    /// It is the <see cref="EvidenceRecord.ActivationId"/> of each record passed to <see cref="CommitAsync"/>.
    /// </remarks>
    Guid ActivationId { get; }

    /// <summary>
    /// Freezes the unit, validates and durably appends <paramref name="evidence"/>, records the receipts, then commits
    /// the transaction. A unit commits at most once.
    /// </summary>
    /// <param name="evidence">
    /// Exactly one record for each effective change the unit made, and nothing else, in dependency order: a record
    /// follows any record it depends on, including its chain predecessor. The caller supplies each record's content and
    /// its chain position (stream, key and sequence); the unit owns the <see cref="EvidenceRecord.PrevHash"/> value and
    /// is the authority for each record's required replay facts.
    /// The list is copied when the call starts, so later changes to it have no effect.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the commit. Before COMMIT is sent, cancellation rolls back and surfaces as
    /// <see cref="PlacementUnavailableException"/>; it never cancels that rollback. After COMMIT is sent, cancellation
    /// is not proof of rollback.
    /// </param>
    /// <returns>A task that completes once every record, every receipt and then the commit are durable.</returns>
    /// <remarks>
    /// <para>
    /// <b>Freeze.</b> From the moment the call starts, the unit rejects every further operation and its set of
    /// effective changes is fixed. An effective change is a row the unit inserted or changed: a winning claim, a
    /// reservation, each transition, and each change made through the unit by another provider that shares it, such
    /// as the ledger. A claim that returned an existing assignment is not one.
    /// </para>
    /// <para>
    /// <b>Validate.</b> Before any append, the copied list is matched one to one against the frozen changes: each
    /// change has exactly one record, and each record matches its change in stream, key, sequence, transition and
    /// target, and carries <see cref="ActivationId"/>. A header match is not enough, so the facts are checked too
    /// (below). A missing, extra, duplicate or mismatched record is rejected, so a mixed unit cannot commit a
    /// reservation while submitting only its ledger record. The list is empty only for a unit with no effective change.
    /// </para>
    /// <para>
    /// <b>Facts.</b> The unit, not the caller, is the authority for each record's required replay facts. Before any
    /// append it derives them from the frozen change itself: <c>unitBinding</c>, the unit's stable binding, on every
    /// record; the placement key a claim assigned; the identity and reservation owner of a reservation, and the
    /// original owner a later transition keeps; and the nonempty <c>fingerprint</c>, <c>callerScopeHash</c> and
    /// <c>interactionKind</c> of a ledger change. The full set per transition is listed in
    /// <c>docs/vnext/write-placement.md</c>. The record the unit encodes carries every derived fact with exactly the
    /// derived value, compared ordinally (for a protected fact, its decoded value). A provider may get there by
    /// validating the supplied facts, where a missing or differing required fact is rejected, or by overwriting them
    /// from the change; even then a supplied value that differs is rejected, never silently replaced. Any other fact
    /// must be in the codec's allowlist for the record's stream and transition and must not contradict the change. So
    /// SQL never commits one reservation owner while the immutable evidence names another.
    /// </para>
    /// <para>
    /// <b>Chain.</b> For each record, in order, the unit finds its predecessor's actual durable receipt: the receipt
    /// returned for an earlier record in this call, whether appended or adopted, or else the receipt recorded for that
    /// key and the previous sequence, read under the unit's lock. At sequence 1 the key must have no recorded receipt.
    /// The unit then reconstructs the record with <see cref="EvidenceRecord.PrevHash"/> set to that receipt's
    /// <see cref="EvidenceReceipt.ContentHash"/>, which reruns the record's validation, and only then encodes and appends
    /// it. A predecessor fixed before its own append cannot be trusted, because an adopted record keeps its original
    /// bytes and time, so its hash can differ from the candidate's. A missing predecessor, a sequence that does not
    /// follow it, or a receipt whose blob name does not match its record's position is a broken chain: the unit rolls
    /// back without sending COMMIT rather than commit it.
    /// </para>
    /// <para>
    /// <b>Receipts.</b> Each returned receipt, its blob name and content hash, is written in the unit's transaction,
    /// so the receipts commit with the rows or not at all. COMMIT is sent only after every record is durable and every
    /// receipt is recorded. Records already appended stay durable even if the unit rolls back; they prove a decision,
    /// never a commit.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="evidence"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="evidence"/> holds a <see langword="null"/> record or one whose
    /// <see cref="EvidenceRecord.ActivationId"/> is not <see cref="ActivationId"/>, or does not match the frozen
    /// effective changes one to one; or a record's required replay facts are missing or differ from the values derived
    /// from its change, or it carries a fact outside the allowlist or one that contradicts the change. Rejected before
    /// any append; the unit rolls back without sending COMMIT and is doomed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The unit was already committed, disposed or doomed. The rejected call initiates no further commit, but proves
    /// nothing about any earlier <see cref="CommitAsync"/>: if that call's outcome is uncertain, the caller still must
    /// not dispatch and must re-read its original ledger key.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// Before COMMIT was sent: the call was cancelled, an append failed or was uncertain, the chain was broken, a
    /// receipt could not be recorded or the provider failed, and the unit rolled back without committing. Or COMMIT was
    /// sent and its outcome was not confirmed, which is unknown rather than a rollback. The caller cannot tell these
    /// apart; in every case it must not dispatch from this attempt and recovers by reading its original ledger key and
    /// receipts in a fresh gated transaction.
    /// </exception>
    Task CommitAsync(IReadOnlyList<EvidenceRecord> evidence, CancellationToken cancellationToken = default);
}