using System.Data;
using System.Globalization;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The catalog advance procedure (<c>placement/0003_advance_catalog_counter</c>, A3.3c-1) against a real SQL Server: one
/// call in the unit's transaction advances <c>[placement].[CatalogCounter]</c> by n and sets the attempt's one-shot range
/// to the n versions after the counter's old value; concurrent advances serialize on C and get disjoint ranges; a rolled
/// back or refused advance consumes no version; and the runtime reaches both tables only through EXECUTE, by ownership
/// chaining.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL failover or restore; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class CatalogCounterTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int ColumnPermissionDenied = 230;
    private const int OutsideATransaction = 51001;
    private const int CountBelowOne = 51002;
    private const int NoCounterRow = 51003;
    private const int NoOneShotRange = 51004;
    private const int CounterNotAdvanced = 51005;
    private const int RangeNotSet = 51006;
    private const int ArithmeticOverflow = 8115;
    private const string Runtime = "counter_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Counter advance and disjoint ranges: each advance returns the first version after the counter's old value, sets the
    // attempt's range to exactly n versions from there, and leaves the counter at the range's last version.
    [Fact]
    public async Task EachAdvance_TakesTheNextNVersions_AndSetsTheAttemptsRange()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid first = await InsertAttemptAsync(db);
        Guid second = await InsertAttemptAsync(db);

        (await AdvanceCommittedAsync(db, first, 3)).ShouldBe(1);
        (await AdvanceCommittedAsync(db, second, 2)).ShouldBe(4);

        (await CounterAsync(db)).ShouldBe(5);
        (await RangeAsync(db, first)).ShouldBe((3, 1L));
        (await RangeAsync(db, second)).ShouldBe((2, 4L));
    }

    // Disjoint ranges under concurrency: the first advance holds C (the counter row) until its transaction ends, so a
    // second waits, then takes the versions after the first's.
    [Fact]
    public async Task ConcurrentAdvances_SerializeOnC_AndGetDisjointRanges()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid first = await InsertAttemptAsync(db);
        Guid second = await InsertAttemptAsync(db);
        await using var one = new SqlConnection(db.ConnectionString);
        await one.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await one.BeginTransactionAsync(Ct);
        (await AdvanceAsync(one, holding, first, 2)).ShouldBe(1);

        Task<long> waiting = AdvanceCommittedAsync(db, second, 3);
        await WaitForCounterLockWaitAsync(db);
        waiting.IsCompleted.ShouldBeFalse("the second advance waits on C");
        await holding.CommitAsync(Ct);

        (await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct)).ShouldBe(3);
        (await CounterAsync(db)).ShouldBe(5);
        (await RangeAsync(db, first)).ShouldBe((2, 1L));
        (await RangeAsync(db, second)).ShouldBe((3, 3L));
    }

    // A rolled-back advance consumes no version: the counter and the attempt's range are as before, and the next advance
    // takes the same versions.
    [Fact]
    public async Task ARolledBackAdvance_ConsumesNoVersion()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            (await AdvanceAsync(connection, transaction, attempt, 4)).ShouldBe(1);
            await transaction.RollbackAsync(Ct);
        }

        (await CounterAsync(db)).ShouldBe(0);
        (await RangeAsync(db, attempt)).ShouldBe((0, (long?)null));
        (await AdvanceCommittedAsync(db, attempt, 4)).ShouldBe(1);
    }

    public static TheoryData<string, int> Refusals => new()
    {
        { "outside a transaction", OutsideATransaction },
        { "a count of zero", CountBelowOne },
        { "a negative count", CountBelowOne },
        { "a missing attempt", NoOneShotRange },
        { "an attempt whose range is already set", NoOneShotRange },
        { "a missing counter row", NoCounterRow },
    };

    // Each refusal THROWs a fixed, payload-free error and, inside a transaction, rolls the whole transaction back: the
    // counter keeps its value (a counter advanced before the range refusal is undone with it), and nothing is left to
    // commit.
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task TheProcedure_Refuses_AndConsumesNoVersion(string refusal, int number)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        if (refusal == "an attempt whose range is already set")
        {
            (await AdvanceCommittedAsync(db, attempt, 1)).ShouldBe(1);
        }

        if (refusal == "a missing counter row")
        {
            await db.ExecuteAsync("DELETE FROM [placement].[CatalogCounter];");
        }

        long before = refusal == "a missing counter row" ? -1 : await CounterAsync(db);
        Guid target = refusal == "a missing attempt" ? Guid.NewGuid() : attempt;
        int count = refusal switch
        {
            "a count of zero" => 0,
            "a negative count" => -1,
            _ => 2,
        };
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        SqlException error;
        if (refusal == "outside a transaction")
        {
            error = await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, null, target, count));
        }
        else
        {
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            error = await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, transaction, target, count));
            (await TrancountAsync(connection)).ShouldBe(0, "the refusal rolled the transaction back");
        }

        error.Number.ShouldBe(number);
        if (before >= 0)
        {
            (await CounterAsync(db)).ShouldBe(before);
        }
    }

    public static TheoryData<string, int> SwallowedUpdates => new()
    {
        { "counter", CounterNotAdvanced },
        { "range", RangeNotSet },
        { "counter moved by a trigger on the attempt", CounterNotAdvanced },
    };

    // OUTPUT is not proof of a write: an INSTEAD OF UPDATE trigger that swallows the update still lets OUTPUT report the
    // row as if it were updated. And a trigger on the attempt can move the counter after the counter's own step. So the
    // procedure reads back both postconditions after both writes, with a locking read in the same batch: the counter's new
    // value and the attempt's range. Any difference THROWs: the transaction rolls back and no version is consumed.
    [Theory]
    [MemberData(nameof(SwallowedUpdates))]
    public async Task AnUpdateATriggerSwallows_IsCaughtByTheReadBack_AndConsumesNoVersion(string swallowed, int number)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        await db.ExecuteAsync(swallowed switch
        {
            "counter" => "CREATE TRIGGER [placement].[SwallowCounterUpdate] ON [placement].[CatalogCounter] INSTEAD OF UPDATE AS BEGIN SET NOCOUNT ON; END;",
            "range" => "CREATE TRIGGER [unit].[SwallowAttemptUpdate] ON [unit].[Attempt] INSTEAD OF UPDATE AS BEGIN SET NOCOUNT ON; END;",
            _ => "CREATE TRIGGER [unit].[MoveCounterOnAttemptUpdate] ON [unit].[Attempt] AFTER UPDATE AS BEGIN SET NOCOUNT ON; UPDATE [placement].[CatalogCounter] SET [Value] = [Value] + 1 WHERE [Singleton] = 1; END;",
        });
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, transaction, attempt, 2))).Number.ShouldBe(number);
            (await TrancountAsync(connection)).ShouldBe(0, "the refusal rolled the transaction back");
        }

        (await CounterAsync(db)).ShouldBe(0);
        (await RangeAsync(db, attempt)).ShouldBe((0, (long?)null));
    }

    // What a result-producing trigger selects: never a first version, which is at least 1.
    private const long TriggerSelected = -1;

    public static TheoryData<string> ResultSetTriggers => ["counter", "attempt"];

    // A trigger that returns a result set (a SELECT in an AFTER UPDATE trigger on the counter or the attempt) would be the
    // first result a caller reads. The procedure returns the first version in its OUTPUT parameter, never as a result
    // set, so the caller reads its allocation whatever a trigger returns: the first version the caller gets is the
    // attempt row's CatalogFirst, not the trigger's value, and both rows are as allocated.
    [Theory]
    [MemberData(nameof(ResultSetTriggers))]
    public async Task ATriggerThatReturnsAResultSet_DoesNotChangeTheAllocationTheCallerReads(string table)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        string selected = TriggerSelected.ToString(CultureInfo.InvariantCulture);
        await db.ExecuteAsync(table == "counter"
            ? "CREATE TRIGGER [placement].[SelectOnCounterUpdate] ON [placement].[CatalogCounter] AFTER UPDATE AS BEGIN SELECT CAST(" + selected + " AS bigint); END;"
            : "CREATE TRIGGER [unit].[SelectOnAttemptUpdate] ON [unit].[Attempt] AFTER UPDATE AS BEGIN SELECT CAST(" + selected + " AS bigint); END;");

        long first = await AdvanceCommittedAsync(db, attempt, 3);

        (int count, long? rowFirst) = await RangeAsync(db, attempt);
        first.ShouldBe(rowFirst.ShouldNotBeNull());
        first.ShouldNotBe(TriggerSelected);
        (count, first).ShouldBe((3, 1L));
        (await CounterAsync(db)).ShouldBe(3);
    }

    // An advance past the counter's bigint limit fails cleanly: SQL Server's arithmetic overflow (8115) under the procedure's
    // XACT_ABORT rolls the whole transaction back, so the counter and the range are as before and nothing is consumed. No
    // THROW of its own is needed for a limit 2^63 versions away.
    [Fact]
    public async Task AnAdvancePastTheCountersLimit_FailsAndConsumesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        await db.ExecuteAsync("UPDATE [placement].[CatalogCounter] SET [Value] = 9223372036854775806 WHERE [Singleton] = 1;");
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, transaction, attempt, 2))).Number.ShouldBe(ArithmeticOverflow);
            (await TrancountAsync(connection)).ShouldBe(0, "the overflow rolled the transaction back");
        }

        (await CounterAsync(db)).ShouldBe(long.MaxValue - 1);
        (await RangeAsync(db, attempt)).ShouldBe((0, (long?)null));
    }

    // A committed ledger-only attempt has the same range as a fresh one (0, NULL). A sealed one is refused as not one-shot
    // (51004), so a wrong attempt id can never give a sealed attempt a range: its range and the counter are unchanged.
    [Fact]
    public async Task ASealedLedgerOnlyAttempt_IsRefused_AndKeepsItsEmptyRange()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid attempt = await InsertAttemptAsync(db);
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) VALUES (@a, @hash, @seal);",
            new SqlParameter("@a", attempt),
            Hash(),
            new SqlParameter("@seal", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)9, 32).ToArray() });
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, transaction, attempt, 2))).Number.ShouldBe(NoOneShotRange);
            (await TrancountAsync(connection)).ShouldBe(0, "the refusal rolled the transaction back");
        }

        (await CounterAsync(db)).ShouldBe(0);
        (await RangeAsync(db, attempt)).ShouldBe((0, (long?)null));
    }

    // A3.3c-2a: the runtime holds EXECUTE on [placement].[InsertAttempt] only, no EXECUTE on the advance, no INSERT on the
    // attempt and no UPDATE on the counter or on the attempt's range columns. It advances the counter only through the
    // insert procedure, which reaches the advance, the counter and the attempt by ownership chaining; a direct EXEC of the
    // advance, a direct attempt insert and every direct change to the counter or a range are denied.
    [Fact]
    public async Task TheRuntimeIdentity_AdvancesOnlyThroughTheProcedure()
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
        Guid attempt = Guid.NewGuid();

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            await using var insert = new SqlCommand("[placement].[InsertAttempt]", connection, transaction) { CommandType = CommandType.StoredProcedure };
            insert.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = attempt });
            insert.Parameters.Add(new SqlParameter("@activationId", SqlDbType.UniqueIdentifier) { Value = Guid.NewGuid() });
            insert.Parameters.Add(new SqlParameter("@unitBinding", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)7, 32).ToArray() });
            insert.Parameters.Add(new SqlParameter("@manifestContentHash", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)8, 32).ToArray() });
            insert.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = 2 });
            insert.Parameters.Add(new SqlParameter("@attemptSeq", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
            SqlParameter first = insert.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
            await insert.ExecuteNonQueryAsync(Ct);
            first.Value.ShouldBe(1L);
            await transaction.CommitAsync(Ct);
        }

        (await CounterAsync(db)).ShouldBe(2);
        (await RangeAsync(db, attempt)).ShouldBe((2, 1L));
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            (await Should.ThrowAsync<SqlException>(() => AdvanceAsync(connection, transaction, attempt, 1))).Number.ShouldBe(PermissionDenied);
        }

        foreach (string statement in new[]
        {
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (NEWID(), NEWID(), 0x00, 0x00, 0, NULL);",
            "UPDATE [placement].[CatalogCounter] SET [Value] = [Value] + 1;",
            "UPDATE [unit].[Attempt] SET [CatalogCount] = 1, [CatalogFirst] = 1 WHERE 1 = 0;",
            "UPDATE [unit].[Attempt] SET [CatalogFirst] = NULL WHERE 1 = 0;",
            "DELETE FROM [placement].[CatalogCounter];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBeOneOf([PermissionDenied, ColumnPermissionDenied], statement);
        }
    }

    // Ownership chaining from the procedure to [unit].[Attempt] holds only while [placement] and [unit] have one owner.
    // Both sets' first scripts create their schema AUTHORIZATION [dbo]; a migration that changed either owner would leave
    // the runtime's EXECUTE refused at the attempt update, so it fails here first.
    [Fact]
    public async Task ThePlacementAndUnitSchemas_KeepOneOwner_SoTheProcedureChains()
    {
        await using TestDatabase db = await MigratedAsync();

        (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM [sys].[schemas] WHERE [name] IN (N'placement', N'unit') AND [principal_id] = USER_ID(N'dbo');"))
            .ShouldBe(2, "both schemas are owned by dbo");
    }

    private const string InsertAttempt =
        """
        INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
        VALUES (@a, NEWID(), @key, @hash, 0, NULL);
        """;

    private static SqlParameter Key() => new("@key", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)7, 32).ToArray() };

    private static SqlParameter Hash() => new("@hash", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)8, 32).ToArray() };

    private static async Task<Guid> InsertAttemptAsync(TestDatabase db)
    {
        Guid attempt = Guid.NewGuid();
        await db.ExecuteAsync(InsertAttempt, new SqlParameter("@a", attempt), Key(), Hash());
        return attempt;
    }

    // One round trip, as a caller must make it: ExecuteNonQuery reads past any result set a trigger returns, and the first
    // version is the OUTPUT parameter, NULL being a failure.
    private static async Task<long> AdvanceAsync(SqlConnection connection, SqlTransaction? transaction, Guid attempt, int count)
    {
        await using var advance = new SqlCommand("[placement].[AdvanceCatalogCounter]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        advance.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = attempt });
        advance.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = count });
        SqlParameter first = advance.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
        await advance.ExecuteNonQueryAsync(Ct);
        return first.Value is long allocated ? allocated : throw new InvalidOperationException("No first version was returned.");
    }

    private static async Task<long> AdvanceCommittedAsync(TestDatabase db, Guid attempt, int count)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        long first = await AdvanceAsync(connection, transaction, attempt, count);
        await transaction.CommitAsync(Ct);
        return first;
    }

    // Waits until some session is blocked on the counter row (C): the observed lock wait, not elapsed time.
    private static async Task WaitForCounterLockWaitAsync(TestDatabase db)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'[placement].[CatalogCounter]');
            """) == 0)
        {
            waited.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "a session should be waiting on the counter row");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<int> TrancountAsync(SqlConnection connection)
    {
        await using var read = new SqlCommand("SELECT @@TRANCOUNT;", connection);
        return (int)(await read.ExecuteScalarAsync(Ct))!;
    }

    private static Task<long> CounterAsync(TestDatabase db) =>
        db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WITH (READCOMMITTEDLOCK) WHERE [Singleton] = 1;");

    private static async Task<(int Count, long? First)> RangeAsync(TestDatabase db, Guid attempt)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var read = new SqlCommand("SELECT [CatalogCount], [CatalogFirst] FROM [unit].[Attempt] WHERE [AttemptId] = @a;", connection);
        read.Parameters.Add(new SqlParameter("@a", attempt));
        await using SqlDataReader row = await read.ExecuteReaderAsync(Ct);
        return await row.ReadAsync(Ct)
            ? (row.GetInt32(0), await row.IsDBNullAsync(1, Ct) ? null : row.GetInt64(1))
            : throw new InvalidOperationException("No attempt row.");
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        return db;
    }
}
