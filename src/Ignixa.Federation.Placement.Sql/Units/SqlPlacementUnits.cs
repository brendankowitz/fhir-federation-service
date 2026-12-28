using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// Opens SQL placement units bound to one configured activation, database and identity-key lineage, and runs unit bodies
/// through <see cref="PlacementUnitRunner"/>, with <see cref="SqlAttemptSettler"/> as its settle delegate (A3.3a).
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
/// lineage to be the configured one, and the database not to force delayed durability (<c>delayed_durability</c> read from
/// <c>sys.databases</c> in the same statement, #141). Anything else, a missing row included, rolls back and throws
/// <see cref="PlacementUnavailableException"/> before any catalog or ledger read and before any K lock. M (membership)
/// and E (epoch) are reserved slots between F and K and take nothing yet; C (the counter) arrives with catalog changes.
/// K is one transaction-owned exclusive application lock per key, named <see cref="PlacementLockKey.LockName"/>, taken
/// one at a time in <see cref="PlacementLockSet"/>'s canonical order.
/// </para>
/// <para>
/// <b>Lock results.</b> Every <c>sp_getapplock</c> return value is read: <c>0</c> and <c>1</c> are acquired; <c>-1</c>
/// (timeout) and every other negative value are <see cref="PlacementUnavailableException"/>; <c>-3</c> (deadlock
/// victim), like SQL error 1205 before the unit's commit starts (<see cref="SqlPlacementUnitOfWork.CommitStarted"/>), is
/// <see cref="PlacementDeadlockVictimException"/>, which the runner restarts within its shared budget. Once commit has
/// started, a 1205 (in the freeze-time read-back, staging or the commit preflight) rolls the unit back as the payload-free
/// <see cref="PlacementUnavailableException"/>, never a restart. A wait for F is bounded by the same lock timeout.
/// </para>
/// <para>
/// Every failure is payload-free: SQL errors can quote key values. Cancellation surfaces as
/// <see cref="OperationCanceledException"/>. Connections never enlist in an ambient transaction. Thread-safe; each unit
/// has its own connection.
/// </para>
/// </remarks>
internal sealed class SqlPlacementUnits
{
    /// <summary>The refusal when no evidence writer is configured.</summary>
    internal const string NoEvidenceWriter =
        "The placement store needs an evidence writer (IEvidenceWriter): every effective change is made durable as evidence before COMMIT, and none is configured.";

    /// <summary>SQL Server's deadlock victim error.</summary>
    internal const int DeadlockVictimError = 1205;

    private const string Fence =
        """
        SELECT [ActivationId], [DatabaseName], [GateState], [KeyId], DB_NAME(),
               (SELECT CAST([delayed_durability] AS int) FROM [sys].[databases] WHERE [database_id] = DB_ID())
        FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK)
        WHERE [Singleton] = 1;
        """;

