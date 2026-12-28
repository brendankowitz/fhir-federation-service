using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The placement directory: persisted key-to-shard assignments and exact identity rows (design §2, I/O).
/// </summary>
/// <remarks>
/// <para>
/// <b>Versions.</b> <see cref="RoutingSnapshot.Generation"/> is fixed at 1 and <see cref="RoutingSnapshot.PolicyVersion"/>
/// starts at 1; neither changes with writes. <see cref="RoutingSnapshot.CatalogVersion"/> is an activation-qualified
/// SQL committed base and increments transactionally once per effective directory row mutation; it does not move on
/// a miss, a losing claim, a rollback, a probe or a ledger-only change. Catalog versions are comparable only within
/// one <see cref="ActivationVersion.ActivationId"/>; the published contiguous prefix is tracked separately by
/// <see cref="PublishedWatermark"/>. A catalog version is never a compare-and-swap token for unrelated keys. This SQL
/// committed base can include pending units; the published prefix advances only through contiguous fully verified
/// seal ranges. Disjoint sealed effects can be used locally, but sealing 12 cannot certify 12 while 11 is pending.
/// An irrecoverable gap keeps writes closed. Verify ledger-only and cross-key membership separately. After a restore
/// to fully accounted H, the next allocated catalog version is H+1.
/// Qualify snapshots, cache entries, external watermarks and version/continuation tokens by activation GUID;
/// reject old generations before use. Assignment.Version remains a per-key expectation inside that activation.
/// </para>
/// <para>
/// <b>Units.</b> Every mutation (<see cref="ClaimAsync"/>, <see cref="ReserveCreateAsync"/> and
/// <see cref="TransitionAsync"/>) requires a live <see cref="IPlacementUnitOfWork"/> and never runs in a transaction of
/// its own: a <see langword="null"/> unit throws <see cref="ArgumentNullException"/> before any work. A mutation's
/// result is provisional and private to its unit until <see cref="IPlacementUnitOfWork.CommitAsync"/> succeeds, and
/// that commit owns member and manifest appends, SQL commit and verified seal, in that order. So no
/// caller can observe a claimed assignment or a reservation that committed before its evidence was durable. Only the
/// reads (<see cref="FindIdentityAsync"/> and <see cref="ReadAsync"/>) accept <see langword="null"/>, which runs them in
/// a standalone short read transaction. A call with a unit borrows the unit's connection and transaction, sees its
/// provisional changes, and never commits or disposes it. Everything derived inside a unit is private to it until
/// that commit succeeds: mutation results, read results, routing decisions and conflicts alike, so no success is
/// published before it. A conflict, whether a <see cref="PlacementConflictException"/> or a <c>409</c> or <c>410</c>
/// reject reason resolved from an in-unit snapshot, was decided from committed rows only if the unit had made no
/// earlier mutation call when it arose; otherwise it can come from the unit's own provisional state (a second reserve
/// of a create pair the unit already reserved reports <see cref="PlacementRejectReason.Occupied"/>). Once a unit rolls
/// back or fails, the caller publishes a <c>409</c> or <c>410</c> from it only if that conflict was decided from
/// sealed committed rows; otherwise it re-checks in a fresh gated transaction (a standalone read or a new unit) or returns
/// <c>503</c>. A standalone read sees committed rows only but must still apply the pending-seal barrier; it never
/// publishes status from an unsealed row. Every read, standalone or enlisted, checks pending membership for every
/// dependency it consumes, including immutable assignments outside the unit's lock set; unresolved membership requires
/// settlement before publication or dependent mutation. A unit from another catalog, provider or database, or one
/// that is disposed, committed, committing or doomed, is rejected (<see cref="ArgumentException"/> for a foreign unit,
/// <see cref="InvalidOperationException"/> for one no longer usable). Any failed catalog operation dooms its unit,
/// including cancellation and failures between SQL execution and change registration. While the catalog commit
/// refusal is in force (until A3.3c lifts it), every mutation, a compare-and-set included, records the effective-change
/// refusal before any mutation SQL runs; the unit's commit then refuses it, and its work rolls back without COMMIT
/// whatever the outcome. Once the refusal is lifted, a mutation decided at its locked read records its effective change
/// after that decision and before the write, and a loss decided at the read records nothing. A compare-and-set whose
/// outcome is known only at execution records its change only after a confirmed win, inside the same doom scope,
/// taking that outcome from what was actually written (<c>OUTPUT</c> or a read-back, never a row count alone); an
/// unconfirmed or ambiguous outcome dooms the unit.
/// </para>
/// <para>
/// <b>Activation.</b> A provider is bound at construction to an externally configured expected activation GUID and
/// expected database name; neither is ever read from the store. Every transaction it opens, whether a unit from
/// <c>BeginAsync</c> or a standalone short read, first, before any other work, locks the singleton control row
/// and holds that activation fence (F) until transaction end. Ordinary units, standalone reads, probes and
/// single-attempt settlement take shared F. Activation, closure and incarnation-wide recovery require exclusive
/// F and check authorized source/destination pairs and gate state instead of requiring an open gate. Ordinary
/// work requires open, reconciled state and verified registry, policy and generation pins. A snapshot alone
/// cannot fence activation. Under F the transaction requires the persisted
/// database name, the name of the database the connection is actually in (<c>DB_NAME()</c> on SQL Server) and the
/// expected database name to be equal, and the persisted activation to equal the expected activation. Names compare
/// exactly, by binary ordinal (<c>BIN2</c>) with equal byte lengths, so collation, case and trailing spaces never
/// make two names equal; a control row copied into another database therefore fails. A mismatch, a missing control
/// row, or a missing or null persisted value fails closed with <see cref="PlacementUnavailableException"/>: nothing is
/// read, claimed, reserved or transitioned. The verified activation is
/// <see cref="IPlacementUnitOfWork.ActivationId"/>.
/// </para>
/// <para>
/// <b>F → M → E → K → C.</b> Under F, a unit that declares <see cref="PlacementControlStages"/> next takes membership
/// stage M and then each shard's dispatch-epoch stage E in canonical shard order, in the declared modes; a unit that
/// declares none takes neither. M and E are control stages, never part of K, and are never held while awaiting
/// egress acknowledgement, drain, shard I/O or any other process; the only I/O under them is the unit's own bounded
/// SQL and Blob evidence work (freeze, append, commit and seal steps 1–4), which aborts the transaction on timeout, as
/// under K. The one exception is dispatch authorization's single bounded read of the shard's current lineage from the
/// external lineage register (<see cref="IBackendLineageAuthority.CurrentAsync"/>), taken inside the unit after its
/// stages, as every backend-dependent decision unit takes it; if that read times out, the unit's transaction aborts
/// and the unit rolls back. A lineage read taken before the stages, or outside the unit, is not acceptable. The stages
/// do not exclude a recovery advance between that read and COMMIT; the committed activation closure under exclusive F
/// does (issue #139).
/// Then take
/// transaction-owned exclusive mutation locks K on the full declared <see cref="PlacementLockSet"/>, including absent
/// keys: ledger, placement, exact identities, evidence heads, then ordinal <see cref="PlacementLockKey.Keyed"/> within
/// class. An empty set cannot authorize mutation.
/// Existing immutable assignment lookups need no exclusive lock. Either <c>BeginAsync</c> overload returns only once
/// F is held, the activation and database are verified, and every declared stage and all of K are held. Require
/// consistent committed reads plus own changes. Read attempts, pending membership and preconditions latest-committed
/// after lock acquisition; restart stale snapshots. Before every operation that needs a lock, the provider verifies that
/// <see cref="IPlacementUnitOfWork.Locks"/> covers it. An undeclared dependency dooms the whole unit before any write
/// under the missing key and throws <see cref="PlacementLockWideningRequiredException"/>; discovery reads under
/// <c>READCOMMITTEDLOCK</c> take only statement-duration row locks, never a K application lock. Pending membership
/// found before any write throws <see cref="PlacementSettlementRequiredException"/> with the predecessor attempt.
/// Restart and settlement both follow <see cref="PlacementUnitRunner"/>: never widen or recursively settle under
/// held locks. Disjoint work proceeds.
/// </para>
/// <para>
/// <b>Cross-key barrier.</b> The ledger, not <see cref="IdentityRecord"/>, persists the immutable
/// <c>OperationIdentity</c> set frozen at admission under (L, admissionId), where L is the keyed
/// <see cref="IPlacementKeyProtector.ProtectLedgerLookup"/> digest, one member per
/// exact (shard, type, id). Index by identity for a single seek for any Dispatched or Unknown owner.
/// <see cref="DispatchState.Blocks"/> is active exactly in those states, not Claimed. Only the owning
/// operation's Completed unit (the original live holder's <see cref="DispatchState.Complete"/>) or Resolved unit
/// lifts it. Recovery never deletes it. Ledger-only changes therefore
/// consume no catalog versions and have an empty range. A POST's barrier member is its gateway-allocated identity
/// (allocated shard, type and assigned id)—the same identity row and the same identity-class lock as its Reserved
/// identity. The barrier applies to any mutation that resolves to that exact (shard, type, id), regardless of
/// interaction, including a PUT, DELETE, explicit-ID import or transaction entry.
/// </para>
/// <para>
/// Every mutation, regardless of interaction or ledger key, takes identity-class K over all its canonical
/// exact identities in the order above before reading the barrier latest-committed. This includes ledger-only
/// units, placement transitions, V6 imports and transaction entries. Lock a transaction's entire set together.
/// Claimed → Dispatched checks under that same K: any overlap with another Dispatched or Unknown operation
/// refuses authorization (409) for the whole transaction. Disjoint mutations proceed.
/// A transaction profile must certify atomicity, exact conditions for every mutation, immutable identity and
/// reference mappings and attributable proof for the whole single-shard operation, or stay disabled.
/// </para>
/// <para>
/// Bound Blob I/O and abort the SQL transaction on timeout. After all precommit evidence is durable, acquire
/// the transactional counter C last only for effective catalog changes. From the current counter v, not the
/// snapshot, persist v+n and map v+i to catalog member i in manifest order. Hold C through immediate COMMIT,
/// never during Blob I/O. No shard I/O under SQL locks. Pending SQL is not publishable until seal verification
/// and cleanup. Concurrent settlers serialize on the same full K; the second sees cleanup or adopts the same
/// seal. In v1 absence stays Uncertain: nothing proves an intact primary, and timeout, failover and restore never
/// prove rollback. Only fenced recovery exclusion sets such an attempt aside, and that is not a rollback.
/// </para>
/// <para>
/// <b>Failures.</b> Invalid arguments throw <see cref="ArgumentException"/>. Expected occupancy and state conflicts throw
/// <see cref="PlacementConflictException"/>. Provider failure, inconsistent persisted data, an activation or database
/// mismatch, a lost fence or an unknown commit outcome throw <see cref="PlacementUnavailableException"/>, which callers
/// must never treat as "absent". Cancelling <c>BeginAsync</c>, a read or a mutation surfaces as
/// <see cref="OperationCanceledException"/>; none of them commits anything, and a unit it was cancelled in is doomed
/// and rolls back. Cancellation inside <see cref="IPlacementUnitOfWork.CommitAsync"/> follows that method's phases
/// instead: before COMMIT is sent it rolls back and surfaces as <see cref="PlacementUnavailableException"/>, and after
/// COMMIT is sent the outcome is unknown, never proof of rollback.
/// </para>
/// </remarks>
public interface IPlacementCatalog
{
    /// <summary>Opens a unit of work for a sequence of calls that must commit together.</summary>
    /// <param name="locks">
    /// The complete declared mutation lock set K, including absent keys and every transaction entry. Run units
    /// through <see cref="PlacementUnitRunner"/>, which restarts with a wider set when the body discovers more.
    /// </param>
    /// <param name="cancellationToken">Cancels opening the unit.</param>
    /// <returns>
    /// An open unit whose transaction already holds shared F through transaction end, has verified the bound
    /// activation and database under it, and holds every lock in <paramref name="locks"/> in canonical order, so
    /// <see cref="IPlacementUnitOfWork.Locks"/> equals <paramref name="locks"/>. It holds no control stage, so
    /// <see cref="IPlacementUnitOfWork.Stages"/> is <see langword="null"/>. Disposing it rolls back only while it
    /// is known not to have committed; see <see cref="IPlacementUnitOfWork"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="locks"/> is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The persisted activation or database does not match the bound expectation, or is missing, or
    /// <paramref name="locks"/> comes from an identity-key lineage other than the configured one. The transaction is
    /// rolled back and no unit is returned.
    /// </exception>
    /// <exception cref="PlacementDeadlockVictimException">
    /// The opening transaction was chosen as a deadlock victim; it was rolled back and nothing is held.
    /// </exception>
    Task<IPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a unit of work that also holds control stages M and E, for example to authorize a dispatch, change egress
    /// membership, or initiate or reopen a dispatch fence.
    /// </summary>
    /// <remarks>
    /// A unit that changes control state persists its pending-seal membership under control keys (membership control
    /// and dispatch-epoch control, key classes 5 and 6) in its own transaction, because the change is sealed later in a
    /// fresh unit. Control keys are never mutation locks, never in <paramref name="locks"/> and never in
    /// <see cref="Evidence.EvidenceManifest.AffectedKeys"/>. The Part 1 candidate excludes control-bearing units, so no
    /// unit does this yet and its manifest has no <c>controlKeys</c> member; that member is reserved for control
    /// evidence (#187), which will record the keys beside <c>AffectedKeys</c>. A unit that
    /// relies on control state, such as dispatch authorization, reads that membership latest committed only after this
    /// method has acquired the stages, and settles an unsealed control attempt it finds by raising
    /// <see cref="PlacementSettlementRequiredException"/>.
    /// </remarks>
    /// <param name="stages">
    /// The control stages to hold for the whole transaction, in the modes they declare. Run units through
    /// <see cref="PlacementUnitRunner"/>, which carries them into every restart, united with any stages a widening
    /// requires.
    /// </param>
    /// <param name="locks">The complete declared mutation lock set K, as for <see cref="BeginAsync(PlacementLockSet, CancellationToken)"/>.</param>
    /// <param name="cancellationToken">Cancels opening the unit.</param>
    /// <returns>
    /// An open unit whose transaction has acquired, in the order F → M → E → K → C: shared F, verified the bound
    /// activation and database under it, then M, then each E in <see cref="PlacementControlStages.Epochs"/> order, then
    /// every lock in <paramref name="locks"/> in canonical order. <see cref="IPlacementUnitOfWork.Stages"/> equals
    /// <paramref name="stages"/> and <see cref="IPlacementUnitOfWork.Locks"/> equals <paramref name="locks"/>. M and E
    /// are released with the transaction and never held while awaiting egress acknowledgement, drain, shard I/O or any
    /// other process; the only I/O under them is the unit's own bounded SQL and Blob evidence work (freeze, append,
    /// commit and seal steps 1–4), which aborts the transaction on timeout, as under K. The one exception is dispatch
    /// authorization's single bounded read of the shard's current lineage from the external lineage register
    /// (<see cref="IBackendLineageAuthority.CurrentAsync"/>), taken inside the unit after its stages, as every
    /// backend-dependent decision unit takes it; if that read times out, the unit's transaction aborts and the unit
    /// rolls back. A lineage read taken before the stages, or outside the unit, is not acceptable. The stages do not
    /// exclude a recovery advance between that read and COMMIT; the committed activation closure under exclusive F
    /// does (issue #139). A caller that must wait for anything else ends the unit first. C, when taken at commit, is
    /// still last.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="stages"/> or <paramref name="locks"/> is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// As for <see cref="BeginAsync(PlacementLockSet, CancellationToken)"/>, or a stage could not be acquired. The
    /// transaction is rolled back and no unit is returned.
    /// </exception>
    /// <exception cref="PlacementDeadlockVictimException">
    /// The opening transaction was chosen as a deadlock victim; it was rolled back and nothing is held.
    /// </exception>
    Task<IPlacementUnitOfWork> BeginAsync(
        PlacementControlStages stages, PlacementLockSet locks, CancellationToken cancellationToken = default);

