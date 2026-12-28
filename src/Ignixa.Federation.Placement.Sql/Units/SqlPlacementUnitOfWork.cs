using System.Data;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The one SQL Server unit of work the catalog and the ledger share: a connection and transaction that hold shared
/// activation fence F and every lock in K from <see cref="SqlPlacementUnits.BeginAsync(PlacementLockSet, CancellationToken)"/>
/// until the transaction ends. Opened only by <see cref="SqlPlacementUnits"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sealed commit, ledger changes only (A3.3a).</b> A provider registers each effective change it made through the
/// unit (<see cref="RecordChange"/>; only the ledger claim does so yet). <see cref="CommitAsync"/> then matches the
/// caller's drafts to those changes, appends every record and the manifest through <see cref="IEvidenceWriter"/> while
/// F and K are held, persists the attempt, receipts, chain heads and pending membership in the same transaction,
/// commits once, and settles its own attempt in a fresh transaction; only a verified seal makes the unit
/// <see cref="PlacementUnitOutcome.CommittedAndSealed"/>. A catalog change (<see cref="RecordEffectiveChange"/>) commits
/// only as far as a rebuild restores it: the per-kind rule (A3.3c-2c-2) refuses any other, and the unit rolls back without
/// COMMIT.
/// </para>
/// <para>
/// <b>Settle before any write.</b> An ordinary unit that found an unsettled attempt on one of its keys when it opened
/// refuses every operation, and <see cref="CommitAsync"/>, with <see cref="PlacementSettlementRequiredException"/>, so
/// the runner settles it first.
/// </para>
/// <para>
/// <b>Commit phases.</b> <see cref="CommitStarted"/> is set on entry, before any statement that could commit. Every
/// failure before COMMIT is sent rolls back and surfaces as <see cref="PlacementUnavailableException"/>, except drafts
/// that do not match the unit's changes, which roll back with <see cref="ArgumentException"/>. A failure while COMMIT is
/// in flight is an unknown outcome (<see cref="SqlUnitCommit.Unknown"/>): never reported as rolled back, never
/// restarted, and left to settlement, so the caller gets the payload-free 503. A committed attempt whose own settlement
/// does not seal it is also 503; its pending membership blocks its keys until a later settlement.
/// </para>
/// <para>
/// Single sequential caller; not thread-safe. A failed lock check (<see cref="RequireLocks"/>) dooms the unit.
/// </para>
/// </remarks>
internal sealed class SqlPlacementUnitOfWork : IPlacementUnitOfWork, ISqlUnitContext
{
    // Every unit reads each chain's head. ChainHead and Attempt are read by their whole primary keys. Receipt is sought by
    // position (FORCESEEK, #178): UQ_Receipt_Position is its only index a position can seek, and it covers AttemptId (the
    // clustered key) but not ContentHash, so the plan is that seek and a key lookup. Unhinted, a nearly empty Receipt was
    // scanned and waited on another unit's uncommitted receipts (CI run 52293629350).
    private const string ReadHead =
        """
        SELECT h.[Sequence], h.[ContentHash], h.[AttemptId], a.[ManifestContentHash], r.[AttemptId], r.[ContentHash]
        FROM [unit].[ChainHead] h WITH (READCOMMITTEDLOCK)
        LEFT JOIN [unit].[Attempt] a WITH (READCOMMITTEDLOCK) ON a.[AttemptId] = h.[AttemptId]
        LEFT JOIN [unit].[Receipt] r WITH (READCOMMITTEDLOCK, FORCESEEK) ON r.[Stream] = h.[Stream] AND r.[RecordKey] = h.[RecordKey] AND r.[Sequence] = h.[Sequence]
        WHERE h.[Stream] = @stream AND h.[RecordKey] = @key;
        """;

    // The runtime's only way to insert an attempt (placement/0004): the row and, for a catalog count of at least 1, its
    // range in the same call, which takes C. Its results are OUTPUT parameters, never a result set.
    private const string InsertAttempt = "[placement].[InsertAttempt]";

    private const string InsertReceipt =
        """
        INSERT INTO [unit].[Receipt] ([AttemptId], [Ordinal], [Stream], [RecordKey], [Sequence], [ContentHash])
        VALUES (@attempt, @ordinal, @stream, @key, @sequence, @hash);
        """;

    // A chain's first record inserts its head; the primary key makes a concurrent or stale genesis fail.
    private const string InsertHead =
        """
        INSERT INTO [unit].[ChainHead] ([Stream], [RecordKey], [Sequence], [ContentHash], [AttemptId])
        OUTPUT INSERTED.[Sequence]
        VALUES (@stream, @key, @sequence, @hash, @attempt);
        """;

    // Every later record advances its head by a compare-and-set on the predecessor's position and content hash.
    private const string AdvanceHead =
        """
        UPDATE [unit].[ChainHead] SET [Sequence] = @sequence, [ContentHash] = @hash, [AttemptId] = @attempt
        OUTPUT INSERTED.[Sequence]
        WHERE [Stream] = @stream AND [RecordKey] = @key AND [Sequence] = @previous AND [ContentHash] = @previousHash;
        """;

    private const string InsertMembership =
        """
        INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId])
        VALUES (@class, @keyed, @seq, @attempt);
        """;

