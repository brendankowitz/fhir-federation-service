using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The steps of a shard's lineage recovery, in their only legal order. The values are persisted tags and never change.
/// </summary>
/// <remarks>
/// Each value is also the number of evidence hashes a recovery at that step carries. A step value grants nothing: only
/// the register's durable record of a step (<see cref="IBackendLineageAuthority.RecordAsync"/>) takes effect.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a recovery step.")]
public enum LineageRecoveryStep
{
    /// <summary>
    /// The closure step; its evidence must be authenticated evidence of a committed closure of this activation and
    /// database under exclusive F, bound to the recovery id, the shard, its current lineage and the predecessor: the
    /// recovery this one supersedes, which is the shard's open recovery when one is open and an explicit none when none
    /// is. An intended closure, a lock or an unconfirmed COMMIT is not enough. From that committed closure until
    /// authorized reactivation no ordinary transaction commits a new backend-dependent decision.
    /// </summary>
    Closed = 1,

    /// <summary>
    /// The exclusion step; its evidence must show a technical control (not a runbook step) that keeps every
    /// pre-recovery writer from reaching the backend: the closure still holds; SQL fencing, evidence-writer revocation,
    /// egress exclusion on every instance and backend drain (queued and deferred effects included) are authenticated;
    /// and superseded restores have completed or been stopped.
    /// </summary>
    Excluded = 2,

    /// <summary>
    /// The generation advance by one; its evidence is the advance request's sealed evidence. Only the register's
    /// durable record of this step is the advance, a compare-and-set on the previous generation. In v1 the register
    /// records it only on authenticated completion of an authorized restore, replacement or route re-point after
    /// verified exclusion: the same unsuperseded recovery at <see cref="Excluded"/>, and no authority for any restore,
    /// replacement or route re-point that could land later. A witness mismatch alone never permits advancement, marker
    /// repair or reopening; absent that proof the shard keeps its closure, reservations and outstanding barriers.
    /// </summary>
    GenerationAdvanced = 3,

    /// <summary>
    /// The witness step; its evidence must show the lineage marker installed and a primary-only, authenticated
    /// observation of the advanced lineage. The register verifies it, including the exact registered marker, before
    /// recording this step.
    /// </summary>
    WitnessVerified = 4,

    /// <summary>The sealing step; its evidence is the seal over every earlier step's evidence.</summary>
    Sealed = 5,

    /// <summary>
    /// The reopen step; its evidence is the reopen evidence the register verifies. The shard may reopen only on the
    /// register's durable record of this step.
    /// </summary>
    Reopened = 6,
}
