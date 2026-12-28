using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The recovery identity's bootstrap and close procedures (<c>unit/0005_bootstrap_activation</c> and
/// <c>unit/0006_close_activation</c>, vNext A3.4a-2) against a real SQL Server. Bootstrap inserts the first activation
/// row, <c>Closed</c>, with one <c>Bootstrap</c> transition; close takes exclusive F, compares the expected
/// <c>GateVersion</c>, closes the gate under a new recovery and records a <c>Close</c> transition. Both refuse a call
/// outside a transaction, and a retry with the same <c>TransitionId</c> returns the original outcome only when the
/// recorded transition matches exactly. Neither can open the gate.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class BootstrapCloseTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int OutsideTransaction = 51021;
    private const int AlreadyBootstrapped = 51023;
    private const int WrongDatabase = 51024;
    private const int BootstrapTransitionMismatch = 51025;
    private const int CloseOutsideTransaction = 51031;
    private const int NoActivation = 51033;
    private const int WrongActivation = 51034;
    private const int CloseTransitionMismatch = 51035;
    private const int VersionMismatch = 51036;
    private const int RecoveryRecorded = 51037;
    private const string Password = "Recovery-Pa55word-For-Tests";

    private static readonly Guid Activation = Guid.Parse("2c4e6a80-1b3d-4f5a-8c7e-9d0b1a2c3e4f");
    private static readonly Guid RecoveryA = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid RecoveryB = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Bootstrap_OnAnEmptyTable_InsertsTheClosedRow_AndOneBootstrapTransition()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();

        (await BootstrapAsync(db, transition)).ShouldBe(1);

        (await ActivationAsync(db)).ShouldBe(
            $"{Activation}|{db.Name}|Closed|1|0|{LedgerFixture.KeyId}|pins:NULL|recovery:NULL|approval:NULL|predecessor:NULL|incarnation:platform");
        (await TransitionsAsync(db)).ShouldBe([$"{transition}|1|Bootstrap|{Activation}|NULL|NULL"]);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Publication];")).ShouldBe(0);
    }

    [Fact]
    public async Task Bootstrap_OutsideATransaction_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        await RefusedAsync(OutsideTransaction, () => ActivationProcedures.BootstrapAsync(connection, null, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId));

        await NothingWrittenAsync(db);
    }

    [Fact]
    public async Task Bootstrap_ForAnotherDatabaseName_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name + " "));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name.ToUpperInvariant()));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name.PadRight(200, 'x')));

        await NothingWrittenAsync(db);
    }

    [Fact]
    public async Task Bootstrap_WithAKeyIdTooLong_IsRefusedByTheKeyIdCheck_NotTruncated()
    {
        await using TestDatabase db = await MigratedAsync();

        SqlException error = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, new string('k', 65))));
        error.Number.ShouldBe(547);
        error.Message.ShouldContain("CK_Activation_KeyId");
        await NothingWrittenAsync(db);
    }

    [Fact]
    public async Task ASecondBootstrap_IsRefused_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid first = Guid.NewGuid();
        await BootstrapAsync(db, first);
        string before = await ActivationAsync(db);

        await RefusedAsync(AlreadyBootstrapped, () => BootstrapAsync(db, Guid.NewGuid()));
        await RefusedAsync(AlreadyBootstrapped, () => BootstrapAsync(db, Guid.NewGuid(), activationId: Guid.NewGuid()));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldHaveSingleItem().ShouldStartWith(first.ToString());
    }

    [Fact]
    public async Task ASecondBootstrap_WaitsForTheFirstAtExclusiveF_ThenIsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var first = new SqlConnection(db.ConnectionString);
        await first.OpenAsync(Ct);
        await using SqlTransaction firstTransaction = (SqlTransaction)await first.BeginTransactionAsync(Ct);
        (await ActivationProcedures.BootstrapAsync(first, firstTransaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId)).ShouldBe(1);

        Task<long?> second = ActivationProcedures.InTransactionAsync(
            db.ConnectionString, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId));
        await WaitForActivationLockWaitAsync(db);
        second.IsCompleted.ShouldBeFalse();

        await firstTransaction.CommitAsync(Ct);

        SqlException error = await Should.ThrowAsync<SqlException>(() => second);
        error.Number.ShouldBe(AlreadyBootstrapped);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(1);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ConcurrentBootstraps_LeaveExactlyOneRow_AndOneTransition()
    {
        await using TestDatabase db = await MigratedAsync();

        Task<long?>[] calls =
        [
            .. Enumerable.Range(0, 8).Select(_ => Task.Run(() => ActivationProcedures.InTransactionAsync(
                db.ConnectionString,
                (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId)))),
        ];
        await Task.WhenAll(calls.Select(call => call.ContinueWith(_ => { }, TaskScheduler.Default)));

        calls.Count(call => call.IsCompletedSuccessfully).ShouldBe(1);
        foreach (Task<long?> refused in calls.Where(call => !call.IsCompletedSuccessfully))
        {
            // The refusal, or the deadlock victim of a race the lock order resolves; never a second row.
            refused.Exception!.InnerException.ShouldBeOfType<SqlException>().Number.ShouldBeOneOf([AlreadyBootstrapped, 1205]);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(1);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ABootstrapRetry_WithTheSameTransition_ReturnsTheOriginalOutcome_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await BootstrapAsync(db, transition);
        await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1);
        string before = await ActivationAsync(db);

        (await BootstrapAsync(db, transition)).ShouldBe(1);

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ABootstrapRetry_ThatDoesNotMatchTheRecordedTransitionExactly_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await BootstrapAsync(db, transition);
        Guid closeTransition = Guid.NewGuid();
        await CloseAsync(db, closeTransition, RecoveryA, expected: 1);

        // Another activation under the same TransitionId, and a TransitionId recorded for a Close.
        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, transition, activationId: Guid.NewGuid()));
        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, closeTransition));
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ABootstrapRetry_AgainstATransitionRecordedWithEvidence_IsRefused()
    {
        // A NULL digest matches only a NULL: a Bootstrap row carrying a digest is not this call's transition.
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (@t, 1, 'Bootstrap', NULL, @a, CONVERT(binary(32), REPLICATE(CHAR(51), 32)));",
            new SqlParameter("@t", transition),
            new SqlParameter("@a", Activation));

        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, transition));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);
    }

    [Fact]
    public async Task Close_AfterBootstrap_SetsEveryGateColumn_AndRecordsOneCloseTransition()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();

        (await CloseAsync(db, transition, RecoveryA, expected: 1)).ShouldBe(2);

        (await ActivationAsync(db)).ShouldBe(
            $"{Activation}|{db.Name}|Closed|2|0|{LedgerFixture.KeyId}|pins:NULL|recovery:{RecoveryA}/1|approval:NULL|predecessor:NULL|incarnation:platform");
        (await TransitionsAsync(db))[1].ShouldBe($"{transition}|2|Close|{Activation}|{RecoveryA}|NULL");
    }

    [Fact]
    public async Task Close_OfAnOpenGate_ClosesIt_AndClearsTheApproval()
    {
        await using TestDatabase db = await MigratedAsync();
        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
        long version = await db.ScalarAsync<long>("SELECT [GateVersion] FROM [unit].[Activation];");
        Guid transition = Guid.NewGuid();

        (await CloseAsync(db, transition, RecoveryA, expected: version)).ShouldBe(version + 1);

        (await db.ColumnAsync(
            "SELECT CONCAT([GateState], '|', [GateVersion], '|', LOWER(CONVERT(varchar(36), [ActiveRecoveryId])), '|', [RecoveryPhase], '|', CASE WHEN [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL THEN 'NULL' ELSE 'set' END, '|', CASE WHEN [RegistryVersion] IS NOT NULL AND [SealKeyFloor] IS NOT NULL THEN 'pinned' ELSE 'unpinned' END) FROM [unit].[Activation];"))
            .ShouldBe([$"Closed|{version + 1}|{RecoveryA}|1|NULL|pinned"]);
        (await TransitionsAsync(db)).ShouldBe([$"{transition}|{version + 1}|Close|{Activation}|{RecoveryA}|NULL"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Close_WithAnotherExpectedGateVersion_IsRefused_AndChangesNothing(long expected)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(VersionMismatch, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Close_OfAnotherActivation_OrWithNoRow_OrOutsideATransaction_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await RefusedAsync(NoActivation, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 0));
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(WrongActivation, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1, activationId: Guid.NewGuid()));
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await RefusedAsync(CloseOutsideTransaction, () => ActivationProcedures.CloseAsync(connection, null, Guid.NewGuid(), Activation, RecoveryA, 1));
        }

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    // S4.2: a new RecoveryId replaces the active one under exclusive F; a recovery id already recorded, including a
    // superseded one, never closes again.
    [Fact]
    public async Task Close_UnderANewRecovery_ReplacesTheActiveOne_AndASupersededRecoveryCannotCloseAgain()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1);

        (await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2)).ShouldBe(3);
        (await db.ScalarAsync<Guid>("SELECT [ActiveRecoveryId] FROM [unit].[Activation];")).ShouldBe(RecoveryB);

        string before = await ActivationAsync(db);
        await RefusedAsync(RecoveryRecorded, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 3));
        await RefusedAsync(RecoveryRecorded, () => CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 3));
        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    // A lost reply: the retry returns the recorded outcome even after another transition took the next version, and is
    // never resolved by GateVersion.
    [Fact]
    public async Task ACloseRetry_WithTheSameTransition_ReturnsTheOriginalOutcome_AfterTheVersionMoved()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);
        await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2);
        string before = await ActivationAsync(db);

        (await CloseAsync(db, transition, RecoveryA, expected: 1)).ShouldBe(2);
        (await CloseAsync(db, transition, RecoveryA, expected: 3)).ShouldBe(2);

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task ACloseRetry_ThatDoesNotMatchTheRecordedTransitionExactly_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid bootstrap = Guid.NewGuid();
        await BootstrapAsync(db, bootstrap);
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);
        Guid withEvidence = Guid.NewGuid();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (@t, 50, 'Close', @r, @a, CONVERT(binary(32), REPLICATE(CHAR(51), 32)));",
            new SqlParameter("@t", withEvidence),
            new SqlParameter("@r", RecoveryB),
            new SqlParameter("@a", Activation));
        string before = await ActivationAsync(db);

        // Another recovery, another activation, a Bootstrap's TransitionId, and a recorded digest against this NULL one.
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, transition, RecoveryB, expected: 2));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, transition, RecoveryA, expected: 2, activationId: Guid.NewGuid()));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, bootstrap, RecoveryA, expected: 2));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, withEvidence, RecoveryB, expected: 2));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    /// <summary>
    /// The recovery identity bootstraps and closes with EXECUTE alone, reaching both tables by ownership chaining, and is
    /// refused a direct write; the runtime, under its documented grants, and the publisher, with none yet, cannot
    /// EXECUTE either procedure.
    /// </summary>
    [Fact]
    public async Task OnlyTheRecoveryIdentity_CanExecuteBootstrapAndClose()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [gate_recovery] WITH PASSWORD = '{Password}';
            GRANT EXECUTE ON OBJECT::[unit].[BootstrapActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[CloseActivation] TO [gate_recovery];
            CREATE USER [gate_publisher] WITH PASSWORD = '{Password}';
            CREATE USER [gate_runtime] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [gate_runtime];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [gate_runtime];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [gate_runtime];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [gate_runtime];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [gate_runtime];
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [gate_runtime];
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [gate_runtime];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [gate_runtime];
            GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [gate_runtime];
            GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[placement].[Assignment] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[placement].[Identity] TO [gate_runtime];
            GRANT UPDATE ([State]) ON OBJECT::[placement].[Identity] TO [gate_runtime];
            GRANT SELECT, INSERT ON OBJECT::[placement].[CreatePair] TO [gate_runtime];
            GRANT SELECT ON OBJECT::[placement].[CatalogCounter] TO [gate_runtime];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [gate_runtime];
            """);

        foreach (string denied in new[] { "gate_runtime", "gate_publisher" })
        {
            string connectionString = db.ConnectionStringFor(denied, Password);
            SqlException bootstrap = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
                connectionString, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId)));
            bootstrap.Number.ShouldBe(PermissionDenied, denied);
            SqlException close = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
                connectionString, (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Activation, RecoveryA, 0)));
            close.Number.ShouldBe(PermissionDenied, denied);
        }

        string recovery = db.ConnectionStringFor("gate_recovery", Password);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId))).ShouldBe(1);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Activation, RecoveryA, 1))).ShouldBe(2);

        await using var direct = new SqlConnection(recovery);
        await direct.OpenAsync(Ct);
        foreach (string write in new[]
        {
            "UPDATE [unit].[Activation] SET [GateVersion] = 9;",
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 9, 'Bootstrap', NULL, NEWID(), NULL);",
            "SELECT COUNT(*) FROM [unit].[Activation];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(direct, write), write);
            error.Number.ShouldBe(PermissionDenied, write);
        }
    }

    private static async Task RefusedAsync(int number, Func<Task> call)
    {
        SqlException error = await Should.ThrowAsync<SqlException>(call);
        error.Number.ShouldBe(number);
    }

    private static Task<long?> BootstrapAsync(TestDatabase db, Guid transitionId, Guid? activationId = null, string? databaseName = null) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.BootstrapAsync(
                connection, transaction, transitionId, activationId ?? Activation, databaseName ?? db.Name, LedgerFixture.KeyId));

    private static Task<long?> CloseAsync(TestDatabase db, Guid transitionId, Guid recoveryId, long expected, Guid? activationId = null) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, transitionId, activationId ?? Activation, recoveryId, expected));

    private static async Task NothingWrittenAsync(TestDatabase db)
    {
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);
        (await TransitionsAsync(db)).ShouldBeEmpty();
    }

    // ActivationId|DatabaseName|GateState|GateVersion|PublishedWatermark|KeyId, then the gate's column groups; the
    // incarnation reads "platform" when it equals what the procedure observes.
    private static async Task<string> ActivationAsync(TestDatabase db) =>
        (await db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [ActivationId])), '|', [DatabaseName], '|', [GateState], '|', [GateVersion], '|',
                [PublishedWatermark], '|', [KeyId], '|',
                'pins:', CASE WHEN [RegistryVersion] IS NULL AND [PolicyVersion] IS NULL AND [TopologyGeneration] IS NULL AND [SealKeyFloor] IS NULL THEN 'NULL' ELSE 'set' END, '|',
                'recovery:', COALESCE(LOWER(CONVERT(varchar(36), [ActiveRecoveryId])) + '/' + CONVERT(varchar(3), [RecoveryPhase]), 'NULL'), '|',
                'approval:', CASE WHEN [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL THEN 'NULL' ELSE 'set' END, '|',
                'predecessor:', COALESCE(LOWER(CONVERT(varchar(36), [PredecessorActivationId])), 'NULL'), '|',
                'incarnation:', CASE
                    WHEN [IncarnationServer] = CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))
                        AND DATALENGTH([IncarnationServer]) = DATALENGTH(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')))
                        AND [IncarnationCreated] = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID())
                    THEN 'platform' ELSE 'other' END)
            FROM [unit].[Activation];
            """)).ShouldHaveSingleItem();

    // TransitionId|GateVersion|Kind|ActivationId|RecoveryId|EvidenceDigest, in GateVersion order.
    private static Task<IReadOnlyList<string>> TransitionsAsync(TestDatabase db) =>
        db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [TransitionId])), '|', [GateVersion], '|', [Kind], '|', LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [RecoveryId])), 'NULL'), '|', COALESCE(CONVERT(varchar(64), [EvidenceDigest], 2), 'NULL'))
            FROM [unit].[GateTransition]
            ORDER BY [GateVersion];
            """);

    // Waits until some session is blocked on a lock on the activation table: the observed state, not elapsed time.
    private static async Task WaitForActivationLockWaitAsync(TestDatabase db)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'[unit].[Activation]');
            """) == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, "the second bootstrap should wait at exclusive F");
            await Task.Delay(50, Ct);
        }
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        return db;
    }
}
