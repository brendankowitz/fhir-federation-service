using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;
using Boundary = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Boundary;
using DurableEvidenceStore = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore;
using Fault = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Fault;

namespace Ignixa.Federation.Tests.PlacementSql;

// A3.3c-2c-2, tests a to e: a standalone create through every fault boundary a ledger-only claim already crosses (the
// numbered tests 8, 9 and 10 in CommitSequenceTests.cs), now with its catalog rows and its range. Each runs the create as
// production would (CreateAsync). Each was red while R2 refused every catalog commit; the per-kind rule that replaced it
// lets the create commit.
public sealed partial class CommitSequenceTests
{
    // The one key two creates of different resources share. A resource key places only the resource it names (the claim
    // facts refuse any other, PlacementGuard.KeyFor), so a key two resources share is a partition key, which places any
    // resource in its scope.
    private static readonly PlacementKey SharedCreateKey = PlacementKey.CreatePartition(PlacementScope.Parse("shared-create"));

    // a (the create's test 10): the create COMMITs, its seal fails, and the unit is a 503 that is never reported sealed.
    // Settlement then seals the attempt with the range its COMMIT allocated, versions 1 to 3, and RebuildUnit over the
    // evidence alone gives the rows SQL holds: the claim, the key's assignment at epoch 1, version 1, and the pair.
    [Fact]
    public async Task ACreateWhoseSealFails_IsCommitted_ThenSettlementSealsItsRange_AndItRebuildsToTheSameRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var fixture = new LedgerFixture(interactionKind: "create");
        long counterBefore = await CounterAsync(db);
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);

        ClaimRun unsealed = await CreateAsync(units, ledger, fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)));

        unsealed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        unsealed.Commit.ShouldBe(SqlUnitCommit.Committed);
        unsealed.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished, "committed is never reported as sealed");
        unsealed.Assigned.ShouldBeTrue();
        (await CounterAsync(db)).ShouldBe(counterBefore + 3, "Assigned and two Reserved: n = 3");
        store.Count(Boundary.Seal).ShouldBe(0);
        Guid attempt = (await AttemptsAsync(db)).ShouldHaveSingleItem();

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.CommittedSealed);

        SealReceipt seal = (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull();
        seal.Seal.Range.ShouldBe(new VersionRange(Activation, counterBefore + 1, 3));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
        await ShouldHoldTheCreateAsync(db, fixture, unsealed);

        RebuiltUnit rebuilt = RebuildFromStore(store, attempt, ledger);
        rebuilt.Claims.ShouldHaveSingleItem().Binding.LedgerKey.ShouldBe(fixture.LedgerKey);
        rebuilt.Assignments.ShouldBe([new Assignment(fixture.Key, CatalogShard, 1, 1)]);
        rebuilt.Assignments.ShouldBe([unsealed.Assignment!]);
        rebuilt.Pairs.ShouldBe([unsealed.Pair!]);
        rebuilt.CatalogVersions.Select(member => member.Version).ShouldBe([counterBefore + 1, counterBefore + 2, counterBefore + 3]);
        rebuilt.MinimumCatalogCounter.ShouldBe(counterBefore + 3);
    }

    // b (the create's test 8): the create's COMMIT reaches the server and only its reply is lost: Unknown and a 503. The
    // same create submitted again settles the attempt first, sealing it with its range, then replays: it writes no second
    // pair, no second assignment and consumes no second range.
    [Fact]
    public async Task ACreateWhoseCommitReplyIsLost_IsSettledWithItsRange_AndItsRetryReplays_WithNoSecondPairOrRange()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture(interactionKind: "create");
        long counterBefore = await CounterAsync(db);
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.AfterCommitReachesTheServer);
        SqlPlacementUnits cut = Units(db, store, cutter.Through(db.ConnectionString));

        ClaimRun lost = await CreateAsync(cut, Ledger(db, store, units: cut), fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)), cutter.Arm);
        await cutter.Cut.WaitAsync(Long, Ct);

        lost.Failure.ShouldBeOfType<PlacementUnavailableException>();
        lost.Commit.ShouldBe(SqlUnitCommit.Unknown);
        await ShouldHoldTheCreateAsync(db, fixture, lost);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(0, "the server committed; only its reply was lost");
        Guid attempt = (await AttemptsAsync(db)).ShouldHaveSingleItem();

        ClaimRun retry = await CreateAsync(Units(db, store), Ledger(db, store), fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)));

        retry.Bodies.ShouldBe(1, "settlement ran before any body, then only the restart's body ran");
        retry.Won.ShouldBe(false);
        retry.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await AttemptsAsync(db)).ShouldBe([attempt]);
        (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull().Seal.Range.ShouldBe(new VersionRange(Activation, counterBefore + 1, 3));
        (await CounterAsync(db)).ShouldBe(counterBefore + 3, "no second range");
        await ShouldHoldTheCreateAsync(db, fixture, lost);
    }

    // c: two creates of different resources under the same new placement key, at once. Their locks overlap on the key, so
    // they serialize: one claims the key's assignment (epoch 1, version 1) and writes its Assigned; the other, whether it
    // waits for the first's locks or finds its attempt unsettled and restarts after settling it, finds that assignment, a
    // decided loss, and reserves its pair under it. Both commit and seal, and their ranges are contiguous: 1 to 3 (Assigned
    // and two Reserved), then 4 and 5 (two Reserved).
    [Fact]
    public async Task TwoConcurrentCreatesUnderOneNewKey_OneAssignsIt_TheOtherCommitsUnderIt_WithContiguousVersions()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var first = new LedgerFixture(suffix: "c1", interactionKind: "create", key: SharedCreateKey);
        var second = new LedgerFixture(suffix: "c2", interactionKind: "create", key: SharedCreateKey);
        long counterBefore = await CounterAsync(db);

        ClaimRun[] runs = await Task.WhenAll(
            Task.Run(() => CreateAsync(units, ledger, first, CreateIntentFor(first, new Target(CatalogShard, 1, 1))), Ct),
            Task.Run(() => CreateAsync(units, ledger, second, CreateIntentFor(second, new Target(CatalogShard, 1, 1))), Ct));

        runs.ShouldAllBe(run => run.Failure == null && run.Outcome == PlacementUnitOutcome.CommittedAndSealed);
        runs.Count(run => run.Assigned).ShouldBe(1, "exactly one unit assigned the key");
        runs.ShouldAllBe(run => run.Assignment == new Assignment(first.Key, CatalogShard, 1, 1));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[Assignment];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[CreatePair];")).ShouldBe(2);
        (await CounterAsync(db)).ShouldBe(counterBefore + 5);
        VersionRange[] ranges = [.. (await Task.WhenAll((await AttemptsAsync(db)).Select(async attempt => (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull().Seal.Range)))
            .OrderBy(range => range.First)];
        ranges.ShouldBe([new VersionRange(Activation, counterBefore + 1, 3), new VersionRange(Activation, counterBefore + 4, 2)]);
    }

    // c, deterministically: the first create under a new key commits but its seal fails, so its attempt stays unsettled on
    // the key. The second create under the same key opens over that attempt, so the runner settles it and restarts before
    // any body runs. The witness: when the second's only body starts, the first's attempt already has its SQL seal row,
    // which nothing but that settlement wrote. The second then finds the first's assignment, a decided loss, commits under
    // it and seals, with versions 4 and 5 after the first's 1 to 3.
    [Fact]
    public async Task ASecondCreateUnderAKeyWhoseFirstCreateIsUnsettled_SettlesItAndRestarts_ThenCommitsUnderItsAssignment()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var first = new LedgerFixture(suffix: "d1", interactionKind: "create", key: SharedCreateKey);
        var second = new LedgerFixture(suffix: "d2", interactionKind: "create", key: SharedCreateKey);
        long counterBefore = await CounterAsync(db);
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);

        ClaimRun unsettled = await CreateAsync(units, ledger, first, CreateIntentFor(first, new Target(CatalogShard, 1, 1)));
        unsettled.Commit.ShouldBe(SqlUnitCommit.Committed);
        unsettled.Assigned.ShouldBeTrue();
        Guid firstAttempt = (await AttemptsAsync(db)).ShouldHaveSingleItem();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(0, "the first create's attempt is unsettled");
        bool? firstSealedAtBodyStart = null;

        ClaimRun restarted = await CreateAsync(
            units,
            ledger,
            second,
            CreateIntentFor(second, new Target(CatalogShard, 1, 1)),
            atBodyStart: async () => firstSealedAtBodyStart ??= await db.ScalarAsync<int>(
                "SELECT COUNT(*) FROM [unit].[Seal] WHERE [AttemptId] = @a;", new Microsoft.Data.SqlClient.SqlParameter("@a", firstAttempt)) == 1);

        firstSealedAtBodyStart.ShouldBe(true, "the runner settled the first create's attempt, then restarted, before the body ran");
        restarted.Bodies.ShouldBe(1, "the unit that found the unsettled attempt ran no body; only the restart's did");
        restarted.Failure.ShouldBeNull();
        restarted.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        restarted.Assigned.ShouldBeFalse("the key's assignment is the first create's");
        restarted.Assignment.ShouldBe(unsettled.Assignment);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[Assignment];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[CreatePair];")).ShouldBe(2);
        (await CounterAsync(db)).ShouldBe(counterBefore + 5);
        (await store.VerifySealAsync(firstAttempt, Ct)).ShouldNotBeNull().Seal.Range.ShouldBe(new VersionRange(Activation, counterBefore + 1, 3));
        Guid secondAttempt = (await AttemptsAsync(db)).Except([firstAttempt]).ShouldHaveSingleItem();
        (await store.VerifySealAsync(secondAttempt, Ct)).ShouldNotBeNull().Seal.Range.ShouldBe(new VersionRange(Activation, counterBefore + 4, 2));
    }

    // d: the same create submitted twice, the second after the first committed and sealed: it replays, adding no catalog
    // row, no ledger or unit row and no version.
    [Fact]
    public async Task TheSameCreateSubmittedTwice_Replays_AndAddsNoRowOrVersion()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var fixture = new LedgerFixture(interactionKind: "create");

        ClaimRun created = await CreateAsync(units, ledger, fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)));
        created.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        IReadOnlyList<string> rows = await RowCountsAsync(db);
        long counter = await CounterAsync(db);

        ClaimRun again = await CreateAsync(units, ledger, fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)));

        again.Won.ShouldBe(false);
        again.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await RowCountsAsync(db)).ShouldBe(rows, "no catalog, ledger or unit row is added");
        (await CounterAsync(db)).ShouldBe(counter, "no version is consumed");
        await ShouldHoldTheCreateAsync(db, fixture, created);
    }

    // e (the create's test 9): a failure between the attempt insert, which allocated the create's range, and COMMIT: the
    // COMMIT never reaches the server, which rolls everything back. No row is left and the counter is unchanged; a later
    // submission of the same create then commits and seals from the same first version.
    [Fact]
    public async Task ACreateThatFailsBetweenItsAttemptInsertAndCommit_LeavesNoRow_AndTheCounterUnchanged()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture(interactionKind: "create");
        IReadOnlyList<string> before = await RowCountsAsync(db);
        long counterBefore = await CounterAsync(db);
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.BeforeCommitReachesTheServer);
        SqlPlacementUnits cut = Units(db, store, cutter.Through(db.ConnectionString));

        ClaimRun lost = await CreateAsync(cut, Ledger(db, store, units: cut), fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)), cutter.Arm);
        await cutter.Cut.WaitAsync(Long, Ct);

        lost.Failure.ShouldBeOfType<PlacementUnavailableException>();
        lost.Commit.ShouldBe(SqlUnitCommit.Unknown);
        lost.AllocatedCatalogFirst.ShouldBe(counterBefore + 1, "the attempt insert allocated the range before COMMIT was sent");
        (await RowCountsAsync(db)).ShouldBe(before, "the server rolled back every row");
        (await CounterAsync(db)).ShouldBe(counterBefore, "the allocated range is not consumed");
        store.Count(Boundary.Manifest).ShouldBe(1);

        ClaimRun next = await CreateAsync(Units(db, store), Ledger(db, store), fixture, CreateIntentFor(fixture, new Target(CatalogShard, 1, 1)));

        next.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        next.AllocatedCatalogFirst.ShouldBe(counterBefore + 1);
        (await CounterAsync(db)).ShouldBe(counterBefore + 3);
    }

    // Creates as production does: one unit through the runner under the create's catalog and claim locks. The claim; when it
    // wins, the key's assignment (claimed at epoch 1, or the key's existing one, a decided loss) and the pair's reservation
    // at that assignment's epoch; then the commit with the ledger's drafts for the claim and the catalog's for its changes,
    // or with no evidence when the claim loses. Failures are captured with what the unit reported.
    private static async Task<ClaimRun> CreateAsync(
        SqlPlacementUnits units, SqlMutationLedger ledger, LedgerFixture fixture, LedgerIntent intent, Action? beforeCommit = null, Func<Task>? atBodyStart = null)
    {
        var run = new ClaimRun();
        SqlPlacementCatalog catalog = Catalog(units);
        QualifiedIdentity target = fixture.Identities[0];
        try
        {
            using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
            await units.RunAsync(CatalogLocks(fixture.Key, target, fixture.Sentinel).Union(ClaimLocks(intent)), async (unit, token) =>
            {
                run.Bodies++;
                if (atBodyStart is not null)
                {
                    await atBodyStart();
                }

                run.Won = await ledger.TryClaimAsync(intent, unit, allotment, token);
                if (run.Won == true)
                {
                    run.Assignment = await catalog.ClaimAsync(fixture.Key, CatalogShard, 0, unit, token);
                    run.Pair = await catalog.ReserveCreateAsync(
                        target, fixture.Sentinel, fixture.Key, run.Assignment.PlacementEpoch, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, token);
                }

                run.Assigned = unit.Changes.Any(change => change.Transition == EvidenceTransitions.Assigned);
                beforeCommit?.Invoke();
                try
                {
                    await unit.CommitAsync(
                        run.Won == true
                            ? [.. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger)]
                            : [],
                        token);
                }
                finally
                {
                    run.Commit = unit.Commit;
                    run.Outcome = unit.Outcome;
                    run.RefusedAt = unit.RefusedAt;
                    run.AllocatedCatalogFirst = unit.AllocatedCatalogFirst;
                }

                return 0;
            }, Ct);
        }
        catch (Exception failure) when (failure is PlacementUnavailableException or ArgumentException)
        {
            run.Failure = failure;
        }

        return run;
    }

    // SQL holds the create's catalog rows: exactly one assignment, the key's at the shard, epoch and version its claim
    // returned, one pair, and the target's and the sentinel's identities.
    private static async Task ShouldHoldTheCreateAsync(TestDatabase db, LedgerFixture fixture, ClaimRun run)
    {
        Assignment assignment = run.Assignment.ShouldNotBeNull();
        assignment.ShouldBe(new Assignment(fixture.Key, CatalogShard, 1, 1));
        (await db.ColumnAsync("SELECT CONCAT([ShardAlias], ':', [PlacementEpoch], ':', [Version]) FROM [placement].[Assignment];"))
            .ShouldBe([$"{CatalogShard.Value}:1:1"]);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[CreatePair];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[Identity];")).ShouldBe(2, "the target and its sentinel");
    }

    // RebuildUnit over the store's bytes alone: the stored manifest under the hash of its bytes, its seal and every member.
    private static RebuiltUnit RebuildFromStore(DurableEvidenceStore store, Guid attempt, SqlMutationLedger ledger)
    {
        byte[] manifestBytes = store.ManifestBytes(attempt).ShouldNotBeNull();
        var receipt = new ManifestReceipt(attempt, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)));
        EvidenceManifest manifest = EvidenceManifest.Decode(manifestBytes, receipt);
        StoredMember[] members = [.. manifest.Members.Select(member => new StoredMember(member.Receipt, store.RecordBytes(member.Receipt).ShouldNotBeNull()))];
        return ClaimEvidence.RebuildUnit(
            LedgerFixture.Federation, LedgerFixture.Keys, ledger.Sealing.Opener, manifestBytes, receipt, store.SealBytes(attempt).ShouldNotBeNull(), members);
    }
}
