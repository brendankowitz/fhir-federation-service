using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Repairs publication and lineage. Neither path returns, recreates or uses a send permit.</summary>
public interface IEvidenceRecovery
{
    /// <summary>Settles a single attempt in place, never by exclusion.</summary>
    /// <remarks>
    /// <para>
    /// Release the entire discovering transaction before settlement. Source K from the verified durable
    /// <see cref="EvidenceManifest.AffectedKeys"/> returned by <see cref="IEvidenceWriter.GetManifestAsync"/>
    /// or the original committer's own frozen <see cref="IPlacementUnitOfWork.Locks"/>, never from a possibly
    /// missing SQL row: the manifest and the pending-seal obligation persist the same complete keyed set, and
    /// recovery reacquires exactly the affected keys' locks. (A control change would also hold control keys its
    /// manifest records beside <see cref="EvidenceManifest.AffectedKeys"/>, never locked; the Part 1 candidate
    /// excludes control-bearing units, so none exist until control evidence lands, #180 and #187.) Require the matching
    /// manifest even with a frozen set; an absent or inconsistent one means only Uncertain, while an unreadable,
    /// undecodable or unavailable one makes settlement fail with <see cref="Placement.PlacementUnavailableException"/>
    /// (the writer raises it before any membership comparison). Both block conflicting work.
    /// Fail closed before inferring absence. In a fresh transaction acquire shared F and the same transaction-owned
    /// exclusive K as the writer over every affected key, including absences, in canonical order. Never widen or
    /// recurse under held locks; a settlement that needs more locks restarts as <see cref="PlacementUnitRunner"/> does.
    /// Read attempt, pending membership and preconditions latest-committed after K; restart a stale snapshot even
    /// if taken under F. In v1 absence stays Uncertain: nothing proves an intact primary, and timeout, failover and
    /// restore never prove rollback. Only fenced recovery exclusion sets such an attempt aside, and that is not a
    /// rollback. Uncertainty blocks conflicts. Leave rolled-back bytes noncanonical.
    /// For committed SQL verify manifest, membership (exactly the affected keys; any other pending row, a class 5 or 6
    /// row beside a decoded manifest included, means Uncertain, and control keys join the check with #187),
    /// predecessor receipts, range and map; finish the original
    /// seal, persist its receipt and clear pending atomically. Concurrent settlers serialize on the full set:
    /// the second sees the cleared obligation or adopts the identical seal. Bound Blob I/O, abort SQL on timeout,
    /// never take C. No dispatch, even when settling a committed authorization.
    /// </para>
    /// <para>
    /// Keyed identifiers cannot rebuild SQL rows. Rebuilding from zero surviving SQL decrypts the replay facts,
    /// recomputes every keyed identifier and rejects any disagreement; see "Identifiers and recovery" in
    /// <c>docs/vnext/write-placement.md</c>.
    /// </para>
    /// </remarks>
    /// <param name="attemptId">The attempt to settle.</param>
    /// <param name="cancellationToken">Cancels settlement; SQL work aborts and the outcome stays unknown.</param>
    /// <returns>
    /// The attempt's disposition after settlement, classified by <see cref="AttemptSettlement.Classify"/>:
    /// <see cref="AttemptOutcome.CommittedSealed"/> once the original seal is finished and pending is cleared
    /// (<see cref="AttemptOutcome.ProvenRolledBack"/>, for proven absence, is unreachable in v1, where absence stays
    /// <see cref="AttemptOutcome.Uncertain"/>). Any other value, including
    /// <see cref="AttemptOutcome.Uncertain"/> and a <see cref="AttemptOutcome.CommittedPending"/> whose seal could not be
    /// finished, leaves the attempt's conflicts blocked; <see cref="PlacementUnitRunner"/> then answers with the
    /// payload-free 503 at once, as it does when this method throws for any reason other than the caller's own
    /// cancellation. An <see cref="OperationCanceledException"/> raised because the caller's token was cancelled
    /// propagates unchanged instead of becoming a 503; the attempt stays unsettled for a later sweep. The outcome is
    /// never a send permit.
    /// </returns>
    Task<AttemptOutcome> SettleAsync(Guid attemptId, CancellationToken cancellationToken = default);

    /// <summary>Reconciles a closed, isolated destination under exclusive F before one-time administrative activation.</summary>
    /// <remarks>
    /// Verify source and fresh external destination GUID/database pairs. Reconciliation itself must obtain
    /// <see cref="IDispatchFence.FenceActivationAsync"/> proof for the previous activation and authenticate
    /// all four records before fixing the final inventory. Never rely on a caller assertion or enumerate
    /// scopes to establish the cut. Without an implemented activation fence, reconciliation fails closed.
    /// Complete surviving committed obligations with original seals. Include repairs and every valid late seal
    /// through the cut. Verify protected baseline, primary inventory, retention, lineage, dependencies, ledger-only
    /// and cross-key membership; replay whole sealed units with original provenance, reservations and deduplication.
    /// Only after lossy restore may an attempt lacking both seal and surviving commit be excluded in the audited
    /// <see cref="RecoveryCut"/>, with no sealed dependent and no required gap. Bind the final inventory to
    /// that fence and verify every sealed manifest and the required high position against it before classifying.
    /// This is not rollback. Lost admission: abandon its ID;
    /// lost authorization: restore sealed admission; lost completion: retain sealed authorization and reservation,
    /// require attributable proof or audited Unknown, never resend. No separate abort path: any future terminal
    /// outcomes must share one create-only outcome.json. Restore highest fully accounted contiguous H, next H+1.
    /// Do not activate on any missing proof, gap or contradiction. Record verified lineage and reconciliation
    /// approval for the new pair, not an open gate.
    /// </remarks>
    Task ReconcileAsync(Guid previousActivationId, Guid newActivationId, CancellationToken cancellationToken = default);
}
