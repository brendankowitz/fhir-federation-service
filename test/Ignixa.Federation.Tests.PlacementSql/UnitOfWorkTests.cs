using System.Diagnostics;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The A3.2 placement unit of work against a real SQL Server: shared fence F verified before anything else, K
/// application locks in canonical order with every <c>sp_getapplock</c> result read, same-key units serialized and
/// disjoint ones parallel, widening, deadlock-victim and settlement restarts within one budget, the uncertain COMMIT,
/// and the refusal of every catalog change, which A3.3a cannot seal. The sealed ledger sequence is in
/// <see cref="CommitSequenceTests"/>.
/// </summary>
/// <remarks>
/// This proves SQL Server locking on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL failover, geo-failover or restore; see docs/vnext/placement-sql.md, "What only Azure can prove". Blocking is
/// observed through <c>sys.dm_tran_locks</c> and <c>APPLOCK_TEST</c>, never inferred from elapsed time.
/// </remarks>
public sealed class UnitOfWorkTests(SqlServerContainer sql)
{
    private const string KeyId = "federation-key-1";
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], KeyId);
    private const string Runtime = "unit_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly Guid Activation = Guid.Parse("4f0c7f43-3a51-4bd4-8d0c-2a8e3c9b1d71");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AUnitWithNoEffectiveChange_Commits_AndATestOwnedWriteThroughItsContextPersists()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlUnitCommit commit = SqlUnitCommit.NotSent;

        int result = await Units(db).RunAsync(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
        {
            await ProbeAsync(unit, 1, token);
            await unit.CommitAsync([], token);
            unit.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
            commit = unit.Commit;
            return 42;
        }, Ct);

        result.ShouldBe(42);
        commit.ShouldBe(SqlUnitCommit.Committed);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(1);
    }

    // #141: ALLOWED lets a transaction opt in to delayed durability, but a unit's COMMIT never does, so units run.
    [Fact]
    public async Task UnderAllowedDelayedDurability_AUnitCommits()
    {
        await using TestDatabase db = await ActivatedAsync();
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = ALLOWED;");

        int result = await Units(db).RunAsync(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
        {
            await ProbeAsync(unit, 1, token);
            await unit.CommitAsync([], token);
            return 42;
        }, Ct);

        result.ShouldBe(42);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(1);
    }

    // No switch or seam lets a catalog change commit. An effective change registered with no evidence is refused at freeze
    // by the permanent guard (A3.3c-2a), before any append or attempt insert: nothing is appended, no SQL row is left and
    // the counter is unchanged; R2, which now runs after the appends, is never reached.
    [Fact]
    public async Task AUnitWithAnEffectiveChange_IsRefused_RolledBack_AndNeverRestarted()
    {
        await using TestDatabase db = await ActivatedAsync();
        int attempts = 0;
        bool commitStarted = false;
        SqlUnitCommit commit = SqlUnitCommit.NotSent;
        SqlUnitStage? refusedAt = null;
        int attemptsBefore = await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];");
        long counterBefore = await db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;");

        await Should.ThrowAsync<PlacementUnavailableException>(() => Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
        {
            attempts++;
            await ProbeAsync(unit, 1, token);
            unit.RecordEffectiveChange();
            try
            {
                await unit.CommitAsync([], token);
            }
            finally
            {
                commitStarted = unit.CommitStarted;
                commit = unit.Commit;
                refusedAt = unit.RefusedAt;
            }

            return 1;
        }, Ct));

        attempts.ShouldBe(1);
        commitStarted.ShouldBeTrue();
        commit.ShouldBe(SqlUnitCommit.RolledBack);
        refusedAt.ShouldBe(SqlUnitStage.EffectiveChangeWithoutEvidence, "the freeze guard, not R2");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(attemptsBefore);
        (await db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;")).ShouldBe(counterBefore);
    }

    internal const string LockSetFromAnotherLineage = "a lock set from another lineage";

    internal static readonly string[] FenceFaultNames = ["another expected database", "stored name in another case", "stored name with a trailing space", "another activation", "a closed gate", "an open gate with a trailing space", "no activation row", "another stored key lineage", LockSetFromAnotherLineage, "delayed durability forced"];

    public static TheoryData<string> FenceFaults => [.. FenceFaultNames];

    /// <summary>
    /// Applies <paramref name="fault"/> if it lives in the database or in the database name a unit expects, and returns
    /// that name. <see cref="LockSetFromAnotherLineage"/> lives in the caller's lock set, so it changes nothing here.
    /// </summary>
    internal static async Task<string> BreakFenceAsync(TestDatabase db, string fault)
    {
        switch (fault)
        {
            case "another expected database": return db.Name + "x";
            case "stored name in another case": await db.ExecuteAsync("UPDATE [unit].[Activation] SET [DatabaseName] = UPPER([DatabaseName]);"); break;
            case "stored name with a trailing space": await db.ExecuteAsync("UPDATE [unit].[Activation] SET [DatabaseName] = [DatabaseName] + N' ';"); break;
            case "another activation": await db.ExecuteAsync("UPDATE [unit].[Activation] SET [ActivationId] = NEWID();"); break;
            case "a closed gate": await db.ExecuteAsync("UPDATE [unit].[Activation] SET [GateState] = 'Closed';"); break;
            case "an open gate with a trailing space": await OpenActivation.PadGateAsync(db); break;
            case "no activation row": await db.ExecuteAsync("DELETE FROM [unit].[Activation];"); break;
            case "another stored key lineage": await db.ExecuteAsync("UPDATE [unit].[Activation] SET [KeyId] = 'federation-key-2';"); break;
            case "delayed durability forced": await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;"); break;
        }

        return db.Name;
    }

    /// <summary>
    /// F is verified before any K lock and before the body: with a K key held elsewhere and a five-minute lock timeout, a
    /// fence fault still fails within seconds instead of waiting on K, and the body (which stands for every catalog and
    /// ledger read) never runs.
    /// </summary>
    [Theory]
    [MemberData(nameof(FenceFaults))]
    public async Task AFenceFault_Is503_BeforeAnyKLockOrTheBody(string fault)
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey key = Key(PlacementLockClass.Ledger, '1');
        string expectedDatabase = await BreakFenceAsync(db, fault);
        PlacementLockSet locks = fault == LockSetFromAnotherLineage
            ? PlacementLockSet.Create([PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('1', 64), "federation-key-2")])
            : Set(key);

        await using AppLockSession holder = await AppLockSession.OpenAsync(db);
        (await holder.TakeAsync(key.LockName, TimeSpan.Zero)).ShouldBeGreaterThanOrEqualTo(0);
        int bodies = 0;

        // K would wait five minutes for the held key; a fence fault must fail long before, without ever asking for it.
        Task<int> run = new SqlPlacementUnits(db.ConnectionString, expectedDatabase, Activation, Keys, TimeSpan.FromMinutes(5), new DurableEvidenceStore())
            .RunAsync(locks, (_, _) => Task.FromResult(++bodies), Ct);
        await Should.ThrowAsync<PlacementUnavailableException>(() => run.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        bodies.ShouldBe(0);
    }

    /// <summary>
    /// K is taken one lock at a time in canonical order: with the lock at each position held elsewhere, the unit holds
    /// exactly the locks before it and none after, then completes once it is released.
    /// </summary>
    [Fact]
    public async Task KLocks_AreTakenInCanonicalOrder()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey[] canonical =
        [
            Key(PlacementLockClass.Ledger, '1'), Key(PlacementLockClass.Ledger, '2'), Key(PlacementLockClass.Placement, '0'),
            Key(PlacementLockClass.Identity, '0'), Key(PlacementLockClass.EvidenceHead, '0'),
        ];
        PlacementLockSet locks = PlacementLockSet.Create([canonical[4], canonical[2], canonical[0], canonical[3], canonical[1]]);
        locks.Keys.ShouldBe(canonical);

        for (int blocked = 0; blocked < canonical.Length; blocked++)
        {
            Task<SqlPlacementUnitOfWork> opening;
            AppLockSession holder = await AppLockSession.OpenAsync(db);
            try
            {
                (await holder.TakeAsync(canonical[blocked].LockName, TimeSpan.Zero)).ShouldBeGreaterThanOrEqualTo(0);

                opening = Units(db).BeginAsync(locks, Ct);
                await WaitForAppLockWaitAsync(db);

                for (int i = 0; i < canonical.Length; i++)
                {
                    (await IsHeldAsync(db, canonical[i].LockName)).ShouldBe(i <= blocked, $"position {i} while position {blocked} is held elsewhere");
                }

                opening.IsCompleted.ShouldBeFalse();
            }
            finally
            {
                await holder.DisposeAsync();
            }

            await using SqlPlacementUnitOfWork unit = await opening;
            foreach (PlacementLockKey key in canonical)
            {
                (await IsHeldAsync(db, key.LockName)).ShouldBeTrue();
            }
        }
    }

    [Fact]
    public async Task UnitsOnTheSameKey_Serialize()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockSet locks = Set(Key(PlacementLockClass.Identity, '7'));
        SqlPlacementUnits units = Units(db);

        SqlPlacementUnitOfWork first = await units.BeginAsync(locks, Ct);
        Task<SqlPlacementUnitOfWork> second = units.BeginAsync(locks, Ct);
        await WaitForAppLockWaitAsync(db);
        second.IsCompleted.ShouldBeFalse("the second unit waits while the first holds the key");

        await first.CommitAsync([], Ct);
        await first.DisposeAsync();
        await using SqlPlacementUnitOfWork next = await second;
        next.Locks.ShouldBe(locks);
    }

    [Fact]
    public async Task UnitsOnDisjointKeys_RunInParallel()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        PlacementLockKey one = Key(PlacementLockClass.Identity, '1');
        PlacementLockKey two = Key(PlacementLockClass.Identity, '2');

        await using SqlPlacementUnitOfWork first = await units.BeginAsync(Set(one), Ct);
        await using SqlPlacementUnitOfWork second = await units.BeginAsync(Set(two), Ct).WaitAsync(Long, Ct);

        (await IsHeldAsync(db, one.LockName)).ShouldBeTrue();
        (await IsHeldAsync(db, two.LockName)).ShouldBeTrue();
    }

    /// <summary>
    /// Canonical order leaves no lock cycle: many concurrent units over overlapping random key sets never deadlock. Units
    /// are opened with BeginAsync directly, not through the runner, so a deadlock while taking K (which the runner would
    /// quietly retry) fails the test.
    /// </summary>
    [Fact]
    public async Task OverlappingRandomUnits_NeverDeadlock()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        PlacementLockKey[] pool =
        [
            Key(PlacementLockClass.Ledger, '1'), Key(PlacementLockClass.Ledger, '2'), Key(PlacementLockClass.Placement, '1'),
            Key(PlacementLockClass.Identity, '1'), Key(PlacementLockClass.Identity, '2'), Key(PlacementLockClass.EvidenceHead, '1'),
        ];

        // A fixed seed, so a failure reproduces; this shuffles test inputs and protects nothing.
