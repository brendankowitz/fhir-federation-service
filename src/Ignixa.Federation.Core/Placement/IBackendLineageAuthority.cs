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
    /// The register is unreadable, or a recovery for the shard has not reached <see cref="LineageRecoveryStep.Reopened"/>.
    /// </exception>
    Task<BackendLineage> CurrentAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>Returns the shard's recovery that has not reopened, or <see langword="null"/>.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The open recovery, to be resumed; or <see langword="null"/> when none is open.</returns>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<LineageRecovery?> FindRecoveryAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>
    /// Durably records <paramref name="recovery"/>, which must be a <see cref="LineageRecoveryStep.Closed"/> recovery
    /// from the current lineage when none is open, or the immediate successor of the persisted one. At
    /// <see cref="LineageRecoveryStep.GenerationAdvanced"/> the register's generation becomes <c>recovery.To</c>.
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
    /// shape. It accepts witness evidence only from the authenticated observer.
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
    /// Likewise, only the durable record of the <see cref="LineageRecoveryStep.Reopened"/> step lets the shard reopen. A
    /// call whose outcome is unknown doesn't count: the shard stays closed until the register confirms the record
    /// (issue #109).
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="recovery"/> is not the immediate successor of the persisted recovery, is a new recovery while
    /// one is open or from a lineage other than the current one, its step's sealed evidence does not verify, it
    /// advances from a generation that is no longer current, or its witness's marker or observed lineage does not match
    /// exactly.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<LineageRecovery> RecordAsync(LineageRecovery recovery, CancellationToken cancellationToken);
}
