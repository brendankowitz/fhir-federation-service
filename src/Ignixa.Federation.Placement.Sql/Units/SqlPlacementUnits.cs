using System.Data;
using System.Globalization;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// Opens SQL placement units bound to one configured activation, database and identity-key lineage, and runs unit bodies
/// through <see cref="PlacementUnitRunner"/> (A3.2: locks and runner only).
/// </summary>
/// <remarks>
/// <para>
/// <b>Lock order F → M → E → K → C.</b> Every unit first takes shared activation fence F: a shared lock on the singleton
/// <c>[unit].[Activation]</c> row, read with <c>HOLDLOCK</c>, a locking read that never comes from the row-version store
/// (so it is latest-committed under READ_COMMITTED_SNAPSHOT) and holds the lock until the transaction ends. Activation
/// and closure will take it exclusively, with an <c>XLOCK, HOLDLOCK, ROWLOCK</c> read as their first fenced statement
/// (an update lock would not wait for the shared F of open units). Under F the unit requires the stored database
/// name, <c>DB_NAME()</c> and the expected name to be equal, compared ordinally (so case, collation and trailing spaces
/// never make two names equal), the stored activation to be the expected one, the gate to be open and the stored key
/// lineage to be the configured one. Anything else, a missing row included, rolls back and throws
/// <see cref="PlacementUnavailableException"/> before any catalog or ledger read and before any K lock. M (membership)
/// and E (epoch) are reserved slots between F and K and take nothing yet; C (the counter) arrives with sealing in A3.3.
/// K is one transaction-owned exclusive application lock per key, named <see cref="PlacementLockKey.LockName"/>, taken
/// one at a time in <see cref="PlacementLockSet"/>'s canonical order.
/// </para>
/// <para>
/// <b>Lock results.</b> Every <c>sp_getapplock</c> return value is read: <c>0</c> and <c>1</c> are acquired; <c>-1</c>
/// (timeout) and every other negative value are <see cref="PlacementUnavailableException"/>; <c>-3</c> (deadlock
/// victim), like SQL error 1205 at any point before COMMIT is sent, is <see cref="PlacementDeadlockVictimException"/>,
/// which the runner restarts within its shared budget. A wait for F is bounded by the same lock timeout.
/// </para>
/// <para>
/// Every failure is payload-free: SQL errors can quote key values. Cancellation surfaces as
/// <see cref="OperationCanceledException"/>. Connections never enlist in an ambient transaction. Thread-safe; each unit
/// has its own connection.
/// </para>
/// </remarks>
internal sealed class SqlPlacementUnits
{
    /// <summary>SQL Server's deadlock victim error.</summary>
    internal const int DeadlockVictimError = 1205;

    private const string Fence =
        """
        SELECT [ActivationId], [DatabaseName], [GateState], [KeyId], DB_NAME()
        FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK)
        WHERE [Singleton] = 1;
        """;

    private const string GetAppLock =
        """
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout;
        SELECT @result;
        """;

    private readonly string _connectionString;
    private readonly string _expectedDatabase;
    private readonly Guid _expectedActivation;
    private readonly string _keyId;
    private readonly int _lockTimeoutMilliseconds;

    // Above the server-side wait (LOCK_TIMEOUT for F, @LockTimeout for K), so the server's own timeout always decides
    // and the client never abandons a lock request that was still allowed to wait.
    private readonly int _commandTimeoutSeconds;
    private readonly string _sessionSettings;