    // What the attempt actually wrote, as one aggregate row whatever the session's ROWCOUNT.
    private const string CountWritten =
        """
        SELECT (SELECT COUNT_BIG(*) FROM [unit].[Receipt] WHERE [AttemptId] = @attempt),
               (SELECT COUNT_BIG(*) FROM [unit].[PendingMembership] WHERE [AttemptId] = @attempt);
        """;

    private readonly SqlPlacementUnits _units;
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;
    private readonly Guid? _unsettled;
    private readonly List<UnitChange> _changes = [];

    // A3.3c-1 (Addendum 9 R3): the claims this unit won, and the create pairs it reserved, matched at freeze.
    private readonly List<LedgerIntent> _winningClaims = [];
    private readonly List<ReservedCreate> _reservedCreates = [];

    // A3.3c-2b: every catalog write the unit made, as the catalog recorded it, read back at freeze.
    private readonly List<CatalogWrite> _catalogWrites = [];
    private State _state = State.Open;

    // A3.3c-2c-2: the record key each registered effective change named, or null for one registered with none.
    private readonly List<string?> _effectiveChanges = [];
    private bool _deadlockVictim;
    private bool _commitStarted;

    // The step StageAsync is in, so a failure there records which step refused the unit (RefusedAt).
    private SqlUnitStage _stage;
    private PlacementUnitOutcome _outcome;

    internal SqlPlacementUnitOfWork(
        SqlPlacementUnits units, SqlConnection connection, SqlTransaction transaction, Guid activationId, PlacementLockSet locks, Guid? unsettled)
    {
        _units = units;
        _connection = connection;
        _transaction = transaction;
        ActivationId = activationId;
        Locks = locks;
        _unsettled = unsettled;
    }

    private enum State
    {
        Open,
        Doomed,
        Committing,
        Finished,
        Disposed,
    }

    /// <inheritdoc/>
    public Guid ActivationId { get; }

    /// <inheritdoc/>
    public PlacementLockSet Locks { get; }

    /// <summary>
    /// Always <see langword="null"/>: this provider opens K-only units and takes no control stage M or E yet.
    /// </summary>
    public PlacementControlStages? Stages => null;

    /// <inheritdoc/>
    public bool CommitStarted
    {
        get
        {
            ObjectDisposedException.ThrowIf(_state == State.Disposed, this);
            return _commitStarted;
        }
    }

    /// <inheritdoc/>
    public PlacementUnitOutcome Outcome
    {
        get
        {
            ObjectDisposedException.ThrowIf(_state == State.Disposed, this);
            return _outcome;
        }
    }

    /// <summary>
    /// Gets the freeze-time create pair match's result (Addendum 9 R3): <see langword="null"/> until <see cref="CommitAsync"/>
    /// reaches it, then whether the newly reserved pairs equal, as whole pairs (target and epoch, sentinel, key, owner), exactly
    /// the pairs <see cref="CreateEvidence.PairsOf"/> derives from the unit's winning claims. Both a mismatch and the later catalog
    /// commit refusal are the same payload-free 503, so this tells which one refused the unit.
    /// </summary>
    internal bool? CreatePairsMatched { get; private set; }

    /// <summary>
    /// Gets the freeze-time catalog read-back's result (A3.3c-2b): <see langword="null"/> until <see cref="CommitAsync"/>
    /// reaches it, or when the read itself failed; then whether every catalog row the unit wrote read back exactly as the
    /// catalog recorded it, and the recorded writes are exactly the unit's Placement-stream changes
    /// (<see cref="CatalogReadBack"/>). A unit refused there has <see cref="RefusedAt"/>
    /// <see cref="SqlUnitStage.CatalogReadBack"/> and never reaches the pair match.
    /// </summary>
    internal bool? CatalogRowsVerified { get; private set; }

    /// <summary>
    /// Gets the first catalog version <c>[placement].[InsertAttempt]</c> allocated to this unit's attempt: <see langword="null"/>
    /// until the attempt is inserted, and for an attempt with no catalog member. A unit refused by the catalog commit refusal
    /// (the per-kind rule, in R2's slot) after its insert rolls the allocation back, so this tells that refusal apart from
    /// one before the insert.
    /// </summary>
    internal long? AllocatedCatalogFirst { get; private set; }

    /// <summary>
    /// Gets the step that refused the unit before COMMIT, or <see langword="null"/> while none has; see
    /// <see cref="SqlUnitStage"/>.
    /// </summary>
    internal SqlUnitStage? RefusedAt { get; private set; }

    /// <summary>Gets what happened to COMMIT; <see cref="SqlUnitCommit.NotSent"/> until <see cref="CommitAsync"/> decides.</summary>
    internal SqlUnitCommit Commit { get; private set; }

    /// <summary>
    /// Whether <paramref name="units"/> is the instance that opened this unit: a store must take only its own units, and
    /// a unit another instance opened (another database, with the same activation and key) is foreign by reference.
    /// </summary>
    /// <param name="units">The candidate opener.</param>
    /// <returns><see langword="true"/> when <paramref name="units"/> opened this unit.</returns>
    internal bool OpenedBy(SqlPlacementUnits units) => ReferenceEquals(_units, units);

