using System.Data;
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
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;
using Boundary = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Boundary;
using Fault = Ignixa.Federation.Core.UnitTests.Evidence.DurableEvidenceStore.Fault;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// #178: every multi-key placement read seeks by key, so it never waits on another unit's uncommitted, unrelated rows.
/// </summary>
/// <remarks>
/// Each test has another transaction hold one uncommitted, unrelated row in every table the statement under test reads,
/// against otherwise nearly empty tables, where an unhinted plan may favour a scan. The read runs in a unit whose lock
/// timeout is <see cref="ShortLockWait"/>: a scan asks for a shared lock on the other transaction's row and waits, and
/// the wait ends as the payload-free 503 once the lock timeout expires. A seek touches only the keys it asks for. Each
/// test asserts the outcome a wait would change (no 503, the stage R2 refuses at, the settlement outcome), never the
/// time: the lock timeout bounds each lock wait, not the whole operation, so a slow runner must not fail a test that
/// never waited. The time is reported in the failure message only. The other transaction starts after the unit opens, except where opening the unit is the read under
/// test, so a wait is attributed to the statement under test. Each hinted read's empty or no-match case also runs with
/// its hint: a FORCESEEK the optimizer cannot satisfy fails to plan (error 8622). The unhinted results are from CI run
/// 52293629350 on 28d1ffc5, the experiment before any hint.
/// </remarks>
public sealed partial class CommitSequenceTests
{
    // The units' lock timeout in these tests: a read that waits on the other transaction fails after it.
    private static readonly TimeSpan ShortLockWait = TimeSpan.FromSeconds(3);