    /// <param name="connectionString">The runtime identity's connection string.</param>
    /// <param name="expectedDatabase">The configured database name; never read from the store.</param>
    /// <param name="expectedActivation">The configured activation; never read from the store.</param>
    /// <param name="keyId">The configured identity-key lineage.</param>
    /// <param name="lockTimeout">How long one lock request (F or a K lock) may wait.</param>
    /// <exception cref="ArgumentException">An argument is empty, or the activation is <see cref="Guid.Empty"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="lockTimeout"/> is not positive or is too long.</exception>
    public SqlPlacementUnits(string connectionString, string expectedDatabase, Guid expectedActivation, string keyId, TimeSpan lockTimeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(expectedDatabase);
        ArgumentException.ThrowIfNullOrEmpty(keyId);
        if (expectedActivation == Guid.Empty)
        {
            throw new ArgumentException("The expected activation must not be empty.", nameof(expectedActivation));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lockTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lockTimeout, TimeSpan.FromMinutes(10));

        // Its own pool: a unit's session settings never reach another component's pooled connection.
        _connectionString = new SqlConnectionStringBuilder(connectionString) { Enlist = false, ApplicationName = "Ignixa placement unit" }.ConnectionString;
        _expectedDatabase = expectedDatabase;
        _expectedActivation = expectedActivation;
        _keyId = keyId;
        _lockTimeoutMilliseconds = (int)lockTimeout.TotalMilliseconds;
        _commandTimeoutSeconds = (_lockTimeoutMilliseconds / 1000) + 30;
        _sessionSettings = string.Create(CultureInfo.InvariantCulture, $"SET XACT_ABORT ON; SET LOCK_TIMEOUT {_lockTimeoutMilliseconds};");
    }

    /// <summary>
    /// Opens a unit holding shared F, with the activation and database verified under it, and every lock in
    /// <paramref name="locks"/> in canonical order.
    /// </summary>
    /// <param name="locks">The complete declared lock set K.</param>
    /// <param name="cancellationToken">Cancels opening the unit.</param>
    /// <returns>The open unit.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// The fence did not verify, <paramref name="locks"/> is from another lineage, a lock timed out or failed, or the
    /// store failed. Nothing is held.
    /// </exception>
    /// <exception cref="PlacementDeadlockVictimException">The unit was chosen as a deadlock victim; nothing is held.</exception>
    public async Task<SqlPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(locks);
        if (!string.Equals(locks.KeyId, _keyId, StringComparison.Ordinal))
        {
            throw new PlacementUnavailableException();
        }

        var connection = new SqlConnection(_connectionString);
        SqlTransaction? transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            // Only the configured lock timeout, an integer, is composed into the text.
#pragma warning disable CA2100
            await using (var session = new SqlCommand(_sessionSettings, connection))
#pragma warning restore CA2100
            {
                await session.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await TakeFenceAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            foreach (PlacementLockKey key in locks.Keys)
            {
                await TakeAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false);
            }

