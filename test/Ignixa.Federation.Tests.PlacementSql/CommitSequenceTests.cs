using System.Data;
using System.Diagnostics;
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
using Boundary = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Boundary;
using Fault = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Fault;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The A3.3a ledger-only commit sequence against a real SQL Server, with a durable evidence store fake: every fault
/// boundary (evidence, manifest, before COMMIT, COMMIT, seal, seal row) is never reported sealed unless it is, blocks
/// later units on the same keys until settled, and settles without duplicating anything.
/// </summary>
/// <remarks>
/// SQL Server behaviour on one container, not Azure SQL failover; the evidence store is a fake standing in for Blob
/// storage. The COMMIT cuts use <see cref="TdsCommitCutter"/>, a TCP relay, not a product seam.
/// </remarks>
public sealed partial class CommitSequenceTests(SqlServerContainer sql)
{
    private const string Runtime = "commit_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";
    private const string NoRows = "intent=0 attempt=0 receipt=0 head=0 membership=0 seal=0";
    // A claim locks three keys (ledger, identity, evidence head), so its attempt has three memberships.
    private const string SealedClaim = "intent=1 attempt=1 receipt=2 head=2 membership=4 seal=1";
    private const string UnsealedClaim = "intent=1 attempt=1 receipt=2 head=2 membership=4 seal=0";

