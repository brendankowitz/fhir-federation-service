using System.Data;
using System.Diagnostics;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The attempt insert procedure (<c>placement/0004_insert_attempt</c>, A3.3c-2a) against a real SQL Server: the runtime's
/// only way to insert a <c>[unit].[Attempt]</c> row. It inserts the row with an empty range (0 and NULL) and, for a catalog
/// count n of at least 1, allocates the range in the same call through <c>[placement].[AdvanceCatalogCounter]</c>, so no
/// committed attempt can ever be given a range. It returns the attempt's sequence and its first version (NULL when n is
/// 0) in OUTPUT parameters, set only after the row reads back.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL failover or restore; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class InsertAttemptTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int UniqueViolation = 2627;
    private const int LockTimedOut = 1222;
    private const int NoCounterRow = 51003;
    private const int NoOneShotRange = 51004;
    private const int OutsideATransaction = 51011;
    private const int NegativeCount = 51012;
    private const int NotInserted = 51013;
    private const int NoReadBack = 51015;
    private const string Runtime = "attempt_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    // What a result-producing trigger selects: never a sequence or a first version, both at least 1.
    private const long TriggerSelected = -1;

    private static readonly Guid Activation = Guid.Parse("5c1e9a37-2b8d-4f60-a3c4-7d9e0b1f2a68");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Counts => [0, 1, 3];

    // n = 0 inserts the empty range and returns NULL as its first version; n >= 1 takes the n versions after the counter's
    // value. Either way the row is the one asked for and its sequence is the one returned.
    [Theory]
    [MemberData(nameof(Counts))]
    public async Task AnInsert_WritesTheRow_AndAllocatesExactlyItsRange(int n)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = Guid.NewGuid();

        (long seq, long? first) = await InsertCommittedAsync(db, attempt, n);

        first.ShouldBe(n == 0 ? null : 1L);
        (await RowAsync(db, attempt)).ShouldBe((seq, n, first));
        (await CounterAsync(db)).ShouldBe(n);
    }

    // Consecutive inserts take contiguous ranges; a ledger-only insert between them takes none.
    [Fact]
    public async Task ConsecutiveInserts_TakeContiguousRanges()
    {
        await using TestDatabase db = await MigratedAsync();

        (await InsertCommittedAsync(db, Guid.NewGuid(), 2)).First.ShouldBe(1);
        (await InsertCommittedAsync(db, Guid.NewGuid(), 0)).First.ShouldBeNull();
        (await InsertCommittedAsync(db, Guid.NewGuid(), 3)).First.ShouldBe(3);
        (await CounterAsync(db)).ShouldBe(5);
    }

    // A ledger-only insert takes no C: it completes while another transaction holds the counter row.
    [Fact]
    public async Task ALedgerOnlyInsert_TakesNoC()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var hold = new SqlCommand("UPDATE [placement].[CatalogCounter] SET [Value] = [Value] WHERE [Singleton] = 1;", holder, holding))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await TestDatabase.ExecuteAsync(connection, "SET LOCK_TIMEOUT 2000;");
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await InsertAsync(connection, transaction, Guid.NewGuid(), 0)).First.ShouldBeNull();
            await transaction.CommitAsync(Ct);
        }

        // A catalog insert does take C: it times out behind the holder.
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await Should.ThrowAsync<SqlException>(() => InsertAsync(connection, transaction, Guid.NewGuid(), 1))).Number.ShouldBe(LockTimedOut);
        }

        await holding.RollbackAsync(Ct);
    }

    // Concurrent catalog inserts serialize on C and take disjoint ranges: the second waits for the first to commit.
    [Fact]
    public async Task ConcurrentCatalogInserts_SerializeOnC_AndTakeDisjointRanges()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var one = new SqlConnection(db.ConnectionString);
        await one.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await one.BeginTransactionAsync(Ct);
        (await InsertAsync(one, holding, Guid.NewGuid(), 2)).First.ShouldBe(1);

        Task<(long Seq, long? First)> waiting = InsertCommittedAsync(db, Guid.NewGuid(), 3);
        await WaitForCounterLockWaitAsync(db);
        waiting.IsCompleted.ShouldBeFalse("the second insert waits on C");
        await holding.CommitAsync(Ct);

        (await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct)).First.ShouldBe(3);
        (await CounterAsync(db)).ShouldBe(5);
    }

    // A rolled-back insert leaves no row and consumes no version: the next insert takes the same versions.
    [Fact]
    public async Task ARolledBackInsert_LeavesNoRow_AndConsumesNoVersion()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = Guid.NewGuid();
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            (await InsertAsync(connection, transaction, attempt, 4)).First.ShouldBe(1);
            await transaction.RollbackAsync(Ct);
        }

        (await AttemptCountAsync(db)).ShouldBe(0);
        (await CounterAsync(db)).ShouldBe(0);
        (await InsertCommittedAsync(db, attempt, 4)).First.ShouldBe(1);
    }

    public static TheoryData<string, int> Refusals => new()
    {
        { "outside a transaction", OutsideATransaction },
        { "a negative count", NegativeCount },
        { "a null count", NegativeCount },
        { "a duplicate attempt id", UniqueViolation },
        { "a missing counter row", NoCounterRow },
    };

    // Each refusal fails the call and, inside a transaction, rolls the whole transaction back: no new row, and the counter
    // keeps its value.
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task TheProcedure_Refuses_LeavesNoRow_AndConsumesNoVersion(string refusal, int number)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = Guid.NewGuid();
        if (refusal == "a duplicate attempt id")
        {
            await InsertCommittedAsync(db, attempt, 0);
        }

        if (refusal == "a missing counter row")
        {
            await db.ExecuteAsync("DELETE FROM [placement].[CatalogCounter];");
        }

        int rowsBefore = await AttemptCountAsync(db);
        long before = refusal == "a missing counter row" ? -1 : await CounterAsync(db);
        int? count = refusal switch
        {
            "a negative count" => -1,
            "a null count" => null,
            _ => 2,
        };
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        SqlException error;
        if (refusal == "outside a transaction")
        {
            error = await Should.ThrowAsync<SqlException>(() => InsertAsync(connection, null, attempt, count));
        }
        else
        {
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            error = await Should.ThrowAsync<SqlException>(() => InsertAsync(connection, transaction, attempt, count));
            (await TrancountAsync(connection)).ShouldBe(0, "the refusal rolled the transaction back");
        }

        error.Number.ShouldBe(number);
        (await AttemptCountAsync(db)).ShouldBe(rowsBefore);
        if (before >= 0)
        {
            (await CounterAsync(db)).ShouldBe(before);
        }
    }

    public static TheoryData<bool> OtherTransactionOutcomes => [true, false];

    // Another transaction's attempt id: the insert waits on that transaction's uncommitted row (the primary key). If it
    // commits, the call fails on the key (2627) and consumes nothing; if it rolls back, the id is new and the call inserts.
    [Theory]
    [MemberData(nameof(OtherTransactionOutcomes))]
    public async Task AnInsertOfAnotherTransactionsAttemptId_WaitsForIt_ThenFailsOrInserts(bool otherCommits)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = Guid.NewGuid();
        await using var other = new SqlConnection(db.ConnectionString);
        await other.OpenAsync(Ct);
        await using SqlTransaction theirs = (SqlTransaction)await other.BeginTransactionAsync(Ct);
        await InsertAsync(other, theirs, attempt, 0);

        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlTransaction ours = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
