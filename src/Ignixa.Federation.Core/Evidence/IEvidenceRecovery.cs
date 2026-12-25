using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Repairs publication and lineage. Neither path returns, recreates or uses a send permit.</summary>
public interface IEvidenceRecovery
{
    /// <summary>Settles a single attempt on the intact primary, never by exclusion.</summary>
    /// <remarks>
    /// Release the entire discovering transaction before settlement. Source K from the verified durable
    /// <see cref="EvidenceManifest.AffectedKeys"/> returned by <see cref="IEvidenceWriter.GetManifestAsync"/>
    /// or the original committer's own frozen set, never from a possibly missing SQL row. Require the matching
    /// manifest even with a frozen set; absent, unreadable, unavailable or inconsistent means only Uncertain.
    /// Fail closed before inferring absence. In a fresh transaction acquire shared F and the same transaction-owned
    /// exclusive K as the writer over every affected key, including absences, in canonical order. Never widen or
    /// recurse: end the transaction and release every lock before discovering or restarting a wider settlement.
    /// Read attempt, pending membership and preconditions latest-committed after K; restart a stale snapshot even
    /// if taken under F. Only absence after the original transaction ended on the intact primary proves rollback;
    /// timeout, failover and restore never do. Uncertainty blocks conflicts. Leave rolled-back bytes noncanonical.
    /// For committed SQL verify manifest, membership, predecessor receipts, range and map; finish the original
    /// seal, persist its receipt and clear pending atomically. Concurrent settlers serialize on the full set:
    /// the second sees the cleared obligation or adopts the identical seal. Bound Blob I/O, abort SQL on timeout,
    /// never take C. No dispatch, even when settling a committed authorization.
    /// </remarks>
    Task SettleAsync(Guid attemptId, CancellationToken cancellationToken = default);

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