    private static readonly Guid Activation = Guid.Parse("2b7e5c1a-9d4f-4a83-b6e2-0c5d8f1a3e97");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private static readonly TestReplayFactProtector Facts = new();
    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>(StringComparer.Ordinal);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static QualifiedIdentity Shared { get; } =
        new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("shared-identity"));

    // 1
    [Fact]
    public async Task ARecordAppendThatFailsBeforeTheWrite_Is503_RolledBack_AndARetrySeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        LedgerIntent intent = new LedgerFixture().Intent();
        store.FailNext(Boundary.Record, Fault.FailBeforeWrite);

        ClaimRun failed = await ClaimAsync(units, Ledger(db, store, units: units), intent);

        failed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        failed.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Record).ShouldBe(0);
        (await ClaimAsync(units, Ledger(db, store, units: units), intent)).Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 2
    [Fact]
    public async Task ARecordWhoseAppendResponseIsLost_Is503_RolledBack_ItsBytesStayNoncanonical_AndARetrySealsUnderANewAttempt()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        LedgerIntent intent = new LedgerFixture().Intent();
        store.FailNext(Boundary.Record, Fault.LoseResponse);

        ClaimRun failed = await ClaimAsync(units, Ledger(db, store, units: units), intent);

        failed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        failed.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Record).ShouldBe(1, "the ClaimFacts record is durable, but no attempt row refers to it");
        store.Count(Boundary.Manifest).ShouldBe(0);

        (await ClaimAsync(units, Ledger(db, store, units: units), intent)).Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        store.Count(Boundary.Record).ShouldBe(3, "the retry is a new attempt with its own two records");
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // 3
    [Fact]
    public async Task AManifestAppendThatFails_Is503_RolledBack_AndNothingIsInSql()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        store.FailNext(Boundary.Manifest, Fault.FailBeforeWrite);

        ClaimRun failed = await ClaimAsync(Units(db, store), Ledger(db, store), new LedgerFixture().Intent());

        failed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        failed.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // 4
    [Fact]
    public async Task AManifestWhoseAppendResponseIsLost_Is503_RolledBack_AndItsKeysAreNotBlocked()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        LedgerIntent intent = new LedgerFixture().Intent();
        store.FailNext(Boundary.Manifest, Fault.LoseResponse);

        ClaimRun failed = await ClaimAsync(units, Ledger(db, store, units: units), intent);

        failed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        failed.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Manifest).ShouldBe(1, "the manifest is durable, with no attempt row");

        ClaimRun next = await ClaimAsync(units, Ledger(db, store, units: units), intent);
        next.Bodies.ShouldBe(1, "no pending membership was committed, so nothing needs settling");
        next.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 5
    [Fact]
    public async Task CancellationAfterTheManifestAndBeforeCommit_Is503_NotACancellation_AndRolledBack()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store);
        LedgerIntent intent = new LedgerFixture().Intent();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        store.AfterAppend = boundary => boundary == Boundary.Manifest ? caller.CancelAsync() : Task.CompletedTask;

        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            await Should.ThrowAsync<PlacementUnavailableException>(
                () => unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), caller.Token));
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
            unit.RefusedAt.ShouldBe(SqlUnitStage.EvidenceAppend, "the cancellation is seen at the manifest read-back, before COMMIT");
        }

        store.Count(Boundary.Manifest).ShouldBe(1);
        (await RowsAsync(db)).ShouldBe(NoRows);
    }

    // 6
    [Fact]
    public async Task AGenesisHeadInsertedUnderTheUnit_FailsItsHeadInsert_Is503_AndRolledBack()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        byte[] chain = Convert.FromHexString(LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Ledger, LedgerFrame(fixture))));
        Guid intruder = Guid.NewGuid();
        store.BeforeAppend = async boundary =>
        {
            if (boundary == Boundary.Manifest)
            {
                await InsertHeadAsync(db, intruder, chain);
            }
        };

        ClaimRun failed = await ClaimAsync(Units(db, store), Ledger(db, store), fixture.Intent());

        failed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        failed.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<Guid>("SELECT [AttemptId] FROM [unit].[ChainHead];")).ShouldBe(intruder, "the stale head is left as it was");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(1, "only the intruder's attempt");
    }

    // 7
    [Fact]
    public async Task AnAdvanceWhoseHeadMovedUnderTheUnit_FailsItsCompareAndSet_Is503_AndRolledBack()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        store.BeforeAppend = async boundary =>
        {
            if (boundary == Boundary.Manifest)
            {
                await db.ExecuteAsync("UPDATE [unit].[ChainHead] SET [ContentHash] = @hash;", Binary("@hash", 0x22));
            }
        };

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => AppendSyntheticAsync(units, locks, headLock, target, recordKey, (2, EvidenceTransitions.Dispatched)));

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Receipt];")).ShouldBe(1);
        (await db.ScalarAsync<string>("SELECT CONCAT([Sequence], ':', CONVERT(varchar(64), [ContentHash], 2)) FROM [unit].[ChainHead];"))
            .ShouldBe("1:" + new string('2', 64), "the compare-and-set wrote nothing");
    }

    // 8
    [Fact]
    public async Task ACommitWhoseReplyIsLost_IsUnknown_And503_ThenTheNextUnitSettlesIt_AndLoses()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.AfterCommitReachesTheServer);

        ClaimRun lost = await ClaimAsync(Units(db, store, cutter.Through(db.ConnectionString)), Ledger(db, store, units: Units(db, store, cutter.Through(db.ConnectionString))), fixture.Intent(), cutter.Arm);
        await cutter.Cut.WaitAsync(Long, Ct);

        lost.Failure.ShouldBeOfType<PlacementUnavailableException>();
        lost.Bodies.ShouldBe(1);
        lost.Commit.ShouldBe(SqlUnitCommit.Unknown);
        lost.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        (await RowsAsync(db)).ShouldBe(UnsealedClaim, "the server committed; only its reply was lost");

        ClaimRun next = await ClaimAsync(Units(db, store), Ledger(db, store), IntentFor(fixture, fixture.Identities));
        next.Bodies.ShouldBe(1, "settlement ran before any body, then only the restart's body ran");
        next.Won.ShouldBe(false);
        next.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await RowsAsync(db)).ShouldBe(SealedClaim);
        store.Count(Boundary.Seal).ShouldBe(1);
    }

    // 9
    [Fact]
    public async Task ACommitThatNeverReachesTheServer_IsUnknown_And503_AndALaterClaimSeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.BeforeCommitReachesTheServer);

        ClaimRun lost = await ClaimAsync(Units(db, store, cutter.Through(db.ConnectionString)), Ledger(db, store, units: Units(db, store, cutter.Through(db.ConnectionString))), fixture.Intent(), cutter.Arm);
        await cutter.Cut.WaitAsync(Long, Ct);

        lost.Failure.ShouldBeOfType<PlacementUnavailableException>();
        lost.Commit.ShouldBe(SqlUnitCommit.Unknown);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Manifest).ShouldBe(1);

        ClaimRun next = await ClaimAsync(Units(db, store), Ledger(db, store), fixture.Intent());
        next.Bodies.ShouldBe(1);
        next.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 10
    [Fact]
    public async Task ASealWriteThatFails_LeavesTheAttemptCommittedButNotSealed_And503_UntilTheNextUnitSettlesIt()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        SqlPlacementUnits units = Units(db, store);
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);

        ClaimRun unsealed = await ClaimAsync(units, Ledger(db, store, units: units), fixture.Intent());

        unsealed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        unsealed.Commit.ShouldBe(SqlUnitCommit.Committed);
        unsealed.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished, "committed is never reported as sealed");
        (await RowsAsync(db)).ShouldBe(UnsealedClaim);
        store.Count(Boundary.Seal).ShouldBe(0);

        ClaimRun next = await ClaimAsync(units, Ledger(db, store, units: units), IntentFor(fixture, fixture.Identities));
        next.Bodies.ShouldBe(1, "settlement ran before any body");
        next.Won.ShouldBe(false);
        next.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // 11
    [Fact]
    public async Task ASealWhoseAppendResponseIsLost_IsAdoptedByTheNextSettlement_WithItsOriginalBytes_NotWrittenTwice()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        SqlPlacementUnits units = Units(db, store);
        store.FailNext(Boundary.Seal, Fault.LoseResponse);

        ClaimRun unsealed = await ClaimAsync(units, Ledger(db, store, units: units), fixture.Intent());

        unsealed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        unsealed.Commit.ShouldBe(SqlUnitCommit.Committed);
        store.Count(Boundary.Seal).ShouldBe(1, "the seal is durable; only its response was lost");
        (await RowsAsync(db)).ShouldBe(UnsealedClaim);
        Guid attempt = (await AttemptsAsync(db)).Single();
        SealReceipt original = (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull();
        byte[] originalBytes = store.SealBytes(attempt).ShouldNotBeNull();

        ClaimRun next = await ClaimAsync(units, Ledger(db, store, units: units), IntentFor(fixture, fixture.Identities));

        next.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        store.Writes(Boundary.Seal).ShouldBe(1, "settlement adopted the durable seal; it wrote no seal");
        store.SealBytes(attempt).ShouldBe(originalBytes);
        (await store.VerifySealAsync(attempt, Ct)).ShouldBe(original);
        (await SealRowAsync(db, attempt)).ShouldBe(original.ContentHash);
    }

    // 12
    [Fact]
    public async Task ASealRowInsertThatIsRefused_Is503_TheSealStaysDurable_AndTheNextSettlementAdoptsIt()
    {
        await using TestDatabase db = await ActivatedAsync(contained: true);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[unit].[Seal] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        SqlPlacementUnits units = Units(db, store, runtime);

        ClaimRun unsealed = await ClaimAsync(units, Ledger(db, store, runtime), fixture.Intent());

        unsealed.Failure.ShouldBeOfType<PlacementUnavailableException>();
        unsealed.Commit.ShouldBe(SqlUnitCommit.Committed);
        store.Count(Boundary.Seal).ShouldBe(1);
        (await RowsAsync(db)).ShouldBe(UnsealedClaim);

        await db.ExecuteAsync($"GRANT INSERT ON OBJECT::[unit].[Seal] TO [{Runtime}];");
        ClaimRun next = await ClaimAsync(units, Ledger(db, store, runtime), IntentFor(fixture, fixture.Identities));

        next.Bodies.ShouldBe(1, "settlement ran before any body");
        next.Outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        store.Count(Boundary.Seal).ShouldBe(1);
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // 13
    [Fact]
    public async Task ASealRowNamingAnotherSealHash_IsUncertain_AndTheRowIsLeftAlone()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Guid attempt = await CommitUnsealedAsync(db, units, store, new LedgerFixture());
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) SELECT [AttemptId], [ManifestContentHash], @hash FROM [unit].[Attempt] WHERE [AttemptId] = @a;",
            new SqlParameter("@a", attempt), Binary("@hash", 0xab));

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        (await SealRowAsync(db, attempt)).ShouldBe(string.Concat(Enumerable.Repeat("ab", 32)));
    }

    // 14: write-placement.md#single-attempt-settlement proves rollback only from absence on the intact primary after the
    // original transaction ended. A3.3a has no intact-primary signal (it arrives in A3.4), so a missing attempt row is
    // Uncertain here. That is this slice's limit, not the contract.
    [Fact]
    public async Task ADurableManifestWithNoAttemptRow_IsUncertain_BecauseA33aCannotProveTheIntactPrimary()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        store.FailNext(Boundary.Manifest, Fault.LoseResponse);
        (await ClaimAsync(units, Ledger(db, store, units: units), new LedgerFixture().Intent())).Commit.ShouldBe(SqlUnitCommit.RolledBack);
        Guid attempt = store.ManifestAttempts().Single();

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        (await RowsAsync(db)).ShouldBe(NoRows);
    }

    // 15
    [Fact]
    public async Task AnAttemptWithNoDurableManifest_IsUncertain()
    {
        await using TestDatabase db = await ActivatedAsync();

        (await Units(db, new DurableEvidenceStore()).Settler.SettleAsync(Guid.NewGuid(), Ct)).ShouldBe(AttemptOutcome.Uncertain);
    }

    // 16
    [Fact]
    public async Task AUnitOverAKeyWithAnUnsettledAttempt_RefusesEveryOperation_AndItsCommit_BeforeCommitStarts()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        var fixture = new LedgerFixture();
        Guid attempt = await CommitUnsealedAsync(db, units, store, fixture);
        LedgerIntent retry = IntentFor(fixture, fixture.Identities);
        SqlMutationLedger ledger = Ledger(db, store);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(retry), Ct))
        {
            (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => ledger.TryClaimAsync(retry, unit, allotment, Ct)))
                .PredecessorAttemptId.ShouldBe(attempt);
            Should.Throw<PlacementSettlementRequiredException>(() => ((ISqlUnitContext)unit).Connection);
            await Should.ThrowAsync<PlacementSettlementRequiredException>(() => unit.CommitAsync([], Ct));
            unit.CommitStarted.ShouldBeFalse();
        }

        (await RowsAsync(db)).ShouldBe(UnsealedClaim);
    }

    public static TheoryData<string> ReservedPairOwners => ["no claim", "the winning claim's owner", "another claim's owner"];

    // A3.3c-1 (Addendum 9 R3), through the real catalog: a reservation records its pair in the unit before it writes, so
    // the freeze-time match sees it. An update claim binds no sentinel and owes no pair, so a reserved pair is unmatched
    // whatever its owner: with no claim, beside a winning update claim whose owner it carries, or beside one with another
    // claim's owner. The unit is refused at the match (CreatePairsMatched false), before the catalog refusal (R2) is
    // reached. A create claim's own pair, which does match, is below.
    [Theory]
    [MemberData(nameof(ReservedPairOwners))]
    public async Task AReservationThroughTheCatalog_WithNoCreateClaimToMatch_IsRefusedAtFreeze(string owner)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        SqlPlacementCatalog catalog = Catalog(units);
        var fixture = new LedgerFixture();
        LedgerIntent intent = IntentFor(fixture, fixture.Identities);
        ReservationOwner reservationOwner = ReservationOwners.OfLedgerEntry(
            owner == "another claim's owner" ? new LedgerFixture("2").LedgerKey : fixture.LedgerKey);
        PlacementLockSet locks = owner == "no claim" ? CatalogLocks() : CatalogLocks().Union(ClaimLocks(intent));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            if (owner != "no claim")
            {
                (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            }

            await catalog.ClaimAsync(CatalogKey, CatalogShard, 0, unit, Ct);
            await catalog.ReserveCreateAsync(CatalogTarget, CatalogSentinel, CatalogKey, 1, reservationOwner, unit, Ct);

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync([], Ct));
            unit.CatalogRowsVerified.ShouldBe(true, "A3.3c-2b: the untampered rows read back as recorded, before the match");
            unit.CreatePairsMatched.ShouldBe(false, "the reserved pair has no create entry to match");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
            unit.AllocatedCatalogFirst.ShouldBeNull("refused before the attempt insert");
            unit.RefusedAt.ShouldBe(SqlUnitStage.PairMatch, "the match, not R2");
        }

        // A3.3c-2a: the match runs at freeze, before any append, so this refusal still appends nothing: unlike R2, which
        // now runs after the appends, it leaves no orphan evidence. No SQL row, and the counter is unchanged.
        (await RowsAsync(db)).ShouldBe(NoRows, "as before the unit");
        store.Count(Boundary.Record).ShouldBe(0);
        store.Count(Boundary.Manifest).ShouldBe(0);
        (await CounterAsync(db)).ShouldBe(0, "as before the unit");
    }

    // A test-owned AFTER trigger alters a stored catalog row after its write, while the write's OUTPUT still reports the
    // keys it expects, so the catalog's own write check passes. Each is a value only the stored row can show.
    private const string OtherOwner = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    public static TheoryData<string> CatalogTampers =>
        ["assignment version", "identity owner", "identity epoch", "pair index", "pair owner", "identity state"];

    // A3.3c-2b: at freeze, before the pair match and before any append, the unit reads back every catalog row it wrote and
    // requires each to be exactly as the catalog recorded it. A row a trigger altered under the unit's K is refused there:
    // 503, rolled back, CatalogRowsVerified false, the match never reached, and nothing appended.
    [Theory]
    [MemberData(nameof(CatalogTampers))]
    public async Task ACatalogRowATriggerAlters_WhileItsOutputReportsTheKeys_IsRefusedAtTheReadBack(string tamper)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        if (tamper == "identity state")
        {
            await SeedCommittedIdentityAsync(db, committed);
        }

        string quarantined = ((byte)IdentityState.Quarantined).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await db.ExecuteAsync(tamper switch
        {
            "assignment version" =>
                "CREATE TRIGGER [placement].[TamperAssignment] ON [placement].[Assignment] AFTER INSERT AS BEGIN SET NOCOUNT ON; "
                + "UPDATE a SET [Version] = a.[Version] + 1 FROM [placement].[Assignment] a JOIN inserted n ON n.[PlacementKeyId] = a.[PlacementKeyId]; END;",
            "identity owner" =>
                "CREATE TRIGGER [placement].[TamperIdentity] ON [placement].[Identity] AFTER INSERT AS BEGIN SET NOCOUNT ON; "
                + $"UPDATE i SET [ReservationOwner] = {OtherOwner} FROM [placement].[Identity] i JOIN inserted n ON n.[IdentityKeyId] = i.[IdentityKeyId]; END;",
            "identity epoch" =>
                "CREATE TRIGGER [placement].[TamperIdentity] ON [placement].[Identity] AFTER INSERT AS BEGIN SET NOCOUNT ON; "
                + "UPDATE i SET [PlacementEpoch] = i.[PlacementEpoch] + 1 FROM [placement].[Identity] i JOIN inserted n ON n.[IdentityKeyId] = i.[IdentityKeyId]; END;",
            "pair index" =>
                "CREATE TRIGGER [placement].[TamperPair] ON [placement].[CreatePair] AFTER INSERT AS BEGIN SET NOCOUNT ON; "
                + "UPDATE p SET [TargetKeyId] = p.[SentinelKeyId], [SentinelKeyId] = p.[TargetKeyId] FROM [placement].[CreatePair] p JOIN inserted n ON n.[TargetKeyId] = p.[TargetKeyId]; END;",
            "pair owner" =>
                "CREATE TRIGGER [placement].[TamperPair] ON [placement].[CreatePair] AFTER INSERT AS BEGIN SET NOCOUNT ON; "
                + $"UPDATE p SET [ExpectedOwner] = {OtherOwner} FROM [placement].[CreatePair] p JOIN inserted n ON n.[TargetKeyId] = p.[TargetKeyId]; END;",
            _ =>
                "CREATE TRIGGER [placement].[TamperState] ON [placement].[Identity] AFTER UPDATE AS BEGIN SET NOCOUNT ON; "
                + $"UPDATE i SET [State] = {quarantined} FROM [placement].[Identity] i JOIN inserted n ON n.[IdentityKeyId] = i.[IdentityKeyId]; END;",
        });
        (int Attempts, int Assignments, string States) before = await CatalogRowsAsync(db);
        long counterBefore = await CounterAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct))
        {
            if (tamper == "identity state")
            {
                await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct);
            }
            else
            {
                await catalog.ClaimAsync(CatalogKey, CatalogShard, 0, unit, Ct);
                await catalog.ReserveCreateAsync(CatalogTarget, CatalogSentinel, CatalogKey, 1, ReservationOwner.Parse(new string('a', 64)), unit, Ct);
            }

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.CatalogRowsVerified.ShouldBe(false, tamper);
            unit.RefusedAt.ShouldBe(SqlUnitStage.CatalogReadBack, "the read-back, before the match and R2");
            unit.CreatePairsMatched.ShouldBeNull("the match is never reached");
            unit.AllocatedCatalogFirst.ShouldBeNull("refused before the attempt insert");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        store.Count(Boundary.Record).ShouldBe(0, "the read-back runs before any append");
        store.Count(Boundary.Manifest).ShouldBe(0);
        (await CatalogRowsAsync(db)).ShouldBe(before, "every catalog write rolled back");
        (await CounterAsync(db)).ShouldBe(counterBefore);
    }

    // A3.3c-2b, Q6: a unit that reserves an identity and then transitions the same identity is refused. The read-back
    // checks each row against the one write that produced it, so a row written twice in one unit cannot be verified and is
    // refused at freeze; but the catalog refuses first, at the transition: the reserved identity's chain has no committed
    // head until its unit commits, and a transition must follow one. The transition is a 503 that dooms the unit, whose
    // commit is then refused as unusable; nothing is appended or kept.
    [Fact]
    public async Task ReservingAnIdentity_ThenTransitioningIt_InOneUnit_IsRefused()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        (int Attempts, int Assignments, string States) before = await CatalogRowsAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct))
        {
            await catalog.ClaimAsync(CatalogKey, CatalogShard, 0, unit, Ct);
            ReservedCreate reserved = await catalog.ReserveCreateAsync(CatalogTarget, CatalogSentinel, CatalogKey, 1, ReservationOwner.Parse(new string('a', 64)), unit, Ct);

            await Should.ThrowAsync<PlacementUnavailableException>(() => catalog.TransitionAsync(reserved.Target, IdentityState.Committed, unit, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.CommitStarted.ShouldBeFalse("the doomed unit never freezes");
        }

        store.Count(Boundary.Record).ShouldBe(0);
        store.Count(Boundary.Manifest).ShouldBe(0);
        (await CatalogRowsAsync(db)).ShouldBe(before, "the doomed unit rolled back");
    }

    // A3.3c-2b: the read-back must seek each key, never scan. A second connection holds an uncommitted, unrelated row in
    // each catalog table. A unit reading back 400 keys (100 assignments, 200 identities, 100 pairs) against those nearly
    // empty tables (where an unhinted plan favours a scan) must finish within a short command timeout: a scan would ask for
    // a shared lock on the other transaction's row and wait, which shows up as a timeout. Nothing is stored under the keys,
    // so the comparison is false; this test measures the read's access path, not the comparison. Observed red in CI
    // without FORCESEEK (run 52283724541: an execution timeout in the read-back after 8.8 s): the unhinted plan scans and
    // blocks. (The commit that added this test said 500 keys; it binds 400.)
    [Fact]
    public async Task TheReadBack_OfManyKeys_SeeksPastAnotherTransactionsUncommittedRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        ReservationOwner owner = ReservationOwner.Parse(new string('a', 64));
        static string Id(int n) => n.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
        CatalogWrite[] writes =
        [
            .. Enumerable.Range(1, 100).Select(i => CatalogWrite.Claim(
                new Assignment(PlacementKey.CreatePartition(PlacementScope.Parse("seek" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))), CatalogShard, 1, 1),
                Id(i))),
            .. Enumerable.Range(1, 100).Select(i => CatalogWrite.Reserve(
                CreateEvidence.Pair(
                    new QualifiedIdentity(CatalogShard, ResourceType.Parse("Patient"), ResourceId.Parse("seek-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    SentinelId.New(),
                    CatalogKey,
                    1,
                    owner),
                new CreateKeyIds(Id(1000 + i), Id(2000 + i), Id(3000 + i)))),
        ];

        await using var blocker = new SqlConnection(db.ConnectionString);
        await blocker.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await blocker.BeginTransactionAsync(Ct);
        await using (var hold = new SqlCommand(
            """
            INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@a, 0x01, 'k7q2', 1, 1);
            INSERT INTO [placement].[Identity] ([IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner])
            VALUES (@t, 'k7q2', 'Patient', 'blocker-target', @a, 1, 1, @o), (@s, 'k7q2', 'Patient', 'blocker-other', @a, 1, 1, @o);
            INSERT INTO [placement].[CreatePair] ([TargetKeyId], [SentinelKeyId], [ExpectedOwner]) VALUES (@t, @s, @o);
            """,
            blocker,
            holding))
        {
            hold.Parameters.Add(new SqlParameter("@a", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0xf1, 32).ToArray() });
            hold.Parameters.Add(new SqlParameter("@t", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0xf2, 32).ToArray() });
            hold.Parameters.Add(new SqlParameter("@s", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0xf3, 32).ToArray() });
            hold.Parameters.Add(new SqlParameter("@o", SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0xbb, 32).ToArray() });
            await hold.ExecuteNonQueryAsync(Ct);
        }

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct))
        {
            ISqlUnitContext context = unit;
            var timer = Stopwatch.StartNew();
            bool matched = await CatalogReadBack.VerifyAsync(context.Connection, context.Transaction, commandTimeoutSeconds: 5, writes, [], Ct);
            timer.Stop();

            matched.ShouldBeFalse("nothing is stored under the keys; the read itself is what is tested");
            timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "a seek does not scan the other transaction's unrelated rows");
        }

        await holding.RollbackAsync(Ct);
    }

    // #171 (Copilot): the catalog commit refusal refuses a unit that registered an effective change, not only one with a
    // catalog member. A valid ledger-only claim (no Placement member, n = 0, so no range is allocated) plus an effective
    // change registered through the unit passes every earlier step, the freeze guard included (it has evidence), and is
    // refused in that slot alone, by the per-kind rule since A3.3c-2c-2 (an effective change no placement draft matches):
    // every SQL write rolls back (the rows as before the unit), the counter is unchanged, and the claim's two records and
    // its manifest stay in the store as orphans.
    [Fact]
    public async Task ALedgerOnlyClaim_WithARegisteredEffectiveChange_IsRefusedAtTheCatalogCommitRefusal()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var fixture = new LedgerFixture();
        LedgerIntent intent = IntentFor(fixture, fixture.Identities);
        string rowsBefore = await RowsAsync(db);
        long counterBefore = await CounterAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            unit.RecordEffectiveChange();

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.CatalogCommitRefusal, "on the registered effective change alone");
            unit.AllocatedCatalogFirst.ShouldBeNull("a ledger-only manifest allocates no range");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        (await RowsAsync(db)).ShouldBe(rowsBefore, "every SQL write rolled back");
        (await CounterAsync(db)).ShouldBe(counterBefore);
        store.Count(Boundary.Record).ShouldBe(2, "the claim's orphan ClaimFacts and Claimed records");
        store.Count(Boundary.Manifest).ShouldBe(1, "the orphan manifest");
    }

    public static TheoryData<string> CatalogChangeKinds =>
        ["an assignment claim", "an identity transition", "a create reservation", "an effective change with no evidence"];

    // A3.3c-2a (parent Q2), A3.3c-2c-2: none of these catalog changes commits, whatever its kind; each is refused with no SQL row
    // left and no catalog version consumed. An identity transition passes the freeze-time checks, appends its evidence,
    // inserts its attempt with its range allocated (version 1) and is refused by the per-kind rule (a placement member
    // after genesis, in R2's slot, RefusedAt = CatalogCommitRefusal) just before COMMIT: the rollback undoes
    // the attempt, the catalog row and the counter, and the appended records and manifest stay in the store as orphans,
    // noncanonical because no attempt row refers to them. A standalone assignment claim is refused at freeze since
    // A3.3c-2c-1, by the placement coverage (no pair the unit owes places by its key), before any append and with no range.
    // A create reservation with no create claim beside it is refused earlier, at the match (no claim in the unit names its
    // pair; a create claim with its reservation commits, below), and an effective change registered with no evidence by
    // the freeze guard; none of these appends anything.
    [Theory]
    [MemberData(nameof(CatalogChangeKinds))]
    public async Task ACatalogChange_IsRefused_LeavesNoRow_AndConsumesNoVersion(string kind)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        if (kind == "an identity transition")
        {
            await SeedCommittedIdentityAsync(db, committed);
        }

        (int Attempts, int Assignments, string States) before = await CatalogRowsAsync(db);
        long counterBefore = await CounterAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct))
        {
            switch (kind)
            {
                case "an assignment claim":
                    await catalog.ClaimAsync(CatalogKey, CatalogShard, 0, unit, Ct);
                    break;
                case "an identity transition":
                    await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct);
                    break;
                case "a create reservation":
                    await catalog.ClaimAsync(CatalogKey, CatalogShard, 0, unit, Ct);
                    await catalog.ReserveCreateAsync(CatalogTarget, CatalogSentinel, CatalogKey, 1, ReservationOwner.Parse(new string('a', 64)), unit, Ct);
                    break;
                default:
                    unit.RecordEffectiveChange();
                    break;
            }

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
            bool reachesR2 = kind is "an identity transition";
            unit.RefusedAt.ShouldBe(kind switch
            {
                "an assignment claim" => SqlUnitStage.PlacementCoverage,
                "a create reservation" => SqlUnitStage.PairMatch,
                "an effective change with no evidence" => SqlUnitStage.EffectiveChangeWithoutEvidence,
                _ => SqlUnitStage.CatalogCommitRefusal,
            });
            unit.CatalogRowsVerified.ShouldBe(true, "every row the unit wrote reads back as recorded");
            unit.AllocatedCatalogFirst.ShouldBe(reachesR2 ? 1L : null, "a unit that reaches R2 allocated version 1 first");
            store.Count(Boundary.Record).ShouldBe(reachesR2 ? unit.Changes.Count : 0, "the orphan records R2 leaves behind");
            store.Count(Boundary.Manifest).ShouldBe(reachesR2 ? 1 : 0, "a refusal at freeze appends no manifest");
        }

        (await CatalogRowsAsync(db)).ShouldBe(before);
        (await CounterAsync(db)).ShouldBe(counterBefore);
    }

    // #164: the ledger claims a single standalone create, whose claim facts name the pair its unit must reserve. With no
    // reservation the unit has no catalog change, so R2 has nothing to refuse: the freeze-time match is what refuses it,
    // before any evidence is appended, and the rollback leaves no row in any table.
    [Fact]
    public async Task ASingleCreateClaim_WithNoReservation_IsRefusedAtFreeze_AndLeavesNoRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        LedgerIntent intent = CreateIntentFor(new LedgerFixture(interactionKind: "create"), new Target(CatalogShard, 1, 1));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        IReadOnlyList<string> before = await RowCountsAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), Ct));
            unit.CatalogRowsVerified.ShouldBe(true, "no catalog row was written");
            unit.RefusedAt.ShouldBe(SqlUnitStage.PairMatch, "the match, at freeze");
            unit.AllocatedCatalogFirst.ShouldBeNull("refused before the attempt insert");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        (await RowsAsync(db)).ShouldBe(NoRows);
        (await RowCountsAsync(db)).ShouldBe(before, "the rollback leaves no row in any table");
        store.Count(Boundary.Record).ShouldBe(0, "the match runs before any append");
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // #164, A3.3c-2c-2: a complete standalone create commits and seals. The claim beside the reservation of exactly its
    // pair (its target, sentinel, key, the key's epoch and its ledger key's owner) passes the freeze-time match; with the
    // ledger's drafts and the catalog's, in the order the unit registered its changes, it passes the draft match, appends
    // every record and the manifest, inserts its attempt with its catalog range allocated (versions 1 to 3), passes the
    // per-kind rule (each placement member a genesis Assigned or Reserved, matched one to one by an effective change),
    // commits, and settles its own attempt with that range: the catalog rows, the counter advanced by 3, and a seal.
    [Fact]
    public async Task ASingleCreateClaim_WithItsMatchingReservation_CommitsAndSeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        SqlPlacementCatalog catalog = Catalog(units);
        var fixture = new LedgerFixture(interactionKind: "create");
        QualifiedIdentity target = fixture.Identities[0];

        // The key's first assignment is at epoch 1, so the claim pins epoch 1.
        LedgerIntent intent = CreateIntentFor(fixture, new Target(CatalogShard, 1, 1));
        PlacementLockSet locks = CatalogLocks(fixture.Key, target, fixture.Sentinel).Union(ClaimLocks(intent));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        IReadOnlyList<string> before = await RowCountsAsync(db);
        (int Attempts, int Assignments, string States) catalogBefore = await CatalogRowsAsync(db);
        long counterBefore = await CounterAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            await catalog.ClaimAsync(fixture.Key, CatalogShard, 0, unit, Ct);
            await catalog.ReserveCreateAsync(target, fixture.Sentinel, fixture.Key, 1, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, Ct);
            unit.Changes.Select(change => (change.Stream, change.Transition)).ShouldBe(
            [
                (EvidenceStream.Ledger, EvidenceTransitions.ClaimFacts),
                (EvidenceStream.Ledger, EvidenceTransitions.Claimed),
                (EvidenceStream.Placement, EvidenceTransitions.Assigned),
                (EvidenceStream.Placement, EvidenceTransitions.Reserved),
                (EvidenceStream.Placement, EvidenceTransitions.Reserved),
            ]);

            // The ledger's drafts for its claim, then the catalog's for its changes, as a provider builds each from its own.
            EvidenceDraft[] drafts =
            [
                .. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow),
                .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger),
            ];

            await unit.CommitAsync(drafts, Ct);
            unit.CatalogRowsVerified.ShouldBe(true, "the assignment and the pair's rows read back as recorded");
            unit.RefusedAt.ShouldBeNull();
            unit.AllocatedCatalogFirst.ShouldBe(counterBefore + 1, "the attempt insert allocated the unit's range from version 1");
            unit.Commit.ShouldBe(SqlUnitCommit.Committed);
            unit.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        }

        (await RowCountsAsync(db)).ShouldNotBe(before);
        (int Attempts, int Assignments, string States) catalogAfter = await CatalogRowsAsync(db);
        catalogAfter.Attempts.ShouldBe(catalogBefore.Attempts + 1);
        catalogAfter.Assignments.ShouldBe(catalogBefore.Assignments + 1);
        catalogAfter.States.Split(',').Length.ShouldBe(2, "the target and its sentinel");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[CreatePair];")).ShouldBe(1);
        (await CounterAsync(db)).ShouldBe(counterBefore + 3, "Assigned and two Reserved: n = 3");
        store.Count(Boundary.Record).ShouldBe(5, "the ClaimFacts, Claimed, Assigned and two Reserved records");
        store.Count(Boundary.Manifest).ShouldBe(1);
        store.Count(Boundary.Seal).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);

        // The range size n is derived from the manifest: its Placement-stream members, Assigned and both Reserved.
        Guid attempt = store.ManifestAttempts().ShouldHaveSingleItem();
        (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull().Seal.Range.ShouldBe(new VersionRange(Activation, counterBefore + 1, 3));
        (EvidenceManifest manifest, _) = (await store.GetManifestAsync(attempt, Ct)).ShouldNotBeNull();
        manifest.Members.Count(member => member.Receipt.Chain.StartsWith("ledger/", StringComparison.Ordinal))
            .ShouldBe(2, "ClaimFacts and Claimed");
        manifest.Members.Count(member => member.Receipt.Chain.StartsWith("placement/", StringComparison.Ordinal))
            .ShouldBe(3, "Assigned and two Reserved");
        manifest.CatalogMutations.Count.ShouldBe(3, "n = 3: Assigned, Reserved, Reserved");
        manifest.CatalogMutations.ShouldAllBe(receipt => receipt.Chain.StartsWith("placement/", StringComparison.Ordinal));
    }

    // A3.3c-2c-1: the freeze's placement coverage derives record keys with the units' protector, under F and K (#159). A
    // protector that fails there (disposed, or a remote one) is a store failure like any other at freeze: the unit rolls
    // back with the payload-free 503 at the PlacementCoverage stage, before any append, and nothing of the protector's
    // failure reaches the caller. The protector here fails only once freeze starts, so the claim and the catalog writes
    // (which derive with their own protector) run as usual first.
    [Fact]
    public async Task AProtectorThatFailsAtFreeze_IsAPayloadFree503AtThePlacementCoverage_AndLeavesNothing()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var failing = new FailingProtector(LedgerFixture.Keys);
        var units = new SqlPlacementUnits(db.ConnectionString, db.Name, Activation, failing, Long, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        SqlPlacementCatalog catalog = Catalog(units);
        var fixture = new LedgerFixture(interactionKind: "create");
        QualifiedIdentity target = fixture.Identities[0];
        LedgerIntent intent = CreateIntentFor(fixture, new Target(CatalogShard, 1, 1));
        PlacementLockSet locks = CatalogLocks(fixture.Key, target, fixture.Sentinel).Union(ClaimLocks(intent));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        IReadOnlyList<string> before = await RowCountsAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            await catalog.ClaimAsync(fixture.Key, CatalogShard, 0, unit, Ct);
            await catalog.ReserveCreateAsync(target, fixture.Sentinel, fixture.Key, 1, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, Ct);
            EvidenceDraft[] drafts =
            [
                .. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow),
                .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger),
            ];
            failing.Fail = true;

            PlacementUnavailableException refusal = await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(drafts, Ct));
            refusal.InnerException.ShouldBeNull("nothing of the protector's failure reaches the caller");
            refusal.Message.ShouldNotContain(FailingProtector.Detail);
            refusal.ToString().ShouldNotContain(FailingProtector.Detail);
            unit.CreatePairsMatched.ShouldBe(true, "the match runs first and passes");
            unit.RefusedAt.ShouldBe(SqlUnitStage.PlacementCoverage);
            unit.AllocatedCatalogFirst.ShouldBeNull("refused before the attempt insert");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        (await RowCountsAsync(db)).ShouldBe(before, "every SQL write rolled back");
        store.Count(Boundary.Record).ShouldBe(0, "refused before any append");
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // A3.3c-2c-1, A3.3c-2c-2: a standalone create under an existing assignment, at epoch 2. Its claim pins epoch 2, the
    // reservation pins the same and reads epoch 2 under the unit's locks, and the unit writes no Assigned. It passes the
    // pair match and the placement coverage (a key with no Assigned, one common shard and epoch), appends its evidence,
    // allocates n = 2 (its two Reserved), passes the per-kind rule, commits and seals.
    [Fact]
    public async Task ACreateUnderAnExistingAssignment_PinningItsEpoch_CommitsAndSeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        SqlPlacementCatalog catalog = Catalog(units);
        var fixture = new LedgerFixture(interactionKind: "create");
        QualifiedIdentity target = fixture.Identities[0];
        await db.ExecuteAsync(
            "INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@id, @key, @alias, 2, 3);",
            new SqlParameter("@id", Convert.FromHexString(CreateEvidence.PlacementKeyId(LedgerFixture.Keys, fixture.Key))),
            new SqlParameter("@key", Convert.FromHexString(fixture.Key.Value)),
            new SqlParameter("@alias", CatalogShard.Value));
        LedgerIntent intent = CreateIntentFor(fixture, new Target(CatalogShard, 1, 2));
        PlacementLockSet locks = CatalogLocks(fixture.Key, target, fixture.Sentinel).Union(ClaimLocks(intent));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        IReadOnlyList<string> before = await RowCountsAsync(db);
        long counterBefore = await CounterAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            await catalog.ReserveCreateAsync(target, fixture.Sentinel, fixture.Key, 2, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, Ct);
            EvidenceDraft[] drafts =
            [
                .. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow),
                .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger),
            ];

            await unit.CommitAsync(drafts, Ct);
            unit.CreatePairsMatched.ShouldBe(true);
            unit.RefusedAt.ShouldBeNull();
            unit.AllocatedCatalogFirst.ShouldBe(counterBefore + 1, "n = 2, the two Reserved, from version 1");
            unit.Commit.ShouldBe(SqlUnitCommit.Committed);
            unit.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        }

        (await RowCountsAsync(db)).ShouldNotBe(before);
        (await CounterAsync(db)).ShouldBe(counterBefore + 2);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[Assignment];")).ShouldBe(1, "the seeded assignment only");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[CreatePair];")).ShouldBe(1);
        store.Count(Boundary.Record).ShouldBe(4, "the ClaimFacts, Claimed and two Reserved records");
        store.Count(Boundary.Seal).ShouldBe(1);
    }

    // #161 (Copilot): settlement reads a ledger-only attempt's empty range and later inserts its seal, in one transaction.
    // An advance on that attempt in between must not give it a range under a seal that says it has none. Through the
    // real settler, paused at its seal append (after its attempt read, before its seal insert): the advance blocks on the
    // attempt row settlement holds, and once settlement commits its seal the advance is refused as 51004, consuming no
    // version, and the attempt keeps its empty range.
    [Fact]
    public async Task AnAdvanceDuringSettlement_WaitsForIt_ThenIsRefused_AndTheSealedRangeStaysEmpty()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        Guid attempt = await CommitSyntheticAttemptAsync(db, store, n: 0, catalogCount: 0, catalogFirst: null);
        var atSeal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeAppend = async boundary =>
        {
            if (boundary == Boundary.Seal)
            {
                atSeal.TrySetResult();
                await release.Task;
            }
        };

        Task<AttemptOutcome> settling = Units(db, store).Settler.SettleAsync(attempt, Ct);
        await atSeal.Task.WaitAsync(Long, Ct);

        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        await using var advance = new SqlCommand("[placement].[AdvanceCatalogCounter]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        advance.Parameters.Add(new SqlParameter("@attemptId", SqlDbType.UniqueIdentifier) { Value = attempt });
        advance.Parameters.Add(new SqlParameter("@catalogCount", SqlDbType.Int) { Value = 1 });
        advance.Parameters.Add(new SqlParameter("@catalogFirst", SqlDbType.BigInt) { Direction = ParameterDirection.Output });
        Task<int> advancing = advance.ExecuteNonQueryAsync(Ct);
        await WaitForAttemptRowLockWaitAsync(db);
        advancing.IsCompleted.ShouldBeFalse("the advance waits on the attempt row settlement holds");

        release.SetResult();
        (await settling.WaitAsync(Long, Ct)).ShouldBe(AttemptOutcome.CommittedSealed);
        (await Should.ThrowAsync<SqlException>(() => advancing.WaitAsync(Long, Ct))).Number.ShouldBe(51004);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempt))).ShouldBe(1);
        (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM [unit].[Attempt] WHERE [AttemptId] = @a AND [CatalogCount] = 0 AND [CatalogFirst] IS NULL;", new SqlParameter("@a", attempt)))
            .ShouldBe(1, "the sealed attempt keeps its empty range");
        (await db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;")).ShouldBe(0);
    }

    // Waits until some session is blocked on a [unit].[Attempt] row: the observed lock wait, not elapsed time.
    private static async Task WaitForAttemptRowLockWaitAsync(TestDatabase db)
    {
        var waited = Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'[unit].[Attempt]');
            """) == 0)
        {
            waited.Elapsed.ShouldBeLessThan(Long, "a session should be waiting on the attempt row");
            await Task.Delay(50, Ct);
        }
    }

    public static TheoryData<string> SpentUnitStates => ["doomed", "disposed"];

    // 16b (#154): a claim first asks the unit whether it can run, usability before settlement, outside the scope in which
    // the claim's own failures doom it. A doomed or disposed unit is "no longer usable" even with an unsettled predecessor
    // on its keys; a live one asks for the settlement, undoomed (16).
    [Theory]
    [MemberData(nameof(SpentUnitStates))]
    public async Task AClaimInASpentUnitOverAKeyWithAnUnsettledAttempt_IsNoLongerUsable_NotSettlementRequired(string state)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        var fixture = new LedgerFixture();
        await CommitUnsealedAsync(db, units, store, fixture);
        LedgerIntent retry = IntentFor(fixture, fixture.Identities);
        SqlMutationLedger ledger = Ledger(db, store);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(retry), Ct))
        {
            if (state == "doomed")
            {
                unit.Doom();
            }
            else
            {
                await unit.DisposeAsync();
            }

            (await Should.ThrowAsync<InvalidOperationException>(() => ledger.TryClaimAsync(retry, unit, allotment, Ct)))
                .Message.ShouldBe("The placement unit is no longer usable.");
        }

        (await RowsAsync(db)).ShouldBe(UnsealedClaim);
    }

    // 17
    [Fact]
    public async Task AcrossAMixedRunOfFaults_NoKeyEverHasMoreThanOneUnsettledAttempt()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (Boundary, Fault)?[] faults =
        [
            null, (Boundary.Seal, Fault.FailBeforeWrite), (Boundary.Seal, Fault.LoseResponse), (Boundary.Manifest, Fault.LoseResponse),
            (Boundary.Seal, Fault.FailBeforeWrite), (Boundary.Record, Fault.FailBeforeWrite), (Boundary.Seal, Fault.FailBeforeWrite),
            (Boundary.Record, Fault.LoseResponse), null, (Boundary.Seal, Fault.LoseResponse), null, null,
        ];

        for (int i = 0; i < faults.Length; i++)
        {
            if (faults[i] is { } fault)
            {
                store.FailNext(fault.Item1, fault.Item2);
            }

            // Every claim has its own L but shares one identity, so every unit locks the shared identity key.
            _ = await ClaimAsync(units, Ledger(db, store, units: units), IntentFor(new LedgerFixture($"mixed-{i}"), [Shared]));
            (await KeysWithTwoUnsettledAsync(db)).ShouldBe(0, $"after run {i}");
        }

        (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM [unit].[Attempt] a WHERE NOT EXISTS (SELECT 1 FROM [unit].[Seal] s WHERE s.[AttemptId] = a.[AttemptId]);"))
            .ShouldBe(0, "the clean runs at the end settled every attempt");
    }

    // 18
    [Fact]
    public async Task TwoLockedKeysAndOneRecord_GiveTwoMemberships_OneReceipt_AndOneHead_CommittedAndSealed()
    {
        await using TestDatabase db = await ActivatedAsync();
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        locks.Keys.Count.ShouldBe(2);

        (await AppendSyntheticAsync(Units(db, new DurableEvidenceStore()), locks, headLock, new LedgerFixture().Target, recordKey,
            (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);

        (await RowsAsync(db)).ShouldBe("intent=0 attempt=1 receipt=1 head=1 membership=2 seal=1");
        Guid attempt = (await AttemptsAsync(db)).Single();
        (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM [unit].[ChainHead] h JOIN [unit].[Receipt] r ON r.[AttemptId] = h.[AttemptId] AND r.[RecordKey] = h.[RecordKey] AND r.[Sequence] = h.[Sequence] AND r.[ContentHash] = h.[ContentHash] WHERE h.[AttemptId] = @a AND h.[Sequence] = 1;",
            new SqlParameter("@a", attempt))).ShouldBe(1);
    }

    // 19
    [Fact]
    public async Task TwoRecordsOnOneChainInOneUnit_LeaveTheHeadOnTheLastReceipt()
    {
        await using TestDatabase db = await ActivatedAsync();
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();

        (await AppendSyntheticAsync(Units(db, new DurableEvidenceStore()), locks, headLock, new LedgerFixture().Target, recordKey,
            (1, EvidenceTransitions.Dispatched), (2, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Receipt];")).ShouldBe(2);
        (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM [unit].[ChainHead] h JOIN [unit].[Receipt] r ON r.[AttemptId] = h.[AttemptId] AND r.[Ordinal] = 1 AND r.[Sequence] = h.[Sequence] AND r.[ContentHash] = h.[ContentHash] WHERE h.[Sequence] = 2;"))
            .ShouldBe(1);
    }

    // 20
    [Fact]
    public async Task AnAdvanceInALaterUnit_DependsOnThePriorManifest_AndMovesTheHead()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;

        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (2, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);

        IReadOnlyList<Guid> attempts = await AttemptsAsync(db);
        attempts.Count.ShouldBe(2);
        string first = (await db.ScalarAsync<string>(
            "SELECT LOWER(CONVERT(varchar(64), [ManifestContentHash], 2)) FROM [unit].[Attempt] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempts[0])));
        EvidenceManifest second = (await store.GetManifestAsync(attempts[1], Ct))!.Value.Manifest;
        second.Dependencies.ShouldBe([new ManifestReceipt(attempts[0], first)]);
        (await db.ScalarAsync<Guid>("SELECT [AttemptId] FROM [unit].[ChainHead] WHERE [Sequence] = 2;")).ShouldBe(attempts[1]);
    }

    // 20b (PR #160)
    [Fact]
    public async Task AnAdvanceOnTwoChains_DependsOnExactlyBothPriorManifests_InCanonicalOrder()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (PlacementLockSet locksA, string keyA, PlacementLockKey headA) = SyntheticChain("synthetic-a");
        (PlacementLockSet locksB, string keyB, PlacementLockKey headB) = SyntheticChain("synthetic-b");
        Target target = new LedgerFixture().Target;
        (await AppendSyntheticAsync(units, locksA, headA, target, keyA, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        (await AppendSyntheticAsync(units, locksB, headB, target, keyB, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        IReadOnlyList<Guid> priors = await AttemptsAsync(db);
        var receipts = new List<ManifestReceipt>();
        foreach (Guid prior in priors)
        {
            receipts.Add(new ManifestReceipt(prior, await db.ScalarAsync<string>(
                "SELECT LOWER(CONVERT(varchar(64), [ManifestContentHash], 2)) FROM [unit].[Attempt] WHERE [AttemptId] = @a;", new SqlParameter("@a", prior))));
        }

        ManifestReceipt[] expected = EvidenceManifest.CanonicalDependencyOrder(receipts);

        // The unit meets the chain whose prior attempt sorts last first, so its predecessors arrive out of canonical order.
        var chains = new[] { (Key: keyA, Head: headA, Prior: priors[0]), (Key: keyB, Head: headB, Prior: priors[1]) }
            .OrderByDescending(c => c.Prior.ToString("D"), StringComparer.Ordinal).ToArray();
        PlacementUnitOutcome outcome = await units.RunAsync(locksA.Union(locksB), async (unit, token) =>
        {
            var drafts = new List<EvidenceDraft>();
            foreach ((string key, PlacementLockKey head, Guid _) in chains)
            {
                unit.RecordChange(new UnitChange(EvidenceStream.Ledger, key, 2, EvidenceTransitions.Dispatched, target, NoFacts, head));
                drafts.Add(new EvidenceDraft(EvidenceStream.Ledger, key, EvidenceTransitions.Dispatched, target, unit.ActivationId, 2, DateTimeOffset.UtcNow, NoFacts));
            }

            await unit.CommitAsync(drafts, token);
            return unit.Outcome;
        }, Ct);

        outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        Guid advance = (await AttemptsAsync(db))[2];
        (await store.GetManifestAsync(advance, Ct))!.Value.Manifest.Dependencies.ShouldBe(expected);
    }

    // 21
    [Fact]
    public async Task EvidenceIoThatHangsUnderTheLocks_IsBounded_RolledBack_503_AndReleasesTheLocks()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeAppend = boundary => boundary == Boundary.Manifest ? hang.Task : Task.CompletedTask;
        SqlPlacementUnits units = Units(db, store, evidenceTimeout: TimeSpan.FromSeconds(2));
        LedgerIntent intent = new LedgerFixture().Intent();
        var elapsed = Stopwatch.StartNew();

        ClaimRun hung = await ClaimAsync(units, Ledger(db, store, units: units), intent);

        elapsed.Elapsed.ShouldBeLessThan(Long);
        hung.Failure.ShouldBeOfType<PlacementUnavailableException>();
        hung.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        foreach (PlacementLockKey key in ClaimLocks(intent).Keys)
        {
            (await IsHeldAsync(db, key.LockName)).ShouldBeFalse(key.Class.ToString());
        }

        store.BeforeAppend = null;
        hang.SetResult();
        (await ClaimAsync(units, Ledger(db, store, units: units), intent)).Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 22
    [Fact]
    public async Task APredecessorOverTwoKeys_IsSettledUnderItsWholeSet_WhenTheNextUnitWantsOnlyOne()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        var fixture = new LedgerFixture();
        _ = await CommitUnsealedAsync(db, units, store, fixture);
        PlacementLockKey[] both = [.. ClaimLocks(fixture.Intent()).Keys];

        int bodies = 0;
        await units.RunAsync(PlacementLockSet.Create([both.Single(key => key.Class == PlacementLockClass.Identity)]), async (unit, token) =>
        {
            bodies++;
            await unit.CommitAsync([], token);
            return 0;
        }, Ct);

        bodies.ShouldBe(1, "the identity key alone asked for settlement before the body, and settlement took the manifest's whole set");
        (await RowsAsync(db)).ShouldBe(SealedClaim);

        int ledgerOnly = 0;
        await units.RunAsync(PlacementLockSet.Create([both.Single(key => key.Class == PlacementLockClass.Ledger)]), async (unit, token) =>
        {
            ledgerOnly++;
            await unit.CommitAsync([], token);
            return 0;
        }, Ct);
        ledgerOnly.ShouldBe(1, "the ledger key was unblocked by the same settlement");
    }

    // 23
    [Fact]
    public async Task TwoSettlersRacing_WriteOneSeal_AndOneSealRow_AndBothReportSettled()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Guid attempt = await CommitUnsealedAsync(db, units, store, new LedgerFixture());

        AttemptOutcome[] outcomes = await Task.WhenAll(units.Settler.SettleAsync(attempt, Ct), units.Settler.SettleAsync(attempt, Ct));

        outcomes.ShouldBe([AttemptOutcome.CommittedSealed, AttemptOutcome.CommittedSealed]);
        store.Count(Boundary.Seal).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
    }

    // 24
    [Fact]
    public async Task ASealRowCommitWhoseReplyIsLost_IsFoundByTheNextSettler_WhichWritesNoSecondRow()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Guid attempt = await CommitUnsealedAsync(db, units, store, new LedgerFixture());
        await using TdsCommitCutter cutter = TdsCommitCutter.Start(db.ConnectionString, TdsCommitCutter.CutMode.AfterCommitReachesTheServer);

        // The settlement connection is idle when the seal is appended; its next COMMIT is the seal row's.
        store.BeforeAppend = boundary =>
        {
            if (boundary == Boundary.Seal)
            {
                cutter.Arm();
            }

            return Task.CompletedTask;
        };
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => Units(db, store, cutter.Through(db.ConnectionString)).Settler.SettleAsync(attempt, Ct));
        await cutter.Cut.WaitAsync(Long, Ct);
        store.BeforeAppend = null;
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1, "the server committed the seal row");

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.CommittedSealed);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
        store.Count(Boundary.Seal).ShouldBe(1);
    }

    // 25
    [Fact]
    public async Task ADurableManifestWhoseHashDiffersFromTheAttemptRow_IsUncertain_AndItsKeysStayBlocked()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        var fixture = new LedgerFixture();
        Guid attempt = await CommitUnsealedAsync(db, units, store, fixture);
        await db.ExecuteAsync("UPDATE [unit].[Attempt] SET [ManifestContentHash] = @hash WHERE [AttemptId] = @a;", Binary("@hash", 0x33), new SqlParameter("@a", attempt));

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        ClaimRun blocked = await ClaimAsync(units, Ledger(db, store, units: units), IntentFor(fixture, fixture.Identities));
        blocked.Failure.ShouldBeOfType<PlacementUnavailableException>();
        blocked.Bodies.ShouldBe(0, "settlement ran before the body, was Uncertain, and the runner answered 503 without a restart");
        (await RowsAsync(db)).ShouldBe(UnsealedClaim);
    }

    public static TheoryData<string> Misreports => ["another attempt's record path", "a record hash of other bytes", "a manifest hash of other bytes"];

    // 26
    [Theory]
    [MemberData(nameof(Misreports))]
    public async Task AWriterReceiptForTheWrongPathOrHash_IsRefusedBeforeCommit(string misreport)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var units = new SqlPlacementUnits(db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, Long, new MisreportingWriter(store, misreport));

        ClaimRun refused = await ClaimAsync(units, Ledger(db, store, units: units), new LedgerFixture().Intent());

        refused.Failure.ShouldBeOfType<PlacementUnavailableException>();
        refused.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
    }

    // A3.3c-2a guard (design 6.1): a manifest receipt the store agrees on, on append and on read-back, but that is not the
    // SHA-256 of the manifest's bytes, is refused before COMMIT (CommitSeal.FromCommitted's receipt check), leaving no SQL
    // row; the same locks then commit through a truthful writer. Green on main by design: it guards the check's move from
    // the manifest read-back into the attempt insert.
    [Fact]
    public async Task AManifestReceiptTheStoreAgreesOn_ButNotItsBytesHash_IsRefused_AndTheSameLocksThenCommit()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var lying = new SqlPlacementUnits(
            db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, Long, new MisreportingWriter(store, "a manifest hash the store agrees on"));
        var fixture = new LedgerFixture();

        ClaimRun refused = await ClaimAsync(lying, Ledger(db, store, units: lying), fixture.Intent());

        refused.Failure.ShouldBeOfType<PlacementUnavailableException>();
        refused.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);

        ClaimRun truthful = await ClaimAsync(Units(db, store), Ledger(db, store), IntentFor(fixture, fixture.Identities));
        truthful.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 27 (PR #121 _19)
    [Fact]
    public async Task AClaimsManifest_AndItsPendingMembership_IncludeItsEvidenceHeadLocks()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        LedgerIntent intent = new LedgerFixture().Intent();
        PlacementLockSet locks = ClaimLocks(intent);
        PlacementLockKey[] heads = [.. locks.Keys.Where(key => key.Class == PlacementLockClass.EvidenceHead)];
        heads.Length.ShouldBe(2, "the Claimed chain's head and the ClaimFacts chain's head (#118)");

        (await ClaimAsync(Units(db, store), Ledger(db, store), intent)).Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);

        EvidenceManifest manifest = (await store.GetManifestAsync((await AttemptsAsync(db)).Single(), Ct))!.Value.Manifest;
        manifest.AffectedKeys.Keys.ShouldBe(locks.Keys);
        foreach (PlacementLockKey head in heads)
        {
            manifest.AffectedKeys.Covers(head).ShouldBeTrue();
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[PendingMembership] WHERE [KeyClass] = 4 AND [Keyed] = @keyed;",
                new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(head.Keyed) })).ShouldBe(1);
        }
    }

    // 28 (PR #121 _19)
    [Fact]
    public async Task AChangeRegisteredWithoutItsHeadLock_AsksToWiden_AndWritesNothing()
    {
        await using TestDatabase db = await ActivatedAsync();
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        PlacementLockSet withoutHead = PlacementLockSet.Create(locks.Keys.Where(key => key != headLock));

        await using (SqlPlacementUnitOfWork unit = await Units(db, new DurableEvidenceStore()).BeginAsync(withoutHead, Ct))
        {
            PlacementLockWideningRequiredException widen = Should.Throw<PlacementLockWideningRequiredException>(() => unit.RecordChange(
                new UnitChange(EvidenceStream.Ledger, recordKey, 1, EvidenceTransitions.Claimed, new LedgerFixture().Target, NoFacts, headLock)));
            widen.Required.Covers(headLock).ShouldBeTrue();
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await RowsAsync(db)).ShouldBe(NoRows);
    }

    // 29 (PR #121 _1d)
    [Fact]
    public async Task ALedgerRead_FailsClosedWhileItsAttemptIsUnsettled_AndReturnsTheRecordOnceSealed()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        var fixture = new LedgerFixture();
        Guid attempt = await CommitUnsealedAsync(db, units, store, fixture);

        await Should.ThrowAsync<PlacementUnavailableException>(() => Ledger(db, store).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.CommittedSealed);
        LedgerRecord? record = await Ledger(db, store).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct);
        record.ShouldNotBeNull();
        record.Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    public static TheoryData<string> ManifestAlterations => ["a member", "the affected keys"];

    // 30 (PR #121 _2K)
    [Theory]
    [MemberData(nameof(ManifestAlterations))]
    public async Task AStoredManifestThatDiffersFromTheBuiltOne_IsRefusedBeforeCommit_AndNothingIsInSql(string alteration)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var units = new SqlPlacementUnits(db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, Long, new AlteringWriter(store, alteration));

        ClaimRun refused = await ClaimAsync(units, Ledger(db, store, units: units), new LedgerFixture().Intent());

        refused.Failure.ShouldBeOfType<PlacementUnavailableException>();
        refused.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Count(Boundary.Manifest).ShouldBe(1, "the altered manifest is durable, but nothing in SQL refers to it");
    }

    public static TheoryData<string> Corruptions =>
    [
        "a missing membership row",
        "an extra membership row",
        "a receipt row naming other bytes",
        "an external predecessor's receipt row naming other bytes",
        "a dependency whose manifest hash differs",
        "a member record the store cannot read",
        "a lost member record",
        "a lost external predecessor record",
        "a dependency manifest that is absent",
        "a dependency manifest the store cannot read",
        "a dependency manifest stored with another hash",
    ];

    // 31 (PR #121): the second of two attempts on one chain is committed but unsealed, then one piece of
    // what settlement checks is corrupted. Settlement is Uncertain, writes no seal and no seal row, and the attempt stays pending.
    [Theory]
    [MemberData(nameof(Corruptions))]
    public async Task SettlingAnAttemptWhoseEvidenceOrSqlIsCorrupt_IsUncertain_AndWritesNoSeal(string corruption)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);
        await Should.ThrowAsync<PlacementUnavailableException>(() => AppendSyntheticAsync(units, locks, headLock, target, recordKey, (2, EvidenceTransitions.Dispatched)));
        IReadOnlyList<Guid> attempts = await AttemptsAsync(db);
        (Guid first, Guid second) = (attempts[0], attempts[1]);
        ManifestMember member = (await store.GetManifestAsync(second, Ct))!.Value.Manifest.Members.Single();
        var a = new SqlParameter("@a", first);
        var b = new SqlParameter("@b", second);

        switch (corruption)
        {
            case "a missing membership row":
                await db.ExecuteAsync("DELETE TOP (1) FROM [unit].[PendingMembership] WHERE [AttemptId] = @b;", b);
                break;
            case "an extra membership row":
                await db.ExecuteAsync(
                    "INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId]) SELECT 2, @keyed, [AttemptSeq], [AttemptId] FROM [unit].[Attempt] WHERE [AttemptId] = @b;",
                    b, Binary("@keyed", 0x77));
                break;
            case "a receipt row naming other bytes":
                await db.ExecuteAsync("UPDATE [unit].[Receipt] SET [ContentHash] = @hash WHERE [AttemptId] = @b;", b, Binary("@hash", 0x44));
                break;
            case "an external predecessor's receipt row naming other bytes":
                await db.ExecuteAsync("UPDATE [unit].[Receipt] SET [ContentHash] = @hash WHERE [AttemptId] = @a;", a, Binary("@hash", 0x66));
                break;
            case "a dependency whose manifest hash differs":
                await db.ExecuteAsync(
                    "DELETE FROM [unit].[Seal] WHERE [AttemptId] = @a; UPDATE [unit].[Attempt] SET [ManifestContentHash] = @hash WHERE [AttemptId] = @a;",
                    a, Binary("@hash", 0x55));
                break;
            case "a member record the store cannot read":
                store.FailNext(Boundary.Record, Fault.Unavailable);
                break;
            case "a lost member record":
                store.Lose(member.Receipt.BlobName);
                break;
            case "a lost external predecessor record":
                store.Lose(member.Predecessor!.BlobName);
                break;
            case "a dependency manifest that is absent":
                store.LoseManifest(first);
                break;
            case "a dependency manifest the store cannot read":
                store.MakeManifestUnreadable(first);
                break;
            default:
                store.AlterManifestHash(first);
                break;
        }

        int seals = store.Count(Boundary.Seal);

        (await units.Settler.SettleAsync(second, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        store.Count(Boundary.Seal).ShouldBe(seals, "no seal is written for evidence that does not verify");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal] WHERE [AttemptId] = @b;", new SqlParameter("@b", second))).ShouldBe(0);
    }

    public static TheoryData<string> HeadCorruptions => ["the head's hash", "the head's receipt row hash"];

    // 32 (PR #121): a chain head that is not its position's canonical receipt row fails the next unit on the chain
    // before any evidence is appended, with nothing committed.
    [Theory]
    [MemberData(nameof(HeadCorruptions))]
    public async Task AHeadThatDisagreesWithItsReceiptRow_FailsTheNextUnit_BeforeAnyEvidence_With503(string corruption)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        await db.ExecuteAsync(
            corruption == "the head's hash"
                ? "UPDATE [unit].[ChainHead] SET [ContentHash] = @hash;"
                : "UPDATE [unit].[Receipt] SET [ContentHash] = @hash;",
            Binary("@hash", 0x88));
        int records = store.Count(Boundary.Record);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => AppendSyntheticAsync(units, locks, headLock, target, recordKey, (2, EvidenceTransitions.Dispatched)));

        store.Count(Boundary.Record).ShouldBe(records, "nothing is appended on a head that does not verify");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Receipt];")).ShouldBe(1);
    }

    // 33 (#123 item 1): the unit releases its pooled connection after a confirmed COMMIT, before settlement opens its own,
    // so with a pool of one connection a winning claim still commits and seals inline.
    [Fact]
    public async Task WithAPoolOfOneConnection_AWinningClaimCommitsAndSealsInline()
    {
        await using TestDatabase db = await ActivatedAsync();
        string onePool = new SqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 1, ConnectTimeout = 5 }.ConnectionString;

        var store = new DurableEvidenceStore();
        ClaimRun run = await ClaimAsync(Units(db, store, onePool), Ledger(db, store, units: Units(db, store, onePool)), new LedgerFixture().Intent());

        run.Failure.ShouldBeNull();
        run.Outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // 34 (PR #160): the member cap through the real freeze. A unit with one change more than a manifest has members is
    // refused when it binds its drafts, before the first append: ArgumentException, rolled back, nothing appended. The
    // changes share one chain, since a lock set cannot hold a head lock for each of that many chains.
    [Fact]
    public async Task AUnitWithMoreChangesThanTheMemberCap_IsRefusedAtFreeze_RollsBack_AndAppendsNothing()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Target target = new LedgerFixture().Target;
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        (long, string)[] records = [.. Enumerable.Range(1, EvidenceManifest.MaxMembers + 1).Select(s => ((long)s, EvidenceTransitions.Dispatched))];

        await Should.ThrowAsync<ArgumentException>(() => AppendSyntheticAsync(units, locks, headLock, target, recordKey, records));

        (await RowsAsync(db)).ShouldBe(NoRows);
        store.Writes(Boundary.Record).ShouldBe(0);
        store.Writes(Boundary.Manifest).ShouldBe(0);
        store.Writes(Boundary.Seal).ShouldBe(0);

        // Rolled back, not left open: the same locks are free and the chain still starts at genesis.
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched)))
            .ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // 35 (#169): the census binding through the real freeze. An Administered whose chain has no census Claimed before it
    // binds, and passes the draft match and the claim-facts agreement, so only AgreeAtFreeze refuses it: 503 at the
    // AdministeredAgreement stage, rolled back before the attempt insert, nothing appended.
    [Fact]
    public async Task AnAdministeredWithoutACensusClaim_IsRefusedAtFreeze_RollsBack_AndAppendsNothing()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Target target = new LedgerFixture().Target;
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        (long Sequence, string Transition)[] records = [(1, EvidenceTransitions.Dispatched), (2, EvidenceTransitions.Administered)];
        SqlUnitStage? refusedAt = null;
        long counterBefore = await CounterAsync(db);

        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync(locks, async (unit, token) =>
        {
            var drafts = new List<EvidenceDraft>();
            foreach ((long sequence, string transition) in records)
            {
                unit.RecordChange(new UnitChange(EvidenceStream.Ledger, recordKey, sequence, transition, target, NoFacts, headLock));
                drafts.Add(new EvidenceDraft(EvidenceStream.Ledger, recordKey, transition, target, unit.ActivationId, sequence, DateTimeOffset.UtcNow, NoFacts));
            }

            try
            {
                await unit.CommitAsync(drafts, token);
            }
            finally
            {
                refusedAt = unit.RefusedAt;
            }

            return 0;
        }, Ct));

        refusedAt.ShouldBe(SqlUnitStage.AdministeredAgreement, "the census binding, after the draft match and claim facts");
        (await RowsAsync(db)).ShouldBe(NoRows);
        (await CounterAsync(db)).ShouldBe(counterBefore);
        store.Writes(Boundary.Record).ShouldBe(0);
        store.Writes(Boundary.Manifest).ShouldBe(0);
        store.Writes(Boundary.Seal).ShouldBe(0);

        // Rolled back, not left open: the same locks are free and the chain still starts at genesis.
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched)))
            .ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
    }

    // Commits a winning claim whose own seal write fails: the attempt is committed and pending, and returned.
    private static async Task<Guid> CommitUnsealedAsync(TestDatabase db, SqlPlacementUnits units, DurableEvidenceStore store, LedgerFixture fixture)
    {
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);
        ClaimRun run = await ClaimAsync(units, Ledger(db, store, units: units), fixture.Intent());
        run.Commit.ShouldBe(SqlUnitCommit.Committed);
        run.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        return (await AttemptsAsync(db)).Single();
    }

    // Claims as production does: one unit through the runner under the claim's locks, committed with the Claimed draft when
    // the claim wins and with no evidence when it loses. Failures are captured with what the unit reported.
    private static async Task<ClaimRun> ClaimAsync(SqlPlacementUnits units, SqlMutationLedger ledger, LedgerIntent intent, Action? beforeCommit = null)
    {
        var run = new ClaimRun();
        try
        {
            // The request's encryptions are taken before its unit runs, with nothing held.
            using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
            await units.RunAsync(ClaimLocks(intent), async (unit, token) =>
            {
                run.Bodies++;
                run.Won = await ledger.TryClaimAsync(intent, unit, allotment, token);
                beforeCommit?.Invoke();
                try
                {
                    await unit.CommitAsync(run.Won == true ? ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow) : [], token);
                }
                finally
                {
                    run.Commit = unit.Commit;
                    run.Outcome = unit.Outcome;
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

    // Appends records on one synthetic ledger chain through a unit, registering each as the unit's change directly: no
    // provider makes two records on one chain yet.
    private static Task<PlacementUnitOutcome> AppendSyntheticAsync(
        SqlPlacementUnits units, PlacementLockSet locks, PlacementLockKey headLock, Target target, string recordKey,
        params (long Sequence, string Transition)[] records) =>
        units.RunAsync(locks, async (unit, token) =>
        {
            var drafts = new List<EvidenceDraft>();
            foreach ((long sequence, string transition) in records)
            {
                unit.RecordChange(new UnitChange(EvidenceStream.Ledger, recordKey, sequence, transition, target, NoFacts, headLock));
                drafts.Add(new EvidenceDraft(EvidenceStream.Ledger, recordKey, transition, target, unit.ActivationId, sequence, DateTimeOffset.UtcNow, NoFacts));
            }

            await unit.CommitAsync(drafts, token);
            return unit.Outcome;
        }, Ct);

    // A3.3c-1: settlement takes the attempt row's catalog range and seals it only when it covers exactly the verified
    // manifest's n Placement members (n derived from the manifest): CatalogCount = n with CatalogFirst >= 1, or 0 and NULL
    // for a ledger-only unit. Any other range writes no seal and leaves the attempt pending (Uncertain). The attempts here
    // are synthetic (records, manifest and rows written directly): no unit can commit a catalog member yet. Each placement
    // member is its chain's genesis, since a later one is never sealed (A3.3c-2c-1, below).
    public static TheoryData<int, int, long?, bool> CommittedRanges => new()
    {
        { 1, 1, 7, true },
        { 2, 2, 9, true },
        { 0, 0, null, true },
        { 1, 0, null, false },
        { 1, 2, 7, false },
        { 2, 1, 9, false },
        { 0, 1, 5, false },
    };

    [Theory]
    [MemberData(nameof(CommittedRanges))]
    public async Task Settlement_SealsTheCommittedRange_OnlyWhenItCoversExactlyTheManifestsCatalogMembers(int n, int catalogCount, long? catalogFirst, bool seals)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Guid attempt = await CommitSyntheticAttemptAsync(db, store, n, catalogCount, catalogFirst, geneses: true);

        AttemptOutcome outcome = await units.Settler.SettleAsync(attempt, Ct);

        if (seals)
        {
            outcome.ShouldBe(AttemptOutcome.CommittedSealed);
            SealReceipt seal = (await store.VerifySealAsync(attempt, Ct)).ShouldNotBeNull();
            seal.Seal.Range.ShouldBe(n == 0 ? VersionRange.Empty(Activation) : new VersionRange(Activation, catalogFirst!.Value, n));
            seal.Seal.Mutations.Count.ShouldBe(n);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
        }
        else
        {
            outcome.ShouldBe(AttemptOutcome.Uncertain);
            store.Count(Boundary.Seal).ShouldBe(0, "no seal for a range that does not cover the catalog members");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(0);
        }
    }

    // A3.3c-2c-1 (b): settlement never seals an attempt with a placement member after its chain's genesis, whatever its
    // range: a rebuild restores only geneses, so until #168 such an attempt is not sealed. Here the manifest's two placement
    // members are one chain at sequences 1 and 2 (Reserved, then Committed), and the committed range covers both exactly,
    // which alone would seal. Settlement is Uncertain, writes no seal, and the attempt's keys stay blocked.
    [Fact]
    public async Task Settlement_DoesNotSealAnAttemptWithAPlacementMemberAfterGenesis()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        Guid attempt = await CommitSyntheticAttemptAsync(db, store, n: 2, catalogCount: 2, catalogFirst: 9);

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        store.Count(Boundary.Seal).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(0);
        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(SyntheticChain().Locks, Ct);
        (await Should.ThrowAsync<PlacementSettlementRequiredException>(() => unit.CommitAsync([], Ct)))
            .PredecessorAttemptId.ShouldBe(attempt, "its keys stay blocked by the unsealed attempt");
    }

    public static TheoryData<string> SealsAlreadyThere => ["a seal in the evidence store", "a SQL seal row"];

    // A3.3c-2c-1 (b), with a seal already there: the guard decides from the verified manifest alone, so a seal already in
    // the evidence store is neither verified nor adopted, and a SQL seal row already there is left as it is. Settlement is
    // Uncertain, verifies and appends no seal, inserts no SQL seal row, and leaves the existing seal's bytes or row unchanged.
    [Theory]
    [MemberData(nameof(SealsAlreadyThere))]
    public async Task Settlement_DoesNotSealAnAttemptWithAPlacementMemberAfterGenesis_WithASealAlreadyThere(string sealThere)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var writer = new SealWatchingWriter(store);
        var units = new SqlPlacementUnits(db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, Long, writer);
        Guid attempt = await CommitSyntheticAttemptAsync(db, store, n: 2, catalogCount: 2, catalogFirst: 9);
        if (sealThere == "a seal in the evidence store")
        {
            (EvidenceManifest manifest, ManifestReceipt receipt) = (await store.GetManifestAsync(attempt, Ct)).ShouldNotBeNull();
            await store.AppendSealAsync(CommitSeal.FromCommitted(manifest, receipt, 2, 9).ShouldNotBeNull(), Ct);
        }
        else
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) SELECT [AttemptId], [ManifestContentHash], @hash FROM [unit].[Attempt] WHERE [AttemptId] = @a;",
                new SqlParameter("@a", attempt), Binary("@hash", 0xab));
        }

        byte[]? sealBytes = store.SealBytes(attempt);
        int sealWrites = store.Writes(Boundary.Seal);
        string? sealRow = await db.ScalarAsync<string?>(
            "SELECT LOWER(CONVERT(varchar(64), [ContentHash], 2)) FROM [unit].[Seal] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempt));
        (sealBytes is null).ShouldNotBe(sealRow is null, "exactly one seal is already there");

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);

        writer.SealVerifications.ShouldBe(0, "no evidence-store seal is verified or adopted");
        writer.SealAppends.ShouldBe(0);
        store.Writes(Boundary.Seal).ShouldBe(sealWrites);
        store.SealBytes(attempt).ShouldBe(sealBytes, "the existing seal's bytes are unchanged");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(sealRow is null ? 0 : 1);
        (await db.ScalarAsync<string?>(
            "SELECT LOWER(CONVERT(varchar(64), [ContentHash], 2)) FROM [unit].[Seal] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempt)))
            .ShouldBe(sealRow, "the existing SQL seal row is unchanged");
    }

    // A3.3c-2c-1 (c): a later Assigned (a placement Assigned after its chain's genesis) is refused where every provider
    // registers its changes, even with its head lock held: an ArgumentException that dooms the unit, whose commit is then
    // refused as unusable. Nothing is recorded, appended or left in SQL.
    [Fact]
    public async Task RegisteringALaterAssigned_IsRefused_AndDoomsTheUnit()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        string rowsBefore = await RowsAsync(db);

        await using (SqlPlacementUnitOfWork unit = await Units(db, store).BeginAsync(locks, Ct))
        {
            Should.Throw<ArgumentException>(() => unit.RecordChange(
                new UnitChange(EvidenceStream.Placement, recordKey, 2, EvidenceTransitions.Assigned, new LedgerFixture().Target, NoFacts, headLock)));
            unit.Changes.ShouldBeEmpty();
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await RowsAsync(db)).ShouldBe(rowsBefore);
        store.Count(Boundary.Record).ShouldBe(0);
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // A3.3c-2b: a Placement-stream change registered with no catalog write recorded beside it, as a catalog write that
    // forgot to record its rows would leave, is refused at the freeze-time read-back: the recorded writes must be exactly
    // what the unit's Placement-stream changes say it wrote. Nothing is appended, no range is allocated, and the rollback
    // leaves no SQL row and the counter unchanged. (Before A3.3c-2b this unit reached R2 after allocating version 1; a real
    // catalog write still does, in ACatalogChange_IsRefused_LeavesNoRow_AndConsumesNoVersion.)
    [Fact]
    public async Task APlacementChangeWithNoRecordedCatalogWrite_IsRefusedAtTheReadBack()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        long? allocated = null;
        SqlUnitStage? refusedAt = null;
        (await RowsAsync(db)).ShouldBe(NoRows);
        long counterBefore = await CounterAsync(db);

        await Should.ThrowAsync<PlacementUnavailableException>(() => Units(db, store).RunAsync(locks, async (unit, token) =>
        {
            unit.RecordChange(new UnitChange(EvidenceStream.Placement, recordKey, 1, EvidenceTransitions.Reserved, target, NoFacts, headLock));
            try
            {
                await unit.CommitAsync(
                    [new EvidenceDraft(EvidenceStream.Placement, recordKey, EvidenceTransitions.Reserved, target, unit.ActivationId, 1, DateTimeOffset.UtcNow, NoFacts)],
                    token);
            }
            finally
            {
                allocated = unit.AllocatedCatalogFirst;
                refusedAt = unit.RefusedAt;
            }

            return 0;
        }, Ct));

        allocated.ShouldBeNull("refused before the attempt insert");
        refusedAt.ShouldBe(SqlUnitStage.CatalogReadBack, "the change names a write no catalog call recorded");
        (await RowsAsync(db)).ShouldBe(NoRows, "as before the unit");
        (await CounterAsync(db)).ShouldBe(counterBefore);
        store.Count(Boundary.Record).ShouldBe(0, "the read-back runs before any append");
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // At freeze, before any evidence append, a reserved create pair recorded with the unit aborts it: rolled back, 503.
    // Without the pair the same unit commits. The pair is recorded with its two Reserved Placement-stream changes, exactly
    // as the catalog registers them, so the recorded writes and the changes agree; only its rows were never written. The
    // read-back (A3.3c-2b) refuses it for the missing rows alone, before the pair match (A3.3c-1, Addendum 9 R3), which a
    // real reservation reaches.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReservedPairRecordedWithoutItsRows_AbortsTheUnitAtFreeze(bool withPair)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        var fixture = new LedgerFixture();
        var targetIdentity = new QualifiedIdentity(fixture.Target.ShardAlias, ResourceType.Parse("Patient"), ResourceId.Parse("unclaimed-create"));
        PlacementKey key = PlacementKey.CreateResource(PlacementScope.Parse("east"), targetIdentity.Type, targetIdentity.Id);
        ReservationOwner owner = ReservationOwners.OfLedgerEntry(fixture.LedgerKey);
        var pair = new ReservedCreate(
            new IdentityRecord(targetIdentity, key, 1, IdentityState.Reserved, owner),
            new IdentityRecord(SentinelId.New().For(targetIdentity), key, 1, IdentityState.Reserved, owner));
        ReserveLocks heads = CreateEvidence.ReserveLocks(LedgerFixture.Keys, pair.Target.Identity, pair.Sentinel.Identity);
        (GenesisChange targetGenesis, GenesisChange sentinelGenesis) = CreateEvidence.Reserved(LedgerFixture.Keys, pair);
        PlacementLockSet locks = SyntheticChain().Locks.Union(PlacementLockSet.Create([heads.TargetHead, heads.SentinelHead]));
        SqlUnitCommit commit = SqlUnitCommit.NotSent;
        bool? matched = null;
        bool? verified = null;
        bool? matchesIfStored = null;
        SqlUnitStage? refusedAt = null;

        Task<int> run = Units(db, store).RunAsync(locks, async (unit, token) =>
        {
            if (withPair)
            {
                unit.RecordReservedCreate(pair, CreateEvidence.KeyIds(LedgerFixture.Keys, pair));
                unit.RecordChange(new UnitChange(
                    EvidenceStream.Placement, targetGenesis.RecordKey, 1, targetGenesis.Transition, targetGenesis.Target, NoFacts, heads.TargetHead));
                unit.RecordChange(new UnitChange(
                    EvidenceStream.Placement, sentinelGenesis.RecordKey, 1, sentinelGenesis.Transition, sentinelGenesis.Target, NoFacts, heads.SentinelHead));

                // Had the rows been stored as recorded, the read-back would pass: the only gap is the rows.
                matchesIfStored = CatalogReadBack.Matches(unit.CatalogWrites, unit.Changes, CatalogRowSet.Concat(unit.CatalogWrites.Select(write => write.Rows)));
            }

            try
            {
                await unit.CommitAsync([], token);
            }
            finally
            {
                commit = unit.Commit;
                matched = unit.CreatePairsMatched;
                verified = unit.CatalogRowsVerified;
                refusedAt = unit.RefusedAt;
            }

            return 0;
        }, Ct);

        if (withPair)
        {
            await Should.ThrowAsync<PlacementUnavailableException>(() => run);
            commit.ShouldBe(SqlUnitCommit.RolledBack);
            matchesIfStored.ShouldBe(true, "the recorded writes and the Placement-stream changes agree");
            verified.ShouldBe(false, "the recorded rows were never written");
            matched.ShouldBeNull("the read-back refuses before the match");
            refusedAt.ShouldBe(SqlUnitStage.CatalogReadBack, "the read-back, not the match or R2");
        }
        else
        {
            await run;
            commit.ShouldBe(SqlUnitCommit.Committed);
            verified.ShouldBe(true, "no catalog write, so nothing to read");
            refusedAt.ShouldBeNull();
        }

        // The read-back runs at freeze, before any append, so the refused unit still appends nothing (R2, which runs after
        // the appends, is never reached); the unit without the pair has no change to append.
        store.Count(Boundary.Record).ShouldBe(0);
        store.Count(Boundary.Manifest).ShouldBe(0);
    }

    // Writes one committed attempt directly: a ledger member, then n Placement members, appended to the store with the unit
    // binding, its manifest, and its SQL rows (attempt with the given catalog range, pending membership and receipts), as a
    // committed unit would have left them. The Placement members are one chain at sequences 1 to n (a Reserved, then
    // Committed records), or, with geneses, n chains each at its genesis (Reserved at sequence 1).
    private static async Task<Guid> CommitSyntheticAttemptAsync(
        TestDatabase db, DurableEvidenceStore store, int n, int catalogCount, long? catalogFirst, bool geneses = false)
    {
        (PlacementLockSet locks, string recordKey, _) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        Guid attempt = Guid.NewGuid();
        DateTimeOffset utc = DateTimeOffset.UtcNow;
        // Reserved is genesis only (#169), so the chain is a Reserved, then Committed records: legal at every position.
        EvidenceDraft[] drafts =
        [
            new(EvidenceStream.Ledger, recordKey, EvidenceTransitions.Dispatched, target, Activation, 1, utc, NoFacts),
            .. Enumerable.Range(1, n).Select(i => geneses
                ? new EvidenceDraft(EvidenceStream.Placement, GenesisKey(i), EvidenceTransitions.Reserved, target, Activation, 1, utc, NoFacts)
                : new EvidenceDraft(
                    EvidenceStream.Placement, recordKey, i == 1 ? EvidenceTransitions.Reserved : EvidenceTransitions.Committed, target, Activation, i, utc, NoFacts)),
        ];
        string binding = EvidenceManifest.ComputeUnitBinding(drafts);
        var members = new List<ManifestMember>();
        var heads = new Dictionary<(EvidenceStream, string), EvidenceReceipt>();
        foreach (EvidenceDraft draft in drafts)
        {
            var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["unitBinding"] = binding };
            EvidenceReceipt? predecessor = heads.GetValueOrDefault((draft.Stream, draft.RecordKey));
            var record = new EvidenceRecord(
                new EvidenceDraft(draft.Stream, draft.RecordKey, draft.Transition, draft.Target, draft.ActivationId, draft.Sequence, draft.Utc, facts),
                attempt,
                predecessor?.ContentHash ?? new string('0', 64));
            EvidenceReceipt receipt = await store.AppendAsync(record, Ct);
            members.Add(new ManifestMember(receipt, predecessor));
            heads[(draft.Stream, draft.RecordKey)] = receipt;
        }

        var manifest = new EvidenceManifest(attempt, Activation, binding, members, locks.Keys, []);
        ManifestReceipt manifestReceipt = await store.AppendManifestAsync(manifest, Ct);

        long sequence = await db.ScalarAsync<long>(
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) OUTPUT INSERTED.[AttemptSeq] VALUES (@a, @activation, @binding, @manifest, @count, @first);",
            new SqlParameter("@a", attempt),
            new SqlParameter("@activation", Activation),
            new SqlParameter("@binding", SqlDbType.Binary, 32) { Value = Convert.FromHexString(binding) },
            new SqlParameter("@manifest", SqlDbType.Binary, 32) { Value = Convert.FromHexString(manifestReceipt.ContentHash) },
            new SqlParameter("@count", SqlDbType.Int) { Value = catalogCount },
            new SqlParameter("@first", SqlDbType.BigInt) { Value = catalogFirst is long first ? first : DBNull.Value });
        foreach (PlacementLockKey key in locks.Keys)
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId]) VALUES (@class, @keyed, @seq, @a);",
                new SqlParameter("@class", SqlDbType.TinyInt) { Value = (byte)key.Class },
                new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(key.Keyed) },
                new SqlParameter("@seq", SqlDbType.BigInt) { Value = sequence },
                new SqlParameter("@a", attempt));
        }

        for (int i = 0; i < drafts.Length; i++)
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[Receipt] ([AttemptId], [Ordinal], [Stream], [RecordKey], [Sequence], [ContentHash]) VALUES (@a, @ordinal, @stream, @key, @sequence, @hash);",
                new SqlParameter("@a", attempt),
                new SqlParameter("@ordinal", SqlDbType.Int) { Value = i },
                new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)drafts[i].Stream },
                new SqlParameter("@key", SqlDbType.Binary, 32) { Value = Convert.FromHexString(drafts[i].RecordKey) },
                new SqlParameter("@sequence", SqlDbType.BigInt) { Value = drafts[i].Sequence },
                new SqlParameter("@hash", SqlDbType.Binary, 32) { Value = Convert.FromHexString(members[i].Receipt.ContentHash) });
        }

        return attempt;
    }

    // A key protector that delegates to another until Fail is set, then fails every call with a detail the caller must
    // never see.
    private sealed class FailingProtector(IPlacementKeyProtector inner) : IPlacementKeyProtector
    {
        public const string Detail = "protector-detail-7f3e";

        public bool Fail { get; set; }

        public string KeyId => inner.KeyId;

        public PlacementLockKey ProtectLock(PlacementLockClass lockClass, PlacementFrame frame) => Fail ? throw Failure() : inner.ProtectLock(lockClass, frame);

        public string ProtectRecordKey(PlacementFrame chainFrame) => Fail ? throw Failure() : inner.ProtectRecordKey(chainFrame);

        public string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest) => Fail ? throw Failure() : inner.ProtectFingerprint(canonicalRequest);

        public string ProtectLedgerLookup(PlacementFrame ledgerFrame) => Fail ? throw Failure() : inner.ProtectLedgerLookup(ledgerFrame);

        public string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey) => Fail ? throw Failure() : inner.ProtectIdempotencyKey(idempotencyKey);

        private static InvalidOperationException Failure() => new(Detail);
    }

    // The record key of a synthetic attempt's i-th placement genesis chain: one no provider writes.
    private static string GenesisKey(int i) => i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);

    // A ledger chain no provider writes: its ledger lock and evidence head lock (two keys), its record key and head lock.
    private static (PlacementLockSet Locks, string RecordKey, PlacementLockKey HeadLock) SyntheticChain(string name = "synthetic")
    {
        var fixture = new LedgerFixture(name);
        PlacementFrame frame = LedgerFrame(fixture);
        PlacementFrame chain = PlacementFrame.Chain(EvidenceChainKind.Ledger, frame);
        PlacementLockKey head = LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, chain);
        return (PlacementLockSet.Create([LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame), head]),
            LedgerFixture.Keys.ProtectRecordKey(chain), head);
    }

    private static PlacementFrame LedgerFrame(LedgerFixture fixture) =>
        PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, LedgerFixture.InteractionKind, fixture.Token);

    // The catalog over the test's units, with the ledger's key protector (one per deployment) and one registered shard,
    // the fixtures' target shard.
    private static readonly ShardAlias CatalogShard = ShardAlias.Parse(LedgerFixture.Alias);
    private static readonly PlacementKey CatalogKey = PlacementKey.CreatePartition(PlacementScope.Parse("reserve"));
    private static readonly QualifiedIdentity CatalogTarget = new(CatalogShard, ResourceType.Parse("Patient"), ResourceId.Parse("reserved-create"));
    private static readonly SentinelId CatalogSentinel = SentinelId.New();

    private static readonly ShardRegistry CatalogRegistry = ShardRegistry.Create(
        [
            new ShardOptions
            {
                Id = "east",
                Alias = LedgerFixture.Alias,
                BaseUrl = "https://east.example/fhir",
                Profile = "MicrosoftFhirServer",
                Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
            },
        ],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    private static SqlPlacementCatalog Catalog(SqlPlacementUnits units) => new(units, LedgerFixture.Keys, CatalogRegistry, 1);

    // The catalog claim's and the reservation's locks: CatalogKey's placement lock and assignment chain head, and the
    // target's and its sentinel's identity locks and chain heads.
    private static PlacementLockSet CatalogLocks() => CatalogLocks(CatalogKey, CatalogTarget, CatalogSentinel);

    private static PlacementLockSet CatalogLocks(PlacementKey key, QualifiedIdentity target, SentinelId sentinelId)
    {
        QualifiedIdentity sentinel = sentinelId.For(target);
        PlacementFrame placement = PlacementFrame.Placement(key);
        return PlacementLockSet.Create(
        [
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Placement, placement),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Assignment, placement)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(target)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(sentinel)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(target))),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(sentinel))),
        ]);
    }

    // Seeds a committed identity at CatalogTarget, placed by CatalogKey (whose assignment is seeded too), with a canonical
    // chain head at sequence 1: an attempt row, its receipt and the head, as a committed and sealed reservation left them.
    private static async Task SeedCommittedIdentityAsync(TestDatabase db, IdentityRecord identity)
    {
        PlacementFrame placement = PlacementFrame.Placement(CatalogKey);
        string placementKeyed = LedgerFixture.Keys.ProtectLock(PlacementLockClass.Placement, placement).Keyed;
        await db.ExecuteAsync(
            "INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@id, @key, @alias, 1, 1);",
            new SqlParameter("@id", Convert.FromHexString(placementKeyed)),
            new SqlParameter("@key", Convert.FromHexString(CatalogKey.Value)),
            new SqlParameter("@alias", CatalogShard.Value));
        await db.ExecuteAsync(
            """
            INSERT INTO [placement].[Identity] ([IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner])
            VALUES (@keyed, @alias, @type, @id, @key, 1, @state, @owner);
            """,
            new SqlParameter("@keyed", Convert.FromHexString(LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity.Identity)).Keyed)),
            new SqlParameter("@alias", identity.Identity.ShardAlias.Value),
            new SqlParameter("@type", identity.Identity.Type.Value),
            new SqlParameter("@id", identity.Identity.Id.Value),
            new SqlParameter("@key", Convert.FromHexString(placementKeyed)),
            new SqlParameter("@state", (byte)identity.State),
            new SqlParameter("@owner", Convert.FromHexString(identity.ReservationOwner.Value)));
        byte[] recordKey = Convert.FromHexString(
            LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity.Identity))));
        await db.ExecuteAsync(
            """
            INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
            VALUES (@attempt, @activation, @hash, @hash, 0, NULL);
            INSERT INTO [unit].[Receipt] ([AttemptId], [Ordinal], [Stream], [RecordKey], [Sequence], [ContentHash]) VALUES (@attempt, 0, 0, @key, 1, @hash);
            INSERT INTO [unit].[ChainHead] ([Stream], [RecordKey], [Sequence], [ContentHash], [AttemptId]) VALUES (0, @key, 1, @hash, @attempt);
            """,
            new SqlParameter("@attempt", Guid.NewGuid()),
            new SqlParameter("@activation", Activation),
            new SqlParameter("@key", recordKey),
            new SqlParameter("@hash", Enumerable.Repeat((byte)0x5a, 32).ToArray()));
    }

    private static Task<long> CounterAsync(TestDatabase db) => db.ScalarAsync<long>("SELECT [Value] FROM [placement].[CatalogCounter] WHERE [Singleton] = 1;");

    // The attempt and assignment counts and every identity's state: what a refused catalog unit must leave as it was.
    private static async Task<(int Attempts, int Assignments, string States)> CatalogRowsAsync(TestDatabase db) =>
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];"),
         await db.ScalarAsync<int>("SELECT COUNT(*) FROM [placement].[Assignment];"),
         await db.ScalarAsync<string>("SELECT CONCAT('', STRING_AGG(CONVERT(varchar(3), [State]), ',') WITHIN GROUP (ORDER BY [IdentityKeyId])) FROM [placement].[Identity];"));

    private static PlacementLockSet ClaimLocks(LedgerIntent intent)
    {
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, intent.Facts.StableCaller, intent.Facts.InteractionKind, intent.Facts.IdempotencyToken);
        return PlacementLockSet.Create(
        [
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame),
            .. intent.Facts.Identities.Select(identity => LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Ledger, frame)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame)),
        ]);
    }

    // The fixture's L under a new admission and the given identities.
    private static LedgerIntent IntentFor(LedgerFixture fixture, QualifiedIdentity[] identities)
    {
        Guid admission = Guid.NewGuid();
        return LedgerIntent.Create(
            LedgerFixture.Federation,
            new AdmissionBinding(fixture.LedgerKey, admission, fixture.Fingerprint, fixture.Target, DispatchInteraction.Update, identities),
            fixture.Facts(admissionId: admission, identities: identities),
            fixture.ClaimFactsFor(admission, identities),
            LedgerFixture.Keys);
    }

    // A "create" fixture's standalone create under a new admission, pinned to the given target: its one CreatePair names
    // the fixture's identity, sentinel and placement key, at the target's placement epoch.
    private static LedgerIntent CreateIntentFor(LedgerFixture fixture, Target target)
    {
        Guid admission = Guid.NewGuid();
        return LedgerIntent.Create(
            LedgerFixture.Federation,
            new AdmissionBinding(
                fixture.LedgerKey, admission, fixture.Fingerprint, target, DispatchInteraction.Create, fixture.Identities,
                new Dictionary<QualifiedIdentity, SentinelId> { [fixture.Identities[0]] = fixture.Sentinel }),
            fixture.Facts(admissionId: admission),
            fixture.ClaimFactsFor(admission, target: target),
            LedgerFixture.Keys);
    }

    // One opener per database, store, connection string and evidence timeout, so a test's ledger and its units are the same
    // opener: the ledger refuses a unit another opener opened.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Database, DurableEvidenceStore Store, string? ConnectionString, TimeSpan? EvidenceTimeout), SqlPlacementUnits> Openers = new();

    private static SqlPlacementUnits Units(TestDatabase db, DurableEvidenceStore store, string? connectionString = null, TimeSpan? evidenceTimeout = null) =>
        Openers.GetOrAdd(
            (db.Name, store, connectionString, evidenceTimeout),
            key => new SqlPlacementUnits(key.ConnectionString ?? db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, Long, key.Store, key.EvidenceTimeout));

    // The ledger over the given units (the default opener when omitted); its encryption counter connects directly, or on
    // connectionString when one is given.
    private static SqlMutationLedger Ledger(TestDatabase db, DurableEvidenceStore store, string? connectionString = null, SqlPlacementUnits? units = null) =>
        new(units ?? Units(db, store, connectionString), LedgerFixture.Federation, LedgerFixture.Keys,
            new ReplayFactSealing(Facts, new SqlEncryptionCounter(connectionString ?? db.ConnectionString)), store);

    private static SqlParameter Binary(string name, byte fill) => new(name, SqlDbType.Binary, 32) { Value = Enumerable.Repeat(fill, 32).ToArray() };

    private static Task<string> RowsAsync(TestDatabase db) =>
        db.ScalarAsync<string>(
            """
            SELECT CONCAT(
                'intent=', (SELECT COUNT(*) FROM [ledger].[Intent]),
                ' attempt=', (SELECT COUNT(*) FROM [unit].[Attempt]),
                ' receipt=', (SELECT COUNT(*) FROM [unit].[Receipt]),
                ' head=', (SELECT COUNT(*) FROM [unit].[ChainHead]),
                ' membership=', (SELECT COUNT(*) FROM [unit].[PendingMembership]),
                ' seal=', (SELECT COUNT(*) FROM [unit].[Seal]));
            """);

    // Every user table's row count, as "schema.table=count" in ordinal order.
    private static async Task<IReadOnlyList<string>> RowCountsAsync(TestDatabase db) =>
        [.. (await db.ColumnAsync(
            """
            DECLARE @counts nvarchar(max) = (
                SELECT STRING_AGG(CAST(CONCAT('SELECT N''', s.[name], '.', t.[name], '='' + CAST(COUNT_BIG(*) AS nvarchar(20)) FROM ', QUOTENAME(s.[name]), '.', QUOTENAME(t.[name])) AS nvarchar(max)), N' UNION ALL ')
                FROM sys.tables t JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]
                WHERE t.[is_ms_shipped] = 0);
            EXEC sp_executesql @counts;
            """)).Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<Guid>> AttemptsAsync(TestDatabase db) =>
        [.. (await db.ColumnAsync("SELECT CONVERT(varchar(36), [AttemptId]) FROM [unit].[Attempt] ORDER BY [AttemptSeq];")).Select(Guid.Parse)];

    private static Task<string> SealRowAsync(TestDatabase db, Guid attempt) =>
        db.ScalarAsync<string>("SELECT LOWER(CONVERT(varchar(64), [ContentHash], 2)) FROM [unit].[Seal] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempt));

    private static Task<int> KeysWithTwoUnsettledAsync(TestDatabase db) =>
        db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM (
                SELECT p.[KeyClass], p.[Keyed] FROM [unit].[PendingMembership] p
                WHERE NOT EXISTS (SELECT 1 FROM [unit].[Seal] s WHERE s.[AttemptId] = p.[AttemptId])
                GROUP BY p.[KeyClass], p.[Keyed] HAVING COUNT(*) > 1) unsettled;
            """);

    private static async Task InsertHeadAsync(TestDatabase db, Guid attempt, byte[] chain) =>
        await db.ExecuteAsync(
            """
            INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
            VALUES (@a, NEWID(), @hash, @hash, 0, NULL);
            INSERT INTO [unit].[ChainHead] ([Stream], [RecordKey], [Sequence], [ContentHash], [AttemptId]) VALUES (1, @key, 1, @hash, @a);
            """,
            new SqlParameter("@a", attempt), new SqlParameter("@key", SqlDbType.Binary, 32) { Value = chain }, Binary("@hash", 0x11));

    // Whether another session holds the application lock: APPLOCK_TEST from a fresh session reports it not grantable.
    private static async Task<bool> IsHeldAsync(TestDatabase db, string name) =>
        await db.ScalarAsync<int>("SELECT APPLOCK_TEST('public', @name, 'Exclusive', 'Session');", new SqlParameter("@name", name)) == 0;

    private Task<TestDatabase> ActivatedAsync(bool contained = false) =>
        sql.PreparedDatabaseAsync(
            async db =>
            {
                await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
                await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
                await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0);");
            },
            contained: contained);

    /// <summary>What one claim run reported.</summary>
    private sealed class ClaimRun
    {
        public int Bodies { get; set; }

        public bool? Won { get; set; }

        public SqlUnitCommit Commit { get; set; } = SqlUnitCommit.NotSent;

        public PlacementUnitOutcome Outcome { get; set; } = PlacementUnitOutcome.NotFinished;

        public SqlUnitStage? RefusedAt { get; set; }

        public long? AllocatedCatalogFirst { get; set; }

        // A create's: the assignment its catalog claim returned (its own or the key's existing one), the pair it reserved,
        // and whether its last body recorded the key's Assigned.
        public Assignment? Assignment { get; set; }

        public ReservedCreate? Pair { get; set; }

        public bool Assigned { get; set; }

        public Exception? Failure { get; set; }
    }

    /// <summary>A writer that stores an altered manifest in place of the one it is given, and reports its true receipt.</summary>
    private sealed class AlteringWriter(DurableEvidenceStore store, string alteration) : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) =>
            store.AppendAsync(record, cancellationToken);

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default)
        {
            ManifestMember[] members = [.. manifest.Members];
            IReadOnlyList<PlacementLockKey> keys = manifest.AffectedKeys.Keys;
            if (alteration == "a member")
            {
                EvidenceReceipt receipt = members[0].Receipt;
                members[0] = new ManifestMember(new EvidenceReceipt(receipt.BlobName, (receipt.ContentHash[0] == '0' ? "1" : "0") + receipt.ContentHash[1..]), members[0].Predecessor);
            }
            else
            {
                keys = PlacementLockSet.Create(
                    [.. keys, PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Placement, new string('f', 64), LedgerFixture.KeyId)]).Keys;
            }

            return store.AppendManifestAsync(
                new EvidenceManifest(manifest.AttemptId, manifest.ActivationId, manifest.UnitBinding, members, keys, manifest.Dependencies), cancellationToken);
        }

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            store.GetManifestAsync(attemptId, cancellationToken);

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) =>
            store.ReadRecordAsync(receipt, cancellationToken);

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) =>
            store.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            store.VerifySealAsync(attemptId, cancellationToken);
    }

    /// <summary>A writer that stores through the fake and counts every seal verification and seal append.</summary>
    private sealed class SealWatchingWriter(DurableEvidenceStore store) : IEvidenceWriter
    {
        private int _verifications;
        private int _appends;

        public int SealVerifications => Volatile.Read(ref _verifications);

        public int SealAppends => Volatile.Read(ref _appends);

        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) =>
            store.AppendAsync(record, cancellationToken);

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) =>
            store.AppendManifestAsync(manifest, cancellationToken);

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            store.GetManifestAsync(attemptId, cancellationToken);

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) =>
            store.ReadRecordAsync(receipt, cancellationToken);

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _appends);
            return store.AppendSealAsync(seal, cancellationToken);
        }

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _verifications);
            return store.VerifySealAsync(attemptId, cancellationToken);
        }
    }

    /// <summary>A writer that stores truthfully through the fake but reports a wrong receipt.</summary>
    private sealed class MisreportingWriter(DurableEvidenceStore store, string misreport) : IEvidenceWriter
    {
        public async Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default)
        {
            EvidenceReceipt actual = await store.AppendAsync(record, cancellationToken);
            return misreport switch
            {
                "another attempt's record path" => EvidenceReceipt.ForRecord(
                    Guid.NewGuid(), record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, actual.ContentHash),
                "a record hash of other bytes" => new EvidenceReceipt(actual.BlobName, Other(actual.ContentHash)),
                _ => actual,
            };
        }

        public async Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default)
        {
            ManifestReceipt actual = await store.AppendManifestAsync(manifest, cancellationToken);
            return misreport is "a manifest hash of other bytes" or "a manifest hash the store agrees on"
                ? new ManifestReceipt(actual.AttemptId, Other(actual.ContentHash))
                : actual;
        }

        // "A manifest hash the store agrees on": the read-back reports the same wrong hash as the append, with the true
        // manifest, so only the hash of the manifest's bytes can tell.
        public async Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            (EvidenceManifest Manifest, ManifestReceipt Receipt)? stored = await store.GetManifestAsync(attemptId, cancellationToken);
            return misreport == "a manifest hash the store agrees on" && stored is { } found
                ? (found.Manifest, new ManifestReceipt(found.Receipt.AttemptId, Other(found.Receipt.ContentHash)))
                : stored;
        }

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) =>
            store.ReadRecordAsync(receipt, cancellationToken);

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) =>
            store.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            store.VerifySealAsync(attemptId, cancellationToken);

        private static string Other(string hash) => (hash[0] == '0' ? "1" : "0") + hash[1..];
    }
}