    /// <inheritdoc/>
    SqlConnection ISqlUnitContext.Connection => Usable()._connection;

    /// <inheritdoc/>
    SqlTransaction ISqlUnitContext.Transaction => Usable()._transaction;

    /// <summary>
    /// Records an effective change a provider sharing this unit makes through it, a catalog row it inserts or changes or
    /// an identity it reserves, naming the record key of each placement record it registers for the change
    /// (<see cref="RecordChange"/>). At freeze the effective changes and the unit's placement drafts must match one to one
    /// by record key; a change recorded with no key matches nothing. The provider records it by the rules of
    /// <see cref="RecordChange"/>: after a locked read decides to write and before the statement runs, or, for a write
    /// that can lose at execution, after its <c>OUTPUT</c> confirms the win.
    /// </summary>
    /// <param name="recordKeys">The record key of each placement record the change registers.</param>
    /// <exception cref="InvalidOperationException">The unit is no longer usable.</exception>
    internal void RecordEffectiveChange(params string[] recordKeys)
    {
        _ = Usable();
        if (recordKeys.Length == 0)
        {
            _effectiveChanges.Add(null);
        }
        else
        {
            _effectiveChanges.AddRange(recordKeys);
        }
    }

    /// <summary>Gets the record keys the registered effective changes named, in order; null for a change that named none.</summary>
    internal IReadOnlyList<string?> EffectiveChanges => _effectiveChanges;

    /// <summary>Gets the changes registered so far, in order; a provider builds its drafts from its own.</summary>
    internal IReadOnlyList<UnitChange> Changes => _changes;

    /// <summary>Registers a claim the unit won, for the freeze-time create pair match.</summary>
    /// <param name="claim">The winning claim; its claim facts name the pairs it must have reserved.</param>
    internal void RecordWinningClaim(LedgerIntent claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        _winningClaims.Add(claim);
    }

    /// <summary>
    /// Registers a create pair the unit reserved: for the freeze-time match against its winning claims, and its two
    /// identity rows and pair row for the freeze-time read-back, so the read-back checks exactly the pair the match sees.
    /// </summary>
    /// <param name="pair">The reserved pair, as the catalog returned it.</param>
    /// <param name="ids">The keyed ids the reservation wrote its rows under, from the locks it already holds.</param>
    internal void RecordReservedCreate(ReservedCreate pair, CreateKeyIds ids)
    {
        ArgumentNullException.ThrowIfNull(pair);
        _catalogWrites.Add(CatalogWrite.Reserve(pair, ids));
        _reservedCreates.Add(pair);
    }

    /// <summary>Registers an assignment a claim inserts, for the freeze-time read-back.</summary>
    /// <param name="assignment">The assignment inserted.</param>
    /// <param name="placementKeyId">The keyed id it is inserted under, from the lock the claim already holds.</param>
    internal void RecordClaimedAssignment(Assignment assignment, string placementKeyId) =>
        _catalogWrites.Add(CatalogWrite.Claim(assignment, placementKeyId));

    /// <summary>Registers an identity row a transition leaves, for the freeze-time read-back.</summary>
    /// <param name="written">The row after the transition.</param>
    /// <param name="identityKeyId">The row's keyed id, from the lock the transition already holds.</param>
    /// <param name="placementKeyId">The keyed id of the row's key, as the transition's update names it.</param>
    internal void RecordIdentityTransition(IdentityRecord written, string identityKeyId, string placementKeyId) =>
        _catalogWrites.Add(CatalogWrite.Transition(written, identityKeyId, placementKeyId));

    /// <summary>Gets the catalog writes registered so far, in order.</summary>
    internal IReadOnlyList<CatalogWrite> CatalogWrites => _catalogWrites;

    /// <summary>
    /// Registers a sealable effective change a provider makes through the unit. <see cref="CommitAsync"/> matches the
    /// caller's drafts one to one, in order, against the registered changes. The unit must hold the change's evidence
    /// head lock; a provider requires it with its other locks before writing.
    /// </summary>
    /// <remarks>
    /// When a provider records depends on where its write can lose. A write decided under the held locks records after its
    /// locked read decides to write and before the statement runs. A compare-and-set that can lose at execution records
    /// only after its <c>OUTPUT</c> confirms the win. Either way a decided loss records nothing, and any failure after
    /// recording dooms the unit.
    /// </remarks>
    /// <param name="change">The change, with the facts and head lock the provider derived.</param>
    /// <exception cref="ArgumentException">
    /// The change's head lock is not an evidence head lock, or the change is a placement <c>Assigned</c> after its chain's
    /// genesis (A3.3c-2c-1: no rebuild restores one); the unit is doomed.
    /// </exception>
    /// <exception cref="PlacementLockWideningRequiredException">The unit does not hold the head lock; the unit is doomed.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer usable.</exception>
    internal void RecordChange(UnitChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.HeadLock is null || change.HeadLock.Class != PlacementLockClass.EvidenceHead)
        {
            Doom();
            throw new ArgumentException("A change needs its chain's evidence head lock.", nameof(change));
        }