    /// <summary>Reads the row for one exact identity, for example to resolve a dependency before a routed read.</summary>
    /// <param name="identity">The exact identity.</param>
    /// <param name="unit">The unit to borrow, or <see langword="null"/> for a standalone short read transaction.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The row, or <see langword="null"/> only when the identity is proven absent. A stored row in the reserved root is
    /// returned only as a canonical sentinel in <see cref="IdentityState.Reserved"/>; any other is never returned and
    /// never read as absent. A canonical sentinel row in <see cref="IdentityState.Reserved"/> is returned whatever its
    /// key's kind, partition or resource, without checking its pair: a sentinel row alone never identifies its target.
    /// A pair is identified only through the admission binding's frozen sentinel map
    /// (<see cref="AdmissionBinding.Sentinels"/>), and for a resource key the sentinel's key must also equal the
    /// target's. Its callers check it there: the paired-sentinel check before send compares the row this method
    /// returns for <c>sentinel.For(target)</c> with the target's, and each row's
    /// <see cref="IdentityRecord.ReservationOwner"/> with the owner derived from that binding by the deterministic rule
    /// (see <see cref="ReservationOwner"/>), not merely with each other; reconciliation checks every pair the same way
    /// afterwards. A mismatch there is a payload-free <see cref="PlacementUnavailableException"/>, which this read never
    /// raises for a pair.
    /// </returns>
    /// <exception cref="PlacementUnavailableException">
    /// Provider failure, an activation or database mismatch, or inconsistent persisted data (see the Failures remarks),
    /// including a stored row in the reserved root that is not a canonical <see cref="SentinelId"/> in
    /// <see cref="IdentityState.Reserved"/>. It is payload-free.
    /// </exception>
    Task<IdentityRecord?> FindIdentityAsync(
        QualifiedIdentity identity,
        IPlacementUnitOfWork? unit = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the routing snapshot <see cref="IShardRouter.Resolve"/> needs for <paramref name="input"/>.</summary>
    /// <param name="input">The write to route; it becomes <see cref="RoutingSnapshot.Query"/>.</param>
    /// <param name="unit">The unit to borrow, or <see langword="null"/> for a standalone short read transaction.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// A snapshot holding only the requested records, all read in one consistent snapshot, including both sides of
    /// every relevant mapping. An empty collection is a proven miss, never "not loaded".
    /// </returns>
    /// <remarks>
    /// <para>The records a snapshot must hold depend on the input:</para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="CreatePlacement"/>: every assignment of the input key. When the key has an assignment, the catalog
    /// resolves its owner and also reads the exact destination identity <c>(owner alias, type, id)</c>. A routed
    /// create with no requested shard names no destination itself, so this owner-resolved lookup is mandatory: without
    /// it an occupied or retired destination would look absent and resolve to a false <see cref="Target"/>. When a
    /// shard is requested, the catalog also reads <c>(requested alias, type, id)</c>, whether or not the key has an
    /// assignment. For every destination row read, the catalog also reads every assignment of that row's stored key,
    /// which can differ from the input key, so the router can check the row before reporting it as a conflict. The
    /// same rules apply to the re-read after <see cref="ClaimAsync"/>, which resolves the winning owner.
    /// </description></item>
    /// <item><description>
    /// <see cref="ReplacePlacement"/> and <see cref="DeletePlacement"/>: every row of the exact input identity, and
    /// every assignment of each such row's key. A replace also reads every assignment of its input key.
    /// </description></item>
    /// </list>
    /// <para>
    /// A stored row in the <see cref="Identity.ReservedIdNamespace"/> root that is not a canonical
    /// <see cref="SentinelId"/> in <see cref="IdentityState.Reserved"/> is inconsistent data: a committed or retired
    /// sentinel, a control marker, an id in the root's unassigned part, or a non-canonical or case-variant form. The
    /// provider throws <see cref="PlacementUnavailableException"/> and never builds an <see cref="IdentityRecord"/> from
    /// it, so it never reaches the router as an occupied or retired row. The same holds for
    /// <see cref="FindIdentityAsync"/>. Neither read checks a sentinel's pair: a sentinel row alone never identifies its
    /// target, which is identified only through the admission binding's frozen sentinel map (see
    /// <see cref="ReserveCreateAsync"/>).
    /// </para>
    /// </remarks>
    Task<RoutingSnapshot> ReadAsync(
        PlacementInput input,
        IPlacementUnitOfWork? unit = null,
        CancellationToken cancellationToken = default);

    /// <summary>Claims a shard for a placement key, or returns the assignment that already holds it.</summary>
    /// <param name="placementKey">The key to assign.</param>
    /// <param name="proposedShard">The shard to assign when the key is unassigned, usually from <see cref="PlacementSeed"/>.</param>
    /// <param name="expectedVersion">
    /// 0 asserts the key is unassigned; a positive value is the <see cref="Assignment.Version"/> the caller last read.
    /// </param>
    /// <param name="unit">The live unit the claim joins; the claim is provisional until that unit commits.</param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    /// <returns>
    /// The assignment now holding the key. A present row always wins, even over a stale positive expectation, so the
    /// result can name a shard other than <paramref name="proposedShard"/>. A new assignment has
    /// <see cref="Assignment.Version"/> 1 and <see cref="Assignment.PlacementEpoch"/> 1. The result is provisional and
    /// private to <paramref name="unit"/> until it commits. A win is not permission to dispatch: the caller re-reads a
    /// snapshot in the same unit and resolves again.
    /// </returns>
    /// <remarks>
    /// A committed claim is sticky and outlives any later rejection of the write that made it, so admission must pass
    /// both gates before calling this: <see cref="PlacementPolicy.Screen"/> before any catalog read, and, before the
    /// claim, a check that the caller is authorized for <paramref name="proposedShard"/> and that a qualified create's
    /// requested shard equals it. A requested shard other than the proposal is rejected with
    /// <see cref="PlacementRejectReason.ShardMismatch"/> without claiming.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="unit"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="expectedVersion"/> is negative.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// <paramref name="expectedVersion"/> is positive but the key has no assignment; the catalog never inserts on it.
    /// </exception>
    Task<Assignment> ClaimAsync(
        PlacementKey placementKey,
        ShardAlias proposedShard,
        long expectedVersion,
        IPlacementUnitOfWork unit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserves a create's target and its sentinel as one pair: inserts a <see cref="IdentityState.Reserved"/> row for
    /// each, or for neither.
    /// </summary>
    /// <param name="target">
    /// The exact identity the create writes; its shard must own <paramref name="placementKey"/>, and it is never in the
    /// <see cref="Identity.ReservedIdNamespace"/> root.
    /// </param>
    /// <param name="sentinel">
    /// The create's sentinel, as frozen in its admission binding (<see cref="AdmissionBinding.Sentinels"/>). The
    /// provider derives the sentinel's identity only as <see cref="SentinelId.For"/> of <paramref name="target"/>, so it
    /// is always a canonical sentinel on the target's shard and type.
    /// </param>
    /// <param name="placementKey">The key the target is placed by.</param>
    /// <param name="placementEpoch">
    /// The placement epoch the create's claim pinned (its <see cref="Target.PlacementEpoch"/>), at least 1. The provider
    /// compares it with the epoch of <paramref name="placementKey"/>'s assignment read under the unit's locks.
    /// </param>
    /// <param name="reservationOwner">
    /// The ledger-derived owner of both rows; never a raw caller key. It is provisional until freeze verifies it (see
    /// the remarks).
    /// </param>
    /// <param name="unit">The live unit the pair joins; it is provisional until that unit commits.</param>
    /// <param name="cancellationToken">Cancels the reservation.</param>
    /// <returns>
    /// The reserved pair, built with the <see cref="ReservedCreate"/> constructor, which refuses a pair that breaks the
    /// pairing rule. <see cref="ReservedCreate.Target"/> is the row at <paramref name="target"/> with
    /// <paramref name="placementKey"/>; <see cref="ReservedCreate.Sentinel"/> is the row at
    /// <c>sentinel.For(target)</c>. Both are owned by <paramref name="reservationOwner"/>, carry
    /// <paramref name="placementKey"/>, whatever its kind, and carry the <see cref="Assignment.PlacementEpoch"/> of the
    /// key's assignment; a resource-keyed sentinel row therefore carries its target's id (see
    /// <see cref="IdentityRecord"/>), though that id never identifies the target (see the remarks). The pair is
    /// provisional and private to <paramref name="unit"/> until it commits.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Insert-only, even for the same owner: a replay goes through the ledger, never through a second reserve. A
    /// reservation is never released on timeout, recycle or delete; an abandoned one stays blocked until explicit
    /// reconciliation.
    /// </para>
    /// <para>
    /// <b>Both or neither.</b> The provider makes every check, for both identities, before its first insert, so a
    /// refusal writes nothing. A failure after the first insert dooms <paramref name="unit"/>, which can then only roll
    /// back, taking both rows with it. So a committed unit holds both rows or neither, whatever the caller does after
    /// the call fails.
    /// </para>
    /// <para>
    /// <b>The sentinel.</b> The sentinel row stays <see cref="IdentityState.Reserved"/> permanently and is never
    /// committed: <see cref="TransitionAsync"/> refuses any transition of a sentinel, whatever proof is offered. It
    /// carries <paramref name="placementKey"/>, but neither row references the other, so a sentinel row alone never
    /// identifies its target. A pair is identified only through the admission binding's frozen sentinel map
    /// (<see cref="AdmissionBinding.Sentinels"/>), as this call's <paramref name="sentinel"/> is, and for a resource key
    /// the sentinel's key must also equal the target's. A row already held at <c>sentinel.For(target)</c> is never a
    /// conflict of its own: it is half of a complete pair or inconsistent data (below).
    /// </para>
    /// <para>
    /// <b>An existing pair.</b> A reserve of an identity already held is refused, even for the same owner: the call
    /// inserts nothing and never returns a held row as a success. A complete pair is a row held at
    /// <paramref name="target"/>, in any state, and a row held at <c>sentinel.For(target)</c> that is
    /// <see cref="IdentityState.Reserved"/> and carries the target row's key, owner and placement epoch. Every create
    /// leaves one behind, so it is not inconsistent data: once its target row is trusted (below), it takes the target's
    /// ordinary outcome, <see cref="PlacementRejectReason.Occupied"/> when the target is
    /// <see cref="IdentityState.Reserved"/> or <see cref="IdentityState.Committed"/>,
    /// <see cref="PlacementRejectReason.Retired"/> when it is <see cref="IdentityState.Retired"/>, unavailable when it is
    /// <see cref="IdentityState.Quarantined"/> (a payload-free <see cref="PlacementUnavailableException"/>, as below), or
    /// <see cref="PlacementRejectReason.ShardMismatch"/> as for any reservation. A half pair is inconsistent data: a row
    /// at <c>sentinel.For(target)</c> with no row at <paramref name="target"/>, or one that does not carry the target
    /// row's key, owner and placement epoch; or a target held by <paramref name="reservationOwner"/>, in any state, with
    /// no row at <c>sentinel.For(target)</c>. A half pair is a payload-free <see cref="PlacementUnavailableException"/>
    /// ahead of every conflict and is never repaired: no missing row is inserted.
    /// </para>
    /// <para>
    /// <b>The owner is verified at freeze.</b> The provider may insert <paramref name="reservationOwner"/> as supplied;
    /// it is provisional until the unit freezes. At freeze, before evidence append, every newly reserved pair is matched
    /// bijectively to its owning create entry in the same unit's winning <c>Claimed</c> binding, irrespective of
    /// enlistment order; the expected owner is derived from that entry's ledger kind and lookup, or its stable keyed
    /// child key, and both provisional rows and any pair index the provider keeps are verified against that owner and
    /// the frozen sentinel map. A missing, ambiguous or differing binding aborts the unit. An existing admission reuses
    /// its frozen reservations and never reserves again. Census-owned identities are owned by
    /// <c>ReservationOwners.OfLedgerEntry(L)</c> of their chunk's ledger entry (Addendum 12, #169) and do not
    /// establish create pairs. No provider implements this yet, and create commits may not be
    /// enabled until one does (see the Expected owner obligation in the write-placement design).
    /// </para>
    /// <para>
    /// <b>Why the same owner's target is a half pair.</b> <paramref name="reservationOwner"/> names one create for this
    /// target (a batch child has its own owner; see <see cref="ReservationOwner"/>), and that create's admission
    /// binding froze <paramref name="sentinel"/> for <paramref name="target"/>. Every reservation that create makes for
    /// that target is this pair, so a target the same owner holds without that sentinel can only be a broken half of
    /// it. The owner is derived from the ledger kind and lookup, not from the admission, so this holds only because a
    /// lookup is never admitted again while catalog rows it owns exist: pruning keeps a tombstone that refuses it (see
    /// the Ledger key tombstones obligation in the write-placement design).
    /// </para>
    /// <para>
    /// <b>Limit: another owner's half pair is not detected here.</b> The provider identifies a pair only through
    /// <c>sentinel.For(target)</c>, the sentinel this call's binding froze: neither row references the other, and another
    /// admission's sentinel is not this call's. So a target held by another owner, with no row at
    /// <c>sentinel.For(target)</c>, takes its ordinary outcome even when that owner's own sentinel is missing. This
    /// cannot cause a wrong create: a target held in any state is refused as <see cref="PlacementRejectReason.Occupied"/>,
    /// <see cref="PlacementRejectReason.Retired"/>, <see cref="PlacementRejectReason.ShardMismatch"/> or unavailable, and
    /// nothing is inserted. That admission's own pair is checked through its binding's frozen sentinel map, by its
    /// paired-sentinel check before send and, because that check never runs again once the admission is dispatched, by
    /// reconciliation (see the Create pair reconciliation obligation in the write-placement design); never by
    /// <see cref="FindIdentityAsync"/>, which never checks a sentinel's pair. Both checks require each row's owner to
    /// equal the owner derived from that binding (see <see cref="ReservationOwner"/>), so two rows that agree on another
    /// admission's owner are a payload-free <see cref="PlacementUnavailableException"/>.
    /// </para>
    /// <para>
    /// <b>Unchanged refusals.</b> The sentinel is on the target's shard by construction, so the pair adds no shard case.
    /// A shard that is not registered, the target's or the one <paramref name="placementKey"/>'s assignment names, is
    /// inconsistent data, a payload-free <see cref="PlacementUnavailableException"/>, as for
    /// <see cref="TransitionAsync"/> and the router's <see cref="PlacementRejectReason.UnknownShard"/>. A lock set K that
    /// does not cover the sentinel's identity as well as everything the target's reservation needs is a mutation outside
    /// K: the unit is doomed before any write and the call throws <see cref="PlacementLockWideningRequiredException"/>,
    /// as the Units remarks require.
    /// </para>
    /// <para>
    /// <b>Bulk.</b> One call reserves one create. A batch method may be added later for units that reserve many creates
    /// (for example V6 import), applying this pairing rule to each create. A provider must not assume one call, or one
    /// round trip, per create.
    /// </para>
    /// <para>
    /// Before reporting any conflict, the provider validates a row already held at <paramref name="target"/> against
    /// its own stored key's assignment, under the same lock. An inconsistent existing row takes precedence over every
    /// reservation conflict, including <see cref="PlacementRejectReason.ShardMismatch"/>, and is reported as
    /// <see cref="PlacementUnavailableException"/>. So, once trusted, is an existing row in
    /// <see cref="IdentityState.Quarantined"/>. The router follows the same rule: it reports any quarantined row it
    /// inspects as <see cref="PlacementRejectReason.Quarantined"/> (503, payload-free, no Retry-After), ahead of
    /// <see cref="PlacementRejectReason.ShardMismatch"/>, never as <see cref="PlacementRejectReason.Occupied"/>,
    /// <see cref="PlacementRejectReason.Retired"/> or <see cref="PlacementRejectReason.MissingIdentity"/>. So neither the
    /// catalog nor the router answers 409 or 410 for a quarantined row.
    /// </para>
    /// <para>
    /// Provider obligation: the only identity in the <see cref="Identity.ReservedIdNamespace"/> root this call inserts
    /// is <c>sentinel.For(target)</c>, the canonical sentinel of the create target it reserves in the same call. A
    /// control marker, an id in the root's unassigned part, a case variant or a sentinel on another shard or type
    /// cannot be expressed as an input, and a <paramref name="target"/> in the root is refused.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="unit"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="target"/> is in the reserved root; the provider refuses it before any read or insert.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="placementEpoch"/> is less than 1.</exception>
    /// <exception cref="PlacementConflictException">
    /// Only once any row already held at <paramref name="target"/> agrees with its own stored key's assignment: the
    /// identity already has that row (<see cref="PlacementRejectReason.Retired"/> when it is retired,
    /// <see cref="PlacementRejectReason.Occupied"/> when it is reserved or committed), or <paramref name="placementKey"/>'s
    /// assignment names another shard (<see cref="PlacementRejectReason.ShardMismatch"/>). Never for a quarantined row
    /// (see the <see cref="PlacementUnavailableException"/> entry). The check sees the unit's own provisional rows, so the
    /// conflict is publishable only under the rule in the Units remarks.
    /// <para>
    /// For the pair, these conflicts apply only to a complete pair (see the remarks), or while no row is held at
    /// <c>sentinel.For(target)</c> and no row at <paramref name="target"/> is held by
    /// <paramref name="reservationOwner"/>. A half pair is the <see cref="PlacementUnavailableException"/> entry's.
    /// </para>
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// The key has no assignment. Admission reserves only after resolving a <see cref="Target"/> from that assignment,
    /// so its absence here means the directory is inconsistent with the caller's read, not an expected conflict. The
    /// caller must abort the unit; it must not retry the reserve or treat the key as unassigned. So is a shard that is not
    /// registered, the target's or the one <paramref name="placementKey"/>'s assignment names. Likewise, a row already
    /// held at <paramref name="target"/> that disagrees with its own stored key's assignment is inconsistent data,
    /// never an <see cref="PlacementRejectReason.Occupied"/>, <see cref="PlacementRejectReason.Retired"/> or
    /// <see cref="PlacementRejectReason.ShardMismatch"/> conflict, whatever <paramref name="placementKey"/>'s assignment
    /// says. So is a row already held in the reserved root that is not a canonical sentinel in
    /// <see cref="IdentityState.Reserved"/>. A trusted row already held at <paramref name="target"/> in
    /// <see cref="IdentityState.Quarantined"/> is reported here too, ahead of every reservation conflict including
    /// <see cref="PlacementRejectReason.ShardMismatch"/>: a payload-free 503, never
    /// <see cref="PlacementRejectReason.Occupied"/> or <see cref="PlacementRejectReason.Retired"/>, matching the router's
    /// <see cref="PlacementRejectReason.Quarantined"/>. So is an assignment whose epoch is not
    /// <paramref name="placementEpoch"/>, after those checks and ahead of <see cref="PlacementRejectReason.ShardMismatch"/>:
    /// the key was reassigned after the claim pinned it, so the admission is stale and nothing is recorded; the caller
    /// retries with a fresh admission.
    /// <para>
    /// For the pair, a half pair (see the remarks) is inconsistent data too, payload-free, ahead of every conflict and
    /// never repaired: a row held at <c>sentinel.For(target)</c> with no row at <paramref name="target"/>, or not
    /// carrying the target row's key, owner and placement epoch; or a target held by
    /// <paramref name="reservationOwner"/>, in any state, with no row at <c>sentinel.For(target)</c>. A complete pair is
    /// not.
    /// </para>
    /// </exception>
    Task<ReservedCreate> ReserveCreateAsync(
        QualifiedIdentity target,
        SentinelId sentinel,
        PlacementKey placementKey,
        long placementEpoch,
        ReservationOwner reservationOwner,
        IPlacementUnitOfWork unit,
        CancellationToken cancellationToken = default);

    /// <summary>Moves an identity row one step along its lifecycle.</summary>
    /// <param name="expected">The full row the caller read; compared field by field under lock.</param>
    /// <param name="nextState">
    /// A legal successor of the expected state. The legal successors are exactly: <see cref="IdentityState.Committed"/>
    /// from <see cref="IdentityState.Reserved"/> on create proof; <see cref="IdentityState.Retired"/> from
    /// <see cref="IdentityState.Committed"/> on delete proof; <see cref="IdentityState.Quarantined"/> from
    /// <see cref="IdentityState.Committed"/> on census evidence of an unexpected external delete; and
    /// <see cref="IdentityState.Committed"/> or <see cref="IdentityState.Retired"/> from
    /// <see cref="IdentityState.Quarantined"/>, only by the fenced, audited operator procedure. A sentinel has no legal
    /// successor.
    /// </param>
    /// <param name="unit">The live unit the transition joins; it is provisional until that unit commits.</param>
    /// <param name="cancellationToken">Cancels the transition.</param>
    /// <returns>
    /// The row in its new state, provisional and private to <paramref name="unit"/> until it commits. The key, epoch and
    /// original reservation owner are unchanged.
    /// </returns>
    /// <remarks>
    /// The caller supplies the proof reference in the evidence passed to <see cref="IPlacementUnitOfWork.CommitAsync"/>,
    /// not to this call. The unit fills or validates the identity and original owner from the frozen row, but cannot
    /// derive proof. It verifies that the reference identifies what the transition requires for that exact identity and
    /// target: certified, attributable create proof from <see cref="IdentityState.Reserved"/> to
    /// <see cref="IdentityState.Committed"/>; delete proof from <see cref="IdentityState.Committed"/> to
    /// <see cref="IdentityState.Retired"/>; census evidence from <see cref="IdentityState.Committed"/> to
    /// <see cref="IdentityState.Quarantined"/>; and, out of <see cref="IdentityState.Quarantined"/>, the operator's
    /// attribution and audited attestation naming the resulting state, never a create or delete proof. The requirement
    /// follows the transition, not the next state alone. The reference must carry the proof's origin activation: the
    /// current activation or a
    /// predecessor in its verified activation lineage. The record itself always carries the current activation.
    /// A missing or mismatched reference or invalid origin dooms the unit and makes commit throw
    /// <see cref="ArgumentException"/> before any append.
    /// <para>
    /// A <see cref="SentinelId"/> is never transitioned, whatever proof is offered. <see cref="IdentityRecord"/> can hold a
    /// sentinel only in <see cref="IdentityState.Reserved"/>, whose only successor would be
    /// <see cref="IdentityState.Committed"/>, so a sentinel has no legal successor and the call throws
    /// <see cref="ArgumentException"/> before the provider reads anything.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="unit"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="nextState"/> is not a legal successor of the expected state, or <paramref name="expected"/> is a
    /// sentinel, which has none. Thrown before the provider reads anything.
    /// </exception>
    /// <exception cref="PlacementConflictException">
    /// Only once the current row is trusted (see the <see cref="PlacementUnavailableException"/> entry), differs from
    /// <paramref name="expected"/> and is not quarantined: <see cref="PlacementRejectReason.Retired"/> when it is
    /// retired, otherwise <see cref="PlacementRejectReason.Occupied"/>. The catalog's conflict set is unchanged:
    /// <see cref="PlacementConflictException"/> refuses <see cref="PlacementRejectReason.Quarantined"/>. The comparison
    /// sees the unit's own provisional rows, so the conflict is publishable only under the rule in the Units remarks.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// Raised before the row is compared with <paramref name="expected"/>, whether or not they match. Under the mutation
    /// locks the provider validates the persisted state itself, not only its counts: exactly one current identity row
    /// for the expected identity, well formed (a defined <see cref="IdentityState"/>, key, owner and epoch), and exactly
    /// one assignment for that row's stored key, well formed and on a registered shard whose alias and
    /// <see cref="Assignment.PlacementEpoch"/> match the row. An absent row (identity rows are never deleted), more than
    /// one row, a malformed row or assignment, a row in the reserved root that is not a canonical sentinel in
    /// <see cref="IdentityState.Reserved"/>, a missing or ambiguous assignment, an unregistered shard, or an alias or
    /// epoch mismatch is inconsistent data. It is never a <see cref="PlacementRejectReason.Retired"/> or
    /// <see cref="PlacementRejectReason.Occupied"/> conflict, and no comparison with <paramref name="expected"/>
    /// happens first.
    /// <para>
    /// Also raised, after that validation, when the trusted current row is <see cref="IdentityState.Quarantined"/> and
    /// differs from <paramref name="expected"/>: a payload-free 503, never <see cref="PlacementRejectReason.Occupied"/>
    /// or <see cref="PlacementRejectReason.Retired"/>, matching the router's
    /// <see cref="PlacementRejectReason.Quarantined"/>. So a duplicated census event (expected
    /// <see cref="IdentityState.Committed"/> against the already quarantined row) appends nothing. A quarantined row
    /// that equals <paramref name="expected"/>, the operator procedure's own transition, is not refused here.
    /// </para>
    /// </exception>
    Task<IdentityRecord> TransitionAsync(
        IdentityRecord expected,
        IdentityState nextState,
        IPlacementUnitOfWork unit,
        CancellationToken cancellationToken = default);
}