#pragma warning disable CA5394
        var random = new Random(20261227);
        PlacementLockSet[][] rounds = [.. Enumerable.Range(0, 20).Select(_ => Enumerable.Range(0, 6)
            .Select(_ => PlacementLockSet.Create(pool.OrderBy(_ => random.Next()).Take(random.Next(1, 5)))).ToArray())];
#pragma warning restore CA5394
        int committed = 0;

        foreach (PlacementLockSet[] round in rounds)
        {
            await Task.WhenAll(round.Select(async locks =>
            {
                // A PlacementDeadlockVictimException here fails the test.
                await using SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct);
                await Task.Yield();
                await unit.CommitAsync([], Ct);
                Interlocked.Increment(ref committed);
            }));
        }

        committed.ShouldBe(rounds.Sum(round => round.Length));
    }

    [Fact]
    public async Task Widening_RerunsTheWholeBodyUnderTheUnion_CarryingNoState()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey declared = Key(PlacementLockClass.Ledger, '1');
        PlacementLockKey discovered = Key(PlacementLockClass.Identity, '1');
        var seen = new List<(IReadOnlyList<PlacementLockKey> Locks, int ProbeRows)>();

        await Units(db).RunAsync(Set(declared), async (unit, token) =>
        {
            seen.Add((unit.Locks.Keys, await CountProbesAsync(unit, token)));
            await ProbeAsync(unit, seen.Count, token);
            unit.RequireLocks([discovered]);
            await unit.CommitAsync([], token);
            return 0;
        }, Ct);

        seen.Count.ShouldBe(2);
        seen[0].Locks.ShouldBe([declared]);
        seen[1].Locks.ShouldBe(Set(declared, discovered).Keys);
        seen[1].ProbeRows.ShouldBe(0, "the first attempt's write rolled back with its unit");
        (await db.ColumnAsync("SELECT CONVERT(varchar(10), [Id]) FROM [dbo].[UnitProbe];")).ShouldBe(["2"]);
    }

    [Fact]
    public async Task ARestartBudgetOfThree_IsShared_Then503()
    {
        await using TestDatabase db = await ActivatedAsync();
        int attempts = 0;

        await Should.ThrowAsync<PlacementUnavailableException>(() => Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), (unit, _) =>
        {
            attempts++;
            unit.RequireLocks([Key(PlacementLockClass.Identity, (char)('a' + attempts))]);
            return Task.FromResult(0);
        }, Ct));

        attempts.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
    }

    /// <summary>
    /// Error 1205 in a body before commit restarts it: two units on disjoint keys update the same two rows in opposite
    /// orders, SQL Server picks one as the victim, and that one's whole body runs again after the other commits.
    /// </summary>
    [Fact]
    public async Task ADeadlockVictimInTheBody_RestartsWithinTheBudget()
    {
        await using TestDatabase db = await ActivatedAsync();
        await db.ExecuteAsync("INSERT INTO [dbo].[UnitProbe] ([Id], [Attempt]) VALUES (1, 0), (2, 0);");
        SqlPlacementUnits units = Units(db);
        var firstHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int bodies = 0;

        Task<int> Run(PlacementLockKey key, int mine, int theirs, TaskCompletionSource held, TaskCompletionSource other)
        {
            int attempt = 0;
            return units.RunAsync(Set(key), async (unit, token) =>
            {
                Interlocked.Increment(ref bodies);
                attempt++;
                await UpdateProbeAsync(unit, mine, attempt, token);
                if (attempt == 1)
                {
                    held.TrySetResult();
                    await other.Task.WaitAsync(Long, token);
                }

                await UpdateProbeAsync(unit, theirs, attempt, token);
                await unit.CommitAsync([], token);
                return attempt;
            }, Ct);
        }

        int[] attempts = await Task.WhenAll(
            Run(Key(PlacementLockClass.Identity, '1'), 1, 2, firstHolds, secondHolds),
            Run(Key(PlacementLockClass.Identity, '2'), 2, 1, secondHolds, firstHolds)).WaitAsync(TimeSpan.FromMinutes(2), Ct);

        attempts.Order().ToArray().ShouldBe([1, 2], "exactly one unit was the victim and restarted once");
        bodies.ShouldBe(3);
    }

    /// <summary>
    /// <c>sp_getapplock</c> returning <c>-3</c> restarts the unit: a session with higher deadlock priority holds the
    /// unit's second key, then asks for its first, so SQL Server makes the unit the victim. The unit releases everything,
    /// the other session gets the key, and the unit's next attempt completes once that session ends.
    /// </summary>
    [Fact]
    public async Task ADeadlockVictimWhileTakingK_RestartsWithinTheBudget()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey first = Key(PlacementLockClass.Ledger, '1');
        PlacementLockKey second = Key(PlacementLockClass.Ledger, '2');
        await using AppLockSession rival = await AppLockSession.OpenAsync(db, highDeadlockPriority: true);
        (await rival.TakeAsync(second.LockName, TimeSpan.Zero)).ShouldBeGreaterThanOrEqualTo(0);
        int bodies = 0;

        Task<int> run = Units(db).RunAsync(Set(first, second), async (unit, token) =>
        {
            bodies++;
            await unit.CommitAsync([], token);
            return 7;
        }, Ct);
        await WaitForAppLockWaitAsync(db);

        // The cycle: the unit holds the first key and waits for the second; the rival holds the second and asks for the first.
        (await rival.TakeAsync(first.LockName, Long)).ShouldBeGreaterThanOrEqualTo(0, "the victim released the first key");
        await rival.DisposeAsync();

        (await run.WaitAsync(Long, Ct)).ShouldBe(7);
        bodies.ShouldBe(1, "the victim never reached its body; its restart did");
    }

    /// <summary>
    /// A body that swallows SQL Server's 1205 and still commits cannot report success: the deadlock already rolled its
    /// transaction back, so the unit sees the transaction is gone, reports it rolled back (not an unknown commit) and fails
    /// with 503. The other unit commits.
    /// </summary>
    [Fact]
    public async Task ABodyThatSwallowsADeadlock_AndCommits_Is503_RolledBack_NeverSuccess()
    {
        await using TestDatabase db = await ActivatedAsync();
        await db.ExecuteAsync("INSERT INTO [dbo].[UnitProbe] ([Id], [Attempt]) VALUES (1, 0), (2, 0);");
        SqlPlacementUnits units = Units(db);
        var firstHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var victims = new List<(SqlUnitCommit Commit, PlacementUnitOutcome Outcome, SqlUnitStage? RefusedAt)>();
        int bodies = 0;

        Task<int> Run(PlacementLockKey key, int mine, int theirs, TaskCompletionSource held, TaskCompletionSource other) =>
            units.RunAsync(Set(key), async (unit, token) =>
            {
                Interlocked.Increment(ref bodies);
                await UpdateProbeAsync(unit, mine, 1, token);
                held.TrySetResult();
                await other.Task.WaitAsync(Long, token);
                bool swallowed = false;
                try
                {
                    await UpdateProbeAsync(unit, theirs, 1, token);
                }
                catch (SqlException deadlock) when (deadlock.Number == SqlPlacementUnits.DeadlockVictimError)
                {
                    swallowed = true;
                }

                try
                {
                    await unit.CommitAsync([], token);
                }
                finally
                {
                    if (swallowed)
                    {
                        lock (victims)
                        {
                            victims.Add((unit.Commit, unit.Outcome, unit.RefusedAt));
                        }
                    }
                }

                return 0;
            }, Ct);

        Task<int>[] runs =
        [
            Run(Key(PlacementLockClass.Identity, '1'), 1, 2, firstHolds, secondHolds),
            Run(Key(PlacementLockClass.Identity, '2'), 2, 1, secondHolds, firstHolds),
        ];
        await Task.WhenAll(runs.Select(run => run.ContinueWith(_ => { }, TaskScheduler.Default))).WaitAsync(TimeSpan.FromMinutes(2), Ct);

        runs.Count(run => run.IsCompletedSuccessfully).ShouldBe(1);
        runs.Single(run => !run.IsCompletedSuccessfully).Exception!.InnerException.ShouldBeOfType<PlacementUnavailableException>();
        victims.ShouldBe([(SqlUnitCommit.RolledBack, PlacementUnitOutcome.NotFinished, (SqlUnitStage?)SqlUnitStage.CommitPreflight)], "the liveness probe found the transaction gone");
        bodies.ShouldBe(2, "a swallowed deadlock is not a restart");
    }

    /// <summary>
    /// A provider that translates 1205 marks its unit a deadlock victim. If the body catches that signal and commits
    /// anyway, the commit repeats the signal before commit starts, so the runner restarts the whole body.
    /// </summary>
    [Fact]
    public async Task ABodyThatCatchesTheDeadlockSignal_AndCommits_IsRestarted()
    {
        await using TestDatabase db = await ActivatedAsync();
        await db.ExecuteAsync("INSERT INTO [dbo].[UnitProbe] ([Id], [Attempt]) VALUES (1, 0), (2, 0);");
        SqlPlacementUnits units = Units(db);
        var firstHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int bodies = 0;

        Task<int> Run(PlacementLockKey key, int mine, int theirs, TaskCompletionSource held, TaskCompletionSource other)
        {
            int attempt = 0;
            return units.RunAsync(Set(key), async (unit, token) =>
            {
                Interlocked.Increment(ref bodies);
                attempt++;
                await UpdateProbeAsync(unit, mine, attempt, token);
                if (attempt == 1)
                {
                    held.TrySetResult();
                    await other.Task.WaitAsync(Long, token);
                }

                try
                {
                    // As a provider does: translate 1205, marking the unit, and throw the payload-free signal.
                    try
                    {
                        await UpdateProbeAsync(unit, theirs, attempt, token);
                    }
                    catch (SqlException deadlock) when (deadlock.Number == SqlPlacementUnits.DeadlockVictimError)
                    {
                        unit.MarkDeadlockVictim();
                        throw new PlacementDeadlockVictimException();
                    }
                }
                catch (PlacementDeadlockVictimException)
                {
                    // Swallowed by a careless body.
                }

                await unit.CommitAsync([], token);
                return attempt;
            }, Ct);
        }

        int[] attempts = await Task.WhenAll(
            Run(Key(PlacementLockClass.Identity, '1'), 1, 2, firstHolds, secondHolds),
            Run(Key(PlacementLockClass.Identity, '2'), 2, 1, secondHolds, firstHolds)).WaitAsync(TimeSpan.FromMinutes(2), Ct);

        attempts.Order().ToArray().ShouldBe([1, 2]);
        bodies.ShouldBe(3);
    }

    /// <summary>
    /// F is a real shared lock under READ_COMMITTED_SNAPSHOT, held to the end of the unit's transaction: a plain write to
    /// the activation row waits for the open unit, which a versioned read would never make it do.
    /// </summary>
    [Fact]
    public async Task FenceF_IsALockedReadHeldToTransactionEnd_SoAWriterWaits()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnitOfWork unit = await Units(db).BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct);
        Task writer;
        try
        {
            writer = db.ExecuteAsync("UPDATE [unit].[Activation] SET [PublishedWatermark] = [PublishedWatermark] + 1;");
            await WaitForRowLockWaitAsync(db);
            writer.IsCompleted.ShouldBeFalse("the writer waits on the unit's shared F");
            await unit.CommitAsync([], Ct);
        }
        finally
        {
            await unit.DisposeAsync();
        }

        await writer.WaitAsync(Long, Ct);
        (await db.ScalarAsync<long>("SELECT [PublishedWatermark] FROM [unit].[Activation];")).ShouldBe(1);
    }

    /// <summary>
    /// Closing the gate takes exclusive F with its first fenced read, <c>XLOCK, HOLDLOCK, ROWLOCK</c> on the activation
    /// row, and that read itself waits for every open unit holding shared F. A unit that opens while the close is still
    /// open is seen waiting behind it; once the close commits, that unit gets 503, as does any unit opened afterwards.
    /// </summary>
    [Fact]
    public async Task ClosingTheGate_WaitsForOpenUnitsAtItsFirstRead_AndUnitsAfterItGet503()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementUnitOfWork open = await units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct);
        await using var closer = new SqlConnection(db.ConnectionString);
        await closer.OpenAsync(Ct);
        await using var closing = (SqlTransaction)await closer.BeginTransactionAsync(Ct);
        await using var fence = new SqlCommand(
            "SELECT [GateState] FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", closer, closing);
        Task<object?> firstRead;
        try
        {
            firstRead = fence.ExecuteScalarAsync(Ct);
            await WaitForRowLockWaitAsync(db);
            firstRead.IsCompleted.ShouldBeFalse("the closer's first read, not just its UPDATE, waits for the open unit's shared F");

            await open.CommitAsync([], Ct);
        }
        finally
        {
            await open.DisposeAsync();
        }

        (await firstRead.WaitAsync(Long, Ct)).ShouldBe("Open");
        await using (var close = new SqlCommand("UPDATE [unit].[Activation] SET [GateState] = 'Closed' WHERE [Singleton] = 1;", closer, closing))
        {
            await close.ExecuteNonQueryAsync(Ct);
        }

        // The close now holds exclusive F, uncommitted. A unit opening now must be seen waiting behind it.
        Task<SqlPlacementUnitOfWork> waiting = units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '2')), Ct);
        await WaitForRowLockWaitAsync(db);
        waiting.IsCompleted.ShouldBeFalse("the opening unit waits behind exclusive F");

        await closing.CommitAsync(Ct);
        await Should.ThrowAsync<PlacementUnavailableException>(() => waiting.WaitAsync(Long, Ct));
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '3')), Ct));
    }

    /// <summary>
    /// <c>[unit].[CloseActivation]</c> takes exclusive F with its first statement: under an open unit's shared F it waits
    /// there, requesting RangeX-X on the activation row's key behind the unit's shared lock, with nothing changed;
    /// once the unit ends it closes the gate, and a unit that arrives while the close is uncommitted stays blocked behind
    /// it and then gets 503, as does any later unit.
    /// </summary>
    [Fact]
    public async Task CloseActivation_WaitsForAnOpenUnitAtItsFirstRead_AndLaterUnitsWaitUntilItCommits()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        await using var closer = new SqlConnection(db.ConnectionString);
        await closer.OpenAsync(Ct);
        await using var closing = (SqlTransaction)await closer.BeginTransactionAsync(Ct);
        short session = await BootstrapCloseTests.SessionAsync(closer, closing);
        using var cancel = new CancellationTokenSource();
        SqlPlacementUnitOfWork open = await units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct);
        Task<long?> close = Task.FromResult<long?>(null);
        try
        {
            try
            {
#pragma warning disable CA2025 // Drained in the finally below, before the connection and the transaction are disposed.
                close = ActivationProcedures.CloseAsync(closer, closing, Guid.NewGuid(), Activation, Guid.NewGuid(), 0, db.Name, cancel.Token);
#pragma warning restore CA2025
                await BootstrapCloseTests.ShouldWaitAtExclusiveFBehindAHolderAsync(db, session);
                close.IsCompleted.ShouldBeFalse("the close's first read waits for the open unit's shared F");
                (await db.ScalarAsync<string>("SELECT CONCAT([GateState], '/', [GateVersion]) FROM [unit].[Activation];")).ShouldBe("Open/0");

                await open.CommitAsync([], Ct);
            }
            finally
            {
                await open.DisposeAsync();
            }

            (await close.WaitAsync(Long, Ct)).ShouldBe(1);

            // The close now holds exclusive F, uncommitted. A unit opening now waits behind it until it commits.
            Task<SqlPlacementUnitOfWork> waiting = units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '2')), Ct);
            await WaitForRowLockWaitAsync(db);
            waiting.IsCompleted.ShouldBeFalse("the opening unit waits behind exclusive F");

            await closing.CommitAsync(Ct);
            await Should.ThrowAsync<PlacementUnavailableException>(() => waiting.WaitAsync(Long, Ct));
            await Should.ThrowAsync<PlacementUnavailableException>(() => units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '3')), Ct));
        }
        finally
        {
            // A pending close must end before its transaction and connection are disposed, or the disposal fails and
            // hides the first failure.
            await ActivationProcedures.DrainAsync(close, cancel);
        }
    }

    /// <summary>
    /// A close whose compare-and-set fails never reaches its UPDATE, yet it still waits at its first read for an open
    /// unit's shared F: the exclusive lock comes from the first statement, before any check.
    /// </summary>
    [Fact]
    public async Task CloseActivation_WithAStaleGateVersion_StillWaitsAtItsFirstRead_ThenIsRefused()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        await using var closer = new SqlConnection(db.ConnectionString);
        await closer.OpenAsync(Ct);
        await using var closing = (SqlTransaction)await closer.BeginTransactionAsync(Ct);
        short session = await BootstrapCloseTests.SessionAsync(closer, closing);
        using var cancel = new CancellationTokenSource();
        SqlPlacementUnitOfWork open = await units.BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct);
        Task<long?> close = Task.FromResult<long?>(null);
        try
        {
            try
            {
#pragma warning disable CA2025 // Drained in the finally below, before the connection and the transaction are disposed.
                close = ActivationProcedures.CloseAsync(closer, closing, Guid.NewGuid(), Activation, Guid.NewGuid(), 5, db.Name, cancel.Token);
#pragma warning restore CA2025
                await BootstrapCloseTests.ShouldWaitAtExclusiveFBehindAHolderAsync(db, session);
                close.IsCompleted.ShouldBeFalse("the stale close still waits at its first read");

                await open.CommitAsync([], Ct);
            }
            finally
            {
                await open.DisposeAsync();
            }

            SqlException refused = await Should.ThrowAsync<SqlException>(() => close.WaitAsync(Long, Ct));
            refused.Number.ShouldBe(51036);
            (await db.ScalarAsync<string>("SELECT CONCAT([GateState], '/', [GateVersion]) FROM [unit].[Activation];")).ShouldBe("Open/0");
        }
        finally
        {
            await ActivationProcedures.DrainAsync(close, cancel);
        }
    }

    /// <summary>
    /// Why exclusive F is XLOCK and never UPDLOCK: an update lock is compatible with the shared F an open unit holds, so
    /// an UPDLOCK read of the activation row completes at once instead of waiting for the unit.
    /// </summary>
    [Fact]
    public async Task AnUpdlockRead_DoesNotWaitForAnOpenUnit_SoItIsNotExclusiveF()
    {
        await using TestDatabase db = await ActivatedAsync();
        await using SqlPlacementUnitOfWork open = await Units(db).BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct);
        await using var reader = new SqlConnection(db.ConnectionString);
        await reader.OpenAsync(Ct);
        await using var transaction = (SqlTransaction)await reader.BeginTransactionAsync(Ct);
        await using var read = new SqlCommand(
            "SELECT [GateState] FROM [unit].[Activation] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", reader, transaction);

        (await read.ExecuteScalarAsync(Ct).WaitAsync(Long, Ct)).ShouldBe("Open", "the read completes while the unit still holds shared F");

        await transaction.RollbackAsync(Ct);
    }

    /// <summary>
    /// A SQL failure in a body never leaves as itself: a duplicate key's message quotes the key, so the run fails with the
    /// payload-free 503, and when the caller's token was cancelled, with OperationCanceledException; neither carries the
    /// key or the SQL error.
    /// </summary>
    [Fact]
    public async Task ASqlFailureInABody_IsSanitized_AndCancellationWins()
    {
        await using TestDatabase db = await ActivatedAsync();

        PlacementUnavailableException unavailable = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
            {
                await ProbeAsync(unit, 4242, token);
                await ProbeAsync(unit, 4242, token);
                return 0;
            }, Ct));

        unavailable.InnerException.ShouldBeNull();
        unavailable.ToString().ShouldNotContain("4242");
        unavailable.ToString().ShouldNotContain("UnitProbe");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        OperationCanceledException cancelled = await Should.ThrowAsync<OperationCanceledException>(() =>
            Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '2')), async (unit, _) =>
            {
                await ProbeAsync(unit, 4343, CancellationToken.None);
                await cancel.CancelAsync();
                await ProbeAsync(unit, 4343, CancellationToken.None);
                return 0;
            }, cancel.Token));

        cancelled.InnerException.ShouldBeNull();
        cancelled.ToString().ShouldNotContain("4343");
        cancelled.ToString().ShouldNotContain("UnitProbe");
    }

    /// <summary>
    /// The client never gives up on a lock request the server may still grant: with a 45-second lock timeout, a K lock
    /// released after 32 seconds (past SqlClient's default 30-second command timeout) is acquired.
    /// </summary>
    [Fact]
    public async Task AKLockReleasedAfterTheDefaultCommandTimeout_IsStillAcquired()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey key = Key(PlacementLockClass.Identity, '5');
        AppLockSession holder = await AppLockSession.OpenAsync(db);
        Task<SqlPlacementUnitOfWork> opening;
        try
        {
            (await holder.TakeAsync(key.LockName, TimeSpan.Zero)).ShouldBeGreaterThanOrEqualTo(0);
            opening = Units(db, TimeSpan.FromSeconds(45)).BeginAsync(Set(key), Ct);
            await WaitForAppLockWaitAsync(db);
            await Task.Delay(TimeSpan.FromSeconds(32), Ct);
            opening.IsFaulted.ShouldBeFalse("the request is still within its 45-second lock timeout");
        }
        finally
        {
            await holder.DisposeAsync();
        }

        await using SqlPlacementUnitOfWork unit = await opening.WaitAsync(Long, Ct);
        (await IsHeldAsync(db, key.LockName)).ShouldBeTrue();
    }

    [Fact]
    public async Task ALockTimeout_Is503_WithoutRestartOrBody()
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey key = Key(PlacementLockClass.Identity, '3');
        await using AppLockSession holder = await AppLockSession.OpenAsync(db);
        (await holder.TakeAsync(key.LockName, TimeSpan.Zero)).ShouldBeGreaterThanOrEqualTo(0);
        int bodies = 0;

        await Should.ThrowAsync<PlacementUnavailableException>(() =>
            Units(db, TimeSpan.FromMilliseconds(300)).RunAsync(Set(key), (_, _) => Task.FromResult(++bodies), Ct));

        bodies.ShouldBe(0);
    }

    /// <summary>
    /// The session is killed before COMMIT is sent: the unit checks its transaction first, finds the session gone, and
    /// reports the transaction rolled back (never sent, so never unknown), with 503 and no restart.
    /// </summary>
    [Fact]
    public async Task ASessionKilledBeforeCommitIsSent_IsRolledBack_And503_WithoutRestart()
    {
        await using TestDatabase db = await ActivatedAsync();
        int bodies = 0;
        SqlUnitCommit commit = SqlUnitCommit.NotSent;
        PlacementUnitOutcome outcome = PlacementUnitOutcome.CommittedAndSealed;
        SqlUnitStage? refusedAt = null;

        await Should.ThrowAsync<PlacementUnavailableException>(() => Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
        {
            bodies++;
            await ProbeAsync(unit, 1, token);
            ISqlUnitContext context = unit;
            await using (var spid = new SqlCommand("SELECT @@SPID;", context.Connection, context.Transaction))
            {
                short session = (short)(await spid.ExecuteScalarAsync(token))!;
                await db.ExecuteAsync($"KILL {session};");
            }

            try
            {
                await unit.CommitAsync([], token);
            }
            finally
            {
                commit = unit.Commit;
                outcome = unit.Outcome;
                refusedAt = unit.RefusedAt;
            }

            return 0;
        }, Ct));

        bodies.ShouldBe(1);
        commit.ShouldBe(SqlUnitCommit.RolledBack);
        outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        refusedAt.ShouldBe(SqlUnitStage.CommitPreflight, "the liveness probe found the session gone before COMMIT was sent");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(0);
    }

    /// <summary>
    /// A unit with no effective change whose caller cancels before it commits: COMMIT is never sent, so the unit rolls back
    /// with 503 (not a cancellation) and records the commit preflight as the step that refused it.
    /// </summary>
    [Fact]
    public async Task ACancelledNoChangeUnit_IsRolledBack_AtTheCommitPreflight()
    {
        await using TestDatabase db = await ActivatedAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using (SqlPlacementUnitOfWork unit = await Units(db).BeginAsync(Set(Key(PlacementLockClass.Ledger, '1')), Ct))
        {
            await ProbeAsync(unit, 1, Ct);
            await caller.CancelAsync();

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync([], caller.Token));
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
            unit.RefusedAt.ShouldBe(SqlUnitStage.CommitPreflight);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(0);
    }

    /// <summary>
    /// COMMIT is sent and the connection is lost before its reply arrives (a relay forwards COMMIT, waits for the server's
    /// answer and drops the connection instead of passing it on). The unit cannot know the outcome: Unknown, 503, never
    /// restarted and never reported rolled back. Here the server did commit, as a fresh connection shows.
    /// </summary>
    [Fact]
    public async Task ACommitWhoseReplyIsLost_IsUnknown_And503_ThoughItCommitted()
    {
        await using TestDatabase db = await ActivatedAsync();
        (int bodies, SqlUnitCommit commit, PlacementUnitOutcome outcome) =
            await CommitThroughCutterAsync(db, TdsCommitCutter.CutMode.AfterCommitReachesTheServer);

        bodies.ShouldBe(1);
        commit.ShouldBe(SqlUnitCommit.Unknown);
        outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(1, "the server committed; only its reply was lost");
    }

    /// <summary>
    /// COMMIT never reaches the server (the relay drops the connection instead of forwarding it). To the unit this looks
    /// the same as a lost reply: Unknown and 503, never assumed rolled back. Here nothing committed.
    /// </summary>
    [Fact]
    public async Task ACommitThatNeverReachesTheServer_IsUnknown_And503_AndNothingCommitted()
    {
        await using TestDatabase db = await ActivatedAsync();
        (int bodies, SqlUnitCommit commit, PlacementUnitOutcome outcome) =
            await CommitThroughCutterAsync(db, TdsCommitCutter.CutMode.BeforeCommitReachesTheServer);

        bodies.ShouldBe(1);
        commit.ShouldBe(SqlUnitCommit.Unknown);
        outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[UnitProbe];")).ShouldBe(0);
    }

    // A predecessor with no durable manifest can only be Uncertain, so settlement unblocks nothing and the request is 503.
    [Fact]
    public async Task APendingPredecessorWithNoManifest_IsUncertain_And503()
    {
        await using TestDatabase db = await ActivatedAsync();
        int bodies = 0;

        await Should.ThrowAsync<PlacementUnavailableException>(() => Units(db).RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), (_, _) =>
        {
            bodies++;
            throw new PlacementSettlementRequiredException(Guid.NewGuid());
        }, Ct));

        bodies.ShouldBe(1);
    }

    // The runtime identity needs A3.1's documented grants, A3.2's SELECT on the activation row for F, and A3.3a's grants
    // on the attempt tables: every ordinary unit reads its keys' latest attempt and seal after K. sp_getapplock is open to
    // every database user. Without either, the unit is 503.
    [Fact]
    public async Task TheRuntimeIdentity_OpensAndCommitsUnits_WithTheDocumentedGrants()
    {
        await using TestDatabase db = await ActivatedAsync(contained: true);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{Runtime}];
            """);
        var units = new SqlPlacementUnits(db.ConnectionStringFor(Runtime, Password), db.Name, Activation, Keys, Long, new DurableEvidenceStore());
        PlacementLockSet locks = Set(Key(PlacementLockClass.Ledger, '1'), Key(PlacementLockClass.Identity, '1'));

        // A3.1's grants alone: F is refused.
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.BeginAsync(locks, Ct));

        // A3.2's one new grant: F is taken, but the settle-before-write read of the attempt tables is refused.
        await db.ExecuteAsync($"GRANT SELECT ON OBJECT::[unit].[Activation] TO [{Runtime}];");
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.BeginAsync(locks, Ct));

        // A3.3a's grants.
        await db.ExecuteAsync(
            $"""
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [{Runtime}];
            """);
        int result = await units.RunAsync(locks, async (unit, token) =>
        {
            await unit.CommitAsync([], token);
            return 5;
        }, Ct);

        result.ShouldBe(5);
    }

    // Runs one unit through a relay that cuts the connection at its COMMIT, after the body wrote one probe row.
    private static async Task<(int Bodies, SqlUnitCommit Commit, PlacementUnitOutcome Outcome)> CommitThroughCutterAsync(
        TestDatabase db, TdsCommitCutter.CutMode mode)
    {
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, mode);
        var units = new SqlPlacementUnits(cutter.Through(db.ConnectionString), db.Name, Activation, Keys, Long, new DurableEvidenceStore());
        int bodies = 0;
        SqlUnitCommit commit = SqlUnitCommit.NotSent;
        PlacementUnitOutcome outcome = PlacementUnitOutcome.CommittedAndSealed;

        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync<int>(Set(Key(PlacementLockClass.Ledger, '1')), async (unit, token) =>
        {
            bodies++;
            await ProbeAsync(unit, 1, token);

            // The connection is idle here, so the relay frames from the next request on.
            cutter.Arm();
            try
            {
                await unit.CommitAsync([], token);
            }
            finally
            {
                commit = unit.Commit;
                outcome = unit.Outcome;
            }

            return 0;
        }, Ct));

        await cutter.Cut.WaitAsync(Long, Ct);
        return (bodies, commit, outcome);
    }

    private static PlacementLockKey Key(PlacementLockClass lockClass, char digit) =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, lockClass, new string(digit, 64), KeyId);

    private static PlacementLockSet Set(params PlacementLockKey[] keys) => PlacementLockSet.Create(keys);

    private static SqlPlacementUnits Units(TestDatabase db, TimeSpan? lockTimeout = null) =>
        new(db.ConnectionString, db.Name, Activation, Keys, lockTimeout ?? Long, new DurableEvidenceStore());

    private static async Task ProbeAsync(ISqlUnitContext unit, int id, CancellationToken token)
    {
        await using var insert = new SqlCommand("INSERT INTO [dbo].[UnitProbe] ([Id], [Attempt]) VALUES (@id, 1);", unit.Connection, unit.Transaction);
        insert.Parameters.AddWithValue("@id", id);
        await insert.ExecuteNonQueryAsync(token);
    }

    private static async Task UpdateProbeAsync(ISqlUnitContext unit, int id, int attempt, CancellationToken token)
    {
        await using var update = new SqlCommand("UPDATE [dbo].[UnitProbe] SET [Attempt] = @attempt WHERE [Id] = @id;", unit.Connection, unit.Transaction);
        update.Parameters.AddWithValue("@id", id);
        update.Parameters.AddWithValue("@attempt", attempt);
        await update.ExecuteNonQueryAsync(token);
    }

    private static async Task<int> CountProbesAsync(ISqlUnitContext unit, CancellationToken token)
    {
        await using var count = new SqlCommand("SELECT COUNT(*) FROM [dbo].[UnitProbe] WITH (READCOMMITTEDLOCK);", unit.Connection, unit.Transaction);
        return (int)(await count.ExecuteScalarAsync(token))!;
    }

    // Whether another session holds the application lock: APPLOCK_TEST from a fresh session reports it not grantable.
    private static async Task<bool> IsHeldAsync(TestDatabase db, string name) =>
        await db.ScalarAsync<int>("SELECT APPLOCK_TEST('public', @name, 'Exclusive', 'Session');", new SqlParameter("@name", name)) == 0;

    // Waits until some session is blocked on an application lock: the observed state, not elapsed time.
    private static async Task WaitForAppLockWaitAsync(TestDatabase db)
    {
        var deadline = Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE [resource_type] = 'APPLICATION' AND [request_status] = 'WAIT' AND [resource_database_id] = DB_ID();") == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, "a unit should be waiting on an application lock");
            await Task.Delay(50, Ct);
        }
    }

    // Waits until some session is blocked on a row lock on the activation row: the observed state, not elapsed time. An
    // UPDATE holds a U lock (compatible with F's S) and waits to convert it to X, so a CONVERT request counts as blocked.
    private static async Task WaitForRowLockWaitAsync(TestDatabase db)
    {
        var deadline = Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'[unit].[Activation]');
            """) == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, "a session should be waiting on the activation row");
            await Task.Delay(50, Ct);
        }
    }

    private Task<TestDatabase> ActivatedAsync(bool contained = false) =>
        sql.PreparedDatabaseAsync(
            async db =>
            {
                await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
                await OpenActivation.InsertAsync(db, Activation, KeyId);
                await db.ExecuteAsync("CREATE TABLE [dbo].[UnitProbe] ([Id] int NOT NULL PRIMARY KEY, [Attempt] int NOT NULL);");
            },
            contained: contained);

    /// <summary>A raw session that takes transaction-owned application locks outside any unit, to block or deadlock one.</summary>
    private sealed class AppLockSession : IAsyncDisposable
    {
        private readonly SqlConnection _connection;
        private readonly SqlTransaction _transaction;
        private bool _disposed;

        private AppLockSession(SqlConnection connection, SqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<AppLockSession> OpenAsync(TestDatabase db, bool highDeadlockPriority = false)
        {
            var connection = new SqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            if (highDeadlockPriority)
            {
                await using var priority = new SqlCommand("SET DEADLOCK_PRIORITY HIGH;", connection);
                await priority.ExecuteNonQueryAsync(Ct);
            }

            return new AppLockSession(connection, (SqlTransaction)await connection.BeginTransactionAsync(Ct));
        }

        public async Task<int> TakeAsync(string name, TimeSpan timeout)
        {
            await using var take = new SqlCommand(
                """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = @name, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout;
                SELECT @result;
                """,
                _connection,
                _transaction);
            take.Parameters.AddWithValue("@name", name);
            take.Parameters.AddWithValue("@timeout", (int)timeout.TotalMilliseconds);
            take.CommandTimeout = 120;
            return (int)(await take.ExecuteScalarAsync(Ct))!;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await _transaction.RollbackAsync(CancellationToken.None);
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