            return new SqlPlacementUnitOfWork(connection, transaction, _expectedActivation, locks);
        }
        catch (Exception failure)
        {
            await AbandonAsync(connection, transaction).ConfigureAwait(false);

            // SqlClient's own failures (a SqlException can quote key values; an InvalidOperationException reports, say, an
            // exhausted pool) never leave here as they are: cancellation first, then the payload-free signals.
            if (failure is SqlException or InvalidOperationException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw failure is SqlException sql && IsDeadlock(sql) ? new PlacementDeadlockVictimException() : new PlacementUnavailableException();
            }

            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> through <see cref="PlacementUnitRunner"/> under <paramref name="initial"/>: widening,
    /// deadlock victims and settlement share one budget of three restarts, then 503.
    /// </summary>
    /// <remarks>
    /// SQL errors from the body are payload-free here: a deadlock victim before commit started restarts, anything else
    /// is <see cref="PlacementUnavailableException"/>. Settlement is a stub that never sends anything: A3.2 writes no
    /// seals, so a pending predecessor is never one this slice can settle, and the request fails closed with 503.
    /// </remarks>
    /// <typeparam name="T">The body's result.</typeparam>
    /// <param name="initial">The lock set the first attempt declares.</param>
    /// <param name="body">The unit body; it completes its unit with <see cref="IPlacementUnitOfWork.CommitAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The result of the attempt that completed.</returns>
    /// <exception cref="NotSupportedException">
    /// The body raised a widening that requires control stages: this provider takes no M or E yet, so it refuses to
    /// open a staged unit rather than open one without the stages it declares.
    /// </exception>
    public Task<T> RunAsync<T>(
        PlacementLockSet initial, Func<SqlPlacementUnitOfWork, CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return PlacementUnitRunner.RunAsync(
            new Opener(this), initial, (unit, token) => RunBodyAsync((SqlPlacementUnitOfWork)unit, body, token), SettleStubAsync, cancellationToken);
    }

    private static async Task<T> RunBodyAsync<T>(
        SqlPlacementUnitOfWork unit, Func<SqlPlacementUnitOfWork, CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        try
        {
            return await body(unit, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException sql)
        {
            // Never rethrown: its message can quote key values. The server has already rolled back a deadlock victim;
            // anything else dooms the unit, which disposal rolls back. Cancellation wins over both.
            if (IsDeadlock(sql) && !unit.CommitStarted && !cancellationToken.IsCancellationRequested)
            {
                unit.MarkDeadlockVictim();
                throw new PlacementDeadlockVictimException();
            }

            unit.Doom();
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
    }

    // Never sends: A3.2 writes no seals, so any pending predecessor is one this slice cannot settle. The runner maps
    // Uncertain to the payload-free 503.
    private static Task<AttemptOutcome> SettleStubAsync(Guid predecessorAttemptId, CancellationToken cancellationToken) =>
        Task.FromResult(AttemptOutcome.Uncertain);

    private static bool IsDeadlock(SqlException sql) => sql.Errors.Cast<SqlError>().Any(error => error.Number == DeadlockVictimError);

    private static async Task AbandonAsync(SqlConnection connection, SqlTransaction? transaction)
    {
        if (transaction is not null)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is SqlException or InvalidOperationException)
            {
                // A deadlock victim's transaction is already gone; closing the connection ends anything left.
            }

            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private async Task TakeFenceAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var read = new SqlCommand(Fence, connection, transaction) { CommandTimeout = _commandTimeoutSeconds };
        await using SqlDataReader row = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        // A missing row or any null (DBNull) value fails the type patterns, so it fails closed like a mismatch.
        if (!await row.ReadAsync(cancellationToken).ConfigureAwait(false)
            || row[0] is not Guid activation || activation != _expectedActivation
            || row[1] is not string stored || !string.Equals(stored, _expectedDatabase, StringComparison.Ordinal)
            || row[4] is not string actual || !string.Equals(actual, _expectedDatabase, StringComparison.Ordinal)
            || row[2] is not "Open"
            || row[3] is not string keyId || !string.Equals(keyId, _keyId, StringComparison.Ordinal))
        {
            throw new PlacementUnavailableException();
        }
    }

    private async Task TakeAsync(SqlConnection connection, SqlTransaction transaction, PlacementLockKey key, CancellationToken cancellationToken)
    {
        await using var take = new SqlCommand(GetAppLock, connection, transaction) { CommandTimeout = _commandTimeoutSeconds };
        take.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = key.LockName });
        take.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = _lockTimeoutMilliseconds });

        // A negative result is never treated as acquired.
        switch (Convert.ToInt32(await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture))
        {
            case 0 or 1:
                return;
            case -3:
                throw new PlacementDeadlockVictimException();
            default:
                throw new PlacementUnavailableException();
        }
    }

    // The catalog the runner needs only to open units; Linden's catalog replaces it and delegates BeginAsync here.
    private sealed class Opener(SqlPlacementUnits units) : IPlacementCatalog
    {
        public async Task<IPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken = default) =>
            await units.BeginAsync(locks, cancellationToken).ConfigureAwait(false);

        // M and E take nothing yet, so a staged unit is refused rather than opened without the stages it declares.
        public Task<IPlacementUnitOfWork> BeginAsync(PlacementControlStages stages, PlacementLockSet locks, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord?> FindIdentityAsync(QualifiedIdentity identity, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RoutingSnapshot> ReadAsync(PlacementInput input, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Assignment> ClaimAsync(PlacementKey placementKey, ShardAlias proposedShard, long expectedVersion, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> ReserveIdentityAsync(QualifiedIdentity identity, PlacementKey placementKey, ReservationOwner reservationOwner, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> TransitionAsync(IdentityRecord expected, IdentityState nextState, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
