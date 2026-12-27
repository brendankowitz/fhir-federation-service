using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The one SQL Server unit of work the catalog and the ledger share (A3.2): a connection and transaction that hold
/// shared activation fence F and every lock in K from <see cref="SqlPlacementUnits.BeginAsync"/> until the transaction
/// ends. Opened only by <see cref="SqlPlacementUnits"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>A3.2 commits only units with no effective change.</b> This slice cannot append evidence, write a manifest or
/// seal, so <see cref="CommitAsync"/> refuses every unit that recorded an effective catalog or ledger change
/// (<see cref="RecordEffectiveChange"/>) and every non-empty evidence list, rolling back without sending COMMIT. There
/// is no switch around it; A3.3 replaces the refusal with the sealed commit.
/// </para>
/// <para>
/// <b>Commit phases.</b> <see cref="CommitStarted"/> is set on entry, before any statement that could commit. Every
/// failure before COMMIT is sent rolls back and surfaces as <see cref="PlacementUnavailableException"/>. A failure while
/// COMMIT is in flight is an unknown outcome (<see cref="SqlUnitCommit.Unknown"/>): it is never reported as rolled back,
/// never restarted, and with settlement stubbed in A3.2 nothing decides it, so the caller gets the payload-free 503.
/// </para>
/// <para>
/// Single sequential caller; not thread-safe. A failed lock check (<see cref="RequireLocks"/>) dooms the unit.
/// </para>
/// </remarks>
internal sealed class SqlPlacementUnitOfWork : IPlacementUnitOfWork, ISqlUnitContext
{
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;
    private State _state = State.Open;
    private bool _hasEffectiveChange;
    private bool _deadlockVictim;
    private bool _commitStarted;
    private PlacementUnitOutcome _outcome;

    internal SqlPlacementUnitOfWork(SqlConnection connection, SqlTransaction transaction, Guid activationId, PlacementLockSet locks)
    {
        _connection = connection;
        _transaction = transaction;
        ActivationId = activationId;
        Locks = locks;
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

    /// <summary>Gets what happened to COMMIT; <see cref="SqlUnitCommit.NotSent"/> until <see cref="CommitAsync"/> decides.</summary>
    internal SqlUnitCommit Commit { get; private set; }

    /// <inheritdoc/>
    SqlConnection ISqlUnitContext.Connection => Usable()._connection;

    /// <inheritdoc/>
    SqlTransaction ISqlUnitContext.Transaction => Usable()._transaction;

    /// <summary>
    /// Records that a provider sharing this unit inserted or changed a catalog or ledger row through it: an effective
    /// change, which needs evidence and a seal. A3.2 cannot seal, so <see cref="CommitAsync"/> then refuses the unit.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit is no longer usable.</exception>
    internal void RecordEffectiveChange()
    {
        _ = Usable();
        _hasEffectiveChange = true;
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

        // Freeze: from here nothing else runs on the unit, and the phase is set before any statement that could commit.
        _state = State.Committing;
        _commitStarted = true;
        EvidenceDraft[] frozen = [.. evidence];

        if (_hasEffectiveChange)
        {
            // An effective change needs its evidence appended and its seal verified, which A3.2 cannot do.
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (frozen.Length > 0)
        {
            await RollBackAsync().ConfigureAwait(false);
            throw new ArgumentException("A unit with no effective change takes an empty evidence list.", nameof(evidence));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        if (!await IsLiveAsync().ConfigureAwait(false))
        {
            // The transaction already ended without this unit sending COMMIT, as after a deadlock or error the body
            // swallowed, or the session's death. It is known not committed only because nothing else may end it: a
            // provider never commits, rolls back or replaces the unit's transaction (ISqlUnitContext). So a rollback,
            // never an unknown outcome and never success.
            await RollBackAsync().ConfigureAwait(false);
            throw new PlacementUnavailableException();
        }

        // The probe ran without the caller's token; a cancellation that arrived meanwhile still rolls back, because
        // COMMIT has not been sent.
        if (cancellationToken.IsCancellationRequested)
        {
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
            // Unknown, not rolled back: settlement decides it, and in A3.2 nothing can, so the caller gets 503.
            _state = State.Finished;
            throw new PlacementUnavailableException();
        }

        Commit = SqlUnitCommit.Committed;
        _state = State.Finished;
        _outcome = PlacementUnitOutcome.NoEffectiveChange;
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
            await using var state = new SqlCommand("SELECT XACT_STATE();", _connection, _transaction);
            return Convert.ToInt32(await state.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
        }
        catch (Exception failure) when (failure is SqlException or InvalidOperationException)
        {
            return false;
        }
    }

    // Usable only while open and while its transaction has not ended underneath it: a provider never gets a connection
    // whose transaction is gone, on which its statements would run in autocommit.
    private SqlPlacementUnitOfWork Usable() =>
        _state == State.Open && _transaction.Connection is not null
            ? this
            : throw new InvalidOperationException("The placement unit is no longer usable.");
}