        // Every provider registers here, so this is the one place a later Assigned (a reassignment) is refused until a
        // rebuild can restore one.
        if (change.Stream == EvidenceStream.Placement && change.Transition == EvidenceTransitions.Assigned && change.Sequence != 1)
        {
            Doom();
            throw new ArgumentException("A placement Assigned is only its chain's genesis.", nameof(change));
        }

        RequireLocks([change.HeadLock]);
        _changes.Add(change);
    }

    /// <summary>
    /// Checks that the unit can still run a provider's operation: open, with its transaction not ended underneath it, and
    /// then with no unsettled predecessor on its keys. A provider calls it first, outside the scope in which its own
    /// failures doom the unit, so these refusals leave the unit as it is.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit is no longer usable: doomed, committing, finished or disposed.</exception>
    /// <exception cref="PlacementSettlementRequiredException">The unit is usable, and a predecessor attempt on a locked key is unsettled.</exception>
    internal void RequireUsable() => _ = Usable();

    /// <summary>Asks for the settlement of the unsettled attempt the unit found on one of its keys when it opened, if any.</summary>
    /// <exception cref="PlacementSettlementRequiredException">A predecessor attempt on a locked key is unsettled.</exception>
    internal void ThrowIfSettlementRequired()
    {
        if (_unsettled is Guid predecessor)
        {
            throw new PlacementSettlementRequiredException(predecessor);
        }
    }

    /// <summary>
    /// Checks, before any write under them, that <see cref="Locks"/> covers <paramref name="keys"/>. An undeclared key
    /// dooms the unit and asks <see cref="PlacementUnitRunner"/> to restart the whole body under the wider set.
    /// </summary>
    /// <param name="keys">The keys the next operation needs.</param>
    /// <exception cref="PlacementLockWideningRequiredException">A key is outside <see cref="Locks"/>.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer usable.</exception>
    internal void RequireLocks(IReadOnlyCollection<PlacementLockKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        _ = Usable();
        if (!keys.All(Locks.Covers))
        {
            _state = State.Doomed;
            throw new PlacementLockWideningRequiredException(Locks, keys);
        }
    }

    /// <summary>
    /// Records that a statement on the unit was chosen as a deadlock victim, so the server has rolled the transaction
    /// back. The unit is doomed; a later <see cref="CommitAsync"/>, from a body that caught the signal, repeats it before
    /// commit starts, so the runner restarts rather than report anything committed.
    /// </summary>
    internal void MarkDeadlockVictim()
    {
        _deadlockVictim = true;
        Doom();
    }

    /// <summary>Marks the unit doomed after a statement on it failed; it can then only be disposed.</summary>
    internal void Doom()
    {
        if (_state == State.Open)
        {
            _state = State.Doomed;
        }
    }

    /// <inheritdoc/>
    public async Task CommitAsync(IReadOnlyList<EvidenceDraft> evidence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (_deadlockVictim && _state == State.Doomed)
        {
            // Nothing can commit: the deadlock rolled the transaction back. Repeat the restart signal before commit starts.
            throw new PlacementDeadlockVictimException();
        }

        if (_state != State.Open)
        {
            throw new InvalidOperationException("The placement unit is no longer usable.");
        }

        // Before commit starts, so the runner can still settle the predecessor and restart.
        ThrowIfSettlementRequired();

        // Freeze: from here nothing else runs on the unit, and the phase is set before any statement that could commit.
        _state = State.Committing;
        _commitStarted = true;
        EvidenceDraft[] frozen = [.. evidence];

        // At freeze, before the pair match and any evidence append (A3.3c-2b): every catalog row the unit wrote reads back,
        // under F and K and before C, exactly as the catalog recorded it, and the recorded writes are exactly what the
        // unit's Placement-stream changes say it wrote. A write is decided by the keys its OUTPUT returns, which a trigger
        // that alters the stored row does not change; this is where such a row is refused.
        try
        {
            CatalogRowsVerified = await CatalogReadBack.VerifyAsync(
                    _connection, _transaction, _units.CommandTimeoutSeconds, _catalogWrites, _changes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // A store failure or the caller's cancellation, before COMMIT: payload-free, as every staging failure is.
            RefusedAt = SqlUnitStage.CatalogReadBack;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (!CatalogRowsVerified.Value)
        {
            RefusedAt = SqlUnitStage.CatalogReadBack;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // At freeze, before any evidence append (Addendum 9 R3): the newly reserved pairs equal, as whole pairs (target and
        // epoch, sentinel, key, owner), exactly the pairs CreateEvidence.PairsOf derives from the claims this unit won. A
        // missing, extra, duplicate or differing pair aborts the unit.
        CreatePairsMatched = CreatePairs.MatchAtFreeze(_winningClaims, _reservedCreates);
        if (!CreatePairsMatched.Value)
        {
            RefusedAt = SqlUnitStage.PairMatch;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // At freeze, before any evidence append (A3.3c-2c-1): the unit's placement geneses are exactly what the pairs its
        // winning claims owe derive, by the rule a rebuild applies (PlacementCoverage), so the unit can commit only what a
        // rebuild restores. The match above alone checks owners and sentinels; this one refuses a standalone Assigned, an
        // Assigned no owed pair accounts for, and creates under one key that disagree on its shard or epoch. It derives
        // record keys under F and K (UnitChanges.PlacementCovered counts them); none for a unit that owes no pair. A protector
        // that fails there (disposed, or a remote one, #159) is a store failure at freeze like its neighbours': rolled back,
        // payload-free, nothing of its failure passed on.
        bool covered;
        try
        {
            covered = UnitChanges.PlacementCovered(_units.Keys, [.. _winningClaims.SelectMany(CreateEvidence.PairsOf)], _changes);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            covered = false;
        }

        if (!covered)
        {
            RefusedAt = SqlUnitStage.PlacementCoverage;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (_effectiveChanges.Count != 0 && _changes.Count == 0)
        {
            // A permanent guard, not the catalog commit refusal: an effective change registered without its evidence
            // would otherwise take the no-change commit path below and commit unsealed.
            RefusedAt = SqlUnitStage.EffectiveChangeWithoutEvidence;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (_changes.Count == 0)
        {
            if (frozen.Length > 0)
            {
                RefusedAt = SqlUnitStage.DraftMatch;
                await RollBackAsync().ConfigureAwait(false);
                throw new ArgumentException("A unit with no effective change takes an empty evidence list.", nameof(evidence));
            }

            await CommitTransactionAsync(cancellationToken).ConfigureAwait(false);
            _outcome = PlacementUnitOutcome.NoEffectiveChange;
            return;
        }

        EvidenceDraft[] bound;
        try
        {
            bound = UnitChanges.Bind(_changes, frozen, ActivationId);
        }
        catch (ArgumentException)
        {
            // The caller's drafts do not match what the unit changed: invalid evidence, nothing appended.
            RefusedAt = SqlUnitStage.DraftMatch;
            await RollBackAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            RefusedAt = SqlUnitStage.DraftMatch;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // Each Claimed must name the payload hash of the ClaimFacts record before it. Both come from the provider, so a
        // disagreement is the unit's fault: 503, nothing appended.
        if (!UnitChanges.ClaimFactsAgree(bound))
        {
            RefusedAt = SqlUnitStage.ClaimFactsAgreement;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // A census claim is administered, never dispatched (#169): the census kind and Administered agree both ways over
        // the bound drafts, before any append. Provider facts again, so a disagreement is the unit's: 503.
        if (!AdministeredClaims.AgreeAtFreeze(bound))
        {
            RefusedAt = SqlUnitStage.AdministeredAgreement;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        Guid attemptId = Guid.NewGuid();
        try
        {
            await StageAsync(attemptId, bound, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // Before COMMIT every failure rolls back: a failed or uncertain append, a stale head, a store error or the
            // caller's cancellation. Payload-free: a SQL error can quote key values. Durable evidence of the attempt
            // stays noncanonical: no SQL attempt row refers to it.
            RefusedAt = _stage;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        await CommitTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Committed. Only a verified seal, written and recorded in a fresh F+K transaction, makes the unit's work
        // visible; anything else leaves its pending membership to block its keys until a later settlement.
        AttemptOutcome settled;
        try
        {
            settled = await _units.Settler.SettleAsync(attemptId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            throw new PlacementUnavailableException();
        }

        if (settled != AttemptOutcome.CommittedSealed)
        {
            throw new PlacementUnavailableException();
        }

        _outcome = PlacementUnitOutcome.CommittedAndSealed;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_state == State.Disposed)
        {
            return;
        }

        if (_state is State.Open or State.Doomed)
        {
            await RollBackAsync().ConfigureAwait(false);
        }

        _state = State.Disposed;
        await _transaction.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    // Sends COMMIT once the unit is known live and the caller has not cancelled; the unit is Committing. Each exit before
    // COMMIT is sent records the commit preflight as the step that refused the unit; once COMMIT is sent, RefusedAt stays
    // unset, because the outcome is unknown, not a refusal.
    private async Task CommitTransactionAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            RefusedAt = SqlUnitStage.CommitPreflight;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (!await IsLiveAsync().ConfigureAwait(false))
        {
            // The transaction already ended without this unit sending COMMIT, as after a deadlock or error the body
            // swallowed, or the session's death. It is known not committed only because nothing else may end it: a
            // provider never commits, rolls back or replaces the unit's transaction (ISqlUnitContext). So a rollback,
            // never an unknown outcome and never success.
            RefusedAt = SqlUnitStage.CommitPreflight;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // The probe ran without the caller's token; a cancellation that arrived meanwhile still rolls back, because
        // COMMIT has not been sent.
        if (cancellationToken.IsCancellationRequested)
        {
            RefusedAt = SqlUnitStage.CommitPreflight;
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        Commit = SqlUnitCommit.Unknown;
        try
        {
            // Once sent, COMMIT's outcome is known only from a confirmed reply; its cancellation proves nothing.
            await _transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is SqlException or InvalidOperationException)
        {
            // Unknown, not rolled back: settlement decides it, and the caller gets the payload-free 503.
            _state = State.Finished;
            throw new PlacementUnavailableException();
        }

        Commit = SqlUnitCommit.Committed;
        _state = State.Finished;

        // Release the pooled connection now, not at disposal: settlement opens its own from the same pool, and a unit that
        // kept this one could wait on itself (Max Pool Size=1) or exhaust a busy pool. Nothing runs on it after COMMIT.
        await _transaction.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    // The precommit sequence under F and K: read each chain's head latest-committed, append every record bound to its
    // actual predecessor receipt, append the manifest, then persist the attempt, receipts, heads and pending membership
    // in the unit's transaction and check what was written. Blob I/O here is allowed: only C forbids it, and C is not
    // taken by a ledger-only unit.
    private async Task StageAsync(Guid attemptId, EvidenceDraft[] bound, CancellationToken cancellationToken)
    {
        IEvidenceWriter writer = _units.Writer;
        _stage = SqlUnitStage.ChainHeadRead;
        var heads = new Dictionary<(EvidenceStream Stream, string RecordKey), StoredHead>();
        foreach ((EvidenceStream Stream, string RecordKey) chain in bound.Select(d => (d.Stream, d.RecordKey)).Distinct())
        {
            if (await ReadHeadAsync(chain.Stream, chain.RecordKey, cancellationToken).ConfigureAwait(false) is { } head)
            {
                heads[chain] = head;
            }
        }

        HeadStep[] steps = UnitChanges.PlanHeads(bound, heads.ToDictionary(h => h.Key, h => h.Value.Sequence));
        _stage = SqlUnitStage.EvidenceAppend;
        var members = new ManifestMember[bound.Length];
        var dependencies = new Dictionary<Guid, ManifestReceipt>();
        var inUnit = new Dictionary<(EvidenceStream, string), EvidenceReceipt>();
        for (int i = 0; i < bound.Length; i++)
        {
            EvidenceDraft draft = bound[i];
            (EvidenceStream, string) chain = (draft.Stream, draft.RecordKey);
            byte[] key = Convert.FromHexString(draft.RecordKey);
            EvidenceReceipt? predecessor = null;
            if (inUnit.TryGetValue(chain, out EvidenceReceipt? earlier))
            {
                predecessor = earlier;
            }
            else if (heads.TryGetValue(chain, out StoredHead? head))
            {
                predecessor = EvidenceReceipt.ForRecord(head.AttemptId, draft.Stream, key, head.Sequence, head.ContentHash);
                dependencies.TryAdd(head.AttemptId, new ManifestReceipt(head.AttemptId, head.ManifestContentHash));
            }

            EvidenceRecord record = draft.Bind(attemptId, predecessor);
            EvidenceReceipt receipt = await _units.BoundedAsync(token => writer.AppendAsync(record, token), cancellationToken).ConfigureAwait(false);
            if (receipt != EvidenceReceipt.ForRecord(attemptId, draft.Stream, key, draft.Sequence, receipt.ContentHash))
            {
                // The writer returned a receipt for another position or attempt.
                throw new PlacementUnavailableException();
            }

            // The receipt is only a claim until the store reads the bytes it names back and they verify against its hash:
            // a hash of other bytes fails the read, and the bytes must be this decision.
            EvidenceRecord durable = await _units.BoundedAsync(token => writer.ReadRecordAsync(receipt, token), cancellationToken).ConfigureAwait(false);
            if (!SameDecision(durable, record))
            {
                throw new PlacementUnavailableException();
            }

            members[i] = new ManifestMember(receipt, predecessor);
            inUnit[chain] = receipt;
        }

        var manifest = new EvidenceManifest(
            attemptId, ActivationId, bound[0].Facts[UnitChanges.UnitBindingFact], members, Locks.Keys, EvidenceManifest.CanonicalDependencyOrder(dependencies.Values));
        ManifestReceipt manifestReceipt = await _units.BoundedAsync(token => writer.AppendManifestAsync(manifest, token), cancellationToken).ConfigureAwait(false);

        // As for records: the receipt must be the one the store reads back for this attempt's durable manifest.
        // Its contents must be the manifest built here, or SQL would commit against a manifest settlement cannot match.
        (EvidenceManifest Manifest, ManifestReceipt Receipt)? stored =
            await _units.BoundedAsync(token => writer.GetManifestAsync(attemptId, token), cancellationToken).ConfigureAwait(false);
        if (manifestReceipt.AttemptId != attemptId || stored is not { } read || read.Receipt != manifestReceipt || !SameManifest(read.Manifest, manifest))
        {
            throw new PlacementUnavailableException();
        }

        await PersistAsync(manifest, manifestReceipt, bound, steps, cancellationToken).ConfigureAwait(false);
        _stage = SqlUnitStage.CatalogCommitRefusal;

        // The per-kind rule (A3.3c-2c-2), in the slot of the catalog commit refusal it replaces (Addendum 9 R2), the last
        // staging rule: only CommitTransactionAsync's preflight (the caller's cancellation and the liveness probe,
        // RefusedAt = CommitPreflight), which writes nothing, runs between it and COMMIT. A unit with a placement member or
        // an effective change commits only what RebuildUnit restores: genesis Assigned and Reserved placement members,
        // genesis ClaimFacts and Claimed ledger members of no census claim, and effective changes matching the placement
        // members one to one by record key (UnitChanges.CatalogCommitAllowed); the freeze-time match and placement coverage
        // have already tied those members to the winning creates. Transitions, later members and anything unmatched stay
        // refused. Its failure rolls everything back, the attempt, its allocated range and the counter included; the unit's
        // evidence is appended by now and stays in the store as orphans, noncanonical because no attempt row refers to
        // them. Under WORM storage they cannot be removed, so whether this rule moves to freeze, before any append, is
        // decided with #168.
        if (!UnitChanges.CatalogCommitAllowed(bound, _effectiveChanges))
        {
            throw new PlacementUnavailableException();
        }
    }

    // The same manifest: attempt, activation, binding, ordered members with their predecessors, affected keys and dependencies.
    internal static bool SameManifest(EvidenceManifest durable, EvidenceManifest built) =>
        durable.AttemptId == built.AttemptId && durable.ActivationId == built.ActivationId && durable.UnitBinding == built.UnitBinding
        && durable.Members.SequenceEqual(built.Members)
        && durable.AffectedKeys.Keys.SequenceEqual(built.AffectedKeys.Keys)
        && durable.Dependencies.SequenceEqual(built.Dependencies);

    // The same decision as the one appended: everything but the time, which adoption may keep from an earlier append.
    // The payload compares byte for byte (key version and ciphertext) and is never decrypted.
    internal static bool SameDecision(EvidenceRecord durable, EvidenceRecord appended) =>
        durable.AttemptId == appended.AttemptId && durable.Stream == appended.Stream && durable.RecordKey == appended.RecordKey
        && durable.Sequence == appended.Sequence && durable.Transition == appended.Transition && durable.Target == appended.Target
        && durable.ActivationId == appended.ActivationId && durable.PrevHash == appended.PrevHash
        && Equals(durable.Draft.Payload, appended.Draft.Payload)
        && durable.Facts.Count == appended.Facts.Count
        && durable.Facts.All(fact => appended.Facts.TryGetValue(fact.Key, out string? value) && string.Equals(value, fact.Value, StringComparison.Ordinal));

    private async Task<StoredHead?> ReadHeadAsync(EvidenceStream stream, string recordKey, CancellationToken cancellationToken)
    {
        await using SqlCommand read = Command(ReadHead);
        read.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)stream });
        read.Parameters.Add(new SqlParameter("@key", SqlDbType.Binary, 32) { Value = Convert.FromHexString(recordKey) });
        await using SqlDataReader row = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await row.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The head must be its chain position's canonical receipt row (same stream, key and sequence, written by the same
        // attempt with the same hash), and its attempt row must name a manifest. Anything else fails closed before any
        // evidence is appended, rather than commit an advance settlement would then reject.
        return row[0] is long sequence && row[1] is byte[] hash && row[2] is Guid attempt && row[3] is byte[] manifest
            && row[4] is Guid receiptAttempt && receiptAttempt == attempt && row[5] is byte[] receiptHash && receiptHash.AsSpan().SequenceEqual(hash)
            ? new StoredHead(sequence, Convert.ToHexStringLower(hash), attempt, Convert.ToHexStringLower(manifest))
            : throw new PlacementUnavailableException();
    }

    private async Task PersistAsync(
        EvidenceManifest manifest, ManifestReceipt manifestReceipt, EvidenceDraft[] bound, HeadStep[] steps, CancellationToken cancellationToken)
    {
        Guid attemptId = manifest.AttemptId;

        // The attempt and, for n >= 1, its range in one call: n is derived from the frozen manifest (its Placement-stream
        // members), never supplied by a caller, so the range covers exactly the members settlement will seal. C, taken
        // inside the call for n >= 1, is held until COMMIT or rollback; after it the unit takes only row locks on its own
        // new rows and on chain heads its own K guards. ExecuteNonQuery reads past any result set a trigger returns; a
        // NULL sequence is a failure.
        _stage = SqlUnitStage.AttemptInsert;
        int catalogCount = manifest.CatalogMutations.Count;
        long attemptSeq;
        long? catalogFirst;
        await using (SqlCommand attempt = Command(InsertAttempt))
        {
            attempt.CommandType = CommandType.StoredProcedure;
            attempt.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = attemptId });
            attempt.Parameters.Add(new SqlParameter("@activationId", SqlDbType.UniqueIdentifier) { Value = ActivationId });
            attempt.Parameters.Add(Hash("@unitBinding", manifest.UnitBinding));
            attempt.Parameters.Add(Hash("@manifestContentHash", manifestReceipt.ContentHash));
            attempt.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = catalogCount });
            SqlParameter seq = attempt.Parameters.Add(new SqlParameter("@attemptSeq", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
            SqlParameter first = attempt.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
            await attempt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            attemptSeq = seq.Value is long inserted ? inserted : throw new PlacementUnavailableException();
            catalogFirst = first.Value as long?;
        }

        AllocatedCatalogFirst = catalogFirst;
        _stage = SqlUnitStage.CommittedRange;

        // The persisted range must give the seal settlement expects: exactly n versions for the manifest's n catalog
        // members (none for a ledger-only unit), and the manifest's own receipt (checked first, before the range).
        if (CommitSeal.FromCommitted(manifest, manifestReceipt, catalogCount, catalogFirst) is null)
        {
            throw new PlacementUnavailableException();
        }

        _stage = SqlUnitStage.Bookkeeping;
        for (int i = 0; i < manifest.Members.Count; i++)
        {
            ManifestMember member = manifest.Members[i];
            EvidenceReceipt receipt = member.Receipt;
            EvidenceStream stream = bound[i].Stream;
            byte[] key = Convert.FromHexString(bound[i].RecordKey);
            await using (SqlCommand insert = Command(InsertReceipt))
            {
                insert.Parameters.Add(new SqlParameter("@attempt", SqlDbType.UniqueIdentifier) { Value = attemptId });
                insert.Parameters.Add(new SqlParameter("@ordinal", SqlDbType.Int) { Value = i });
                insert.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)stream });
                insert.Parameters.Add(new SqlParameter("@key", SqlDbType.Binary, 32) { Value = key });
                insert.Parameters.Add(new SqlParameter("@sequence", SqlDbType.BigInt) { Value = receipt.Sequence });
                insert.Parameters.Add(Hash("@hash", receipt.ContentHash));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // One compare-and-set per record, so the head always names the chain's last receipt in this unit.
            await using SqlCommand head = Command(steps[i].IsGenesis ? InsertHead : AdvanceHead);
            head.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)stream });
            head.Parameters.Add(new SqlParameter("@key", SqlDbType.Binary, 32) { Value = key });
            head.Parameters.Add(new SqlParameter("@sequence", SqlDbType.BigInt) { Value = receipt.Sequence });
            head.Parameters.Add(Hash("@hash", receipt.ContentHash));
            head.Parameters.Add(new SqlParameter("@attempt", SqlDbType.UniqueIdentifier) { Value = attemptId });
            if (!steps[i].IsGenesis)
            {
                head.Parameters.Add(new SqlParameter("@previous", SqlDbType.BigInt) { Value = steps[i].PreviousSequence });
                head.Parameters.Add(Hash("@previousHash", member.Predecessor!.ContentHash));
            }

            // No OUTPUT row means the head moved since it was read: a stale head fails the unit.
            if (await head.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long advanced || advanced != receipt.Sequence)
            {
                throw new PlacementUnavailableException();
            }
        }

        foreach (PlacementLockKey key in Locks.Keys)
        {
            await using SqlCommand member = Command(InsertMembership);
            member.Parameters.Add(new SqlParameter("@class", SqlDbType.TinyInt) { Value = (byte)key.Class });
            member.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(key.Keyed) });
            member.Parameters.Add(new SqlParameter("@seq", SqlDbType.BigInt) { Value = attemptSeq });
            member.Parameters.Add(new SqlParameter("@attempt", SqlDbType.UniqueIdentifier) { Value = attemptId });
            await member.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using SqlCommand count = Command(CountWritten);
        count.Parameters.Add(new SqlParameter("@attempt", SqlDbType.UniqueIdentifier) { Value = attemptId });
        await using SqlDataReader written = await count.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await written.ReadAsync(cancellationToken).ConfigureAwait(false)
            || written[0] is not long receipts || receipts != manifest.Members.Count
            || written[1] is not long memberships || memberships != Locks.Keys.Count)
        {
            throw new PlacementUnavailableException();
        }
    }

    // Only this class's constant statements are passed; every value is a parameter.
#pragma warning disable CA2100
    private SqlCommand Command(string text) => new(text, _connection, _transaction) { CommandTimeout = _units.CommandTimeoutSeconds };
#pragma warning restore CA2100

    private static SqlParameter Hash(string name, string hex) => new(name, SqlDbType.Binary, 32) { Value = Convert.FromHexString(hex) };

    // Rolls back a transaction known not to have committed, ignoring the caller's token. If the session is already gone,
    // the server has rolled it back; closing the connection ends it either way.
    private async Task RollBackAsync()
    {
        Commit = SqlUnitCommit.RolledBack;
        try
        {
            await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is SqlException or InvalidOperationException)
        {
            // Nothing to report: the transaction never committed, and the connection is closed on disposal.
        }

        if (_state is State.Open or State.Doomed or State.Committing)
        {
            _state = State.Finished;
        }
    }

    // Whether the unit's transaction is still the one open on the session. After a deadlock or an error under XACT_ABORT the
    // server has rolled it back and SqlClient detaches it, so a statement would otherwise run outside the unit.
    private async Task<bool> IsLiveAsync()
    {
        if (_transaction.Connection is null)
        {
            return false;
        }

        try
        {
            await using var state = new SqlCommand("SELECT XACT_STATE();", _connection, _transaction) { CommandTimeout = _units.CommandTimeoutSeconds };
            return Convert.ToInt32(await state.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
        }
        catch (Exception failure) when (failure is SqlException or InvalidOperationException)
        {
            return false;
        }
    }

    // Usable only while open and while its transaction has not ended underneath it: a provider never gets a connection
    // whose transaction is gone, on which its statements would run in autocommit. An unsettled predecessor on a locked
    // key is settled before any operation: the provider's next step asks for it.
    private SqlPlacementUnitOfWork Usable()
    {
        if (_state != State.Open || _transaction.Connection is null)
        {
            throw new InvalidOperationException("The placement unit is no longer usable.");
        }

        ThrowIfSettlementRequired();
        return this;
    }

    // A chain's latest committed head, its record's attempt, and that attempt's manifest hash (all hashes lowercase hex).
    private sealed record StoredHead(long Sequence, string ContentHash, Guid AttemptId, string ManifestContentHash);
}
