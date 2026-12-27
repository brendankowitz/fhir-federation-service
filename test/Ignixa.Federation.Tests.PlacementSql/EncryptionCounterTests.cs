using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Ledger;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The A3.3b encryption counter against a real SQL Server: reservations only grow and stop exactly at 2^28, a missing row
/// is reported, an unconfirmed reservation is counted as used, concurrent takers share one reservation, and the runtime
/// identity can only read the row and update its count.
/// </summary>
/// <remarks>SQL Server behaviour on one container, not Azure SQL failover; see docs/vnext/placement-sql.md.</remarks>
public sealed class EncryptionCounterTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int ColumnPermissionDenied = 230;
    private const string Runtime = "counter_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reservations_OnlyGrow()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        var counter = new SqlEncryptionCounter(db.ConnectionString);

        (await counter.ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.Granted(1024));
        (await counter.ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.Granted(2048));
        (await counter.ReserveAsync(1, 1, Ct)).ShouldBe(EncryptionReservation.Granted(2049));

        (await ReservedAsync(db, 1)).ShouldBe(2049);
    }

    [Fact]
    public async Task TheLastBlock_FitsExactlyAtTheLimit_AndTheNextIsRefusedWithNothingCounted()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1, reserved: ReplayFactSealing.Limit - 1024);
        var counter = new SqlEncryptionCounter(db.ConnectionString);

        (await counter.ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.Granted(ReplayFactSealing.Limit));
        (await counter.ReserveAsync(1, 1, Ct)).ShouldBe(EncryptionReservation.LimitReached(ReplayFactSealing.Limit));

        (await ReservedAsync(db, 1)).ShouldBe(ReplayFactSealing.Limit);
    }

    [Fact]
    public async Task AKeyVersionWithNoRow_IsMissing_AndSealingIsRefused503()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        var counter = new SqlEncryptionCounter(db.ConnectionString);

        (await counter.ReserveAsync(2, 1024, Ct)).ShouldBe(EncryptionReservation.Missing);
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => new ReplayFactSealing(new TestReplayFactProtector(currentKeyVersion: 2), counter).TakeAsync(1, Ct));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[EncryptionCounter];")).ShouldBe(1, "the runtime never inserts a row");
    }

    /// <summary>
    /// The reservation's reply is lost after the server counted it (the relay drops the reply of the UPDATE batch). The
    /// taker gets 503 and nothing enters memory; the block stays counted, and the next taker reserves a fresh one.
    /// </summary>
    [Fact]
    public async Task AReservationWhoseReplyIsLost_CountsAsUsed_AndTheNextTakerReservesAgain()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.AfterNextRequestReachesTheServer);
        var relayed = new SqlEncryptionCounter(cutter.Through(db.ConnectionString, pooled: true));

        // The first reservation opens the relayed connection and returns it to the pool, idle; the relay is armed then.
        (await relayed.ReserveAsync(1, 8, Ct)).ShouldBe(EncryptionReservation.Granted(8));
        cutter.Arm();
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), relayed, blockSize: 8);

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));
        await cutter.Cut.WaitAsync(Long, Ct);
        (await ReservedAsync(db, 1)).ShouldBe(16, "the server counted the block whose reply was lost");

        var direct = new ReplayFactSealing(new TestReplayFactProtector(), new SqlEncryptionCounter(db.ConnectionString), blockSize: 8);
        using (EncryptionAllotment allotment = await direct.TakeAsync(1, Ct))
        {
            allotment.Remaining.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        }

        (await ReservedAsync(db, 1)).ShouldBe(24, "the lost block was never handed out; a fresh one was reserved");
    }

    [Fact]
    public async Task ConcurrentTakers_ShareOneReservation()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), new SqlEncryptionCounter(db.ConnectionString), blockSize: 1024);

        EncryptionAllotment[] allotments = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => sealing.TakeAsync(1, Ct)));

        (await ReservedAsync(db, 1)).ShouldBe(1024, "one UPDATE served every concurrent taker");
        foreach (EncryptionAllotment allotment in allotments)
        {
            allotment.Dispose();
        }
    }

    [Fact]
    public async Task TheRuntimeIdentity_CanOnlyReadTheCounter_AndUpdateItsCount()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0);");
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);

        (await new SqlEncryptionCounter(runtime).ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.Granted(1024));

        await using var connection = new SqlConnection(runtime);
        await connection.OpenAsync(Ct);
        foreach (string statement in new[]
        {
            "INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (2, 0);",
            "DELETE FROM [ledger].[EncryptionCounter];",
            "UPDATE [ledger].[EncryptionCounter] SET [KeyVersion] = 3;",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBeOneOf([PermissionDenied, ColumnPermissionDenied], statement);
        }

        (await ReservedAsync(db, 1)).ShouldBe(1024);
    }

    private static Task<long> ReservedAsync(TestDatabase db, int keyVersion) =>
        db.ScalarAsync<long>("SELECT [Reserved] FROM [ledger].[EncryptionCounter] WHERE [KeyVersion] = @v;", new SqlParameter("@v", keyVersion));

    // A migrated database whose operator provisioned one key version's counter.
    private async Task<TestDatabase> ProvisionedAsync(int keyVersion, long reserved = 0)
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            "INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (@v, @reserved);",
            new SqlParameter("@v", keyVersion), new SqlParameter("@reserved", reserved));
        return db;
    }
}
