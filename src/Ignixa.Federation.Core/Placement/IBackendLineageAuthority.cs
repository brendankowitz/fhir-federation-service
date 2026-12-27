using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The external lineage register: the only authority for a shard's <see cref="BackendLineage"/>. It is held outside
/// the data a backend restore can roll back.
/// </summary>
/// <remarks>
/// <para>
/// Obligations, not enforced by this contract: recovery exclusion must be technically enforced (old execution cannot
/// reach the backend), not a runbook step; and the lineage marker is isolated as <see cref="LineageWitness"/>
/// describes. Platform ids (Azure SQL <c>databaseId</c> and <c>creationDate</c>; SQL Server
/// <c>recovery_fork_guid</c>, <c>family_guid</c> and <c>database_guid</c>) are recorded as evidence only and never
/// compared as authority.
/// </para>
/// <para>
/// Restore exclusion, also not enforced by this contract: a restore, replacement, storage or snapshot rollback, a
/// failover that loses committed writes, or re-pointing the shard's route at a copy happens only through the fenced
/// recovery (closure, then the full recovery that advances the generation), for administrators, automation and
/// break-glass access too, with old execution excluded before restored state is reachable. A platform that cannot
/// technically enforce this is ineligible for writes. Neither the marker nor the witness detects a rollback within one
/// generation, so they are additional defence only and never replace exclusion.
/// </para>
/// <para>
/// The restore, replacement or re-pointing happens after exclusion and completes before the generation advance. It
/// may start only against the shard's open recovery, never a superseded one, that this register has durably recorded
/// through <see cref="LineageRecoveryStep.Excluded"/> and not yet advanced. From the advance until the durable
/// <see cref="LineageRecoveryStep.Reopened"/> none happens: a later one first records a new recovery from closure,
/// which supersedes the open one. Superseding a recovery revokes its restore. A recovery may be superseded only after
/// every restore started under it has completed or been technically stopped, and the new recovery's exclusion
/// evidence must show this, so nothing started under the old recovery lands after the new advance. A crash between
/// the restore and the advance leaves the shard closed.
/// </para>
/// <para>
/// Supersession rules, which <see cref="RecordAsync"/> applies to a <see cref="LineageRecoveryStep.Closed"/> request:
/// a superseding recovery carries a <see cref="LineageRecovery.RecoveryId"/> the register has never recorded for the
/// shard, and its closure evidence names the recovery it supersedes; the register refuses it unless that is the
/// shard's open recovery. A <see cref="LineageRecoveryStep.Closed"/> request with an id already recorded is an
/// idempotent retry: the register returns the recorded recovery if the request is identical and refuses it
/// otherwise, and it never supersedes or resets anything. The register records supersession durably and refuses
/// every later step of a superseded recovery, including <see cref="LineageRecoveryStep.WitnessVerified"/> and
/// <see cref="LineageRecoveryStep.Reopened"/>. A superseded recovery is a different thing from a superseded lineage
/// (<see cref="BackendLineage.IsSupersededBy"/>), which only orders generations.
/// </para>
/// <para>
/// The shard's current lineage is the one <see cref="CurrentAsync"/> returns while no recovery is open. During an open
/// recovery it is that recovery's <see cref="LineageRecovery.From"/> before
/// <see cref="LineageRecoveryStep.GenerationAdvanced"/> and its <see cref="LineageRecovery.To"/> from then on, read
/// through <see cref="FindRecoveryAsync"/>; a superseding recovery starts from that lineage.
/// </para>
/// <para>
/// <see cref="FindRecoveryAsync"/> is for recovery only, never for ordinary authorization or any other ordinary unit.
/// An ordinary backend-dependent decision (dispatch authorization, holder completion, and monotonic, physical and
/// late-Applied resolution) takes one bounded <see cref="CurrentAsync"/> read inside its unit. Its shared activation
/// fence F keeps the activation closure, and so any generation advance, out until its COMMIT (issue #139).
/// </para>
/// <para>
/// The register keeps the shard's current marker, and any retired markers it keeps, durably outside the backend data.
/// Its marker registration and lookup members are not defined yet (issue #111); no shard can be activated for writes
/// until they exist and are implemented.
/// </para>
/// </remarks>
public interface IBackendLineageAuthority
{
    /// <summary>Reads the shard's current lineage.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The register's lineage for <paramref name="shard"/>.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// The register is unreadable, or the shard has an open recovery (neither reopened nor superseded).
    /// </exception>
    Task<BackendLineage> CurrentAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the shard's open recovery, neither reopened nor superseded, or <see langword="null"/>.
    /// </summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The open recovery, to be resumed; or <see langword="null"/> when none is open.</returns>
    /// <remarks>Recovery only; never used for ordinary authorization.</remarks>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<LineageRecovery?> FindRecoveryAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>
    /// Durably records <paramref name="recovery"/>, which must be the immediate successor of the persisted open
    /// recovery, or a <see cref="LineageRecoveryStep.Closed"/> recovery with a new id from the shard's current lineage
    /// (during an open recovery, its <see cref="LineageRecovery.From"/> before the advance and its
    /// <see cref="LineageRecovery.To"/> from then on). A new closed recovery that names the open one supersedes it
    /// under the supersession rules above. At <see cref="LineageRecoveryStep.GenerationAdvanced"/> the register's
    /// generation becomes <c>recovery.To</c>.
    /// </summary>
    /// <param name="recovery">The recovery at its next step.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>
    /// The recovery as recorded, which for a <see cref="LineageRecoveryStep.GenerationAdvanced"/> step is the advance's
    /// receipt.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The register verifies each step's sealed evidence before recording it, never only the step order and the hash
    /// shape, and requires that evidence to name this shard, this <see cref="LineageRecovery.RecoveryId"/> and this
    /// step, so evidence sealed for another recovery or step is refused. It accepts witness evidence only from the
    /// authenticated observer.
    /// </para>
    /// <para>
    /// Before recording <see cref="LineageRecoveryStep.Closed"/> it requires authenticated evidence of a committed
    /// closure of this activation and database under exclusive F, bound to the recovery id, the shard, the shard's
    /// current lineage and the predecessor: the recovery this one supersedes, which is the shard's open recovery when one
    /// is open and an explicit none when none is (the shard's first recovery, or any after the last one reopened). The
    /// evidence is durable, not replayable, and interlocked against reopening. An intended closure, a lock or an
    /// unconfirmed COMMIT is not enough. Before <see cref="LineageRecoveryStep.Excluded"/> it requires that the closure
    /// still holds; that SQL fencing, evidence-writer revocation, egress exclusion on every instance and backend drain
    /// (queued and deferred effects included) are authenticated; and that superseded restores have completed or been
    /// stopped. Before <see cref="LineageRecoveryStep.GenerationAdvanced"/> it requires, in v1, authenticated completion
    /// of an authorized restore, replacement or route re-point after verified exclusion: the same unsuperseded recovery
    /// at <see cref="LineageRecoveryStep.Excluded"/>, and no authority for any restore, replacement or route re-point that
    /// could land later. A witness mismatch alone never permits advancement, marker repair or reopening; absent that
    /// proof the shard keeps its closure, reservations and outstanding barriers. SQL opens only after
    /// the confirmed <see cref="LineageRecoveryStep.Reopened"/>, the witness, sealed evidence, the census and
    /// reconciliation approval (issue #139).
    /// </para>
    /// <para>
    /// It refuses <see cref="LineageRecoveryStep.WitnessVerified"/> unless both hold: the witness's
    /// <see cref="LineageWitness.Marker"/> is the shard's registered current marker, with the same resource type and an
    /// ordinally equal canonical id; and its <see cref="LineageWitness.Observed"/> is exactly <c>recovery.To</c>, the
    /// lineage the generation advance produced.
    /// </para>
    /// <para>
    /// A <see cref="LineageRecovery"/> value carries no trust, whatever built it; all trust comes from this check. The
    /// register checks every step against the recovery it has persisted itself, the step's sealed evidence and the
    /// authenticated witness, the same way for a value from <see cref="LineageRecovery.Restore"/> as for any other, so
    /// a recovery resumed after a restart gets the same check and can proceed.
    /// </para>
    /// <para>
    /// Recording the <see cref="LineageRecoveryStep.GenerationAdvanced"/> step <em>is</em> the generation advance, and
    /// its result is the receipt. The register records it as a compare-and-set on the previous generation
    /// (<c>recovery.From.Generation</c>), so two concurrent recoveries can never both advance from the same generation:
    /// the loser gets <see cref="InvalidOperationException"/>, or <see cref="PlacementUnavailableException"/> when its
    /// outcome is unknown.
    /// </para>
    /// <para>
    /// Supersession is durable: the register records which recovery a new closed recovery superseded and refuses every
    /// later step of the superseded one, including <see cref="LineageRecoveryStep.WitnessVerified"/> and
    /// <see cref="LineageRecoveryStep.Reopened"/>. A <see cref="LineageRecoveryStep.Closed"/> request whose id is
    /// already recorded is an idempotent retry: it returns the recorded recovery if identical, is refused otherwise,
    /// and never supersedes or resets a recovery.
    /// </para>
    /// <para>
    /// Likewise, only the durable record of the <see cref="LineageRecoveryStep.Reopened"/> step lets the shard reopen. A
    /// call whose outcome is unknown doesn't count: the shard stays closed until the register confirms the record
    /// (issue #109).
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="recovery"/> is not the immediate successor of the persisted recovery, belongs to a superseded
    /// recovery, is a new recovery from a lineage other than the shard's current one, reuses a recorded id without
    /// being identical to the recorded recovery, names as superseded a recovery that is not the shard's open one (or
    /// names none while one is open), its step's sealed evidence does not verify, it advances from a generation that is
    /// no longer current, or its witness's marker or observed lineage does not match exactly. Also refused: a
    /// <see cref="LineageRecoveryStep.Closed"/> step without authenticated evidence of a committed closure under
    /// exclusive F, and a <see cref="LineageRecoveryStep.GenerationAdvanced"/> step without authenticated completion of
    /// an authorized restore, replacement or route re-point, including one after a witness mismatch alone, or with
    /// authority for any of them still outstanding.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<LineageRecovery> RecordAsync(LineageRecovery recovery, CancellationToken cancellationToken);
}