#pragma warning disable CA2025 // Awaited in both branches below, before the connection and the transaction are disposed.
        Task<(long Seq, long? First)> inserting = InsertAsync(connection, ours, attempt, 2);
#pragma warning restore CA2025
        await WaitForAttemptLockWaitAsync(db);
        inserting.IsCompleted.ShouldBeFalse("the insert waits on the other transaction's row");

        if (otherCommits)
        {
            await theirs.CommitAsync(Ct);
            (await Should.ThrowAsync<SqlException>(() => inserting.WaitAsync(TimeSpan.FromSeconds(30), Ct))).Number.ShouldBe(UniqueViolation);
            (await TrancountAsync(connection)).ShouldBe(0, "the failure rolled our transaction back");
            (long _, int count, long? first) = await RowAsync(db, attempt);
            (count, first).ShouldBe((0, (long?)null), "the row is theirs, with its empty range");
            (await CounterAsync(db)).ShouldBe(0);
        }
        else
        {
            await theirs.RollbackAsync(Ct);
            (await inserting.WaitAsync(TimeSpan.FromSeconds(30), Ct)).First.ShouldBe(1);
            await ours.CommitAsync(Ct);
            (await RowAsync(db, attempt)).Count.ShouldBe(2);
        }
    }

    // Two inserts with different ids in one transaction: the procedure allows it, and each takes its own range. One attempt
    // per unit is the unit's rule (it inserts exactly one attempt per commit), not the procedure's.
    [Fact]
    public async Task TwoInsertsInOneTransaction_AreAllowed_EachWithItsOwnRange()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await InsertAsync(connection, transaction, Guid.NewGuid(), 2)).First.ShouldBe(1);
            (await InsertAsync(connection, transaction, Guid.NewGuid(), 1)).First.ShouldBe(3);
            await transaction.CommitAsync(Ct);
        }

        (await AttemptCountAsync(db)).ShouldBe(2);
        (await CounterAsync(db)).ShouldBe(3);
    }

    public static TheoryData<int> RangeSettingTriggerCounts => [0, 2];

    // A trigger that sets a range on the inserted row is refused: by the advance's one-shot check (51004) when n >= 1, by
    // the read-back (51015) when n is 0. The transaction rolls back, so no row is left and no version consumed.
    [Theory]
    [MemberData(nameof(RangeSettingTriggerCounts))]
    public async Task ATriggerThatSetsARangeOnInsert_IsRefused(int n)
    {
        await using TestDatabase db = await MigratedAsync();
        await db.ExecuteAsync(
            "CREATE TRIGGER [unit].[RangeOnAttemptInsert] ON [unit].[Attempt] AFTER INSERT AS BEGIN SET NOCOUNT ON; UPDATE a SET [CatalogCount] = 1, [CatalogFirst] = 1 FROM [unit].[Attempt] a JOIN inserted i ON i.[AttemptId] = a.[AttemptId]; END;");

        (await RefusedInTransactionAsync(db, n)).ShouldBe(n == 0 ? NoReadBack : NoOneShotRange);
        (await AttemptCountAsync(db)).ShouldBe(0);
        (await CounterAsync(db)).ShouldBe(0);
    }

    // An INSTEAD OF INSERT trigger that swallows the insert still lets OUTPUT report a row; the read-back (n = 0) or the
    // advance's one-shot check (n >= 1) refuses it, or the OUTPUT row itself is refused (51013).
    [Theory]
    [MemberData(nameof(RangeSettingTriggerCounts))]
    public async Task AnInsertATriggerSwallows_IsRefused(int n)
    {
        await using TestDatabase db = await MigratedAsync();
        await db.ExecuteAsync("CREATE TRIGGER [unit].[SwallowAttemptInsert] ON [unit].[Attempt] INSTEAD OF INSERT AS BEGIN SET NOCOUNT ON; END;");

        (await RefusedInTransactionAsync(db, n)).ShouldBeOneOf(n == 0 ? [NotInserted, NoReadBack] : [NotInserted, NoOneShotRange]);
        (await AttemptCountAsync(db)).ShouldBe(0);
        (await CounterAsync(db)).ShouldBe(0);
    }

    // A trigger that returns a result set does not change the OUTPUT values the caller reads.
    [Fact]
    public async Task ATriggerThatReturnsAResultSet_DoesNotChangeTheOutputs()
    {
        await using TestDatabase db = await MigratedAsync();
        await db.ExecuteAsync(
            "CREATE TRIGGER [unit].[SelectOnAttemptInsert] ON [unit].[Attempt] AFTER INSERT AS BEGIN SELECT CAST(-1 AS bigint); END;");
        Guid attempt = Guid.NewGuid();

        (long seq, long? first) = await InsertCommittedAsync(db, attempt, 2);

        seq.ShouldNotBe(TriggerSelected);
        first.ShouldBe(1);
        (await RowAsync(db, attempt)).ShouldBe((seq, 2, (long?)1));
    }

    // Under exactly the runtime's new grants (EXECUTE on the insert procedure, SELECT on the attempt and the counter): the
    // procedure inserts and allocates by ownership chaining through the advance, while a direct INSERT into the attempt
    // table and a direct EXEC of the advance are denied, the latter on a committed ledger-only attempt whose range stays
    // empty.
    [Fact]
    public async Task TheRuntimeIdentity_InsertsAttemptsOnlyThroughTheProcedure()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[placement].[CatalogCounter] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            """);
        await using var connection = new SqlConnection(db.ConnectionStringFor(Runtime, Password));
        await connection.OpenAsync(Ct);
        Guid ledgerOnly = Guid.NewGuid();
        Guid catalog = Guid.NewGuid();

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await InsertAsync(connection, transaction, ledgerOnly, 0)).First.ShouldBeNull();
            (await InsertAsync(connection, transaction, catalog, 2)).First.ShouldBe(1);
            await transaction.CommitAsync(Ct);
        }

        SqlException insert = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(
            connection,
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (NEWID(), NEWID(), 0x00, 0x00, 0, NULL);"));
        insert.Number.ShouldBe(PermissionDenied);

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            await using var advance = new SqlCommand("[placement].[AdvanceCatalogCounter]", connection, transaction) { CommandType = CommandType.StoredProcedure };
            advance.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = ledgerOnly });
            advance.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = 1 });
            advance.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
            (await Should.ThrowAsync<SqlException>(() => advance.ExecuteNonQueryAsync(Ct))).Number.ShouldBe(PermissionDenied);
        }

        (await RowAsync(db, ledgerOnly)).Count.ShouldBe(0);
        (await RowAsync(db, ledgerOnly)).First.ShouldBeNull();
        (await CounterAsync(db)).ShouldBe(2);
    }

    // One call, as a caller must make it: ExecuteNonQuery reads past any result set a trigger returns, and the outputs
    // are the sequence (NULL being a failure) and the first version (NULL exactly when n is 0).
    private static async Task<(long Seq, long? First)> InsertAsync(SqlConnection connection, SqlTransaction? transaction, Guid attempt, int? count)
    {
        await using var insert = new SqlCommand("[placement].[InsertAttempt]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        insert.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = attempt });
        insert.Parameters.Add(new SqlParameter("@activationId", SqlDbType.UniqueIdentifier) { Value = Activation });
        insert.Parameters.Add(new SqlParameter("@unitBinding", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)7, 32).ToArray() });
        insert.Parameters.Add(new SqlParameter("@manifestContentHash", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)8, 32).ToArray() });
        insert.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = count is { } n ? n : DBNull.Value });
        SqlParameter seq = insert.Parameters.Add(new SqlParameter("@attemptSeq", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
        SqlParameter first = insert.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
        await insert.ExecuteNonQueryAsync(Ct);
        return seq.Value is long inserted
            ? (inserted, first.Value as long?)
            : throw new InvalidOperationException("No attempt sequence was returned.");
    }

    private static async Task<(long Seq, long? First)> InsertCommittedAsync(TestDatabase db, Guid attempt, int count)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        (long Seq, long? First) inserted = await InsertAsync(connection, transaction, attempt, count);
        await transaction.CommitAsync(Ct);
        return inserted;
    }

    // One insert inside a transaction, which must be refused and roll the transaction back; returns the error number.
    private static async Task<int> RefusedInTransactionAsync(TestDatabase db, int count)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        SqlException error = await Should.ThrowAsync<SqlException>(() => InsertAsync(connection, transaction, Guid.NewGuid(), count));
        (await TrancountAsync(connection)).ShouldBe(0, "the refusal rolled the transaction back");
        return error.Number;
    }

    private static async Task<int> TrancountAsync(SqlConnection connection)
    {
        await using var read = new SqlCommand("SELECT @@TRANCOUNT;", connection);
        return (int)(await read.ExecuteScalarAsync(Ct))!;
    }

    private static Task<long> CounterAsync(TestDatabase db) =>
        db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WITH (READCOMMITTEDLOCK) WHERE [Singleton] = 1;");

    private static Task<int> AttemptCountAsync(TestDatabase db) => db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];");

    // The attempt row's sequence, count and first version; (0, 0, NULL) when there is no row.
    private static async Task<(long Seq, int Count, long? First)> RowAsync(TestDatabase db, Guid attempt)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var read = new SqlCommand("SELECT [AttemptSeq], [CatalogCount], [CatalogFirst] FROM [unit].[Attempt] WHERE [AttemptId] = @a;", connection);
        read.Parameters.Add(new SqlParameter("@a", attempt));
        await using SqlDataReader row = await read.ExecuteReaderAsync(Ct);
        return await row.ReadAsync(Ct)
            ? (row.GetInt64(0), row.GetInt32(1), await row.IsDBNullAsync(2, Ct) ? null : row.GetInt64(2))
            : (0, 0, null);
    }

    // Waits until some session is blocked on the counter row (C): the observed lock wait, not elapsed time.
    private static Task WaitForCounterLockWaitAsync(TestDatabase db) => WaitForKeyLockWaitAsync(db, "[placement].[CatalogCounter]");

    // Waits until some session is blocked on an attempt row: the observed lock wait, not elapsed time.
    private static Task WaitForAttemptLockWaitAsync(TestDatabase db) => WaitForKeyLockWaitAsync(db, "[unit].[Attempt]");

    private static async Task WaitForKeyLockWaitAsync(TestDatabase db, string table)
    {
        var waited = Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(@table);
            """,
            new SqlParameter("@table", table)) == 0)
        {
            waited.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), $"a session should be waiting on {table}");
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
