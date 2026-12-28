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

    // #141: a database that forces delayed durability could lose a reservation already handed out, so nothing is counted:
    // the counter reports it, the sealing's take is 503, and Reserved does not change.
    [Fact]
    public async Task UnderForcedDelayedDurability_AReservationIsRefused_AndNothingIsCounted()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;");
        var counter = new SqlEncryptionCounter(db.ConnectionString);

        (await counter.ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.DurabilityForced);
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => new ReplayFactSealing(new TestReplayFactProtector(), counter).TakeAsync(1, Ct));

        (await ReservedAsync(db, 1)).ShouldBe(0);
    }

    // #141: ALLOWED only lets a transaction opt in; the reservation's autocommitted UPDATE never does.
    [Fact]
    public async Task UnderAllowedDelayedDurability_ReservationsAreGranted()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = ALLOWED;");

        (await new SqlEncryptionCounter(db.ConnectionString).ReserveAsync(1, 1024, Ct)).ShouldBe(EncryptionReservation.Granted(1024));
        (await ReservedAsync(db, 1)).ShouldBe(1024);
    }

    // Repeated in the test body so one CI run exercises the cut several times; each attempt uses its own relay. An attempt
    // whose reservation went out on a connection opened after arming is not a cut: the relay lets it through and the attempt
    // is repeated, up to MaxAttempts. A test where no attempt cut the reservation fails; it never passes without a cut.
    private const int Rounds = 5;
    private const int MaxAttempts = 4 * Rounds;
    private const string Reservation = "UPDATE [ledger].[EncryptionCounter]";

    /// <summary>
    /// The reservation's whole reply is withheld and the connection cut after its last packet: the batch ran to its end, so
    /// the server counted the block, but the taker never saw it. The taker gets 503 and nothing enters memory: the same
    /// sealing's next take reserves a fresh block, and the lost one is never handed out.
    /// </summary>
    [Fact]
    public async Task AReservationWhoseWholeReplyIsLost_CountsAsUsed_AndTheNextTakerReservesAgain()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        await RepeatCutsAsync(db, TdsCommitCutter.CutMode.AfterNextReplyCompletes, (round, before, cut) =>
        {
            cut.AfterCut.ShouldBe(before + 16, $"round {round}: the warm-up block and the block whose complete reply was lost are both counted");
            cut.Calls.ShouldBe(2, $"round {round}: the next take reserved again, so nothing entered memory");
            cut.AfterNextTake.ShouldBe(before + 24, $"round {round}: the lost block was never handed out; a fresh one was reserved");
        });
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
        await RepeatCutsAsync(db, TdsCommitCutter.CutMode.AfterNextReplyStarts, (round, before, cut) =>
        {
            cut.AfterCut.ShouldBeOneOf([before + 8, before + 16], $"round {round}: the warm-up block, and the cut block only if it committed");
            cut.Calls.ShouldBe(2, $"round {round}: the next take reserved again, so nothing entered memory");
            cut.AfterNextTake.ShouldBe(cut.AfterCut + 8, $"round {round}: whatever was counted, a fresh block was reserved and handed out");
        });
    }

    // Runs attempts until Rounds of them cut the reservation, or MaxAttempts have run; checks each cut round. Fails unless
    // at least one attempt cut it.
    private static async Task RepeatCutsAsync(TestDatabase db, TdsCommitCutter.CutMode mode, Action<int, long, CutRound> check)
    {
        int exercised = 0;
        int attempts = 0;
        while (exercised < Rounds && attempts < MaxAttempts)
        {
            attempts++;
            long before = await ReservedAsync(db, 1);
            if (await TakeThroughACutAsync(db, mode) is { } cut)
            {
                check(exercised, before, cut);
                exercised++;
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{mode}: {exercised} of {attempts} attempts cut the reservation");
        exercised.ShouldBeGreaterThan(0, $"none of {attempts} attempts cut the reservation: each went out on a connection opened after arming");
    }

    // One attempt: a relayed counter reserves a warm-up block (opening the pooled relayed connection), the relay is armed
    // while that connection is idle, and a sealing's take is cut in the given mode (503). The relay cuts only that warmed
    // connection; if the pool replaced it, the take goes through uncut and the attempt returns null (not exercised).
    // Otherwise it checks the cut request was the reservation, reads the counter from a fresh connection, and takes again
    // through the same sealing, whose counter now reaches the database directly: its call count shows whether the first
    // take left anything in memory.
    private static async Task<CutRound?> TakeThroughACutAsync(TestDatabase db, TdsCommitCutter.CutMode mode)
    {
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, mode);
        var relayed = new SqlEncryptionCounter(cutter.Through(db.ConnectionString, pooled: true)) { AfterOutputRowRead = cutter.OutputRowReadAsync };
        (await relayed.ReserveAsync(1, 8, Ct)).Status.ShouldBe(EncryptionReservationStatus.Granted);
        cutter.Arm();
        var counter = new CountingCounter(relayed, new SqlEncryptionCounter(db.ConnectionString));
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 8);

        EncryptionAllotment? uncut = null;
        try
        {
            uncut = await sealing.TakeAsync(1, Ct);
        }
        catch (PlacementUnavailableException) when (cutter.Cut.IsCompleted)
        {
            // The cut: a 503 with no cut is a failure, so it is not caught. Cut is awaited, so a relay that faulted it
            // (a reply it could not parse) fails the test with that cause.
            await cutter.Cut;
        }

        if (uncut is not null)
        {
            uncut.Dispose();
            cutter.Cut.IsCompleted.ShouldBeFalse("a take that was granted was not cut");
            return null;
        }

        TdsRequest cutRequest = cutter.CutRequest.ShouldNotBeNull();
        cutRequest.Carries(Reservation).ShouldBeTrue("the request whose reply was cut is the reservation");

        // A locking read, so a row-versioned read under READ_COMMITTED_SNAPSHOT can never return an older count.
        long afterCut = await LockedReservedAsync(db, 1);

        using (EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct))
        {
            allotment.Remaining.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        }

        return new CutRound(counter.Calls, afterCut, await LockedReservedAsync(db, 1), cutter.RowConsumedBeforeTheCut);
    }

    private static Task<long> LockedReservedAsync(TestDatabase db, int keyVersion) =>
        db.ScalarAsync<long>(
            "SELECT [Reserved] FROM [ledger].[EncryptionCounter] WITH (READCOMMITTEDLOCK) WHERE [KeyVersion] = @v;", new SqlParameter("@v", keyVersion));

    /// <summary>
    /// The reservation's reply is delivered up to its OUTPUT row, then the connection is cut: the client reads the row but
    /// never the rest. The batch completed, so the block is counted; a grant is reported only once the batch is drained,
    /// so the taker gets 503, nothing enters memory, and the next take reserves a fresh block (#129 follow-up b).
    /// </summary>
    [Fact]
    public async Task AReservationWhoseOutputRowArrivesButNotTheRest_Is503_AndTheNextTakerReservesAgain()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        await RepeatCutsAsync(db, TdsCommitCutter.CutMode.AfterTheFirstRowOfTheNextReply, (round, before, cut) =>
        {
            // #151 (Copilot Jagk0): the relay drops the connection only after the counter reports reading the OUTPUT row,
            // so the round tests row-only handling, never an earlier connection failure.
            cut.RowConsumed.ShouldBeTrue($"round {round}: the counter consumed the OUTPUT row before the cut");
            cut.AfterCut.ShouldBe(before + 16, $"round {round}: the warm-up block and the block whose OUTPUT row alone arrived are both counted");
            cut.Calls.ShouldBe(2, $"round {round}: the OUTPUT row alone granted nothing, so the next take reserved again");
            cut.AfterNextTake.ShouldBe(before + 24, $"round {round}: the cut block was never handed out; a fresh one was reserved");
        });
    }

    /// <summary>
    /// A reservation never enlists in the caller's transaction: reserved inside a TransactionScope that is disposed without
    /// completing, it is still counted, as a fresh connection outside the scope shows (#129 follow-up c).
    /// </summary>
    [Fact]
    public async Task AReservationInsideAnAmbientTransactionThatRollsBack_StaysCounted()
    {
        await using TestDatabase db = await ProvisionedAsync(keyVersion: 1);
        var counter = new SqlEncryptionCounter(db.ConnectionString);

        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            (await counter.ReserveAsync(1, 8, Ct)).ShouldBe(EncryptionReservation.Granted(8));
        }

        (await LockedReservedAsync(db, 1)).ShouldBe(8, "the reservation committed on its own; the rolled-back scope could not undo it");
    }

    // What one cut round observed: the counter's calls, and Reserved after the cut and after the next take.
    // RowConsumed: in the OUTPUT-row mode, whether the counter read the row before the relay dropped the connection.
    private sealed record CutRound(int Calls, long AfterCut, long AfterNextTake, bool RowConsumed);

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
