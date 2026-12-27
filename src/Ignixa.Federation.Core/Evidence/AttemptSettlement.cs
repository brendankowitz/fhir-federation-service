using System.Collections.Frozen;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Evidence available after authoritative post-lock reads, never a guess from a client error.</summary>
public enum SqlAttempt
{
    /// <summary>Includes stale snapshots, timeouts, failover and an unfinished transaction.</summary>
    Uncertain,
    /// <summary>Canonical SQL membership and manifest receipt verified.</summary>
    Committed,
    /// <summary>
    /// Absent on an intact primary after transaction end under all affected locks. Unreachable in v1: nothing proves an
    /// intact primary, so absence stays <see cref="Uncertain"/>.
    /// </summary>
    ProvenAbsent,
    /// <summary>No surviving committed SQL after a lossy restore; not proof of rollback.</summary>
    MissingAfterRestore,
}

/// <summary>Result of checking the exact seal against its manifest, members and any surviving committed mapping.</summary>
public enum SealStatus
{
    /// <summary>Verification could not complete.</summary>
    Unavailable,
    /// <summary>Present but inconsistent.</summary>
    Invalid,
    /// <summary>Definitively absent in the primary inventory.</summary>
    Absent,
    /// <summary>Complete and valid, including original activation lineage.</summary>
    Verified,
}

/// <summary>Disposition of a physical attempt. None grants permission to send.</summary>
public enum AttemptOutcome
{
    /// <summary>Block conflicts; do not guess.</summary>
    Uncertain,
    /// <summary>Recover the whole unit and finish pending bookkeeping.</summary>
    CommittedSealed,
    /// <summary>Complete the original seal before publication.</summary>
    CommittedPending,
    /// <summary>
    /// Leave immutable noncanonical evidence; a fresh attempt may reuse logical positions. Unreachable in v1.
    /// </summary>
    ProvenRolledBack,
    /// <summary>Audit an exclusion from a lossy cut, never a rollback.</summary>
    ExcludedAfterFence,
}

/// <summary>Audited final inventory after activation-wide drain, late seals and surviving SQL repairs.</summary>
/// <remarks>
/// Only reconciliation can authenticate the inventory against the fence and establish its completeness.
/// Supply all surviving committed attempt IDs, verified sealed manifests and the highest required position
/// from that same inventory. The published prefix must account for that position, not merely the SQL base.
/// </remarks>
public sealed class RecoveryCut
{
    private readonly FrozenSet<Guid> _unsealed;
    private readonly FrozenSet<Guid> _sealed;
    private readonly FrozenSet<Guid> _dependencies;
    private readonly FrozenSet<Guid> _unsettled;
    private readonly PublishedWatermark _prefix;
    private readonly ActivationVersion _requiredThrough;

    internal RecoveryCut(ActivationFenceProof fence, string inventoryHash, IReadOnlyList<Guid> unsealedAttempts,
        IReadOnlyList<Guid> survivingCommits, IReadOnlyList<EvidenceManifest> sealedManifests,
        PublishedWatermark prefix, ActivationVersion requiredThrough)
    {
        Fence = fence ?? throw new ArgumentNullException(nameof(fence));
        InventoryHash = EvidenceGuard.Sha256Hex(inventoryHash, nameof(inventoryHash));
        _unsealed = unsealedAttempts.ToFrozenSet();
        _sealed = sealedManifests.Select(m => m.AttemptId).ToFrozenSet();
        _dependencies = sealedManifests.SelectMany(m => m.Dependencies).Select(d => d.AttemptId).ToFrozenSet();
        _unsettled = survivingCommits.Except(_sealed).ToFrozenSet();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _requiredThrough = requiredThrough ?? throw new ArgumentNullException(nameof(requiredThrough));
    }

    /// <summary>Gets the verified irreversible fence that precedes this inventory.</summary>
    public ActivationFenceProof Fence { get; }

    /// <summary>Gets the content hash of the durable final inventory bound to this fence.</summary>
    public string InventoryHash { get; }

    internal bool CanExclude(EvidenceManifest manifest) =>
        manifest.ActivationId == Fence.ActivationId && _prefix.Position.ActivationId == Fence.ActivationId
        && _requiredThrough.ActivationId == Fence.ActivationId && _prefix.Position.Version >= _requiredThrough.Version
        && _unsettled.Count == 0 && _unsealed.Contains(manifest.AttemptId)
        && !_sealed.Contains(manifest.AttemptId) && !_dependencies.Contains(manifest.AttemptId);
}

/// <summary>Pure decision after settlement or incarnation recovery has collected authoritative evidence.</summary>
public static class AttemptSettlement
{
    /// <summary>
    /// Requires the verified durable manifest for this attempt. Pass null if it could not be verified.
    /// Only the provider can establish post-lock SQL observations; no cut justifies ordinary rollback.
    /// </summary>
    public static AttemptOutcome Classify(
        Guid attemptId, EvidenceManifest? manifest, SqlAttempt sql, SealStatus seal, RecoveryCut? cut = null)
    {
        if (manifest is null || manifest.AttemptId != attemptId)
        {
            return AttemptOutcome.Uncertain;
        }

        return (sql, seal) switch
        {
            (SqlAttempt.Committed or SqlAttempt.MissingAfterRestore, SealStatus.Verified) => AttemptOutcome.CommittedSealed,
            (SqlAttempt.Committed, SealStatus.Absent) => AttemptOutcome.CommittedPending,
            (SqlAttempt.ProvenAbsent, SealStatus.Absent) => AttemptOutcome.ProvenRolledBack,
            (SqlAttempt.MissingAfterRestore, SealStatus.Absent) when cut?.CanExclude(manifest) == true =>
                AttemptOutcome.ExcludedAfterFence,
            _ => AttemptOutcome.Uncertain,
        };
    }
}
