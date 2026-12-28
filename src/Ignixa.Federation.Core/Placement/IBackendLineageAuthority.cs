using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The external lineage register: the only authority for a shard's <see cref="BackendLineage"/>, its recovery steps,
/// its restore bindings, its lineage markers and the federation's genesis. It is held outside the data a backend
/// restore can roll back.
/// </summary>
/// <remarks>
/// <para>
/// This is the provider-neutral contract only (Addendum 16). It names no store, account topology, immutability
/// mechanism or resource profile; a provider's conformance to it is demonstrated separately, and until one is, no
/// shard can be activated for writes.
/// </para>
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
/// The register's immutable records are the only authority: each shard's hash-chained, ordered log for its lineage,
/// recoveries, bindings and markers, together with the federation's genesis and the uniqueness claims for aliases,
/// tokens and markers. Any mutable state record a provider keeps is an optional projection of them, never independent
/// authority. After a crash between appending an entry and updating such a projection, the log wins. A competing
/// request first reconciles the entry already in the log, replaying it if identical, before it attempts a successor.
/// Neither a replay nor a stale projection ever moves a shard's state backwards. A hash chain cannot detect a cleanly
/// truncated suffix without a surviving witness, such as a sealed receipt or pin recording a later position, so
/// continuity is checked by <c>LineageHistory.Contains</c> against those witnesses, which must themselves be
/// independently trustworthy (Addendum 16 §4), never by the chain alone.
/// </para>
/// <para>
/// Seal each authoritative mutation receipt before relying on it, including the federation's genesis, which has no
/// shard position. A shard's Live pin and each receipt for a mutation of that shard record a <see cref="RegisterPosition"/>;
/// the floor a recovery checks is derived from them, never kept as a separate counter.
/// Recovery verifies the authenticated <see cref="HistoryAsync"/> against every applicable pin and sealed shard receipt; a
/// greater sequence alone is insufficient. Each witness uses the <see cref="LineageHistory"/> overload matching what it
/// records: a Live pin, a <see cref="LineageReading"/>, uses <see cref="LineageHistory.Contains(LineageReading)"/>; a
/// <see cref="RestoreBinding.Position"/>, a <see cref="MarkerRegistration.Position"/> and a
/// <see cref="RecoveryReceipt.Position"/> use <see cref="LineageHistory.Contains(RegisterPosition)"/>, so the caller
/// never chooses between a recovery's <see cref="LineageRecovery.From"/> and <see cref="LineageRecovery.To"/>.
/// </para>
/// <para>
/// One recovery runs in this order: <see cref="CloseAsync"/> records <see cref="LineageRecoveryStep.Closed"/>, only
/// once an authorized backend-changing operation has been selected; <see cref="RecordAsync"/> records
/// <see cref="LineageRecoveryStep.Excluded"/>; <see cref="BindRestoreAsync"/> binds the one operation; the operation
/// runs and completes; <see cref="RecordAsync"/> records <see cref="LineageRecoveryStep.GenerationAdvanced"/>;
/// <see cref="RegisterMarkerAsync"/> registers the marker for <see cref="LineageRecovery.To"/>; and
/// <see cref="RecordAsync"/> records <see cref="LineageRecoveryStep.WitnessVerified"/>,
/// <see cref="LineageRecoveryStep.Sealed"/> and <see cref="LineageRecoveryStep.Reopened"/>. Once
/// <see cref="LineageRecoveryStep.Closed"/> is recorded, v1 has no cancellation or no-operation advance. From the
/// advance until the durable <see cref="LineageRecoveryStep.Reopened"/> no operation starts: a later one first records
/// a new recovery from closure, which supersedes the open one. A crash between the operation and the advance leaves
/// the shard closed.
/// </para>
/// <para>
/// Supersession: a superseding recovery carries a <see cref="LineageRecovery.RecoveryId"/> the register has never
/// recorded for the shard, and its closure evidence names the recovery it supersedes; the register refuses it unless
/// that is the shard's open recovery. Superseding a recovery revokes its bound operation, and is allowed only after
/// every operation bound since the last <see cref="LineageRecoveryStep.Reopened"/> (<see cref="RestoreBindingsAsync"/>)
/// has completed or been technically stopped, as the new recovery's exclusion evidence must show, so nothing started
/// under the old recovery lands after the new advance. The register records supersession durably and refuses every
/// later step of a superseded recovery. A superseded recovery is a different thing from a superseded lineage
/// (<see cref="BackendLineage.IsSupersededBy"/>), which only orders generations.
/// </para>
/// <para>
/// Replay: an identical re-record of any step, of any binding, of an establishment, of a marker or of the genesis
/// returns its original receipt, for a superseded recovery too, and records nothing new; a request that reuses a
/// recorded identity without being identical is refused. A step's receipt is a <see cref="RecoveryReceipt"/>, equal on
/// every replay; read-time standing, such as a later supersession, is reported separately by
/// <see cref="GetRecoveryAsync"/>. A <see cref="LineageRecovery.RecoveryId"/> is SQL's active
/// recovery id; one recovery may cover several shards, so the register keys recoveries by shard and recovery id. A
/// receipt, replayed or historical, never restores authority: it shows what was recorded, and every new decision
/// rereads the register.
/// </para>
/// <para>
/// The shard's current lineage is the one <see cref="CurrentAsync"/> returns while no recovery is open. During an open
/// recovery it is that recovery's <see cref="LineageRecovery.From"/> before
/// <see cref="LineageRecoveryStep.GenerationAdvanced"/> and its <see cref="LineageRecovery.To"/> from then on, read
/// through <see cref="FindRecoveryAsync"/>; a superseding recovery starts from that lineage, and its
/// <see cref="LineageRecovery.To"/> is used only after the advance and the witness's verification.
/// </para>
/// <para>
/// <see cref="FindRecoveryAsync"/>, <see cref="GetRecoveryAsync"/>, <see cref="HistoryAsync"/> and
/// <see cref="RestoreBindingsAsync"/> are for recovery only, never for ordinary authorization or any other ordinary
/// unit. Each ordinary lineage-dependent decision (dispatch authorization, holder completion, and monotonic, physical
/// and late-Applied resolution) takes one bounded <see cref="CurrentAsync"/> read inside its unit and compares it with
/// the shard's Live pin. Its shared activation fence F keeps the activation closure, and so any generation advance,
/// out until its COMMIT (issue #139). Unrelated reads, ledger-only operations and settlement take no register
/// dependency.
/// </para>
/// <para>
/// Register loss fails closed: if the register is lost, unreadable or cannot prove continuity, writes stay suspended
/// and nothing is re-established automatically. Recovery requires independently trustworthy evidence of register
/// continuity; if the register and its witnesses may have suffered common loss and no independent proof establishes
/// the required history, recovery remains closed.
/// </para>
/// </remarks>
public interface IBackendLineageAuthority
{
    /// <summary>Reads the shard's current lineage and the register position it was read at.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The register's lineage for <paramref name="shard"/>, with its position.</returns>
    /// <remarks>
    /// For ordinary lineage-dependent decisions only: one bounded read inside the deciding unit, compared with the
    /// shard's Live pin under F.
    /// </remarks>
    /// <exception cref="PlacementUnavailableException">
    /// The register is unreadable or its answer is uncertain, the shard has never been established, or the shard has an
    /// open recovery (neither reopened nor superseded).
    /// </exception>
    Task<LineageReading> CurrentAsync(ShardAlias shard, CancellationToken cancellationToken);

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
    /// Looks up the recovery recorded for <paramref name="shard"/> with <paramref name="recoveryId"/>, open, reopened or
    /// superseded (issue #109).
    /// </summary>
    /// <param name="shard">The shard.</param>
    /// <param name="recoveryId">The recovery id, which is SQL's active recovery id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The receipt of the recovery's latest recorded step and its standing at the time of the read; or
    /// <see langword="null"/> when the register has never recorded that recovery for the shard.
    /// </returns>
    /// <remarks>
    /// Recovery only. The result is a read; its <see cref="RecordedRecovery.Receipt"/> is the recorded receipt. Neither
    /// is permission.
    /// </remarks>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<RecordedRecovery?> GetRecoveryAsync(ShardAlias shard, Guid recoveryId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the shard's authenticated history from its establishment: one entry per register entry for the shard, each
    /// with the lineage current after it.
    /// </summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The shard's history, against which recovery checks every applicable pin and sealed receipt.</returns>
    /// <remarks>Recovery only; never used for ordinary authorization.</remarks>
    /// <exception cref="PlacementUnavailableException">
    /// The register is unreadable, the shard has no established history, or its history cannot be authenticated.
    /// </exception>
    Task<LineageHistory> HistoryAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>
    /// Durably records <paramref name="recovery"/> at <see cref="LineageRecoveryStep.Closed"/> and consumes
    /// <paramref name="authority"/> in the same entry. A new recovery starts from the shard's current lineage with an
    /// id not yet recorded for the shard. If it names the shard's open recovery, it supersedes it under the rules above.
    /// </summary>
    /// <param name="recovery">The recovery at <see cref="LineageRecoveryStep.Closed"/>, new or replayed.</param>
    /// <param name="authority">The single-use closure authority that names this shard and recovery.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>The closure's receipt.</returns>
    /// <remarks>
    /// <para>
    /// Record <see cref="LineageRecoveryStep.Closed"/> only when an authorized backend-changing operation has been
    /// selected; an investigative activation closure opens no register recovery. Once recorded, v1 has no cancellation
    /// or no-operation advance.
    /// </para>
    /// <para>
    /// The closure authority is single-use and recovery-bound, and is interlocked against SQL reopening and
    /// supersession: for a new closure the register refuses an authority already consumed or not authenticated as
    /// current. Historical closure evidence alone cannot authorize a new register mutation. Before SQL approval or
    /// supersession completes, the caller revokes and drains outstanding register-mutation requests from the preceding
    /// authority, or establishes an equivalent durable interlock. No SQL lock spans this call.
    /// </para>
    /// <para>
    /// Single use is keyed by shard and <see cref="LineageClosureAuthority.AuthorityId"/>: on one shard an authority id
    /// is consumed once, for one recovery, while one recovery covering several shards may close each of them with the
    /// same authority id. No member of this contract revokes an authority. Revocation happens at the credential level,
    /// outside this interface: the holder's register-mutation rights are removed, then its outstanding requests are
    /// drained. The register refuses a new closure delayed past revocation, even with historical closure evidence.
    /// </para>
    /// <para>
    /// The register requires authenticated evidence of a committed closure of this activation and database under
    /// exclusive F, bound to the recovery id, the shard, the shard's current lineage and the predecessor: the recovery
    /// this one supersedes, which is the shard's open recovery when one is open and an explicit none when none is. The
    /// evidence is durable, not replayable, and interlocked against reopening. An intended closure, a lock or an
    /// unconfirmed COMMIT is not enough.
    /// </para>
    /// <para>
    /// For an already recorded shard and recovery id, an identical replay with the same authority returns the original
    /// receipt even after revocation or supersession. It consumes nothing, restores no authority and never supersedes
    /// or resets anything. Any other request for that shard and recovery id is refused.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="recovery"/> is not at <see cref="LineageRecoveryStep.Closed"/>, or <paramref name="authority"/>
    /// does not name it (<see cref="LineageClosureAuthority.Names"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of the recorded closure with the same authority, and:
    /// the authority is consumed by another closure, revoked or unauthenticated; the closure evidence does not verify;
    /// the recovery starts from a lineage other than the shard's current one; it names as superseded a recovery that is
    /// not the shard's open one, or names none while one is open; or its id is already recorded for the shard.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<RecoveryReceipt> CloseAsync(
        LineageRecovery recovery,
        LineageClosureAuthority authority,
        CancellationToken cancellationToken);

    /// <summary>
    /// Durably records <paramref name="recovery"/> at a step after <see cref="LineageRecoveryStep.Closed"/>. A new step
    /// must be the immediate successor of the persisted, unsuperseded recovery. At
    /// <see cref="LineageRecoveryStep.GenerationAdvanced"/> the register's generation becomes <c>recovery.To</c>.
    /// </summary>
    /// <param name="recovery">The recovery at its next step or at the recorded step being replayed.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>
    /// The step's receipt; for a <see cref="LineageRecoveryStep.GenerationAdvanced"/> step this is the advance's receipt.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The register verifies each step's sealed evidence before recording it, never only the step order and the hash
    /// shape, and requires that evidence to name this shard, this <see cref="LineageRecovery.RecoveryId"/> and this
    /// step, so evidence sealed for another recovery or step is refused. It accepts witness evidence only from the
    /// authenticated observer.
    /// </para>
    /// <para>
    /// Before <see cref="LineageRecoveryStep.Excluded"/> it requires that the closure still holds; that SQL fencing,
    /// evidence-writer revocation, egress exclusion on every instance and backend drain (queued and deferred effects
    /// included) are authenticated; and that every operation bound since the last
    /// <see cref="LineageRecoveryStep.Reopened"/> has completed or been stopped. Before
    /// <see cref="LineageRecoveryStep.GenerationAdvanced"/> it requires authenticated completion of the previously bound
    /// operation (<see cref="BindRestoreAsync"/>) after exclusion, in the same unsuperseded recovery, and no authority
    /// for any other operation that could land later. An uncontrolled rollback or failover that occurred before
    /// exclusion is a recovery discrepancy, not a qualifying operation. A witness mismatch alone never permits
    /// advancement, marker repair or reopening; absent that proof the shard keeps its closure, reservations and
    /// outstanding barriers. After a register recovery, SQL opens only after the confirmed
    /// <see cref="LineageRecoveryStep.Reopened"/>, the witness, sealed evidence, the census and reconciliation approval
    /// (issue #139).
    /// </para>
    /// <para>
    /// It refuses a new <see cref="LineageRecoveryStep.WitnessVerified"/> step unless both hold: the witness's
    /// <see cref="LineageWitness.Marker"/> is the shard's registered current marker (<see cref="MarkersAsync"/>), with the
    /// same resource type and an ordinally equal canonical id; and its <see cref="LineageWitness.Observed"/> is exactly
    /// <c>recovery.To</c>, the lineage the generation advance produced.
    /// </para>
    /// <para>
    /// A <see cref="LineageRecovery"/> value carries no trust, whatever built it; all trust comes from these checks. The
    /// register checks every step against the recovery it has persisted itself, the step's sealed evidence and the
    /// authenticated witness, the same way for a value from <see cref="LineageRecovery.Restore"/> as for any other, so
    /// a recovery resumed after a restart gets the same check and can proceed.
    /// </para>
    /// <para>
    /// Recording the <see cref="LineageRecoveryStep.GenerationAdvanced"/> step <em>is</em> the generation advance. The
    /// register records it as a compare-and-set on the previous generation (<c>recovery.From.Generation</c>), so two
    /// concurrent recoveries can never both advance from the same generation: the loser gets
    /// <see cref="InvalidOperationException"/>, or <see cref="PlacementUnavailableException"/> when its outcome is
    /// unknown.
    /// </para>
    /// <para>
    /// An identical re-record of a recorded step, superseded recoveries included, returns its original receipt and
    /// records nothing; any other request for a recorded step is refused. Only the durable record of the
    /// <see cref="LineageRecoveryStep.Reopened"/> step lets the shard reopen. A call whose outcome is unknown doesn't
    /// count: the shard stays closed until the register confirms the record (issue #109).
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="recovery"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="recovery"/> is at <see cref="LineageRecoveryStep.Closed"/>, which only <see cref="CloseAsync"/>
    /// records.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of a recorded step, and:
    /// <paramref name="recovery"/> is not the immediate successor of the persisted recovery; the recovery is superseded;
    /// the step's sealed evidence does not verify; the step advances from a generation that is no longer current;
    /// the witness's marker or observed lineage does not match exactly; or the request attempts
    /// <see cref="LineageRecoveryStep.GenerationAdvanced"/> with no bound operation, without authenticated completion
    /// of the bound operation, after a witness mismatch alone, or with authority for any other operation still outstanding.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<RecoveryReceipt> RecordAsync(LineageRecovery recovery, CancellationToken cancellationToken);

    /// <summary>
    /// Durably binds <paramref name="operation"/> to <paramref name="recovery"/>, before the operation executes (issue
    /// #115). The binding is separate from the six recovery steps.
    /// </summary>
    /// <param name="recovery">
    /// The shard's unsuperseded recovery, at <see cref="LineageRecoveryStep.Excluded"/>; or, for an identical replay, the
    /// recovery the binding was recorded for, whatever its standing now.
    /// </param>
    /// <param name="operation">The selected backend-changing operation.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>The binding as recorded, with its receipt.</returns>
    /// <remarks>
    /// A recovery binds at most one operation. The operation starts only after the binding is durable, and its executor
    /// authenticates the binding and rechecks current authorization first. An uncontrolled rollback or failover that
    /// has already happened can never be bound. A re-binding is identical if it names the same shard,
    /// <see cref="RestoreBinding.RecoveryId"/> and operation. <see cref="RestoreBinding"/> records no recovery step.
    /// An identical re-binding returns the original receipt and records nothing, even if the recovery has since
    /// advanced or been superseded. Any other binding for the recovery is refused.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of a recorded binding, and:
    /// <paramref name="recovery"/> is not the shard's unsuperseded recovery as recorded at
    /// <see cref="LineageRecoveryStep.Excluded"/>; it already binds a different operation; or the operation id is
    /// already bound elsewhere.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<RestoreBinding> BindRestoreAsync(
        LineageRecovery recovery,
        RestoreOperation operation,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the shard's operation bindings since its last durable <see cref="LineageRecoveryStep.Reopened"/>, oldest
    /// first, superseded recoveries' included.
    /// </summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The bindings that exclusion evidence must show completed or stopped before a later exclusion or supersession.
    /// </returns>
    /// <remarks>Recovery only; never used for ordinary authorization.</remarks>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<IReadOnlyList<RestoreBinding>> RestoreBindingsAsync(ShardAlias shard, CancellationToken cancellationToken);

    /// <summary>
    /// Durably records the federation's genesis, once. Genesis is distinct from adding a shard
    /// (<see cref="EstablishAsync"/>).
    /// </summary>
    /// <param name="genesis">The genesis identity the configured trust anchor names.</param>
    /// <param name="firstUseEvidenceHash">The SHA-256 hex of the sealed, independently authorized first-use evidence.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>The genesis as recorded.</returns>
    /// <remarks>
    /// First establishment requires independently authorized first-use evidence. Missing stores, mutually consistent
    /// empty replacements or an inability to establish continuity never authorize a second genesis. An identical
    /// re-record returns the recorded genesis; any other request after genesis is refused.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="firstUseEvidenceHash"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of the recorded genesis, and:
    /// the first-use evidence does not verify; the genesis is not the configured trust anchor's; or a genesis is
    /// already recorded.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<FederationGenesis> CreateGenesisAsync(
        FederationGenesis genesis,
        string firstUseEvidenceHash,
        CancellationToken cancellationToken);

    /// <summary>Reads the register's recorded genesis.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The recorded genesis, which the caller compares with the configured trust anchor's by equality; or
    /// <see langword="null"/> when none is recorded, which never by itself authorizes a genesis.
    /// </returns>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<FederationGenesis?> GetGenesisAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Durably establishes a shard's lineage at generation 1, as the first entry of its history, under the recorded
    /// genesis.
    /// </summary>
    /// <param name="establishment">The establishment request.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>The established lineage at register sequence 1.</returns>
    /// <remarks>
    /// The register claims the alias, the stable shard id and the lineage token in the same entry: an alias stays bound
    /// to its shard id for good, and a token is never issued twice in the federation. An identical re-request returns
    /// the recorded result; any difference is refused. Register loss never leads to an automatic re-establishment.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="establishment"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of a recorded establishment, and:
    /// no genesis is recorded; the evidence does not verify; or the alias, shard id or token is already claimed by a
    /// different establishment.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<LineageReading> EstablishAsync(ShardEstablishment establishment, CancellationToken cancellationToken);

    /// <summary>
    /// Durably registers <paramref name="marker"/> as the current marker for its lineage and retires the shard's
    /// previous marker in the same entry (issue #111).
    /// </summary>
    /// <param name="marker">The marker to register.</param>
    /// <param name="cancellationToken">Cancels the write; the outcome may then be unknown.</param>
    /// <returns>The registration receipt, with the registered marker and its position in the shard's log.</returns>
    /// <remarks>
    /// One marker per generation, registered only for the shard's established lineage at generation 1, or for
    /// <see cref="LineageRecovery.To"/> after <see cref="LineageRecoveryStep.GenerationAdvanced"/> in the shard's open
    /// recovery. Retired markers are kept forever. An identical re-registration returns the original receipt and
    /// records nothing, even after the marker is retired or its recovery has reopened or been superseded; a different
    /// marker for the same lineage is refused, never a repair.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not an identical replay of a recorded registration, and:
    /// the marker's lineage is neither the just-established lineage nor the open recovery's advanced
    /// <see cref="LineageRecovery.To"/>; a different marker is registered for it; or its id is already used.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">The register is unreachable or the outcome is unknown.</exception>
    Task<MarkerRegistration> RegisterMarkerAsync(RegisteredMarker marker, CancellationToken cancellationToken);

    /// <summary>Reads the shard's current and retired markers.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Every marker the register holds for the shard, which the reserved-id activation check exempts.</returns>
    /// <exception cref="PlacementUnavailableException">The register is unreadable.</exception>
    Task<ShardMarkers> MarkersAsync(ShardAlias shard, CancellationToken cancellationToken);
}
