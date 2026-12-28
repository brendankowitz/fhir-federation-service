using System.Diagnostics;
using System.Globalization;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The A3.3b SQL placement catalog against a real SQL Server: every mutation decided from its locked read before it
/// writes, a decided loss recording nothing, the effective change recorded before the write and any later failure
/// dooming the unit (R6.2), the pending-membership barrier on every row a read consumes, inside K or not (R6.1), and C1:
/// a unit with an effective catalog change never commits until A3.3c allocates its catalog version range.
/// </summary>
/// <remarks>
/// C1 refuses every catalog commit, so the rows a test starts from are seeded directly as the database owner. Waits are
/// observed through <c>sys.dm_tran_locks</c> and <c>sys.dm_exec_requests</c>, never inferred from elapsed time.
/// </remarks>
public sealed class SqlPlacementCatalogTests(SqlServerContainer sql)
{
    private const string KeyId = "federation-identity.1";
    private const string Runtime = "catalog_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";
    private const int PermissionDenied = 229;
    private const int ColumnPermissionDenied = 230;
    private const int ConstraintViolation = 547;
    private const int UniqueViolation = 2627;
    private const int PolicyVersion = 1;

    private static readonly Guid Activation = Guid.Parse("0b6f2d84-5e1a-4c3b-9a7d-3e8f1c2b4a95");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], KeyId);

    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ShardAlias Unregistered = ShardAlias.Parse("z3z3");

    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [Shard("east", East), Shard("west", West)],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    private static readonly PlacementKey KeyA = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly PlacementKey KeyB = PlacementKey.CreatePartition(PlacementScope.Parse("west"));
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly QualifiedIdentity Target = new(East, Patient, ResourceId.Parse("p1"));
    private static readonly SentinelId Sid = SentinelId.New();
    private static readonly QualifiedIdentity Sentinel = Sid.For(Target);
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));
    private static readonly ReservationOwner OtherOwner = ReservationOwner.Parse(new string('b', 64));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AClaim_InsertsItsAssignment_AndItsUnitsCommitRefusesIt()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        string before = await SqlStateAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct))
        {
            Assignment claimed = await catalog.ClaimAsync(KeyA, East, 0, unit, Ct);

            claimed.ShouldBe(new Assignment(KeyA, East, 1, 1));
            (await InUnitCountAsync(unit, "Assignment")).ShouldBe(1);
            (await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), unit, Ct)).Assignments.ShouldBe([claimed]);

            // A standalone assignment: the commit refuses, payload-free, at freeze (A3.3c-2c-1). No pair the unit owes places
            // by its key, so the placement coverage refuses it before any append and before the attempt insert allocates a
            // range: the rollback leaves no row and the counter unchanged (nothing appended is asserted in
            // CommitSequenceTests.ACatalogChange_IsRefused_...).
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.PlacementCoverage);
            unit.AllocatedCatalogFirst.ShouldBeNull("refused at freeze, before the attempt insert");
        }

        (await CountAsync(db, "Assignment")).ShouldBe(0);
        (await SqlStateAsync(db)).ShouldBe(before, "the rows and the counter as before the unit");
    }

    [Fact]
    public async Task AClaimLostToAPresentRow_ReturnsThatRow_RecordsNoChange_AndItsUnitCommits()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, West, epoch: 2, version: 3);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct);
        (await catalog.ClaimAsync(KeyA, East, 0, unit, Ct)).ShouldBe(new Assignment(KeyA, West, 2, 3));

        // A loss is decided from the locked read, so it is no effective change and no false 503.
        await unit.CommitAsync([], Ct);
        unit.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        unit.Commit.ShouldBe(SqlUnitCommit.Committed);
    }

    // C5: a claim refused at its locked read, for an expected version on an unassigned key or a shard the registry does
    // not name, writes nothing, and like every catalog failure in a unit dooms it. Counted through the transaction
    // captured before the call, since a doomed unit no longer hands out its connection; it is still open until dispose.
    [Theory]
    [InlineData("expected version")]
    [InlineData("unregistered shard")]
    public async Task AClaimRefusedAtItsLockedRead_IsAPayloadFree503_WritesNothing_AndDoomsTheUnit(string refusal)
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        (ShardAlias shard, long expectedVersion) = refusal == "expected version" ? (East, 1L) : (Unregistered, 0L);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct);
        ISqlUnitContext context = unit;
        (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
        (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ClaimAsync(KeyA, shard, expectedVersion, unit, Ct)))
            .InnerException.ShouldBeNull();

        (await CountInAsync(connection, transaction, "Assignment")).ShouldBe(0);
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    // J1: a unit is the catalog's only if the catalog's own SqlPlacementUnits opened it. Another instance's unit, over
    // another database under the same activation and key, would otherwise run the claim in that database.
    [Fact]
    public async Task AUnitAnotherInstanceOpened_IsRefusedBeforeAnySql_AndStaysUsable()
    {
        await using TestDatabase home = await ActivatedAsync();
        await using TestDatabase elsewhere = await ActivatedAsync();
        SqlPlacementCatalog catalog = Catalog(Units(home));

        await using SqlPlacementUnitOfWork foreign = await Units(elsewhere).BeginAsync(ClaimLocks(KeyA), Ct);
        (await Should.ThrowAsync<ArgumentException>(() => catalog.ClaimAsync(KeyA, East, 0, foreign, Ct))).ParamName.ShouldBe("unit");

        // Nothing ran in the foreign unit, nothing was recorded on it, and it was not doomed.
        (await InUnitCountAsync(foreign, "Assignment")).ShouldBe(0);
        await foreign.CommitAsync([], Ct);
        foreign.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await CountAsync(home, "Assignment")).ShouldBe(0);
        (await CountAsync(elsewhere, "Assignment")).ShouldBe(0);
    }

    public static TheoryData<string, string> EnlistedOperationsByUnitState => new()
    {
        { "claim", "live" }, { "claim", "doomed" }, { "claim", "disposed" },
        { "lookup", "live" }, { "lookup", "doomed" }, { "lookup", "disposed" },
    };

    // #154: an enlisted operation first asks the unit whether it can run, outside the scope in which the operation's own
    // failures doom it: usability, then the unit's own settle-before-any-write signal. A doomed or disposed unit is "no
    // longer usable" even with an unsettled predecessor on its keys. A live one asks for the settlement, which is the
    // runner's control signal, not a failure, so the unit is not doomed and keeps asking, its commit included, before
    // commit starts. (A settlement the barrier finds is different: the unit does not know it, so that read dooms it; see
    // ARead_RequiresSettlementOfEveryInputKey_WhenItFindsNoRowThere.)
    [Theory]
    [MemberData(nameof(EnlistedOperationsByUnitState))]
    public async Task AnEnlistedOperation_InAUnitWithAnUnsettledPredecessor_IsRefusedByTheUnit_UsabilityFirst(string operation, string state)
    {
        await using TestDatabase db = await ActivatedAsync();
        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, PlacementLock(KeyA));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct))
        {
            if (state == "doomed")
            {
                unit.Doom();
            }
            else if (state == "disposed")
            {
                await unit.DisposeAsync();
            }

            Func<Task> act = operation == "claim"
                ? () => catalog.ClaimAsync(KeyA, East, 0, unit, Ct)
                : () => catalog.FindIdentityAsync(Target, unit, Ct);
            if (state == "live")
            {
                (await Should.ThrowAsync<PlacementSettlementRequiredException>(act)).PredecessorAttemptId.ShouldBe(attempt);
                Should.Throw<PlacementSettlementRequiredException>(() => ((ISqlUnitContext)unit).Connection);
                (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => unit.CommitAsync([], Ct))).PredecessorAttemptId.ShouldBe(attempt);
                unit.CommitStarted.ShouldBeFalse();
            }
            else
            {
                (await Should.ThrowAsync<InvalidOperationException>(act)).Message.ShouldBe("The placement unit is no longer usable.");
            }
        }

        (await CountAsync(db, "Assignment")).ShouldBe(0);
    }

    [Fact]
    public async Task AFailureAfterTheWriteStarts_DoomsTheUnit_AndLeavesNoRow()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);

        // Both identity rows are inserted before the pair row's insert fails.
        await db.ExecuteAsync("CREATE TRIGGER [placement].[FailPair] ON [placement].[CreatePair] AFTER INSERT AS THROW 50000, N'injected', 1;");
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct))
        {
            await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct));

            // R6.2: doomed, so the commit refuses without reaching the store.
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    [Fact]
    public async Task ACancellationAfterTheWriteStarts_DoomsTheUnit_AndLeavesNoRow()
    {
        await using TestDatabase db = await ActivatedAsync();
        await db.ExecuteAsync("CREATE TRIGGER [placement].[SlowAssignment] ON [placement].[Assignment] AFTER INSERT AS WAITFOR DELAY '00:02:00';");
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct))
        {
            Task<Assignment> claim = catalog.ClaimAsync(KeyA, East, 0, unit, cancel.Token);

            // The row is inserted and the statement is inside its trigger when the caller cancels.
            await WaitUntilAsync(
                db,
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE [database_id] = DB_ID() AND [wait_type] = 'WAITFOR';",
                "the claim's insert should be waiting in its trigger");
            await cancel.CancelAsync();

            (await Record.ExceptionAsync(() => claim)).ShouldBeAssignableTo<OperationCanceledException>();
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await CountAsync(db, "Assignment")).ShouldBe(0);
    }

    // SqlClient's own failures in a unit: a reader left open on the unit's connection (SqlClient's
    // InvalidOperationException, as MARS is off) or the unit's session killed under it (whatever SqlClient raises for the
    // broken connection). Either is a payload-free 503 that dooms the unit, which then refuses every call as itself.
    [Theory]
    [InlineData("open-reader")]
    [InlineData("killed-session")]
    public async Task AnEnlistedOperation_WhoseConnectionFails_IsAPayloadFree503_AndDoomsTheUnit(string failure)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct);
        ISqlUnitContext context = unit;
        await using var probe = new SqlCommand("SELECT @@SPID;", context.Connection, context.Transaction);
        await using SqlDataReader? open = failure == "open-reader" ? await probe.ExecuteReaderAsync(Ct) : null;
        if (open is null)
        {
            short session = (short)(await probe.ExecuteScalarAsync(Ct))!;
            await db.ExecuteAsync($"KILL {session};");
        }

        (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.FindIdentityAsync(Target, unit, Ct))).InnerException.ShouldBeNull();

        // Doomed: the unit's own refusal passes through as itself, never mapped to a 503, and so does its commit's.
        (await Should.ThrowAsync<InvalidOperationException>(() => catalog.FindIdentityAsync(Target, unit, Ct))).Message
            .ShouldBe("The placement unit is no longer usable.");
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    // A standalone read waiting in its data statement: a schema modification lock blocks even a snapshot read. Killed,
    // its session's failure is a payload-free 503; cancelled by its caller, it is the caller's cancellation.
    [Theory]
    [InlineData("killed")]
    [InlineData("cancelled")]
    public async Task AStandaloneRead_InterruptedWhileItWaits_IsA503_UnlessItsCallerCancelled(string interruption)
    {
        const string Waiting = "FROM sys.dm_exec_requests WHERE [database_id] = DB_ID() AND [wait_type] = 'LCK_M_SCH_S'";
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var alter = new SqlCommand("ALTER TABLE [placement].[Identity] NOCHECK CONSTRAINT ALL;", holder, held))
        {
            await alter.ExecuteNonQueryAsync(Ct);
        }

        Task<IdentityRecord?> find = catalog.FindIdentityAsync(Target, cancellationToken: cancel.Token);
        await WaitUntilAsync(db, "SELECT COUNT(*) " + Waiting + ";", "the read should be waiting on the schema lock");
        if (interruption == "killed")
        {
            short session = await db.ScalarAsync<short>("SELECT TOP (1) [session_id] " + Waiting + ";");
            await db.ExecuteAsync($"KILL {session};");
            (await Should.ThrowAsync<PlacementUnavailableException>(() => find)).InnerException.ShouldBeNull();
        }
        else
        {
            await cancel.CancelAsync();
            (await Record.ExceptionAsync(() => find)).ShouldBeAssignableTo<OperationCanceledException>();
        }

        await held.RollbackAsync(Ct);
    }

    // B3': guards the outcomes of the open-and-fence path standalone reads and units share against regression. Killed
    // while its fence read waits behind an exclusive F, or refused a pooled connection (SqlClient's own
    // InvalidOperationException), opening is a payload-free 503; cancelled by its caller while it waits, it is the
    // caller's cancellation. Nothing is held either way. A SqlClient cancellation while the caller's token is live cannot
    // be produced on demand against a real server; PlacementSqlBoundaryTests proves that it is a 503.
    // Pools: SqlPlacementUnits rewrites its connection string (Enlist, ApplicationName), so a connection opened on the raw
    // string is in another pool. Killed and cancelled need no shared pool: their holder blocks the opener through F.
    // Pool-exhausted must share one: its holder is a unit opened through the opener's own SqlPlacementUnits, whose
    // string keeps Max Pool Size 1 and Connect Timeout 2 through the rewrite, and once the holder is disposed the same
    // opening succeeds.
    [Theory]
    [InlineData("killed", false)]
    [InlineData("killed", true)]
    [InlineData("pool-exhausted", false)]
    [InlineData("pool-exhausted", true)]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    public async Task Opening_InterruptedAtItsFence_IsA503_UnlessItsCallerCancelled(string interruption, bool unit)
    {
        await using TestDatabase db = await ActivatedAsync();
        bool poolExhausted = interruption == "pool-exhausted";
        SqlPlacementUnits units = Units(
            db, poolExhausted ? new SqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 1, ConnectTimeout = 2 }.ConnectionString : null);
        SqlPlacementCatalog catalog = Catalog(units);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Holds the units' only pooled connection, or exclusive F, so the opening cannot complete.
        await using SqlPlacementUnitOfWork? poolHolder = poolExhausted ? await units.BeginAsync(TransitionLocks(Target), Ct) : null;
        await using var holder = new SqlConnection(db.ConnectionString);
        await using SqlTransaction? held = poolExhausted ? null : await HoldExclusiveFenceAsync(holder);

        Task opening = unit
            ? OpenAndDisposeAsync(units, TransitionLocks(Target), cancel.Token)
            : catalog.FindIdentityAsync(Target, cancellationToken: cancel.Token);
        switch (interruption)
        {
            case "killed":
                await WaitForRowLockWaitAsync(db, "[unit].[Activation]");
                int session = await db.ScalarAsync<int>(
                    """
                    SELECT TOP (1) l.[request_session_id] FROM sys.dm_tran_locks l
                    JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
                    WHERE l.[resource_type] = 'KEY' AND l.[request_status] = 'WAIT' AND l.[resource_database_id] = DB_ID()
                      AND p.[object_id] = OBJECT_ID(N'[unit].[Activation]');
                    """);
                await db.ExecuteAsync($"KILL {session};");
                (await Should.ThrowAsync<PlacementUnavailableException>(() => opening.WaitAsync(Long, Ct))).InnerException.ShouldBeNull();
                break;
            case "pool-exhausted":
                (await Should.ThrowAsync<PlacementUnavailableException>(() => opening.WaitAsync(Long, Ct))).InnerException.ShouldBeNull();

                // The refused opening holds nothing: with the holder's connection back in the pool, it succeeds.
                await poolHolder!.DisposeAsync();
                await (unit
                    ? OpenAndDisposeAsync(units, TransitionLocks(Target), Ct)
                    : catalog.FindIdentityAsync(Target, cancellationToken: Ct)).WaitAsync(Long, Ct);
                break;
            default:
                await WaitForRowLockWaitAsync(db, "[unit].[Activation]");
                await cancel.CancelAsync();
                (await Record.ExceptionAsync(() => opening.WaitAsync(Long, Ct))).ShouldBeAssignableTo<OperationCanceledException>();
                break;
        }

        if (held is not null)
        {
            await held.RollbackAsync(Ct);
        }

        static async Task<SqlTransaction> HoldExclusiveFenceAsync(SqlConnection connection)
        {
            await connection.OpenAsync(Ct);
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            await using var fence = new SqlCommand(
                "SELECT [GateState] FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", connection, transaction);
            await fence.ExecuteScalarAsync(Ct);
            return transaction;
        }

        static async Task OpenAndDisposeAsync(SqlPlacementUnits opener, PlacementLockSet lockSet, CancellationToken token)
        {
            await using SqlPlacementUnitOfWork opened = await opener.BeginAsync(lockSet, token);
        }
    }

    // J2: a lookup trusts a row only if it agrees with its own key's assignment, as every locked read does: another shard
    // or another epoch is a payload-free 503, standalone and in a unit (which it dooms).
    [Theory]
    [InlineData("shard", false)]
    [InlineData("shard", true)]
    [InlineData("epoch", false)]
    [InlineData("epoch", true)]
    public async Task ALookupOfARowThatDisagreesWithItsKeysAssignment_IsAPayloadFree503(string disagreement, bool enlisted)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, disagreement == "shard" ? West : East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner, epoch: disagreement == "epoch" ? 2 : 1);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        if (!enlisted)
        {
            (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.FindIdentityAsync(Target, cancellationToken: Ct))).InnerException.ShouldBeNull();
            return;
        }

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct);
        (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.FindIdentityAsync(Target, unit, Ct))).InnerException.ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    // A1: a snapshot holds only rows that agree with their own key's assignment, as a lookup does; a consumer such as the
    // router need not be the one to catch a row on another shard or epoch. Standalone and in a unit (which it dooms).
    [Theory]
    [InlineData("shard", false)]
    [InlineData("shard", true)]
    [InlineData("epoch", false)]
    [InlineData("epoch", true)]
    public async Task ASnapshotOfARowThatDisagreesWithItsKeysAssignment_IsAPayloadFree503(string disagreement, bool enlisted)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, disagreement == "shard" ? West : East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner, epoch: disagreement == "epoch" ? 2 : 1);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        if (!enlisted)
        {
            (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct)))
                .InnerException.ShouldBeNull();
            return;
        }

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct);
        (await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), unit, Ct)))
            .InnerException.ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    [Fact]
    public async Task ATransitionWhoseRowChangedAfterItsRead_UpdatesNoRow_AndIsADoomAndA503()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, OtherOwner);
        await SeedHeadAsync(db, Target, 1);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        var expected = new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, OtherOwner);

        // A writer outside K, which no runtime writer is: it holds the barrier's membership row while another session
        // changes the identity row the transition has already read. The held key is the identity's key assignment, which
        // the barrier checks (R6.1) and K does not cover, so the unit opens and only the barrier waits.
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await SeedMembershipAsync(holder, held, await SeedAttemptAsync(holder, held), PlacementLock(KeyA));

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct))
        {
            Task<IdentityRecord> transition = catalog.TransitionAsync(expected, IdentityState.Retired, unit, Ct);
            await WaitForRowLockWaitAsync(db, "[unit].[PendingMembership]");
            await db.ExecuteAsync(
                "UPDATE [placement].[Identity] SET [State] = 3 WHERE [IdentityKeyId] = @id;", Bytes("@id", IdentityLock(Target).Keyed));
            await held.RollbackAsync(Ct);

            // The update names the whole expected row, so it changes nothing: never a quiet loss.
            await Should.ThrowAsync<PlacementUnavailableException>(() => transition);
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await db.ScalarAsync<byte>("SELECT [State] FROM [placement].[Identity];")).ShouldBe((byte)IdentityState.Quarantined);
    }

    [Fact]
    public async Task AReservation_WritesBothRowsAndThePair_AndItsUnitsCommitRefusesIt()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East, epoch: 4);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct))
        {
            ReservedCreate reserved = await catalog.ReserveCreateAsync(Target, Sid, KeyA, 4, Owner, unit, Ct);

            reserved.Target.ShouldBe(new IdentityRecord(Target, KeyA, 4, IdentityState.Reserved, Owner));
            reserved.Sentinel.ShouldBe(new IdentityRecord(Sentinel, KeyA, 4, IdentityState.Reserved, Owner));
            (await InUnitCountAsync(unit, "Identity")).ShouldBe(2);
            (await InUnitCountAsync(unit, "CreatePair")).ShouldBe(1);
            (await catalog.FindIdentityAsync(Target, unit, Ct)).ShouldBe(reserved.Target);
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync([], Ct));
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    [Theory]
    [InlineData("no-assignment", "503")]
    [InlineData("unregistered-shard", "503")]
    [InlineData("sentinel-only", "503")]
    [InlineData("own-half-pair", "503")]
    [InlineData("quarantined", "503")]
    [InlineData("inconsistent-epoch", "503")]
    [InlineData("unchecked-sentinel", "503")]
    [InlineData("shard-mismatch", nameof(PlacementRejectReason.ShardMismatch))]
    [InlineData("occupied", nameof(PlacementRejectReason.Occupied))]
    [InlineData("complete-pair", nameof(PlacementRejectReason.Occupied))]
    [InlineData("complete-pair-retired", nameof(PlacementRejectReason.Retired))]
    [InlineData("sentinel-with-another-resource-key", "503")]
    [InlineData("retired", nameof(PlacementRejectReason.Retired))]
    public async Task AReservation_IsDecidedFromItsLockedRead_AndARefusalWritesNothing(string held, string expected)
    {
        await using TestDatabase db = await ActivatedAsync();
        QualifiedIdentity target = held == "unregistered-shard" ? new QualifiedIdentity(Unregistered, Patient, ResourceId.Parse("p1")) : Target;
        QualifiedIdentity sentinel = Sid.For(target);
        if (held != "no-assignment")
        {
            await SeedAssignmentAsync(db, KeyA, held == "shard-mismatch" ? West : East);
        }

        switch (held)
        {
            case "sentinel-only":
                await SeedIdentityAsync(db, sentinel, KeyA, IdentityState.Reserved, Owner);
                break;
            case "own-half-pair":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Reserved, Owner);
                break;
            case "quarantined":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Quarantined, OtherOwner);
                break;
            case "inconsistent-epoch":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Committed, OtherOwner, epoch: 2);
                break;
            case "unchecked-sentinel":
                // A reserved-root row only a disabled constraint lets in: the catalog refuses it on read.
                await db.ExecuteAsync("ALTER TABLE [placement].[Identity] NOCHECK CONSTRAINT [CK_Identity_Root];");
                await SeedIdentityAsync(db, sentinel, KeyA, IdentityState.Committed, Owner);
                break;
            case "occupied":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Committed, OtherOwner);
                break;
            case "complete-pair":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Reserved, OtherOwner);
                await SeedIdentityAsync(db, sentinel, KeyA, IdentityState.Reserved, OtherOwner);
                await SeedPairAsync(db, target, sentinel, OtherOwner);
                break;
            case "complete-pair-retired":
                // #190: a complete pair whose target is retired takes the target's outcome, Retired, and writes nothing.
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Retired, OtherOwner);
                await SeedIdentityAsync(db, sentinel, KeyA, IdentityState.Reserved, OtherOwner);
                await SeedPairAsync(db, target, sentinel, OtherOwner);
                break;
            case "sentinel-with-another-resource-key":
                // #190: the row at sentinel.For(target) matches the target row in every way but its resource key, which
                // names another id. Without the key check this would be a complete pair, so Occupied; it is a 503.
                PlacementKey targetKey = PlacementKey.CreateResource(PlacementScope.Parse("east"), Patient, target.Id);
                PlacementKey otherKey = PlacementKey.CreateResource(PlacementScope.Parse("east"), Patient, ResourceId.Parse("p2"));
                await SeedAssignmentAsync(db, targetKey, East);
                await SeedAssignmentAsync(db, otherKey, East);
                await SeedIdentityAsync(db, target, targetKey, IdentityState.Reserved, OtherOwner);
                await SeedIdentityAsync(db, sentinel, otherKey, IdentityState.Reserved, OtherOwner);
                await SeedPairAsync(db, target, sentinel, OtherOwner);
                break;
            case "retired":
                await SeedIdentityAsync(db, target, KeyA, IdentityState.Retired, OtherOwner);
                break;
        }

        int identities = await CountAsync(db, "Identity");
        int pairs = await CountAsync(db, "CreatePair");
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(target, sentinel), Ct);
        ISqlUnitContext context = unit;
        (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
        Exception? refusal = await Record.ExceptionAsync(() => catalog.ReserveCreateAsync(target, Sid, KeyA, 1, Owner, unit, Ct));

        if (expected == "503")
        {
            refusal.ShouldBeOfType<PlacementUnavailableException>();
        }
        else
        {
            refusal.ShouldBeOfType<PlacementConflictException>().Reason.ShouldBe(Enum.Parse<PlacementRejectReason>(expected));
        }

        // The refusal doomed the unit, so count through the transaction captured before it.
        (await CountInAsync(connection, transaction, "Identity")).ShouldBe(identities);
        (await CountInAsync(connection, transaction, "CreatePair")).ShouldBe(pairs);
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    // A3.3c-2c-1: a reservation pins the epoch its claim placed under. The key's assignment is at epoch 2. Pinning 1 (the
    // key was reassigned after the claim) is a payload-free 503 before anything is recorded: no catalog write, no change,
    // no row, and the unit doomed, so the caller retries with a fresh admission. Pinning 2 passes the reserve and writes
    // the pair; its unit is then refused at the freeze-time match, since no create claim owes the pair.
    [Theory]
    [InlineData(1L)]
    [InlineData(2L)]
    public async Task AReservation_PinsItsClaimsEpoch_AndAStaleOneRecordsNothing(long pinned)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East, epoch: 2);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct))
        {
            ISqlUnitContext context = unit;
            (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
            if (pinned == 1)
            {
                await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, pinned, Owner, unit, Ct));
                unit.CatalogWrites.ShouldBeEmpty();
                unit.Changes.ShouldBeEmpty();
                (await CountInAsync(connection, transaction, "Identity")).ShouldBe(0);
                (await CountInAsync(connection, transaction, "CreatePair")).ShouldBe(0);
                await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            }
            else
            {
                ReservedCreate reserved = await catalog.ReserveCreateAsync(Target, Sid, KeyA, pinned, Owner, unit, Ct);
                reserved.Target.PlacementEpoch.ShouldBe(2);
                unit.CatalogWrites.Count.ShouldBe(1);
                unit.Changes.Count.ShouldBe(2);
                await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
                unit.RefusedAt.ShouldBe(SqlUnitStage.PairMatch, "no create claim owes the pair");
            }
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    [Fact]
    public async Task AReservationOfAReservedRootTarget_IsAnArgumentError_AndDoomsTheUnit()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct);
        await Should.ThrowAsync<ArgumentException>(() => catalog.ReserveCreateAsync(Sentinel, Sid, KeyA, 1, Owner, unit, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    [Fact]
    public async Task FindIdentity_ReturnsAStoredSentinel_AndMatchesNamesExactly()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Sentinel, KeyA, IdentityState.Reserved, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        // A point lookup is no reservation: it reports the row held without the pair check a reserve makes.
        (await catalog.FindIdentityAsync(Sentinel, cancellationToken: Ct)).ShouldBe(new IdentityRecord(Sentinel, KeyA, 1, IdentityState.Reserved, Owner));
        (await catalog.FindIdentityAsync(Target, cancellationToken: Ct)).ShouldBeNull();
        (await catalog.FindIdentityAsync(
            new QualifiedIdentity(East, Patient, ResourceId.Parse(Sentinel.Id.Value.ToUpperInvariant())), cancellationToken: Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task ATransition_UpdatesTheState_AndItsUnitsCommitRefusesIt()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        await SeedHeadAsync(db, Target, 3);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        var expected = new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner);
        string before = await SqlStateAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct))
        {
            IdentityRecord retired = await catalog.TransitionAsync(expected, IdentityState.Retired, unit, Ct);

            retired.ShouldBe(new IdentityRecord(Target, KeyA, 1, IdentityState.Retired, Owner));
            (await catalog.FindIdentityAsync(Target, unit, Ct)).ShouldBe(retired);

            // Refused before any append: the seeded chain head has no receipt row, so the head read at freeze fails closed,
            // and R2 (now after the appends) is never reached. The state is unchanged and the counter too.
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.ChainHeadRead, "the head read, not R2");
        }

        (await catalog.FindIdentityAsync(Target, cancellationToken: Ct)).ShouldBe(expected);
        (await SqlStateAsync(db)).ShouldBe(before, "the rows and the counter as before the unit");
    }

    [Fact]
    public async Task ATransitionWithoutAChainHead_IsUnavailable_AndDoomsTheUnit()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct);
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => catalog.TransitionAsync(new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner), IdentityState.Retired, unit, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    [Fact]
    public async Task ATransitionOfASentinel_IsAnArgumentError_AndDoomsTheUnit()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Sentinel), Ct);
        await Should.ThrowAsync<ArgumentException>(
            () => catalog.TransitionAsync(new IdentityRecord(Sentinel, KeyA, 1, IdentityState.Reserved, Owner), IdentityState.Committed, unit, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    public static TheoryData<IdentityState, string> SentinelTransitionProofs => new()
    {
        { IdentityState.Reserved, "partition" },
        { IdentityState.Committed, "partition" },
        { IdentityState.Retired, "partition" },
        { IdentityState.Quarantined, "partition" },
        { IdentityState.Reserved, "resource" },
        { IdentityState.Committed, "resource" },
        { IdentityState.Retired, "resource" },
        { IdentityState.Quarantined, "resource" },
    };

    // #190: a sentinel has no lifecycle transition, whatever proof is offered. The proof here is the strongest there is:
    // the expected row is exactly the stored sentinel, with a chain head, under the unit's locks, partition- or
    // resource-keyed. Every next state is refused as an argument error naming the expected row, before any read: the unit
    // is doomed and the row is unchanged. The parameter name is what tells the sentinel guard apart. Without it, Reserved to
    // Committed still could not write, because building the transitioned IdentityRecord refuses a sentinel that is not
    // Reserved (an ArgumentException naming the identity), and every other next state fails the successor check (one
    // naming the next state).
    [Theory]
    [MemberData(nameof(SentinelTransitionProofs))]
    public async Task ATransitionOfASentinel_IsRefusedWhateverProofIsOffered(IdentityState next, string keying)
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementKey key = keying == "resource" ? PlacementKey.CreateResource(PlacementScope.Parse("east"), Patient, Target.Id) : KeyA;
        await SeedAssignmentAsync(db, key, East);
        await SeedIdentityAsync(db, Sentinel, key, IdentityState.Reserved, Owner);
        await SeedHeadAsync(db, Sentinel, 1);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        var expected = new IdentityRecord(Sentinel, key, 1, IdentityState.Reserved, Owner);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Sentinel), Ct))
        {
            ISqlUnitContext context = unit;
            (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
            ArgumentException refusal = await Should.ThrowAsync<ArgumentException>(() => catalog.TransitionAsync(expected, next, unit, Ct));

            refusal.ParamName.ShouldBe("expected", "the sentinel rule, not the successor check");
            unit.Changes.ShouldBeEmpty();
            (await CountInAsync(connection, transaction, "Identity")).ShouldBe(1);
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await catalog.FindIdentityAsync(Sentinel, cancellationToken: Ct)).ShouldBe(expected);
    }

    public static TheoryData<string> ReserveLockOmissions => ["target", "sentinel", "target head", "sentinel head"];

    // #190: both identities and both chain heads must be in the unit's declared K. A reserve whose K misses any of them
    // asks to widen (PlacementLockWideningRequiredException, naming the missing lock) and dooms the unit at its first
    // statement, before any read, record or write. The key is assigned and nothing is held, so without that check a reserve
    // missing an identity lock would succeed and write both rows and the pair. One missing a chain head would still be
    // refused later, by RecordChange's own head-lock check, but only after the reservation had recorded its catalog write;
    // so every case also asserts that nothing was recorded.
    [Theory]
    [MemberData(nameof(ReserveLockOmissions))]
    public async Task AReservationOutsideItsLocks_RequiresWidening_DoomsTheUnit_AndWritesNothing(string omitted)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        PlacementLockKey missing = omitted switch
        {
            "target" => IdentityLock(Target),
            "sentinel" => IdentityLock(Sentinel),
            "target head" => Head(IdentityChain(Target)),
            _ => Head(IdentityChain(Sentinel)),
        };
        PlacementLockSet locks = PlacementLockSet.Create([.. ReserveLocks(Target, Sentinel).Keys.Where(key => key != missing)]);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            ISqlUnitContext context = unit;
            (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
            PlacementLockWideningRequiredException widen =
                await Should.ThrowAsync<PlacementLockWideningRequiredException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct));

            widen.Required.Covers(missing).ShouldBeTrue(omitted);
            unit.CatalogWrites.ShouldBeEmpty("refused before the reservation records anything");
            unit.Changes.ShouldBeEmpty();
            (await CountInAsync(connection, transaction, "Identity")).ShouldBe(0);
            (await CountInAsync(connection, transaction, "CreatePair")).ShouldBe(0);
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    // #190: a stored sentinel in any state but Reserved (here retired, which only a disabled constraint lets in) is
    // inconsistent data. A lookup reads it as unavailable, never as a retired row, and a reservation of its target is a
    // 503, never a Retired conflict; nothing is written.
    [Fact]
    public async Task AStoredRetiredSentinel_IsReadAsUnavailable_NeverAsRetired()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await db.ExecuteAsync("ALTER TABLE [placement].[Identity] NOCHECK CONSTRAINT [CK_Identity_Root];");
        await SeedIdentityAsync(db, Sentinel, KeyA, IdentityState.Retired, Owner);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.FindIdentityAsync(Sentinel, cancellationToken: Ct));

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct))
        {
            ISqlUnitContext context = unit;
            (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
            await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct));
            (await CountInAsync(connection, transaction, "Identity")).ShouldBe(1, "only the seeded sentinel");
            (await CountInAsync(connection, transaction, "CreatePair")).ShouldBe(0);
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }
    }

    [Fact]
    public async Task AStandaloneRead_RequiresSettlementOfTheAssignmentOfAnIdentityItRead()
    {
        await using TestDatabase db = await ActivatedAsync();

        // The identity was placed by KeyB, not the input key KeyA: its key's assignment is still a row the read consumes.
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, PlacementLock(KeyB));
        SqlPlacementCatalog catalog = Catalog(Units(db));

        (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct)))
            .PredecessorAttemptId.ShouldBe(attempt);
    }

    // WP:82: a standalone read never returns a row an unsealed attempt wrote. The identity is placed by KeyB, so each key
    // the barrier checks is distinct: the identity row itself, its own key's assignment, and a create's input key KeyA.
    [Theory]
    [InlineData("find", "identity")]
    [InlineData("find", "identity's key")]
    [InlineData("create", "identity")]
    [InlineData("create", "identity's key")]
    [InlineData("create", "input key")]
    public async Task AStandaloneRead_RequiresSettlementOfEveryKeyWhoseRowsItWouldReturn(string read, string pendingOn)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, pendingOn switch
        {
            "identity" => IdentityLock(Target),
            "identity's key" => PlacementLock(KeyB),
            _ => PlacementLock(KeyA),
        });
        SqlPlacementCatalog catalog = Catalog(Units(db));

        Func<Task> act = read == "find"
            ? () => catalog.FindIdentityAsync(Target, cancellationToken: Ct)
            : () => catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, null), cancellationToken: Ct);
        (await Should.ThrowAsync<PlacementSettlementRequiredException>(act)).PredecessorAttemptId.ShouldBe(attempt);
    }

    // A standalone read takes no lock hint, so it never waits behind another unit's uncommitted membership: its statement
    // snapshot sees the committed rows, and a unit's membership commits with its catalog rows, so there is nothing to
    // settle yet. The holder keeps its transaction open until both reads return; a read that waited would only finish by
    // its command timeout's 503. Enlisted, the barrier does wait (ATransitionWhoseRowChangedAfterItsRead_...).
    [Fact]
    public async Task AStandaloneRead_DoesNotWaitBehindAnotherUnitsUncommittedMembership()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        Guid attempt = await SeedAttemptAsync(holder, held);
        foreach (PlacementLockKey key in new[] { IdentityLock(Target), PlacementLock(KeyA), PlacementLock(KeyB) })
        {
            await SeedMembershipAsync(holder, held, attempt, key);
        }

        (await catalog.FindIdentityAsync(Target, cancellationToken: Ct).WaitAsync(Long, Ct))
            .ShouldBe(new IdentityRecord(Target, KeyB, 1, IdentityState.Committed, Owner));
        RoutingSnapshot snapshot = await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct).WaitAsync(Long, Ct);
        snapshot.Identities.ShouldBe([new IdentityRecord(Target, KeyB, 1, IdentityState.Committed, Owner)]);
        held.Connection.ShouldBeSameAs(holder, "the holder's membership must still be uncommitted when the reads return");

        await held.RollbackAsync(Ct);
    }

    // A miss is a decision too: an input key with no row is checked like a row the read consumed. In a unit, K holds an
    // unrelated key (or, for a reservation, the target and sentinel), so the barrier, not the unit's own settle-before-
    // any-write check on K, is what asks for the settlement.
    [Theory]
    [InlineData("find", "identity", false)]
    [InlineData("find", "identity", true)]
    [InlineData("replace", "identity", false)]
    [InlineData("replace", "identity", true)]
    [InlineData("replace", "input key", false)]
    [InlineData("replace", "input key", true)]
    [InlineData("create", "destination", false)]
    [InlineData("create", "destination", true)]
    [InlineData("reserve", "input key", true)]
    public async Task ARead_RequiresSettlementOfEveryInputKey_WhenItFindsNoRowThere(string operation, string pendingOn, bool inUnit)
    {
        await using TestDatabase db = await ActivatedAsync();
        if (operation == "create")
        {
            // The key is assigned to East, so the destination is Target, which has no row.
            await SeedAssignmentAsync(db, KeyA, East);
        }

        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, pendingOn == "input key" ? PlacementLock(KeyA) : IdentityLock(Target));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        SqlPlacementUnitOfWork? unit = inUnit ? await units.BeginAsync(operation == "reserve" ? ReserveLocks(Target, Sentinel) : ClaimLocks(KeyB), Ct) : null;
        await using (unit)
        {
            Func<Task> act = operation switch
            {
                "find" => () => catalog.FindIdentityAsync(Target, unit, Ct),
                "replace" => () => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), unit, Ct),
                "create" => () => catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, null), unit, Ct),
                _ => () => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit!, Ct),
            };
            (await Should.ThrowAsync<PlacementSettlementRequiredException>(act)).PredecessorAttemptId.ShouldBe(attempt);
            if (unit is not null)
            {
                await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            }
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
    }

    // The fence check is shared with the unit: every F fault refuses a standalone read too. A lock set from another
    // lineage does not apply, as a standalone read takes no K.
    public static TheoryData<string, string> StandaloneReadFenceFaults
    {
        get
        {
            TheoryData<string, string> data = [];
            foreach (string fault in UnitOfWorkTests.FenceFaultNames.Where(fault => fault != UnitOfWorkTests.LockSetFromAnotherLineage))
            {
                data.Add(fault, "find");
                data.Add(fault, "read");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StandaloneReadFenceFaults))]
    public async Task AStandaloneRead_UnderAFenceFault_IsAPayloadFree503(string fault, string read)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        string expectedDatabase = await UnitOfWorkTests.BreakFenceAsync(db, fault);
        SqlPlacementCatalog catalog = Catalog(new SqlPlacementUnits(db.ConnectionString, expectedDatabase, Activation, Keys, Long, new DurableEvidenceStore()));

        Func<Task> act = read == "find"
            ? () => catalog.FindIdentityAsync(Target, cancellationToken: Ct)
            : () => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct);
        (await Should.ThrowAsync<PlacementUnavailableException>(act)).InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task AReservation_RequiresSettlementOfItsKeysAssignment_ReadOutsideItsLocks()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, PlacementLock(KeyA));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        // K holds the target and sentinel and their heads, not KeyA's placement lock: R6.1 covers the assignment anyway.
        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct);
        ISqlUnitContext context = unit;
        (SqlConnection connection, SqlTransaction transaction) = (context.Connection, context.Transaction);
        (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct)))
            .PredecessorAttemptId.ShouldBe(attempt);
        (await CountInAsync(connection, transaction, "Identity")).ShouldBe(0);
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    [Fact]
    public async Task ATransition_RequiresSettlementOfItsIdentitysKeyAssignment_ReadOutsideItsLocks()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        await SeedHeadAsync(db, Target, 1);
        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, PlacementLock(KeyA));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct);
        (await Should.ThrowAsync<PlacementSettlementRequiredException>(
                () => catalog.TransitionAsync(new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner), IdentityState.Retired, unit, Ct)))
            .PredecessorAttemptId.ShouldBe(attempt);
        await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
    }

    [Fact]
    public async Task AKeyWhoseLatestAttemptIsSealed_IsSettled_WhateverItsOlderAttempts()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        await SeedMembershipAsync(db, await SeedAttemptAsync(db, @sealed: false), PlacementLock(KeyB));
        await SeedMembershipAsync(db, await SeedAttemptAsync(db, @sealed: true), PlacementLock(KeyB));
        SqlPlacementCatalog catalog = Catalog(Units(db));

        (await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct)).Identities
            .ShouldBe([new IdentityRecord(Target, KeyB, 1, IdentityState.Committed, Owner)]);
    }

    [Fact]
    public async Task AStandaloneRead_ReportsTheUnverifiedPins_TheCommittedCounter_AndEveryConsumedAssignment()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East, epoch: 2, version: 3);
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct);

        // R4: the configured registry and policy, and generation 1, none verified against the store before A3.4.
        snapshot.RegistryVersion.ShouldBe(Registry.Version);
        snapshot.PolicyVersion.ShouldBe(PolicyVersion);
        snapshot.Generation.ShouldBe(1);
        snapshot.CatalogVersion.ShouldBe(new ActivationVersion(Activation, 0));
        snapshot.Assignments.ShouldBe([new Assignment(KeyA, East, 2, 3), new Assignment(KeyB, East, 1, 1)], ignoreOrder: true);
        snapshot.Identities.ShouldBe([new IdentityRecord(Target, KeyB, 1, IdentityState.Committed, Owner)]);
    }

    [Fact]
    public async Task ACreateRead_ResolvesItsDestinationFromItsKeysAssignment()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, null), cancellationToken: Ct);

        snapshot.Assignments.ShouldBe([new Assignment(KeyA, East, 1, 1)]);
        snapshot.Identities.ShouldBe([new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner)]);
    }

    // The owner probe binds one destination per registered shard; the key's assignment picks West's, so East's row at
    // the same type and id is never read.
    [Fact]
    public async Task ACreateRead_ReturnsOnlyItsOwnersRow_WhenAnotherShardHoldsTheSameName()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, West);
        QualifiedIdentity west = new(West, Patient, Target.Id);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        await SeedIdentityAsync(db, west, KeyA, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, null), cancellationToken: Ct);

        snapshot.Assignments.ShouldBe([new Assignment(KeyA, West, 1, 1)]);
        snapshot.Identities.ShouldBe([new IdentityRecord(west, KeyA, 1, IdentityState.Committed, Owner)]);
    }

    // The registry cannot name a destination on an unregistered owner, so the read cannot seek it or check it for a
    // pending attempt: it fails closed rather than answer without it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreateRead_WhoseKeyIsAssignedToAnUnregisteredShard_IsAPayloadFree503(bool inUnit)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, Unregistered);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        SqlPlacementUnitOfWork? unit = inUnit ? await units.BeginAsync(ClaimLocks(KeyA), Ct) : null;
        await using (unit)
        {
            (await Should.ThrowAsync<PlacementUnavailableException>(
                () => catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, null), unit, Ct))).InnerException.ShouldBeNull();
            if (unit is not null)
            {
                await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            }
        }
    }

    // C4: CK_CatalogCounter_Value keeps the counter non-negative; a negative one, with that check disabled, is untrusted
    // data refused at the read, never an ArgumentOutOfRangeException from building the catalog version.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadOfANegativeCatalogCounter_IsAPayloadFree503(bool inUnit)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await db.ExecuteAsync("ALTER TABLE [placement].[CatalogCounter] NOCHECK CONSTRAINT [CK_CatalogCounter_Value];");
        await db.ExecuteAsync("UPDATE [placement].[CatalogCounter] SET [Value] = -1;");
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        SqlPlacementUnitOfWork? unit = inUnit ? await units.BeginAsync(ClaimLocks(KeyA), Ct) : null;
        await using (unit)
        {
            (await Should.ThrowAsync<PlacementUnavailableException>(
                () => catalog.ReadAsync(new ReplacePlacement(Target, KeyA), unit, Ct))).InnerException.ShouldBeNull();
            if (unit is not null)
            {
                await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            }
        }
    }

    // C3: a requested shard names a second identity to read, beside the owner probe's destination. The requested row is
    // read by name whether or not the input key is assigned, and brings its own key's assignment.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACreateRead_WithARequestedShard_ReturnsTheRequestedRowAndItsKeysAssignment(bool keyAssigned)
    {
        await using TestDatabase db = await ActivatedAsync();
        QualifiedIdentity west = new(West, Patient, Target.Id);
        if (keyAssigned)
        {
            await SeedAssignmentAsync(db, KeyA, West);
            await SeedIdentityAsync(db, west, KeyA, IdentityState.Committed, Owner);
        }

        await SeedAssignmentAsync(db, KeyB, East, epoch: 2, version: 3);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Reserved, OtherOwner, epoch: 2);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, East), cancellationToken: Ct);

        var requested = new IdentityRecord(Target, KeyB, 2, IdentityState.Reserved, OtherOwner);
        if (keyAssigned)
        {
            snapshot.Assignments.ShouldBe([new Assignment(KeyA, West, 1, 1), new Assignment(KeyB, East, 2, 3)], ignoreOrder: true);
            snapshot.Identities.ShouldBe([requested, new IdentityRecord(west, KeyA, 1, IdentityState.Committed, Owner)], ignoreOrder: true);
        }
        else
        {
            snapshot.Assignments.ShouldBe([new Assignment(KeyB, East, 2, 3)]);
            snapshot.Identities.ShouldBe([requested]);
        }
    }

    // C3: when the requested shard is the key's owner, the name and the owner probe find the same row: it is returned once.
    [Fact]
    public async Task ACreateRead_WhoseRequestedShardIsItsKeysOwner_ReturnsThatRowOnce()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new CreatePlacement(Patient, Target.Id, KeyA, East), cancellationToken: Ct);

        snapshot.Assignments.ShouldBe([new Assignment(KeyA, East, 1, 1)]);
        snapshot.Identities.ShouldBe([new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner)]);
    }

    // C3: a delete names no key; it reads its identity, and that row's stored key's assignment, or nothing at all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeleteRead_ReturnsItsIdentityAndItsStoredKeysAssignment(bool present)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, West);
        await SeedAssignmentAsync(db, KeyB, East, epoch: 2, version: 3);
        if (present)
        {
            await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner, epoch: 2);
        }

        SqlPlacementCatalog catalog = Catalog(Units(db));

        RoutingSnapshot snapshot = await catalog.ReadAsync(new DeletePlacement(Target), cancellationToken: Ct);

        snapshot.Assignments.ShouldBe(present ? [new Assignment(KeyB, East, 2, 3)] : []);
        snapshot.Identities.ShouldBe(present ? [new IdentityRecord(Target, KeyB, 2, IdentityState.Committed, Owner)] : []);
    }

    // C3: the requested identity and a delete's identity are input keys, checked whether or not a row is there, and a
    // row found brings its stored key's assignment into the barrier. In a unit, K holds an unrelated key, so the barrier,
    // not the unit's own check on K, is what asks for the settlement.
    [Theory]
    [InlineData("requested create", "absent identity", false)]
    [InlineData("requested create", "absent identity", true)]
    [InlineData("requested create", "identity's key", false)]
    [InlineData("requested create", "identity's key", true)]
    [InlineData("delete", "absent identity", false)]
    [InlineData("delete", "absent identity", true)]
    [InlineData("delete", "identity's key", false)]
    [InlineData("delete", "identity's key", true)]
    public async Task ARequestedCreateOrDeleteRead_RequiresSettlementOfItsIdentityAndItsKey(string read, string pendingOn, bool inUnit)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, West);
        await SeedAssignmentAsync(db, KeyB, East);
        if (pendingOn == "identity's key")
        {
            await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        }

        Guid attempt = await SeedAttemptAsync(db, @sealed: false);
        await SeedMembershipAsync(db, attempt, pendingOn == "identity's key" ? PlacementLock(KeyB) : IdentityLock(Target));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        PlacementKey unrelated = PlacementKey.CreatePartition(PlacementScope.Parse("north"));

        SqlPlacementUnitOfWork? unit = inUnit ? await units.BeginAsync(ClaimLocks(unrelated), Ct) : null;
        await using (unit)
        {
            PlacementInput input = read == "delete" ? new DeletePlacement(Target) : new CreatePlacement(Patient, Target.Id, KeyA, East);
            (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => catalog.ReadAsync(input, unit, Ct)))
                .PredecessorAttemptId.ShouldBe(attempt);
            if (unit is not null)
            {
                await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            }
        }
    }

    [Fact]
    public async Task AnEnlistedRead_ReturnsEveryRow_WhateverTheSessionsRowcount()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedAssignmentAsync(db, KeyB, East);
        await SeedIdentityAsync(db, Target, KeyB, IdentityState.Committed, Owner);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        // A missing row is a valid answer, so a truncated read would decide from a smaller catalog without noticing.
        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyA), Ct);
        await SetSessionAsync(unit, "SET ROWCOUNT 1;");
        RoutingSnapshot snapshot = await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), unit, Ct);

        snapshot.CatalogVersion.ShouldBe(new ActivationVersion(Activation, 0));
        snapshot.Assignments.ShouldBe([new Assignment(KeyA, East, 1, 1), new Assignment(KeyB, East, 1, 1)], ignoreOrder: true);
        snapshot.Identities.ShouldBe([new IdentityRecord(Target, KeyB, 1, IdentityState.Committed, Owner)]);
        await unit.CommitAsync([], Ct);
        unit.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
    }

    // Each write's success is the keys its OUTPUT returns. ROWCOUNT 1 lets only one of the two identity rows in, so the
    // pair row cannot follow; ROWCOUNT 2 writes all three rows but returns two keys. Either way it fails closed.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AReservationTheSessionsRowcountTruncates_IsADoomAndA503(int rowcount)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(Target, Sentinel), Ct))
        {
            await SetSessionAsync(unit, "SET ROWCOUNT " + rowcount.ToString(CultureInfo.InvariantCulture) + ";");
            await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    // OUTPUT without INTO fails on a table with an enabled trigger, and NOCOUNT hides every row count: neither changes
    // what a write decides, because it reads its own keys back from a table variable.
    [Theory]
    [InlineData("claim")]
    [InlineData("reserve")]
    [InlineData("transition")]
    public async Task AWrite_UnderEnabledTriggersAndNocount_IsDecidedByTheKeysItsOutputReturns(string write)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        QualifiedIdentity transitioned = new(East, Patient, ResourceId.Parse("p2"));
        await SeedIdentityAsync(db, transitioned, KeyA, IdentityState.Committed, Owner);
        await SeedHeadAsync(db, transitioned, 1);
        foreach (string table in new[] { "Assignment", "Identity", "CreatePair" })
        {
            await db.ExecuteAsync($"CREATE TRIGGER [placement].[Audit{table}] ON [placement].[{table}] AFTER INSERT, UPDATE AS SET NOCOUNT ON;");
        }

        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        PlacementLockSet locks = write switch
        {
            "claim" => ClaimLocks(KeyB),
            "reserve" => ReserveLocks(Target, Sentinel),
            _ => TransitionLocks(transitioned),
        };
        string before = await SqlStateAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            await SetSessionAsync(unit, "SET NOCOUNT ON;");
            switch (write)
            {
                case "claim":
                    (await catalog.ClaimAsync(KeyB, East, 0, unit, Ct)).ShouldBe(new Assignment(KeyB, East, 1, 1));
                    (await InUnitCountAsync(unit, "Assignment")).ShouldBe(2);
                    break;
                case "reserve":
                    await catalog.ReserveCreateAsync(Target, Sid, KeyA, 1, Owner, unit, Ct);
                    (await InUnitCountAsync(unit, "CreatePair")).ShouldBe(1);
                    break;
                default:
                    var committed = new IdentityRecord(transitioned, KeyA, 1, IdentityState.Committed, Owner);
                    (await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct)).State.ShouldBe(IdentityState.Retired);
                    break;
            }

            // The write succeeded and left the unit usable, and its commit is refused, at a stage that depends on the write:
            // the claim by the placement coverage at freeze (a standalone assignment, nothing appended), the reservation at the freeze-time
            // match (its pair has no create claim; nothing appended), and the transition at the head read (its seeded chain
            // head has no receipt row; nothing appended). The rows and the counter are as the unit found them.
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(write switch
            {
                "claim" => SqlUnitStage.PlacementCoverage,
                "reserve" => SqlUnitStage.PairMatch,
                _ => SqlUnitStage.ChainHeadRead,
            });
        }

        (await SqlStateAsync(db)).ShouldBe(before);
    }

    [Fact]
    public async Task AClaimOutsideItsLocks_RequiresWidening_AndTheRunnerRestartsIt()
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        int bodies = 0;

        // The first body holds KeyA's placement lock but not its assignment chain's head lock.
        PlacementUnitOutcome outcome = await units.RunAsync(
            PlacementLockSet.Create([PlacementLock(KeyA)]),
            async (unit, token) =>
            {
                bodies++;
                (await catalog.ClaimAsync(KeyA, East, 0, unit, token)).ShouldBe(new Assignment(KeyA, East, 1, 1));
                await unit.CommitAsync([], token);
                return unit.Outcome;
            },
            Ct);

        bodies.ShouldBe(2);
        outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
    }

    [Fact]
    public async Task ADeadlockBetweenTwoEnlistedReads_MakesOneUnitTheVictim()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = Catalog(units);
        QualifiedIdentity nobody = new(East, Patient, ResourceId.Parse("nobody"));

        // Each unit holds its own uncommitted assignment, then reads the other's.
        await using SqlPlacementUnitOfWork a = await units.BeginAsync(ClaimLocks(KeyA), Ct);
        await using SqlPlacementUnitOfWork b = await units.BeginAsync(ClaimLocks(KeyB), Ct);
        await catalog.ClaimAsync(KeyA, East, 0, a, Ct);
        await catalog.ClaimAsync(KeyB, East, 0, b, Ct);
        Task<RoutingSnapshot> readA = catalog.ReadAsync(new ReplacePlacement(nobody, KeyB), a, Ct);
        await WaitForRowLockWaitAsync(db, "[placement].[Assignment]");
        Task<RoutingSnapshot> readB = catalog.ReadAsync(new ReplacePlacement(nobody, KeyA), b, Ct);

        Exception?[] outcomes = [await Record.ExceptionAsync(() => readA), await Record.ExceptionAsync(() => readB)];

        outcomes.Count(outcome => outcome is PlacementDeadlockVictimException).ShouldBe(1);
        outcomes.Count(outcome => outcome is null).ShouldBe(1);
        SqlPlacementUnitOfWork victim = outcomes[0] is null ? b : a;
        await Should.ThrowAsync<PlacementDeadlockVictimException>(() => victim.CommitAsync([], Ct));
    }

    [Fact]
    public async Task TheRuntimeIdentity_RunsTheCatalogUnderExactlyItsGrants()
    {
        await using TestDatabase db = await ActivatedAsync(contained: true);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[placement].[Assignment] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[placement].[Identity] TO [{Runtime}];
            GRANT UPDATE ([State]) ON OBJECT::[placement].[Identity] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[placement].[CreatePair] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[placement].[CatalogCounter] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            """);
        await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0);");
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        await SeedHeadAsync(db, Target, 1);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        SqlPlacementUnits units = Units(db, runtime);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(Target, KeyA, 1, IdentityState.Committed, Owner);
        QualifiedIdentity created = new(East, Patient, ResourceId.Parse("p2"));

        // Every operation runs, and each unit the catalog cannot commit is refused at a named stage, never by a grant (a
        // denied statement would fail at an earlier stage): the claim by the placement coverage at freeze (a standalone
        // assignment), the reservation at the freeze-time match, and the transition at the head read, its seeded chain head
        // having no receipt row. Each leaves the rows and the counter as it found them. A standalone create then commits
        // and seals under exactly these grants (below), through the attempt insert and its range allocation.
        (await catalog.ReadAsync(new ReplacePlacement(Target, KeyA), cancellationToken: Ct)).Identities.ShouldBe([committed]);
        (await catalog.FindIdentityAsync(Target, cancellationToken: Ct)).ShouldBe(committed);
        string before = await SqlStateAsync(db);
        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(KeyB), Ct))
        {
            await catalog.ClaimAsync(KeyB, East, 0, unit, Ct);
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.PlacementCoverage, "a standalone assignment, refused at freeze under exactly these grants");
            unit.AllocatedCatalogFirst.ShouldBeNull();
        }

        (await SqlStateAsync(db)).ShouldBe(before);
        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ReserveLocks(created, Sid.For(created)), Ct))
        {
            await catalog.ReserveCreateAsync(created, Sid, KeyA, 1, Owner, unit, Ct);
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync([], Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.PairMatch, "the match, not the catalog commit refusal");
        }

        (await SqlStateAsync(db)).ShouldBe(before);
        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(TransitionLocks(Target), Ct))
        {
            await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct);
            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.ChainHeadRead, "the head read, not the catalog commit refusal");
        }

        (await SqlStateAsync(db)).ShouldBe(before);

        // A3.3c-2c-2: a standalone create, its claim, the key's new assignment and its pair, commits and seals as the
        // runtime, with the ledger's grants beside the catalog's: through the attempt insert procedure, which allocates its
        // range of three versions, and the seal row insert.
        await CreateAsTheRuntimeAsync(db, runtime);

        await using var connection = new SqlConnection(runtime);
        await connection.OpenAsync(Ct);
        await Should.NotThrowAsync(() => TestDatabase.ExecuteAsync(connection, "UPDATE [placement].[Identity] SET [State] = [State] WHERE 1 = 0;"));

        // Insert-only but for an identity row's state; the counter is SELECT only (it advances only through the attempt
        // insert procedure, A3.3c-2a, never by UPDATE).
        foreach (string statement in new[]
        {
            "UPDATE [placement].[Assignment] SET [Version] = [Version];",
            "DELETE FROM [placement].[Assignment];",
            "UPDATE [placement].[Identity] SET [ReservationOwner] = [ReservationOwner];",
            "UPDATE [placement].[Identity] SET [PlacementEpoch] = [PlacementEpoch];",
            "DELETE FROM [placement].[Identity];",
            "UPDATE [placement].[CreatePair] SET [ExpectedOwner] = [ExpectedOwner];",
            "DELETE FROM [placement].[CreatePair];",
            "UPDATE [placement].[CatalogCounter] SET [Value] = [Value];",
            "INSERT INTO [placement].[CatalogCounter] ([Singleton], [Value]) VALUES (2, 0);",
            "DELETE FROM [placement].[CatalogCounter];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBeOneOf([PermissionDenied, ColumnPermissionDenied], statement);
        }

        await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, "CREATE TABLE [placement].[Extra] ([Id] int NOT NULL);"));
    }

    [Theory]
    [InlineData("root-noncanonical", ConstraintViolation)]
    [InlineData("root-committed", ConstraintViolation)]
    [InlineData("self-pair", ConstraintViolation)]
    [InlineData("no-assignment", ConstraintViolation)]
    [InlineData("duplicate-key-id", UniqueViolation)]
    [InlineData("second-counter", ConstraintViolation)]
    public async Task TheSchema_RefusesARowTheCatalogNeverWrites(string row, int number)
    {
        await using TestDatabase db = await ActivatedAsync();
        await SeedAssignmentAsync(db, KeyA, East);
        await SeedIdentityAsync(db, Target, KeyA, IdentityState.Committed, Owner);
        string unassigned = PlacementLock(KeyB).Keyed;
        string sentinelId = Sentinel.Id.Value;

        Func<Task> insert = row switch
        {
            "root-noncanonical" => () => InsertIdentityAsync(db, new string('1', 64), East.Value, "Patient", "ixfed-s-" + sentinelId[8..].ToUpperInvariant(), PlacementLock(KeyA).Keyed, 1, 0, Owner.Value),
            "root-committed" => () => InsertIdentityAsync(db, new string('1', 64), East.Value, "Patient", sentinelId, PlacementLock(KeyA).Keyed, 1, 1, Owner.Value),
            "self-pair" => () => SeedPairAsync(db, Target, Target, Owner),
            "no-assignment" => () => InsertIdentityAsync(db, new string('1', 64), East.Value, "Patient", "p2", unassigned, 1, 1, Owner.Value),
            "duplicate-key-id" => () => InsertIdentityAsync(db, IdentityLock(Target).Keyed, East.Value, "Patient", "p2", PlacementLock(KeyA).Keyed, 1, 1, Owner.Value),
            _ => () => db.ExecuteAsync("INSERT INTO [placement].[CatalogCounter] ([Singleton], [Value]) VALUES (2, 0);"),
        };

        (await Should.ThrowAsync<SqlException>(insert)).Number.ShouldBe(number);
    }

    [Fact]
    public void TheCatalog_RefusesAKeyProtectorOfAnotherLineage()
    {
        var units = new SqlPlacementUnits("Server=localhost;Database=catalog", "catalog", Activation, Keys, Long, new DurableEvidenceStore());

        Should.Throw<ArgumentException>(() => new SqlPlacementCatalog(units, new HmacPlacementKeyProtector(new byte[32], "another-lineage.1"), Registry, PolicyVersion));
    }

    [Fact]
    public async Task TheCatalog_RefusesAStagedUnit_WhichNeedsControlStagesNotYetImplemented()
    {
        var units = new SqlPlacementUnits("Server=localhost;Database=catalog", "catalog", Activation, Keys, Long, new DurableEvidenceStore());

        await Should.ThrowAsync<NotSupportedException>(
            () => Catalog(units).BeginAsync(PlacementControlStages.ForAuthorization(East), ClaimLocks(KeyA), Ct));
    }

    private static ShardOptions Shard(string id, ShardAlias alias) => new()
    {
        Id = id,
        Alias = alias.Value,
        BaseUrl = $"https://{id}.example/fhir",
        Profile = "MicrosoftFhirServer",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
    };

    private static SqlPlacementUnits Units(TestDatabase db, string? connectionString = null) =>
        new(connectionString ?? db.ConnectionString, db.Name, Activation, Keys, Long, new DurableEvidenceStore());

    private static SqlPlacementCatalog Catalog(SqlPlacementUnits units) => new(units, Keys, Registry, PolicyVersion);

    // A standalone create of a fresh resource under a fresh key, as production runs it, on the given connection string:
    // the ledger's claim, the key's assignment and the pair's reservation in one unit through the runner, committed with
    // the ledger's drafts then the catalog's. Under the ledger fixtures' key protector, which their ledger keys use.
    private static async Task CreateAsTheRuntimeAsync(TestDatabase db, string connectionString)
    {
        var store = new DurableEvidenceStore();
        var units = new SqlPlacementUnits(connectionString, db.Name, Activation, LedgerFixture.Keys, Long, store);
        var ledger = new SqlMutationLedger(
            units, LedgerFixture.Federation, LedgerFixture.Keys, new ReplayFactSealing(new TestReplayFactProtector(), new SqlEncryptionCounter(connectionString)), store);
        var catalog = new SqlPlacementCatalog(units, LedgerFixture.Keys, Registry, PolicyVersion);
        var fixture = new LedgerFixture(suffix: "runtime-create", interactionKind: "create");
        QualifiedIdentity target = fixture.Identities[0];
        var pinned = new Target(target.ShardAlias, 1, 1);
        Guid admission = Guid.NewGuid();
        LedgerIntent intent = LedgerIntent.Create(
            LedgerFixture.Federation,
            new AdmissionBinding(
                fixture.LedgerKey, admission, fixture.Fingerprint, pinned, DispatchInteraction.Create, fixture.Identities,
                new Dictionary<QualifiedIdentity, SentinelId> { [target] = fixture.Sentinel }),
            fixture.Facts(admissionId: admission),
            fixture.ClaimFactsFor(admission, target: pinned),
            LedgerFixture.Keys);
        (PlacementLockKey placementLock, PlacementLockKey assignmentHead) = CreateEvidence.AssignmentLocks(LedgerFixture.Keys, fixture.Key);
        ReserveLocks reserveLocks = CreateEvidence.ReserveLocks(LedgerFixture.Keys, target, fixture.Sentinel.For(target));
        PlacementLockSet locks = PlacementLockSet.Create(ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, intent.Facts)).Union(
            PlacementLockSet.Create([placementLock, assignmentHead, reserveLocks.Target, reserveLocks.Sentinel, reserveLocks.TargetHead, reserveLocks.SentinelHead]));
        long counterBefore = await db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;");
        PlacementUnitOutcome outcome = PlacementUnitOutcome.NotFinished;
        long? first = null;

        using (EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct))
        {
            await units.RunAsync(locks, async (unit, token) =>
            {
                (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
                Assignment assignment = await catalog.ClaimAsync(fixture.Key, target.ShardAlias, 0, unit, token);
                await catalog.ReserveCreateAsync(
                    target, fixture.Sentinel, fixture.Key, assignment.PlacementEpoch, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, token);
                try
                {
                    await unit.CommitAsync(
                        [.. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger)],
                        token);
                }
                finally
                {
                    outcome = unit.Outcome;
                    first = unit.AllocatedCatalogFirst;
                }

                return 0;
            }, Ct);
        }

        outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        first.ShouldBe(counterBefore + 1);
        (await db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;")).ShouldBe(counterBefore + 3);
        store.Count(DurableEvidenceStore.Boundary.Seal).ShouldBe(1);
    }

    private static PlacementLockKey PlacementLock(PlacementKey key) => Keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(key));

    private static PlacementLockKey IdentityLock(QualifiedIdentity identity) => Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity));

    private static PlacementFrame IdentityChain(QualifiedIdentity identity) => PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity));

    private static PlacementLockKey Head(PlacementFrame chain) => Keys.ProtectLock(PlacementLockClass.EvidenceHead, chain);

    private static PlacementLockSet ClaimLocks(PlacementKey key) =>
        PlacementLockSet.Create([PlacementLock(key), Head(PlacementFrame.Chain(EvidenceChainKind.Assignment, PlacementFrame.Placement(key)))]);

    private static PlacementLockSet ReserveLocks(QualifiedIdentity target, QualifiedIdentity sentinel) =>
        PlacementLockSet.Create([IdentityLock(target), IdentityLock(sentinel), Head(IdentityChain(target)), Head(IdentityChain(sentinel))]);

    private static PlacementLockSet TransitionLocks(QualifiedIdentity identity) =>
        PlacementLockSet.Create([IdentityLock(identity), Head(IdentityChain(identity))]);

    private static SqlParameter Bytes(string name, string hex) => new(name, Convert.FromHexString(hex));

    private async Task<TestDatabase> ActivatedAsync(bool contained = false)
    {
        TestDatabase db = await sql.CreateDatabaseAsync(contained: contained);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await OpenActivation.InsertAsync(db, Activation, KeyId);
        return db;
    }

    private static Task SeedAssignmentAsync(TestDatabase db, PlacementKey key, ShardAlias alias, long epoch = 1, long version = 1) =>
        db.ExecuteAsync(
            "INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@id, @key, @alias, @epoch, @version);",
            Bytes("@id", PlacementLock(key).Keyed),
            Bytes("@key", key.Value),
            new SqlParameter("@alias", alias.Value),
            new SqlParameter("@epoch", epoch),
            new SqlParameter("@version", version));

    private static Task SeedIdentityAsync(TestDatabase db, QualifiedIdentity identity, PlacementKey key, IdentityState state, ReservationOwner owner, long epoch = 1) =>
        InsertIdentityAsync(
            db, IdentityLock(identity).Keyed, identity.ShardAlias.Value, identity.Type.Value, identity.Id.Value, PlacementLock(key).Keyed, epoch, (byte)state, owner.Value);

    private static Task InsertIdentityAsync(
        TestDatabase db, string keyed, string alias, string type, string id, string placementKeyed, long epoch, byte state, string owner) =>
        db.ExecuteAsync(
            """
            INSERT INTO [placement].[Identity] ([IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner])
            VALUES (@keyed, @alias, @type, @id, @key, @epoch, @state, @owner);
            """,
            Bytes("@keyed", keyed),
            new SqlParameter("@alias", alias),
            new SqlParameter("@type", type),
            new SqlParameter("@id", id),
            Bytes("@key", placementKeyed),
            new SqlParameter("@epoch", epoch),
            new SqlParameter("@state", state),
            Bytes("@owner", owner));

    private static Task SeedPairAsync(TestDatabase db, QualifiedIdentity target, QualifiedIdentity sentinel, ReservationOwner owner) =>
        db.ExecuteAsync(
            "INSERT INTO [placement].[CreatePair] ([TargetKeyId], [SentinelKeyId], [ExpectedOwner]) VALUES (@target, @sentinel, @owner);",
            Bytes("@target", IdentityLock(target).Keyed),
            Bytes("@sentinel", IdentityLock(sentinel).Keyed),
            Bytes("@owner", owner.Value));

    // An attempt row; sealed, it is settled. Neither hash is checked by SQL.
    private static async Task<Guid> SeedAttemptAsync(TestDatabase db, bool @sealed)
    {
        Guid attempt = Guid.NewGuid();
        await db.ExecuteAsync(AttemptInsert, AttemptParameters(attempt));
        if (@sealed)
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) VALUES (@attempt, @manifest, @manifest);",
                new SqlParameter("@attempt", attempt),
                new SqlParameter("@manifest", Manifest));
        }

        return attempt;
    }

    private static async Task<Guid> SeedAttemptAsync(SqlConnection connection, SqlTransaction transaction)
    {
        Guid attempt = Guid.NewGuid();
        await using var insert = new SqlCommand(AttemptInsert, connection, transaction);
        insert.Parameters.AddRange(AttemptParameters(attempt));
        await insert.ExecuteNonQueryAsync(Ct);
        return attempt;
    }

    private const string AttemptInsert =
        """
        INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
        VALUES (@attempt, @activation, @manifest, @manifest, 0, NULL);
        """;

    private const string MembershipInsert =
        """
        INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId])
        SELECT @class, @keyed, [AttemptSeq], [AttemptId] FROM [unit].[Attempt] WHERE [AttemptId] = @attempt;
        """;

    private static readonly byte[] Manifest = [.. Enumerable.Repeat((byte)0x5a, 32)];

    private static SqlParameter[] AttemptParameters(Guid attempt) =>
        [new SqlParameter("@attempt", attempt), new SqlParameter("@activation", Activation), new SqlParameter("@manifest", Manifest)];

    private static SqlParameter[] MembershipParameters(Guid attempt, PlacementLockKey key) =>
        [new SqlParameter("@class", (byte)key.Class), Bytes("@keyed", key.Keyed), new SqlParameter("@attempt", attempt)];

    private static Task SeedMembershipAsync(TestDatabase db, Guid attempt, PlacementLockKey key) =>
        db.ExecuteAsync(MembershipInsert, MembershipParameters(attempt, key));

    private static async Task SeedMembershipAsync(SqlConnection connection, SqlTransaction transaction, Guid attempt, PlacementLockKey key)
    {
        await using var insert = new SqlCommand(MembershipInsert, connection, transaction);
        insert.Parameters.AddRange(MembershipParameters(attempt, key));
        await insert.ExecuteNonQueryAsync(Ct);
    }

    // The latest record of an identity's placement chain, under a sealed attempt.
    private static async Task SeedHeadAsync(TestDatabase db, QualifiedIdentity identity, long sequence) =>
        await db.ExecuteAsync(
            "INSERT INTO [unit].[ChainHead] ([Stream], [RecordKey], [Sequence], [ContentHash], [AttemptId]) VALUES (0, @key, @sequence, @hash, @attempt);",
            Bytes("@key", Keys.ProtectRecordKey(IdentityChain(identity))),
            new SqlParameter("@sequence", sequence),
            new SqlParameter("@hash", Manifest),
            new SqlParameter("@attempt", await SeedAttemptAsync(db, @sealed: true)));

    // The SQL a refused unit must leave as it found it: every catalog row (identities with their state), every attempt row
    // and the counter.
    private static Task<string> SqlStateAsync(TestDatabase db) =>
        db.ScalarAsync<string>(
            """
            SELECT CONCAT(
                'assignments=', (SELECT COUNT(*) FROM [placement].[Assignment]),
                ' identities=', (SELECT COUNT(*) FROM [placement].[Identity]),
                ' states=', (SELECT STRING_AGG(CONVERT(varchar(3), [State]), ',') WITHIN GROUP (ORDER BY [IdentityKeyId]) FROM [placement].[Identity]),
                ' pairs=', (SELECT COUNT(*) FROM [placement].[CreatePair]),
                ' attempts=', (SELECT COUNT(*) FROM [unit].[Attempt]),
                ' counter=', (SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1));
            """);

    private static Task<int> CountAsync(TestDatabase db, string table) => db.ScalarAsync<int>($"SELECT COUNT(*) FROM [placement].[{table}];");

    // A session option, outside any parameterized batch, so it holds for every later statement on the unit's connection.
    private static async Task SetSessionAsync(ISqlUnitContext unit, string option)
    {
#pragma warning disable CA2100 // The option is one of this class's literals.
        await using var set = new SqlCommand(option, unit.Connection, unit.Transaction);
#pragma warning restore CA2100
        await set.ExecuteNonQueryAsync(Ct);
    }

    // Counts through the unit's own transaction, so a row it wrote and has not committed is visible.
    private static Task<int> InUnitCountAsync(ISqlUnitContext unit, string table) => CountInAsync(unit.Connection, unit.Transaction, table);

    // Counts through a unit's connection and transaction captured while it was open. A doomed unit refuses its accessors,
    // but Doom only marks it: its transaction stays open until dispose, so this still sees whatever a refused call wrote.
    // Never count after dispose, when everything has rolled back and the count would pass vacuously.
    private static async Task<int> CountInAsync(SqlConnection connection, SqlTransaction transaction, string table)
    {
        transaction.Connection.ShouldBeSameAs(connection, "the unit's transaction must still be open, or the count proves nothing");
#pragma warning disable CA2100 // The table name is one of this class's literals, quoted.
        await using var count = new SqlCommand($"SELECT COUNT(*) FROM [placement].[{table}];", connection, transaction);
#pragma warning restore CA2100
        return (int)(await count.ExecuteScalarAsync(Ct))!;
    }

    private static async Task WaitUntilAsync(TestDatabase db, string count, string because)
    {
        var deadline = Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(count) == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, because);
            await Task.Delay(50, Ct);
        }
    }

    // Some session waits on a row lock of the table: the observed state, not elapsed time.
    private static Task WaitForRowLockWaitAsync(TestDatabase db, string table) =>
        WaitUntilAsync(
            db,
            $"""
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] = 'WAIT' AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'{table}');
            """,
            $"a session should be waiting on a row of {table}");
}