    // Run once per locked key when a unit opens. Sought by the (KeyClass, Keyed) prefix of PendingMembership's primary key
    // and Seal's primary key (FORCESEEK, #178): PendingMembership is where other units' uncommitted rows are, and a unit can
    // open with thousands of keys, so the plan must not depend on the key count or the statistics.
    private const string LatestAttempt =
        """
        SELECT TOP (1) p.[AttemptId],
               CASE WHEN EXISTS (SELECT 1 FROM [unit].[Seal] s WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE s.[AttemptId] = p.[AttemptId]) THEN 1 ELSE 0 END
        FROM [unit].[PendingMembership] p WITH (READCOMMITTEDLOCK, FORCESEEK)
        WHERE p.[KeyClass] = @class AND p.[Keyed] = @keyed
        ORDER BY p.[AttemptSeq] DESC;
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
    /// <param name="keys">
    /// The identity key protector, whose <see cref="IPlacementKeyProtector.KeyId"/> is the configured identity-key lineage; a
    /// unit's freeze-time placement coverage derives record keys with it.
    /// </param>
    /// <param name="lockTimeout">How long one lock request (F or a K lock) may wait; sub-millisecond parts round up.</param>
    /// <param name="writer">The evidence writer; required.</param>
    /// <param name="evidenceTimeout">
    /// The bound on each evidence store call made while SQL locks are held; 30 seconds when omitted. A call whose task has
    /// not finished by then is abandoned and the unit rolls back (503), so a hung store never holds F or K. It bounds only
    /// the task the store returns; a store that blocks before returning it breaks the <see cref="IEvidenceWriter"/>
    /// contract and is not bounded.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An argument is empty, or the activation is <see cref="Guid.Empty"/>.</exception>
    /// <exception cref="InvalidOperationException">No evidence writer is configured (<see cref="NoEvidenceWriter"/>).</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="lockTimeout"/> or <paramref name="evidenceTimeout"/> is not positive or is longer than ten minutes.
    /// </exception>
    public SqlPlacementUnits(
        string connectionString, string expectedDatabase, Guid expectedActivation, IPlacementKeyProtector keys, TimeSpan lockTimeout, IEvidenceWriter? writer,
        TimeSpan? evidenceTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(expectedDatabase);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentException.ThrowIfNullOrEmpty(keys.KeyId);
        if (expectedActivation == Guid.Empty)
        {
            throw new ArgumentException("The expected activation must not be empty.", nameof(expectedActivation));
        }

        Writer = writer ?? throw new InvalidOperationException(NoEvidenceWriter);
        PlacementTimeouts.Require(lockTimeout);
        EvidenceTimeout = PlacementTimeouts.Require(evidenceTimeout ?? TimeSpan.FromSeconds(30), nameof(evidenceTimeout));

        // Its own pool: a unit's session settings never reach another component's pooled connection.
        _connectionString = new SqlConnectionStringBuilder(connectionString) { Enlist = false, ApplicationName = "Ignixa placement unit" }.ConnectionString;
        _expectedDatabase = expectedDatabase;
        _expectedActivation = expectedActivation;
        _keyId = keys.KeyId;
        Keys = keys;
        // Whole milliseconds, rounded up: a sub-millisecond budget must never become 0, which fails every lock at once.
        _lockTimeoutMilliseconds = PlacementMigrationOptions.Milliseconds(lockTimeout);
        _commandTimeoutSeconds = (_lockTimeoutMilliseconds / 1000) + 30;
        _sessionSettings = string.Create(CultureInfo.InvariantCulture, $"SET XACT_ABORT ON; SET LOCK_TIMEOUT {_lockTimeoutMilliseconds};");
        Settler = new SqlAttemptSettler(this, Writer);
    }

    /// <summary>Gets the configured activation every unit is fenced to.</summary>
    internal Guid ExpectedActivation => _expectedActivation;

    /// <summary>Gets the identity key protector of <see cref="KeyId"/>'s lineage.</summary>
    internal IPlacementKeyProtector Keys { get; }

    /// <summary>Gets the configured identity-key lineage every unit's lock set and the fence must carry.</summary>
    internal string KeyId => _keyId;

    /// <summary>Gets the server-side wait for one lock request (F or a K lock), in the whole milliseconds SQL Server takes.</summary>
    internal int LockTimeoutMilliseconds => _lockTimeoutMilliseconds;

    /// <summary>Gets the client command timeout for statements on a unit: above the server-side lock wait.</summary>
    internal int CommandTimeoutSeconds => _commandTimeoutSeconds;

    /// <summary>Gets the evidence writer every effective change is appended through before COMMIT.</summary>
    internal IEvidenceWriter Writer { get; }

    /// <summary>Gets the bound on one evidence store call made while SQL locks are held.</summary>
    internal TimeSpan EvidenceTimeout { get; }

    /// <summary>
    /// Runs one evidence store call bounded by <see cref="EvidenceTimeout"/>. A call still running then is abandoned,
    /// whether or not the store honours cancellation, and reported as <see cref="PlacementUnavailableException"/>. Only a
    /// returned task is bounded (see <see cref="IEvidenceWriter"/>); the
    /// caller's own cancellation propagates as <see cref="OperationCanceledException"/>. An abandoned call is observed, so
    /// a late fault never surfaces as an unobserved task exception (<see cref="BoundedEvidenceCall"/>).
    /// </summary>
    internal Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken) =>
        BoundedEvidenceCall.RunAsync(call, EvidenceTimeout, cancellationToken);

    /// <summary>Gets the single-attempt settler: the runner's settle delegate and each sealed commit's own settlement.</summary>
    internal SqlAttemptSettler Settler { get; }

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
    public Task<SqlPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken) =>
        BeginAsync(locks, forSettlement: false, cancellationToken);

    /// <summary>
    /// Opens a unit as <see cref="BeginAsync(PlacementLockSet, CancellationToken)"/> does. An ordinary unit then reads,
    /// latest-committed under its locks, the latest attempt on every locked key; if one is unsettled (no seal row) the
    /// unit carries it, and every operation on the unit asks for its settlement before any write
    /// (<see cref="PlacementSettlementRequiredException"/>). A settlement unit skips that read: it is the settlement.
    /// </summary>
    internal async Task<SqlPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, bool forSettlement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(locks);
        if (!string.Equals(locks.KeyId, _keyId, StringComparison.Ordinal))
        {
            throw new PlacementUnavailableException();
        }

        return await OpenFencedAsync(
                async (connection, transaction, token) =>
                {
                    foreach (PlacementLockKey key in locks.Keys)
                    {
                        await TakeAsync(connection, transaction, key, token).ConfigureAwait(false);
                    }

                    Guid? pending = forSettlement ? null : await FindUnsettledAsync(connection, transaction, locks, token).ConfigureAwait(false);
                    return new SqlPlacementUnitOfWork(this, connection, transaction, _expectedActivation, locks, pending);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a standalone short read transaction: shared F, with the activation and database verified under it, and no
    /// K. Its statements read under the database's read-committed snapshot. The caller owns the connection and the
    /// transaction and disposes both; disposing rolls the transaction back, releasing F.
    /// </summary>
    /// <param name="cancellationToken">Cancels opening the transaction.</param>
    /// <returns>The open connection and its transaction.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// The fence did not verify, or the store failed, a deadlock included: a standalone read is not a unit, so it is never
    /// restarted (<see cref="PlacementUnitRunner"/>). Nothing is held.
    /// </exception>
    internal async Task<(SqlConnection Connection, SqlTransaction Transaction)> BeginReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await OpenFencedAsync((connection, transaction, _) => Task.FromResult((connection, transaction)), cancellationToken).ConfigureAwait(false);
        }
        catch (PlacementDeadlockVictimException)
        {
            throw new PlacementUnavailableException();
        }
    }

    // The one open-and-fence path, for units and standalone reads alike, so every check made at F reaches both: opens a
    // connection, applies the session settings, begins the transaction, takes F with its checks, then runs underFence.
    // Each SqlClient call on this path runs inside PlacementSqlBoundary, so SqlClient's own InvalidOperationException, or
    // a cancellation the caller did not ask for, is already a 503 here; the checks made on what those calls return (the
    // fence's, an app lock's result) are decided outside it. On any failure it abandons the transaction and the
    // connection, so nothing is held; a SqlException (it can quote key values), or an InvalidOperationException (nothing
    // on this path raises one deliberately), never leaves as it is: cancellation first, then the payload-free signals, a
    // deadlock victim or 503. On success the result owns both.
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "underFence's result owns the connection on success; every failure disposes it.")]
    private async Task<T> OpenFencedAsync<T>(Func<SqlConnection, SqlTransaction, CancellationToken, Task<T>> underFence, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        SqlTransaction? transaction = null;
        try
        {
            await PlacementSqlBoundary.RunAsync(() => connection.OpenAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            await PlacementSqlBoundary.RunAsync(
                    async () =>
                    {
                        // Only the configured lock timeout, an integer, is composed into the text.
#pragma warning disable CA2100
                        // Its own timeout, as every command here sets one, so the connection string's (0: forever) is never used.
                        await using var session = new SqlCommand(_sessionSettings, connection) { CommandTimeout = _commandTimeoutSeconds };
#pragma warning restore CA2100
                        return await session.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            transaction = (SqlTransaction)await PlacementSqlBoundary.RunAsync(
                    () => connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).AsTask(), cancellationToken)
                .ConfigureAwait(false);
            await TakeFenceAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            return await underFence(connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            await AbandonAsync(connection, transaction).ConfigureAwait(false);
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
    /// is <see cref="PlacementUnavailableException"/>. A unit that opened over an unsettled attempt asks for its
    /// settlement before the body runs; <see cref="SqlAttemptSettler.SettleAsync"/> settles it, and only a sealed
    /// predecessor lets the runner restart (a proven rollback would too, but it is unreachable in v1, where absence
    /// stays Uncertain).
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
            new Opener(this), initial, (unit, token) => RunBodyAsync((SqlPlacementUnitOfWork)unit, body, token), Settler.SettleAsync, cancellationToken);
    }

    private static async Task<T> RunBodyAsync<T>(
        SqlPlacementUnitOfWork unit, Func<SqlPlacementUnitOfWork, CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        try
        {
            // Settle-before-any-write: an unsettled predecessor on any locked key is settled before the body runs.
            unit.ThrowIfSettlementRequired();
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

    // The latest attempt on each locked key (highest AttemptSeq), read latest-committed under K; the first that has no seal
    // row is unsettled. At most one per key can be: no unit writes on a key before its latest attempt is settled. A seal
    // row's existence is all this reads: its foreign key ties it to the attempt's own manifest, and whether its content
    // hash is the right seal is settlement's check against the evidence store, not the opener's.
    private async Task<Guid?> FindUnsettledAsync(SqlConnection connection, SqlTransaction transaction, PlacementLockSet locks, CancellationToken cancellationToken)
    {
        foreach (PlacementLockKey key in locks.Keys)
        {
            Guid? unsettled = await PlacementSqlBoundary.RunAsync<Guid?>(
                    async () =>
                    {
                        await using var latest = new SqlCommand(LatestAttempt, connection, transaction) { CommandTimeout = _commandTimeoutSeconds };
                        latest.Parameters.Add(new SqlParameter("@class", SqlDbType.TinyInt) { Value = (byte)key.Class });
                        latest.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(key.Keyed) });
                        await using SqlDataReader row = await latest.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        return await row.ReadAsync(cancellationToken).ConfigureAwait(false) && row[1] is 0 && row[0] is Guid attempt ? attempt : null;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (unsettled is not null)
            {
                return unsettled;
            }
        }

        return null;
    }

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
        // The row's values, read under the boundary; the checks on them are deliberate refusals, decided outside it.
        object[]? row = await PlacementSqlBoundary.RunAsync<object[]?>(
                async () =>
                {
                    await using var read = new SqlCommand(Fence, connection, transaction) { CommandTimeout = _commandTimeoutSeconds };
                    await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return null;
                    }

                    object[] values = new object[6];
                    reader.GetValues(values);
                    return values;
                },
                cancellationToken)
            .ConfigureAwait(false);

        // A missing row, a missing column or any null (DBNull) value fails the type patterns, so it fails closed like a
        // mismatch.
        if (row is null
            || row[0] is not Guid activation || activation != _expectedActivation
            || row[1] is not string stored || !string.Equals(stored, _expectedDatabase, StringComparison.Ordinal)
            || row[4] is not string actual || !string.Equals(actual, _expectedDatabase, StringComparison.Ordinal)
            || row[2] is not "Open"
            || row[3] is not string keyId || !string.Equals(keyId, _keyId, StringComparison.Ordinal)

            // DISABLED (0) or ALLOWED (1): a unit's COMMIT never opts in to delayed durability. FORCED (2), or a setting
            // that cannot be read, could acknowledge a commit a crash then loses.
            || row[5] is not (0 or 1))
        {
            throw new PlacementUnavailableException();
        }
    }

    private async Task TakeAsync(SqlConnection connection, SqlTransaction transaction, PlacementLockKey key, CancellationToken cancellationToken)
    {
        object? result = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using var take = new SqlCommand(GetAppLock, connection, transaction) { CommandTimeout = _commandTimeoutSeconds };
                    take.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = key.LockName });
                    take.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = _lockTimeoutMilliseconds });
                    return await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);

        // A negative result is never treated as acquired.
        switch (AppLockResult.Read(result))
        {
            case 0 or 1:
                return;
            case -3:
                throw new PlacementDeadlockVictimException();
            default:
                throw new PlacementUnavailableException();
        }
    }

    // The catalog the runner needs only to open units. SqlPlacementCatalog is the full catalog over the same units; it opens
    // units by delegating BeginAsync here the same way, so the runner's restarts open exactly what a catalog caller opens.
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

        public Task<ReservedCreate> ReserveCreateAsync(QualifiedIdentity target, SentinelId sentinel, PlacementKey placementKey, long placementEpoch, ReservationOwner reservationOwner, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> TransitionAsync(IdentityRecord expected, IdentityState nextState, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