    // #178, item 1: the settlement barrier (SqlPlacementCatalog.Barrier) reads PendingMembership through CROSS APPLY TOP (1)
    // and Seal through NOT EXISTS, for every key a catalog read decided on. A create read with a requested shard decides on
    // the most keys a catalog read can (the key, its assignment and the destination identity). Each key has a committed,
    // sealed member, so the barrier probes the seal; the other transaction holds an unrelated membership row in every key
    // class and an unrelated seal. Observed red in CI without FORCESEEK (run 52293629350: the read failed after about 7 s,
    // waiting on the other transaction's rows): the unhinted barrier scans.
    [Fact]
    public async Task TheSettlementBarrier_SeeksPastAnotherTransactionsUncommittedMembershipAndSeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        await SeedCommittedIdentityAsync(db, committed);
        await SeedSealedMembershipAsync(
            db,
            [
                LedgerFixture.Keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(CatalogKey)),
                LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(CatalogTarget)),
            ]);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals);

        (RoutingSnapshot? snapshot, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(
            () => catalog.ReadAsync(new CreatePlacement(CatalogTarget.Type, CatalogTarget.Id, CatalogKey, CatalogShard), unit, Ct));

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"the read failed after {elapsed}: it waited on the other transaction's rows"));
        snapshot!.Identities.ShouldBe([committed]);
    }

    // #178, item 2: the owner probe (SqlPlacementCatalog.OwnerProbeBranch) joins a VALUES list of one (alias, keyed id) per
    // registered shard, 64 here, to Identity, and each identity to its key's Assignment (ia) and the CreatePair it is the
    // target of (p). The key's owner is the last shard registered, and the destination identity is there, so every join
    // runs; the other transaction holds an unrelated assignment, two identities and their pair. Passed in CI without a hint
    // (run 52293629350), but the public paths bind only one key and one owner row past the VALUES list, so that is weak
    // evidence; FORCESEEK is there because #178 requires it.
    [Fact]
    public async Task TheOwnerProbe_OfManyShards_SeeksPastAnotherTransactionsUncommittedCatalogRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        var catalog = new SqlPlacementCatalog(units, LedgerFixture.Keys, ManyShards(63), 1);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        await SeedCommittedIdentityAsync(db, committed);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Catalog);

        (RoutingSnapshot? snapshot, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(
            () => catalog.ReadAsync(new CreatePlacement(CatalogTarget.Type, CatalogTarget.Id, CatalogKey, null), unit, Ct));

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"the read failed after {elapsed}: it waited on the other transaction's rows"));
        snapshot!.Identities.ShouldBe([committed]);
    }

    public static TheoryData<string> IdentityReads => ["a lookup", "a reservation"];

    // #178, item 3: the identity read (SqlPlacementCatalog.IdentityBranch) joins a VALUES list of names to Identity, with
    // the same ia and p joins. A lookup reads one name; a reservation reads two (the target and its sentinel), the most any
    // read binds, beside the key's assignment. The other transaction holds an unrelated assignment, two identities and
    // their pair. A reservation then inserts its two identities and their pair, which take only their own new keys.
    // Passed in CI without a hint (run 52293629350), but the public paths bind at most two names, so that is weak evidence;
    // FORCESEEK is there because #178 requires it.
    [Theory]
    [MemberData(nameof(IdentityReads))]
    public async Task TheIdentityRead_SeeksPastAnotherTransactionsUncommittedCatalogRows(string read)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        await SeedCommittedIdentityAsync(db, committed);
        var reserved = new QualifiedIdentity(CatalogShard, ResourceType.Parse("Patient"), ResourceId.Parse("seek-reserve"));
        SentinelId sentinel = SentinelId.New();

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(
            read == "a lookup" ? CatalogLocks() : CatalogLocks(CatalogKey, reserved, sentinel), Ct);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Catalog);

        (object? result, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync<object?>(async () => read == "a lookup"
            ? await catalog.FindIdentityAsync(CatalogTarget, unit, Ct)
            : await catalog.ReserveCreateAsync(reserved, sentinel, CatalogKey, 1, ReservationOwner.Parse(new string('a', 64)), unit, Ct));

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"the read failed after {elapsed}: it waited on the other transaction's rows"));
        if (read == "a lookup")
        {
            result.ShouldBe(committed);
        }
        else
        {
            result.ShouldBeOfType<ReservedCreate>().Target.Identity.ShouldBe(reserved);
        }
    }

    // #178, to check: opening a unit reads the latest attempt on every locked key (SqlPlacementUnits.LatestAttempt), one
    // key per statement, its seal through EXISTS. Sixty-four keys, each with a committed, sealed member; the other
    // transaction, started before the unit opens, holds an unrelated membership row in every key class and an unrelated seal.
    // Passed in CI without a hint (run 52293629350), but a unit can open with thousands of keys and the plan depends on the
    // key count and the statistics, so one run of 64 keys is weak evidence: it is hinted (FORCESEEK) all the same.
    [Fact]
    public async Task OpeningAUnit_OfManyKeys_SeeksPastAnotherTransactionsUncommittedMembershipAndSeals()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        PlacementLockKey[] keys = ManyKeys();
        await SeedSealedMembershipAsync(db, keys);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals);

        (SqlPlacementUnitOfWork? unit, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(
            () => units.BeginAsync(PlacementLockSet.Create(keys), Ct));
        await using SqlPlacementUnitOfWork? opened = unit;

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"opening failed after {elapsed}: it waited on the other transaction's rows"));
        opened.ShouldNotBeNull();
    }

    public static TheoryData<string> LedgerReadNeighbours => ["memberships and seals", "receipts", "intents and identities"];

    // #178, to check: a ledger read reads the latest attempt on its ledger key (SqlMutationLedger.LatestLedgerAttempt:
    // PendingMembership, and Seal through EXISTS), then its claim's two receipts by position
    // (SqlMutationLedger.ReadClaimReceipts: Receipt, IN two record keys, through UQ_Receipt_Position). One case per
    // statement: the other transaction holds unrelated rows only in the tables that statement reads. A third case (Juniper,
    // #186) holds another intent and its identities for the replay read (SqlMutationLedger.ReadIntent: the intent by
    // primary key, then its identities on the prefix of PK_OperationIdentity, hinted). In CI without a hint
    // (run 52293629350) the latest-attempt case passed and the receipts case failed after about 7 s, waiting on the other
    // transaction's receipt: the unhinted claim-receipt read scans. Both are hinted now; the latest-attempt read because it
    // reads PendingMembership, where other units' uncommitted rows are, and one passing run is weak evidence.
    [Theory]
    [MemberData(nameof(LedgerReadNeighbours))]
    public async Task ALedgerRead_SeeksPastAnotherTransactionsUncommittedRows(string neighbours)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        var fixture = new LedgerFixture();
        (await ClaimAsync(units, ledger, fixture.Intent())).Won.ShouldBe(true);
        (await RowsAsync(db)).ShouldBe(SealedClaim);

        await using UncommittedNeighbours held = await UncommittedNeighbours.HoldAsync(
            db,
            neighbours switch
            {
                "receipts" => Neighbours.Receipts,
                "intents and identities" => Neighbours.Ledger,
                _ => Neighbours.Memberships | Neighbours.Seals,
            });

        (LedgerRecord? record, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(
            () => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"the read failed after {elapsed}: it waited on the other transaction's rows"));
        record.ShouldNotBeNull().Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    // #178, Juniper on #186: a claim reads back what it wrote under L (SqlMutationLedger.VerifyIdentities: its identities,
    // on the prefix of PK_OperationIdentity, hinted) while another transaction holds another intent and its identities,
    // uncommitted. A scan would wait on them and end as a 503; the claim must win and commit.
    [Fact]
    public async Task ALedgerClaim_SeeksPastAnotherTransactionsUncommittedIdentities()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        ClaimRun run;
        await using (UncommittedNeighbours held = await UncommittedNeighbours.HoldAsync(db, Neighbours.Ledger))
        {
            run = await ClaimAsync(units, ledger, new LedgerFixture().Intent());
        }

        run.Failure.ShouldBeNull();
        run.Won.ShouldBe(true);
        run.Commit.ShouldBe(SqlUnitCommit.Committed);
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // #178, to check: staging a commit reads each chain's head (SqlPlacementUnitOfWork.ReadHead: ChainHead by key, its
    // Attempt, and its Receipt by position through UQ_Receipt_Position). A transition of a committed identity stages
    // sequence 2 on a chain whose head is there, so both joins run. The transition's own reads run before the other
    // transaction starts; it then holds an unrelated attempt, receipt and head while the unit commits. The catalog commit
    // refusal (R2, the per-kind rule since A3.3c-2c-2: a placement member after genesis) refuses the commit after every
    // staging statement, so a refusal there is the expected outcome, and any earlier stage names the
    // statement that waited. Observed red in CI without FORCESEEK (run 52293629350: refused at the chain head read after
    // about 7 s): the unhinted Receipt join scans.
    [Fact]
    public async Task TheChainHeadRead_SeeksPastAnotherTransactionsUncommittedRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        await SeedCommittedIdentityAsync(db, committed);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct);
        await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.ChainHeads | Neighbours.Receipts);

        (bool _, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(async () =>
        {
            await unit.CommitAsync(UnitDrafts.Of(unit), Ct);
            return true;
        });

        unit.RefusedAt.ShouldBe(
            SqlUnitStage.CatalogCommitRefusal,
            string.Create(CultureInfo.InvariantCulture, $"refused after {elapsed}: a stage that waited on the other transaction's rows"));
        failure.ShouldNotBeNull("the catalog commit refusal refuses the transition");
    }

    // #178, to check: settlement (SqlAttemptSettler) reads the attempt row, its membership (IX_PendingMembership_AttemptId),
    // its receipts and its seal by attempt id, then each member's receipt by position and the manifest hash. The other
    // transaction holds an unrelated attempt, membership in every key class, receipt and seal. Passed in CI without a hint
    // (run 52293629350). The reads that return several rows (the attempt's membership and receipts) and the position read
    // are hinted now; the attempt, seal and manifest-hash reads are single rows by primary key and stay unhinted. This
    // attempt's one member has no external predecessor, so the position read does not run here (see below).
    [Fact]
    public async Task Settlement_SeeksPastAnotherTransactionsUncommittedRows()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        Guid attempt = await CommitSyntheticAttemptAsync(db, store, n: 0, catalogCount: 0, catalogFirst: null);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(
            db, Neighbours.Memberships | Neighbours.Seals | Neighbours.Receipts);

        (AttemptOutcome outcome, PlacementUnavailableException? failure, TimeSpan elapsed) = await TimedAsync(() => units.Settler.SettleAsync(attempt, Ct));

        failure.ShouldBeNull(string.Create(CultureInfo.InvariantCulture, $"settlement failed after {elapsed}: it waited on the other transaction's rows"));
        outcome.ShouldBe(AttemptOutcome.CommittedSealed);
    }

    public static TheoryData<string> EmptyOrHeld => ["empty tables", "another transaction's uncommitted rows"];

    // #178, parent: every unit reads each chain's head, and a claim's two chains have none yet. The hinted Receipt join
    // must still plan (no 8622) and the read must find no head, or the claim's genesis records could not commit. Run on
    // empty tables, and with another transaction holding an unrelated head and receipt. A wait or a plan failure is a 503.
    [Theory]
    [MemberData(nameof(EmptyOrHeld))]
    public async Task TheChainHeadRead_OfAChainWithNoHeadYet_PlansAndFindsNone(string tables)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        ClaimRun run;
        await using (UncommittedNeighbours? held = tables == "empty tables" ? null : await UncommittedNeighbours.HoldAsync(db, Neighbours.ChainHeads | Neighbours.Receipts))
        {
            run = await ClaimAsync(units, ledger, new LedgerFixture().Intent());
        }

        run.Failure.ShouldBeNull();
        run.Won.ShouldBe(true);
        run.Commit.ShouldBe(SqlUnitCommit.Committed, "both chains had no head, so their genesis records committed");
        (await RowsAsync(db)).ShouldBe(SealedClaim);
    }

    // #178, parent: the hinted catalog statements on keys with nothing stored. A create read with a requested shard runs
    // the owner probe over 64 owners (no assignment at the key), the identity read (no row) and the barrier (no
    // membership); a lookup runs the identity read alone. Each must plan and find nothing. Run on empty tables, and with
    // another transaction holding unrelated catalog rows, memberships and a seal.
    [Theory]
    [MemberData(nameof(EmptyOrHeld))]
    public async Task ACatalogReadOfKeysWithNothingStored_PlansAndFindsNothing(string tables)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        var catalog = new SqlPlacementCatalog(units, LedgerFixture.Keys, ManyShards(63), 1);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct);
        await using UncommittedNeighbours? held = tables == "empty tables"
            ? null
            : await UncommittedNeighbours.HoldAsync(db, Neighbours.Catalog | Neighbours.Memberships | Neighbours.Seals);

        RoutingSnapshot snapshot = await catalog.ReadAsync(new CreatePlacement(CatalogTarget.Type, CatalogTarget.Id, CatalogKey, CatalogShard), unit, Ct);
        IdentityRecord? found = await catalog.FindIdentityAsync(CatalogTarget, unit, Ct);

        snapshot.Assignments.ShouldBeEmpty();
        snapshot.Identities.ShouldBeEmpty();
        found.ShouldBeNull();
    }

    // #178, parent: the barrier's Seal probe with no match. The key's latest attempt has no seal, so the hinted NOT EXISTS
    // finds none and the barrier asks for that attempt's settlement, which a plan failure or a wait (both 503) cannot
    // pass for. The unit locks other keys, so it opens without the signal; the other transaction holds an unrelated
    // membership in every key class and an unrelated seal.
    [Fact]
    public async Task TheBarrier_OnAMemberWithNoSeal_PlansAndAsksForItsSettlement()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        Guid unsealed = await SeedMembershipAsync(
            db, [LedgerFixture.Keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(CatalogKey))], withSeal: false);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(SyntheticChain().Locks, Ct);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals);

        PlacementSettlementRequiredException settle = await Should.ThrowAsync<PlacementSettlementRequiredException>(
            () => catalog.ReadAsync(new ReplacePlacement(CatalogTarget, CatalogKey), unit, Ct));
        settle.PredecessorAttemptId.ShouldBe(unsealed);
    }

    // #178, parent: the claim-receipt read when no receipt is there. Through the ledger a read that finds no receipt is a
    // 503 by design, which a plan failure would also be, so the statement runs here as the ledger runs it, on a
    // read-committed transaction with a 3-second lock timeout: it must plan and return no row. Run on empty tables, and
    // with another transaction holding an unrelated receipt.
    [Theory]
    [MemberData(nameof(EmptyOrHeld))]
    public async Task TheClaimReceiptRead_OfNoReceipts_PlansAndFindsNone(string tables)
    {
        await using TestDatabase db = await ActivatedAsync();
        await using UncommittedNeighbours? held = tables == "empty tables" ? null : await UncommittedNeighbours.HoldAsync(db, Neighbours.Receipts);
        await using SqlConnection connection = await ReadCommittedAsync(db);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
        await using var read = new SqlCommand(SqlMutationLedger.ReadClaimReceipts, connection, transaction);
        read.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)1 });
        read.Parameters.Add(Binary("@claimed", 0x21));
        read.Parameters.Add(Binary("@claimFacts", 0x22));

        await using SqlDataReader rows = await read.ExecuteReaderAsync(Ct);
        (await rows.ReadAsync(Ct)).ShouldBeFalse();
    }

    // #178, parent: opening a unit on keys with no member. The hinted latest-attempt read must plan and find none, so the
    // unit opens with no settlement to ask for. Sixty-four keys, on empty tables and with another transaction holding an
    // unrelated membership in every key class and an unrelated seal.
    [Theory]
    [MemberData(nameof(EmptyOrHeld))]
    public async Task OpeningAUnit_OnKeysWithNoMember_PlansAndFindsNone(string tables)
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = SeekUnits(db, new DurableEvidenceStore());
        await using UncommittedNeighbours? held = tables == "empty tables" ? null : await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(PlacementLockSet.Create(ManyKeys()), Ct);

        Should.NotThrow(unit.ThrowIfSettlementRequired);
    }

    // #178, parent: opening a unit on a key whose latest member has no seal. The hinted EXISTS on Seal finds none, and the
    // unit opens asking for that attempt's settlement, which a plan failure or a wait (both 503) cannot pass for.
    [Fact]
    public async Task OpeningAUnit_OnAMemberWithNoSeal_PlansAndAsksForItsSettlement()
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = SeekUnits(db, new DurableEvidenceStore());
        PlacementLockKey[] keys = ManyKeys();
        Guid unsealed = await SeedMembershipAsync(db, [keys[^1]], withSeal: false);
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals);

        await using SqlPlacementUnitOfWork unit = await units.BeginAsync(PlacementLockSet.Create(keys), Ct);

        Should.Throw<PlacementSettlementRequiredException>(unit.ThrowIfSettlementRequired).PredecessorAttemptId.ShouldBe(unsealed);
    }

    // #178, parent: the ledger's latest-attempt read with no member, and with a member that has no seal. Through the ledger
    // both are a 503 by design, which a plan failure would also be, so the statement runs here as the ledger runs it, on a
    // read-committed transaction with a 3-second lock timeout: no member returns no row, an unsealed member returns 0.
    [Theory]
    [InlineData("no member", false)]
    [InlineData("no member", true)]
    [InlineData("a member with no seal", true)]
    public async Task TheLedgerLatestAttemptRead_WithNoMatch_PlansAndFindsNone(string member, bool held)
    {
        await using TestDatabase db = await ActivatedAsync();
        PlacementLockKey ledgerLock = SyntheticChain().Locks.Keys.Single(key => key.Class == PlacementLockClass.Ledger);
        if (member == "a member with no seal")
        {
            await SeedMembershipAsync(db, [ledgerLock], withSeal: false);
        }

        await using UncommittedNeighbours? neighbours = held ? await UncommittedNeighbours.HoldAsync(db, Neighbours.Memberships | Neighbours.Seals) : null;
        await using var connection = await ReadCommittedAsync(db);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
        await using var read = new SqlCommand(SqlMutationLedger.LatestLedgerAttempt, connection, transaction);
        read.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(ledgerLock.Keyed) });

        object? settled = await read.ExecuteScalarAsync(Ct);

        settled.ShouldBe(member == "no member" ? null : 0);
    }

    // #178, parent: settlement's reads with nothing in SQL. The attempt's manifest is durable but its unit rolled back, so
    // the attempt read finds no row and settlement is Uncertain, which a plan failure cannot pass for: the batch with the
    // hinted membership and receipt reads is compiled whole, so an unsatisfiable hint fails it with 8622, a 503, before
    // any row. Settlement stops at the missing attempt without reading the later results, so this does not show those two
    // reads never wait; the settlement tests that seal (above and below) read every result under held rows. The other
    // transaction holds an unrelated attempt, memberships, receipts and a seal.
    [Fact]
    public async Task Settlement_OfAnAttemptWithNoRows_PlansAndFindsNone()
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        store.FailNext(Boundary.Manifest, Fault.LoseResponse);
        (await ClaimAsync(units, Ledger(db, store, units: units), new LedgerFixture().Intent())).Commit.ShouldBe(SqlUnitCommit.RolledBack);
        Guid attempt = store.ManifestAttempts().Single();
        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(
            db, Neighbours.Memberships | Neighbours.Seals | Neighbours.Receipts);

        (await units.Settler.SettleAsync(attempt, Ct)).ShouldBe(AttemptOutcome.Uncertain);
    }

    public static TheoryData<string> Predecessors => ["there", "gone"];

    // #178, parent and Copilot: settlement's position read (SqlAttemptSettler.ReadPosition: Receipt by UQ_Receipt_Position
    // and a key lookup) and its dependency read (ReadManifestHash: the attempt row by primary key), which a ledger-only
    // first attempt never runs. The second attempt on a chain commits but its seal fails; its member's predecessor is the
    // first attempt's record, and its manifest depends on the first attempt's. Settlement reads that receipt by position
    // and then the first manifest's hash: with the receipt there, it seals; gone (the receipt deleted), it finds none and
    // is Uncertain. A plan failure or a wait is a 503 instead. The other transaction holds an unrelated attempt,
    // memberships, a receipt in each stream and a seal. Not run in the unhinted experiment.
    [Theory]
    [MemberData(nameof(Predecessors))]
    public async Task Settlement_ReadsAnExternalPredecessorByPosition_WithASeek(string predecessor)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = SeekUnits(db, store);
        (PlacementLockSet locks, string recordKey, PlacementLockKey headLock) = SyntheticChain();
        Target target = new LedgerFixture().Target;
        (await AppendSyntheticAsync(units, locks, headLock, target, recordKey, (1, EvidenceTransitions.Dispatched))).ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        store.FailNext(Boundary.Seal, Fault.FailBeforeWrite);
        await Should.ThrowAsync<PlacementUnavailableException>(() => AppendSyntheticAsync(units, locks, headLock, target, recordKey, (2, EvidenceTransitions.Dispatched)));
        IReadOnlyList<Guid> attempts = await AttemptsAsync(db);
        EvidenceManifest second = (await store.GetManifestAsync(attempts[1], Ct))!.Value.Manifest;
        second.Members.Single().Predecessor!.AttemptId.ShouldBe(attempts[0], "an external predecessor: the position read runs");
        second.Dependencies.Single().AttemptId.ShouldBe(attempts[0], "a dependency: the manifest-hash read runs");
        if (predecessor == "gone")
        {
            await db.ExecuteAsync("DELETE FROM [unit].[Receipt] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempts[0]));
        }

        await using UncommittedNeighbours neighbours = await UncommittedNeighbours.HoldAsync(
            db, Neighbours.Memberships | Neighbours.Seals | Neighbours.Receipts);

        (await units.Settler.SettleAsync(attempts[1], Ct)).ShouldBe(predecessor == "there" ? AttemptOutcome.CommittedSealed : AttemptOutcome.Uncertain);
    }

    // Sixty-four identity lock keys no test writes under.
    private static PlacementLockKey[] ManyKeys() =>
    [
        .. Enumerable.Range(1, 64).Select(i => LedgerFixture.Keys.ProtectLock(
            PlacementLockClass.Identity,
            PlacementFrame.Exact(new QualifiedIdentity(CatalogShard, ResourceType.Parse("Patient"), ResourceId.Parse(string.Create(CultureInfo.InvariantCulture, $"seek-{i}")))))),
    ];

    // A connection whose lock waits end after ShortLockWait, as a unit's do.
    private static async Task<SqlConnection> ReadCommittedAsync(TestDatabase db)
    {
        var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var wait = new SqlCommand("SET LOCK_TIMEOUT 3000;", connection);
        await wait.ExecuteNonQueryAsync(Ct);
        return connection;
    }

    // Units whose lock waits end after ShortLockWait. Not the shared opener: its waits are long.
    private static SqlPlacementUnits SeekUnits(TestDatabase db, DurableEvidenceStore store) =>
        new(db.ConnectionString, db.Name, Activation, LedgerFixture.Keys, ShortLockWait, store);

    // The read under test, and its time for a failure message. A read that waited on the other transaction fails as the
    // payload-free 503; the time is not asserted.
    private static async Task<(T? Result, PlacementUnavailableException? Failure, TimeSpan Elapsed)> TimedAsync<T>(Func<Task<T>> read)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            T result = await read();
            return (result, null, timer.Elapsed);
        }
        catch (PlacementUnavailableException failure)
        {
            return (default, failure, timer.Elapsed);
        }
    }

    // A registry of `others` shards and then the fixtures' target shard, last.
    private static ShardRegistry ManyShards(int others) => ShardRegistry.Create(
        [
            .. Enumerable.Range(1, others).Select(i => Shard(
                string.Create(CultureInfo.InvariantCulture, $"shard{i}"), string.Create(CultureInfo.InvariantCulture, $"s{i}"))),
            Shard("east", LedgerFixture.Alias),
        ],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    private static ShardOptions Shard(string id, string alias) => new()
    {
        Id = id,
        Alias = alias,
        BaseUrl = string.Create(CultureInfo.InvariantCulture, $"https://{alias}.example/fhir"),
        Profile = "MicrosoftFhirServer",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
    };

    // One committed, sealed attempt that is a member on every given key, so a read of the latest attempt on any of them
    // finds a settled one and probes its seal.
    private static Task<Guid> SeedSealedMembershipAsync(TestDatabase db, IEnumerable<PlacementLockKey> keys) => SeedMembershipAsync(db, keys, withSeal: true);

    // One committed attempt that is a member on every given key, sealed or not.
    private static async Task<Guid> SeedMembershipAsync(TestDatabase db, IEnumerable<PlacementLockKey> keys, bool withSeal)
    {
        Guid attempt = Guid.NewGuid();
        long sequence = await db.ScalarAsync<long>(
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) OUTPUT INSERTED.[AttemptSeq] VALUES (@a, @activation, @hash, @hash, 0, NULL);",
            new SqlParameter("@a", attempt),
            new SqlParameter("@activation", Activation),
            Binary("@hash", 0x5c));
        foreach (PlacementLockKey key in keys)
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId]) VALUES (@class, @keyed, @seq, @a);",
                new SqlParameter("@class", SqlDbType.TinyInt) { Value = (byte)key.Class },
                new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(key.Keyed) },
                new SqlParameter("@seq", SqlDbType.BigInt) { Value = sequence },
                new SqlParameter("@a", attempt));
        }

        if (withSeal)
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) VALUES (@a, @hash, @hash);",
                new SqlParameter("@a", attempt),
                Binary("@hash", 0x5c));
        }

        return attempt;
    }

    /// <summary>The tables in which <see cref="UncommittedNeighbours"/> holds an unrelated row.</summary>
    [Flags]
    private enum Neighbours
    {
        /// <summary>An assignment, two identities under it and their create pair.</summary>
        Catalog = 1,

        /// <summary>
        /// A receipt in each stream, so a read that sought on the stream alone would still pass one in its own stream.
        /// Every unit-table row belongs to one unrelated attempt row, also held.
        /// </summary>
        Receipts = 2,

        /// <summary>A chain head in each stream.</summary>
        ChainHeads = 4,

        /// <summary>A pending membership row in each of the four key classes.</summary>
        Memberships = 8,

        /// <summary>A seal.</summary>
        Seals = 16,

        /// <summary>
        /// An intent and two operation identities under it, at the all-zero ledger key, below every key a test uses: a
        /// claim's existence check (UPDLOCK, HOLDLOCK) locks the range up to the next key, so a held row above the claim's
        /// key would make it wait by that serialization, not by a scan.
        /// </summary>
        Ledger = 32,
    }

    /// <summary>
    /// Another transaction's uncommitted rows, on keys no test reads, held until disposed (rolled back). A read that scans
    /// a table holding one asks for a shared lock on it and waits.
    /// </summary>
    private sealed class UncommittedNeighbours : IAsyncDisposable
    {
        private const string Hold =
            """
            IF @catalog = 1
            BEGIN
                INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@a, 0x01, 'k7q2', 1, 1);
                INSERT INTO [placement].[Identity] ([IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner])
                VALUES (@t, 'k7q2', 'Patient', 'neighbour-target', @a, 1, 0, @o), (@s, 'k7q2', 'Patient', 'neighbour-other', @a, 1, 0, @o);
                INSERT INTO [placement].[CreatePair] ([TargetKeyId], [SentinelKeyId], [ExpectedOwner]) VALUES (@t, @s, @o);
            END;
            IF @ledger = 1
            BEGIN
                DECLARE @admission uniqueidentifier = NEWID();
                INSERT INTO [ledger].[Intent] ([LedgerKey], [State], [AdmissionId], [TargetShardAlias], [TargetGeneration], [TargetEpoch], [FactsKeyVersion], [Facts])
                VALUES (@l, 'Claimed', @admission, 'k7q2', 1, 1, 1, 0x01);
                INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey]) VALUES (@l, @admission, @t), (@l, @admission, @s);
            END;
            IF (@receipts | @heads | @memberships | @seals) = 1
            BEGIN
                INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
                VALUES (@attempt, NEWID(), @o, @o, 0, NULL);
                DECLARE @seq bigint = SCOPE_IDENTITY();
                IF @receipts = 1
                    INSERT INTO [unit].[Receipt] ([AttemptId], [Ordinal], [Stream], [RecordKey], [Sequence], [ContentHash])
                    VALUES (@attempt, 0, 0, @k, 1, @o), (@attempt, 1, 1, @k, 1, @o);
                IF @heads = 1
                    INSERT INTO [unit].[ChainHead] ([Stream], [RecordKey], [Sequence], [ContentHash], [AttemptId]) VALUES (0, @k, 1, @o, @attempt), (1, @k, 1, @o, @attempt);
                IF @memberships = 1
                    INSERT INTO [unit].[PendingMembership] ([KeyClass], [Keyed], [AttemptSeq], [AttemptId])
                    VALUES (1, @k, @seq, @attempt), (2, @k, @seq, @attempt), (3, @k, @seq, @attempt), (4, @k, @seq, @attempt);
                IF @seals = 1
                    INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) VALUES (@attempt, @o, @o);
            END;
            """;

        private readonly SqlConnection _connection;
        private readonly SqlTransaction _transaction;

        private UncommittedNeighbours(SqlConnection connection, SqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<UncommittedNeighbours> HoldAsync(TestDatabase db, Neighbours tables)
        {
            var connection = new SqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
            await using (var hold = new SqlCommand(Hold, connection, transaction))
            {
                hold.Parameters.Add(Flag("@catalog", tables.HasFlag(Neighbours.Catalog)));
                hold.Parameters.Add(Flag("@receipts", tables.HasFlag(Neighbours.Receipts)));
                hold.Parameters.Add(Flag("@heads", tables.HasFlag(Neighbours.ChainHeads)));
                hold.Parameters.Add(Flag("@memberships", tables.HasFlag(Neighbours.Memberships)));
                hold.Parameters.Add(Flag("@seals", tables.HasFlag(Neighbours.Seals)));
                hold.Parameters.Add(Flag("@ledger", tables.HasFlag(Neighbours.Ledger)));
                hold.Parameters.Add(Binary("@a", 0xf1));
                hold.Parameters.Add(Binary("@t", 0xf2));
                hold.Parameters.Add(Binary("@s", 0xf3));
                hold.Parameters.Add(Binary("@k", 0xf4));
                hold.Parameters.Add(Binary("@o", 0xbb));
                hold.Parameters.Add(Binary("@l", 0x00));
                hold.Parameters.Add(new SqlParameter("@attempt", Guid.NewGuid()));
                await hold.ExecuteNonQueryAsync(Ct);
            }

            return new UncommittedNeighbours(connection, transaction);
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.RollbackAsync(CancellationToken.None);
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }

        private static SqlParameter Flag(string name, bool value) => new(name, SqlDbType.Bit) { Value = value };
    }
}
