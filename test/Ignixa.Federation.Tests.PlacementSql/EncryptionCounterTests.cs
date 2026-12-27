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

    // Repeated in the test body so one CI run exercises the cut several times; each round uses its own relay.
    private const int Rounds = 5;

    /// <summary>
    /// The reservation's whole reply is withheld and the connection cut after its last packet: the batch ran to its end, so
    /// the server counted the block, but the taker never saw it. The taker gets 503 and nothing enters memory: the same
    /// sealing's next take reserves a fresh block, and the lost one is never handed out.
    /// </summary>
    [Fact]
    public async Task AReservationWhoseWholeReplyIsLost_CountsAsUsed_AndTheNextTakerReservesAgain()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        for (int round = 0; round < Rounds; round++)
        {
            long before = await ReservedAsync(db, 1);
            (CountingCounter counter, long lost) = await TakeThroughACutAsync(db, TdsCommitCutter.CutMode.AfterNextReplyCompletes);

            lost.ShouldBe(before + 16, $"round {round}: the warm-up block and the block whose complete reply was lost are both counted");
            counter.Calls.ShouldBe(2, $"round {round}: the next take reserved again, so nothing entered memory");
            (await ReservedAsync(db, 1)).ShouldBe(before + 24, $"round {round}: the lost block was never handed out; a fresh one was reserved");
        }
    }

    /// <summary>
    /// The connection is cut on the first bytes of the reservation's reply, before the reply is complete: the server may
    /// or may not have committed the block (an OUTPUT row can be sent before its statement commits). The taker gets 503,
    /// nothing enters memory, and the block, counted or not, is never handed out.
    /// </summary>
    [Fact]
    public async Task AReservationCutBeforeItsReplyIsComplete_Is503_AndIsNeverHandedOut()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        for (int round = 0; round < Rounds; round++)
        {
            long before = await ReservedAsync(db, 1);
            (CountingCounter counter, long afterCut) = await TakeThroughACutAsync(db, TdsCommitCutter.CutMode.AfterNextReplyStarts);

            afterCut.ShouldBeOneOf([before + 8, before + 16], $"round {round}: the warm-up block, and the cut block only if it committed");
            counter.Calls.ShouldBe(2, $"round {round}: the next take reserved again, so nothing entered memory");
            (await ReservedAsync(db, 1)).ShouldBe(afterCut + 8, $"round {round}: whatever was counted, a fresh block was reserved and handed out");
        }
    }

    // One round: a relayed counter reserves a warm-up block (opening the pooled relayed connection), the relay is armed
    // while that connection is idle, and a sealing's take is cut in the given mode (503). Returns the counter after the cut,
    // read from a fresh connection once the cut is complete, and then takes again through the same sealing, whose counter
    // now reaches the database directly: its call count shows whether the first take left anything in memory.
    private static async Task<(CountingCounter Counter, long AfterCut)> TakeThroughACutAsync(TestDatabase db, TdsCommitCutter.CutMode mode)
    {
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, mode);
        var relayed = new SqlEncryptionCounter(cutter.Through(db.ConnectionString, pooled: true));
        (await relayed.ReserveAsync(1, 8, Ct)).Status.ShouldBe(EncryptionReservationStatus.Granted);
        cutter.Arm();
        var counter = new CountingCounter(relayed, new SqlEncryptionCounter(db.ConnectionString));
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 8);

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));
        await cutter.Cut.WaitAsync(Long, Ct);
        long afterCut = await ReservedAsync(db, 1);

        using (EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct))
        {
            allotment.Remaining.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        }

        return (counter, afterCut);
    }

    /// <summary>Sends the first reservation through <paramref name="first"/> and every later one through <paramref name="rest"/>, counting calls.</summary>
    private sealed class CountingCounter(IEncryptionCounter first, IEncryptionCounter rest) : IEncryptionCounter
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1
                ? first.ReserveAsync(keyVersion, count, cancellationToken)
                : rest.ReserveAsync(keyVersion, count, cancellationToken);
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
