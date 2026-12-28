using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One catalog transaction that several <see cref="IPlacementCatalog"/> calls share, so a claim, a re-read and a
/// reservation commit or roll back together, after their evidence is durable.
/// </summary>
/// <remarks>
/// <para>
/// Created by <c>IPlacementCatalog.BeginAsync</c>, which takes shared activation fence F and verifies the
/// provider's bound activation and database under it, inside the unit's transaction, before returning the unit; the
/// lock is held until the transaction ends (see the Activation remarks on <see cref="IPlacementCatalog"/>). A mismatch
/// or missing value fails closed with <see cref="PlacementUnavailableException"/> and yields no unit. Every call that
/// receives the unit borrows the same connection and transaction and never commits or disposes it. Reads inside the
/// unit see its own provisional changes. Follow F → M → E → K → C as specified by <see cref="IPlacementCatalog"/>, where
/// M and E are taken only when the unit declares <see cref="Stages"/>:
/// latest committed after the declared <see cref="Locks"/>, restart stale snapshots, and end the whole transaction
/// before settlement or widening, as <see cref="PlacementUnitRunner"/> does. Bound Blob I/O and abort SQL on timeout.
/// No Blob I/O under counter lock C.
/// </para>
/// <para>
/// Everything derived inside the unit is private to it until <see cref="CommitAsync"/> succeeds: mutation results,
/// read results, routing decisions and conflicts. No success is published before then. A conflict that arose after
/// the unit's first mutation call can come from the unit's own provisional rows, so after a rollback or failure the
/// caller publishes a <c>409</c> or <c>410</c> only for a conflict decided from sealed committed rows, otherwise re-checks
/// in a fresh gated transaction or returns <c>503</c> (see the Units remarks on <see cref="IPlacementCatalog"/>).
/// </para>
/// <para>
/// <see cref="CommitAsync"/> is the only place a unit's evidence is appended and its transaction committed, always in
/// this order: freeze the unit, validate the evidence against the unit's effective changes, durably append it through
/// the provider's <see cref="IEvidenceWriter"/> in the order given while binding each record to its predecessor's
/// durable receipt, append the complete manifest, persist receipts and pending obligations, allocate the counter
/// range and send COMMIT. Confirmed COMMIT selects the canonical attempt; only verified sealing permits publication.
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
/// failure phases apart and treats failure as possibly committed: it does not dispatch and recovers as above.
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
    /// It is the <see cref="EvidenceDraft.ActivationId"/> of each draft passed to <see cref="CommitAsync"/>.
    /// </remarks>
    Guid ActivationId { get; }

    /// <summary>Gets the complete declared lock set K this unit holds for its whole transaction.</summary>
    /// <remarks>
    /// Every lock-requiring operation must be covered by it; otherwise the unit is doomed and the operation throws
    /// <see cref="PlacementLockWideningRequiredException"/> with this set united with the discovered keys. On
    /// commit it becomes the manifest's affected keys and the K part of the pending-seal obligation, unchanged. A
    /// control change's obligation will also hold its control keys, but the Part 1 candidate excludes control-bearing
    /// units and its manifest has no <c>controlKeys</c> member; that member is reserved for control evidence (#187).
    /// </remarks>
    PlacementLockSet Locks { get; }

    /// <summary>
    /// Gets the control stages M and E this unit holds for its whole transaction, or <see langword="null"/> for a
    /// K-only unit.
    /// </summary>
    /// <remarks>
    /// Equals the stages passed to <c>IPlacementCatalog.BeginAsync</c>, unchanged. They are acquired after F and
    /// before <see cref="Locks"/>, are never part of K or of the manifest's affected keys, and are released with the
    /// transaction. <see cref="PlacementUnitRunner"/> carries them into every restart. A body that needs a stage this
    /// unit lacks, or a stronger mode, raises <see cref="PlacementLockWideningRequiredException"/> with these stages
    /// and the stages it needs.
    /// </remarks>
    PlacementControlStages? Stages { get; }

    /// <summary>Gets a value indicating whether <see cref="CommitAsync"/> has begun on this unit.</summary>
    /// <remarks>
    /// Read-only phase indicator, <see langword="true"/> from the moment <see cref="CommitAsync"/> is entered, whether
    /// it later succeeded, failed or is still uncertain, and never reset. <see cref="CommitAsync"/> sets it before any
    /// statement that could commit, so neither a widening request (<see cref="PlacementLockWideningRequiredException"/>)
    /// nor a settlement request (<see cref="PlacementSettlementRequiredException"/>) thrown from inside
    /// <see cref="CommitAsync"/> is ever treated as precommit. Once it is set the unit may have sent COMMIT, so a
    /// widening or settlement request becomes the payload-free <c>503</c> and its out-of-band settlement, and the
    /// runner never settles a predecessor or restarts. Every other exception propagates unchanged after disposal; the
    /// caller still treats the unit as possibly committed. See <see cref="PlacementUnitRunner"/>. Callers read it while
    /// the unit is live: after disposal an implementation may throw <see cref="ObjectDisposedException"/>.
    /// </remarks>
    bool CommitStarted { get; }

    /// <summary>Gets how this unit ended, as only the unit itself can report it.</summary>
    /// <remarks>
    /// <see cref="PlacementUnitOutcome.NotFinished"/> until <see cref="CommitAsync"/> returns successfully, which sets
    /// <see cref="PlacementUnitOutcome.CommittedAndSealed"/> when the frozen set had an effective change and
    /// <see cref="PlacementUnitOutcome.NoEffectiveChange"/> when it had none. <see cref="CommitAsync"/> with an empty
    /// evidence list is the only no-change completion, so a body that made no change still calls it. A failed,
    /// cancelled or uncertain <see cref="CommitAsync"/> leaves <see cref="PlacementUnitOutcome.NotFinished"/>; a
    /// terminal value is never reset. A body that returns while the outcome is not terminal has staged work that is
    /// rolled back, or swallowed a commit failure, so <see cref="PlacementUnitRunner"/> refuses its result. Callers
    /// read it while the unit is live: after disposal an implementation may throw <see cref="ObjectDisposedException"/>.
    /// </remarks>
    PlacementUnitOutcome Outcome { get; }

    /// <summary>
    /// Freezes, validates and binds <paramref name="evidence"/>, commits once and settles its seal.
    /// </summary>
    /// <param name="evidence">
    /// Exactly one immutable draft for each effective change and nothing else, in dependency order: a draft
    /// follows any record it depends on, including its chain predecessor. The caller supplies each record's chain
    /// position (stream, key and sequence) and all required facts the unit cannot derive. The unit owns
    /// <see cref="EvidenceRecord.PrevHash"/> and fills or validates the facts it derives from the frozen changes.
    /// The list is copied when the call starts, so later changes to it have no effect.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the commit. Before COMMIT is sent, cancellation rolls back and surfaces as
    /// <see cref="PlacementUnavailableException"/>; it never cancels that rollback. After COMMIT is sent, cancellation
    /// is not proof of rollback.
    /// </param>
    /// <returns>
    /// Success only after confirmed commit, verified seal and pending cleanup. No changes need no seal. Success sets
    /// <see cref="Outcome"/> to a terminal value; failure leaves it <see cref="PlacementUnitOutcome.NotFinished"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>Freeze.</b> From the moment the call starts, the unit rejects every further operation and its set of
    /// effective changes is fixed. Assign one fresh, nonempty attempt GUID for the entire frozen set, independent
    /// of admission and permit IDs. An effective change is a row the unit inserted or changed: a winning claim, a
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
    /// <b>Derived facts.</b> The unit is the authority for each record's required replay facts. Before any append,
    /// it derives from the frozen changes the stable <c>unitBinding</c> on every record, the placement key a claim
    /// assigned, and the exact identity and original reservation owner on reservation and later transitions.
    /// For every ledger record it derives the nonempty <c>fingerprint</c>, <c>callerScopeHash</c> and
    /// <c>interactionKind</c>. The fingerprint and caller scope are keyed HMACs from
    /// <see cref="IPlacementKeyProtector"/>, each under its own versioned purpose domain, never plain hashes. It also
    /// derives the provider's fresh admission ID, fixed IDs and mappings for <c>Claimed</c>
    /// or, for <c>Dispatched</c>, the sealed <see cref="PermitBinding"/> authority (the exact
    /// <see cref="DispatchScope"/> with its PermitId, dispatch epoch, process incarnation, backend lineage and frozen
    /// dispatch digest), the <c>permitCommitment</c> with its explicit <c>permitCommitmentVersion</c> and the sealed
    /// UTC <c>sendDeadline</c>. At issuance generate a fresh cryptographically random 32-byte holder nonce.
    /// Persist only its authority-bound <see cref="DispatchState.PermitCommitment"/>. The nonce stays in the live
    /// holder's memory; never log, transmit or include it in ledger, evidence or any other durable state.
    /// Admission, authorization and outcome each use separate attempts and seals. Only the original live
    /// authorization execution may consume the one-use capability after successful commit and seal.
    /// The unit fills every omitted derived fact by rebuilding the record, rerunning validation
    /// as it does when rebinding <see cref="EvidenceRecord.PrevHash"/>. It compares supplied values ordinally with
    /// the derived values (after decoding protected facts) and rejects conflicts rather than overwriting them.
    /// </para>
    /// <para>
    /// <b>Caller-supplied facts.</b> The caller must reference certified, attributable proof for the exact qualified
    /// identity: create proof for <c>Committed</c>, delete proof for <c>Retired</c>. The unit never accepts create or
    /// delete proof for a <see cref="SentinelId"/>, which has no transition. For <c>Completed</c> the
    /// caller must supply the sanitized outcome, a reference to its proof and a sanitized ledger receipt attributing
    /// it to the same ledger key and operation, not the <see cref="EvidenceReceipt"/> returned by the writer. The
    /// unit itself verifies the <see cref="CompletionProof"/> facts: the exact original dispatch scope, durable
    /// consumption and <c>Finished</c> records, a certified definite outcome and the live holder's commitment
    /// match. The ledger receipt, completion and any corresponding identity transition commit together.
    /// <c>Unknown</c> requires neither a receipt nor a reason. Only <c>Resolved</c> can follow it. Even for a
    /// ledger-only change, <c>Resolved</c> requires the sanitized outcome and a reference to attributable proof of
    /// that outcome for the same ledger key and operation. Certified proof kinds establish that outcome. Enforce
    /// <see cref="DispatchState"/> under F+K after pending settlement and authoritative reread; authorization also
    /// takes the <see cref="PlacementControlStages.ForAuthorization"/> stages (shared M plus shared E[shard]).
    /// Recording Unknown
    /// after deadline plus skew retains every binding, reservation, expectation and cross-key barrier without
    /// fencing. Every resolution, even Applied or attested, requires one of four certified bases: matching
    /// <see cref="IDispatchFence"/> proof plus drain (physical); a monotonic proof under a write capability the
    /// backend's profile certifies, on the backend lineage the permit was authorized against; the original live holder's
    /// NotSent proof; or its certified final Applied proof for this exact consumed and finished dispatch. Never
    /// overwrite another resolution. Before any append the unit itself obtains and verifies the completion, fence,
    /// monotonic, NotSent and late Applied proofs, never accepting them from the caller. Treat outcome references
    /// only as locators. Authenticate the records and match the locked original scope, binding and whole
    /// operation. For fence-backed Resolved call <see cref="IDispatchFence.VerifyAsync"/>; until a fence
    /// implementation exists this path fails closed, as does declaring holder loss. For <c>Completed</c> and for
    /// late Applied independently authenticate durable consumption, conclusive dispatch finish and the certified
    /// outcome: definite for <c>Completed</c>, final success for late Applied. Under F+K recompute the commitment
    /// from the sealed <see cref="PermitBinding"/> authority and consumed capability's private nonce and compare in
    /// fixed time with the
    /// original sealed Dispatched value on the locked read. Missing or mismatched commitment or nonce refuses
    /// <c>Completed</c> and late Applied. Loss of the live holder permanently loses both paths: recovery has
    /// only the commitment, records Unknown when due and then needs a non-holder basis: a fence verified via
    /// <see cref="IDispatchFence"/>, or a monotonic proof under a certified write capability. Until these guarantees
    /// exist both paths fail closed.
    /// </para>
    /// <para>
    /// An <c>operatorAttestation</c> is attributable proof for <c>Resolved</c> only once A3 defines the
    /// admin-resolution record shape and its transition. Until then, <c>Resolved</c> backed by
    /// <c>operatorAttestation</c> is unavailable and fails closed. Once defined, the admin-resolution record is
    /// itself one of the unit's frozen effective ledger-stream changes: the unit validates it with every other
    /// change before any append and appends it before <c>Resolved</c> in the same <see cref="CommitAsync"/>, so
    /// <c>Resolved</c> references its durable receipt. Before any append, the unit checks the caller's proof
    /// reference against the frozen record's ledger key and ledger-stream sequence. The persisted proof reference
    /// in <c>Resolved</c> also carries the audit record's receipt (blob name and content hash). As with
    /// <see cref="EvidenceRecord.PrevHash"/>, the unit binds it only after the audit append or adoption returns: it
    /// rebuilds <c>Resolved</c> with that returned receipt before appending it. An adopted record's hash can differ
    /// from the candidate's, so no check before the first append can compare it. If a caller-supplied value
    /// conflicts with the returned receipt, <see cref="CommitAsync"/> throws <see cref="ArgumentException"/>
    /// and the doomed unit rolls back without sending COMMIT. This attempt appends no <c>Resolved</c> and makes
    /// no SQL state change. The audit record alone does not resolve the ledger key.
    /// </para>
    /// <para>
    /// The audit record contains the admin principal digest, claimed outcome, ledger lookup L and permit ID. The
    /// principal digest is a keyed HMAC from <see cref="IPlacementKeyProtector"/> under its own versioned
    /// <c>principal</c> domain; if audit must read the principal back, it is also carried encrypted. L is the
    /// <see cref="IPlacementKeyProtector.ProtectLedgerLookup"/> digest. L and the permit ID must match that exact
    /// ledger key and operation, so one attestation cannot resolve another key. The record carries the current
    /// writing activation,
    /// while the attested dispatch may come from a verified predecessor activation. For an
    /// <c>operatorAttestation</c> the unit verifies only that an authorized operator attested the supplied outcome
    /// for that ledger key and permit, not that the backend produced it. Its proof kind remains in evidence and the
    /// outcome is never reported as backend-confirmed. It cannot replace certified create or delete proof for
    /// placement <c>Committed</c> or <c>Retired</c>, and it leaves the placement row unchanged: an unproven create
    /// stays <c>Reserved</c>, and an existing identity with an unproven delete stays <c>Committed</c>. It never
    /// makes the identity reusable or reassignable. When independently certified proof produces an identity
    /// transition, that transition commits in the same unit as <c>Resolved</c>. <c>certifiedReadBack</c> and
    /// <c>backendIdempotencyLookup</c> are reserved; neither is accepted under this contract until a later certified
    /// profile enables it. Any other fact must be on the codec's allowlist for the stream and transition and must
    /// not contradict the change.
    /// </para>
    /// <para>
    /// <b>Proof origin.</b> Before any append, the unit verifies each proof reference, ledger receipt and outcome
    /// against the frozen transition and its target. Every proof reference and attributed ledger receipt must carry
    /// the proof's origin activation. The record's <see cref="EvidenceRecord.ActivationId"/> always identifies the
    /// current writing activation. Proof may originate under that activation or a predecessor in its verified
    /// activation lineage: the predecessor chain that reconciliation established and recorded as evidence before
    /// the one-time administrative activation. Activation lineage is not backend lineage: a predecessor activation
    /// never admits a proof from an older <see cref="BackendLineage"/> generation. A backend-dependent proof or
    /// outcome must also have been observed under a <see cref="BackendLineage"/> equal to both the dispatch's frozen
    /// lineage and the register's current lineage (<see cref="IBackendLineageAuthority.CurrentAsync"/>), compared
    /// by equality and rechecked before sealing. The unit reads the current lineage inside the unit, and the committed
    /// activation closure under exclusive F excludes an advance between that read and COMMIT (issue #139). Dispatch
    /// records carry the frozen lineage in <see cref="PermitBinding"/>, and the monotonic proof carries its lineage;
    /// other proofs carry none yet, so for them this is an obligation, not enforced. Until it is, and until a provider
    /// meets the lineage-exclusion obligations, backend-dependent completion and resolution stay unavailable.
    /// </para>
    /// <para>
    /// <b>Chain.</b> For each record, in order, the unit finds its predecessor's actual durable receipt: the receipt
    /// returned for an earlier record in this call, whether appended or adopted, or else the receipt recorded for that
    /// key and the previous sequence, read under the unit's lock. At sequence 1 the key must have no recorded receipt.
    /// The unit calls <see cref="EvidenceDraft.Bind"/> with that attempt and actual receipt, setting
    /// <see cref="EvidenceRecord.PrevHash"/> to 64
    /// zeroes at genesis and otherwise to that receipt's
    /// <see cref="EvidenceReceipt.ContentHash"/>, which reruns the record's validation, and only then encodes and appends
    /// it. A predecessor fixed before its own append cannot be trusted, because an adopted record keeps its original
    /// bytes and time, so its hash can differ from the candidate's. A missing predecessor, a sequence that does not
    /// follow it, or a receipt whose blob name does not match its record's position is a broken chain: the unit rolls
    /// back without sending COMMIT rather than commit it.
    /// </para>
    /// <para>
    /// <b>Receipts.</b> Append the complete manifest after all members. Persist the attempt, exact manifest
    /// receipt, member receipts, canonical heads and a pending-seal obligation that persists the complete frozen
    /// <see cref="Locks"/> and is indexed by every key in it, in this same transaction. A control change would also be
    /// indexed by its control keys, but the Part 1 candidate excludes control-bearing units and its manifest has no
    /// <c>controlKeys</c> member, which is reserved for control evidence (#187). Neither members nor manifest carry
    /// final watermarks. Persist the contiguous range
    /// and ordered catalog member map just before COMMIT. After confirmed commit release transaction locks and
    /// settle as in <see cref="IEvidenceRecovery.SettleAsync"/>. A seal or cleanup failure leaves recoverable
    /// committed work, not rollback. Unsealed bytes alone prove neither commit nor authorization. Even a durable
    /// Resolved from an attempt whose commit is not confirmed, or that recovery excluded, remains noncanonical; retry
    /// with fresh attempt paths.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="evidence"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="evidence"/> holds a <see langword="null"/> record or one whose
    /// <see cref="EvidenceDraft.ActivationId"/> is not <see cref="ActivationId"/>, or does not match the frozen
    /// effective changes one to one. A required caller-supplied fact (including a proof reference, ledger receipt
    /// or outcome) is missing or does not belong to its frozen transition. A proof origin is missing, is neither
    /// current nor a verified predecessor, or was fenced without reconciliation. A supplied fact conflicts with
    /// a derived value, is outside the allowlist or contradicts the change. Any such error dooms the unit before
    /// any append, except a receipt value conflicting with the audit receipt bound into an attestation-backed
    /// <c>Resolved</c>, which is rejected after the audit append but before <c>Resolved</c> is appended. In every
    /// case the unit rolls back without sending COMMIT. Omitted derived facts are filled, not rejected.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The unit was already committed, disposed or doomed. The rejected call initiates no further commit, but proves
    /// nothing about any earlier <see cref="CommitAsync"/>: if that call's outcome is uncertain, the caller still must
    /// not dispatch and must re-read its original ledger key.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// Before COMMIT was sent: the call was cancelled, an append failed or was uncertain, the chain was broken, a
    /// receipt could not be recorded or the provider failed, and the unit rolled back without committing. Or COMMIT was
    /// sent and its outcome was not confirmed, or sealing or bookkeeping failed after commit. The caller cannot tell these
    /// apart; in every case it must not dispatch from this attempt and recovers by reading its original ledger key and
    /// receipts in a fresh gated transaction.
    /// </exception>
    Task CommitAsync(IReadOnlyList<EvidenceDraft> evidence, CancellationToken cancellationToken = default);
}
