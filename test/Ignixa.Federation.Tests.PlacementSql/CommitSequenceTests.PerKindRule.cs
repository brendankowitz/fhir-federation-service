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

namespace Ignixa.Federation.Tests.PlacementSql;

// A3.3c-2c-2: what the per-kind rule, in R2's slot (the last staging rule, RefusedAt = CatalogCommitRefusal), still
// refuses. Each unit passes every earlier freeze step, appends its evidence and inserts its attempt with its range, and is
// refused just before COMMIT: every SQL write rolls back, the counter is unchanged, and the appended records and manifest
// stay in the store as orphans (noncanonical: no attempt row refers to them; under WORM they cannot be removed, #168).
// R2 refused each of these too, at the same stage; they held before the rule replaced it and hold after.
public sealed partial class CommitSequenceTests
{
    public static TheoryData<IdentityState> CommittedSuccessors => [IdentityState.Retired, IdentityState.Quarantined];

    // A transition of a committed target is a placement member after its chain's genesis, which a rebuild cannot restore
    // until #168: refused, with no version consumed.
    [Theory]
    [MemberData(nameof(CommittedSuccessors))]
    public async Task ATransitionOfACommittedTarget_StaysRefusedAtTheCatalogCommitRefusal_AndConsumesNoVersion(IdentityState next)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlPlacementCatalog catalog = Catalog(units);
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        await SeedCommittedIdentityAsync(db, committed);
        IReadOnlyList<string> before = await RowCountsAsync(db);
        long counterBefore = await CounterAsync(db);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(CatalogLocks(), Ct))
        {
            await catalog.TransitionAsync(committed, next, unit, Ct);
            unit.Changes.ShouldHaveSingleItem().Sequence.ShouldBe(2, "after the seeded genesis");

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(UnitDrafts.Of(unit), Ct));
            unit.RefusedAt.ShouldBe(SqlUnitStage.CatalogCommitRefusal);
            unit.AllocatedCatalogFirst.ShouldBe(counterBefore + 1, "the attempt insert allocated its range before the refusal");
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        (await RowCountsAsync(db)).ShouldBe(before, "every SQL write rolled back");
        (await CounterAsync(db)).ShouldBe(counterBefore, "no version consumed");
        store.Count(Boundary.Manifest).ShouldBe(1, "the orphan manifest");
    }

    public static TheoryData<string> BesideAValidCreate =>
        ["a placement member after genesis", "a ledger member after genesis", "an effective change no draft matches"];

    // A valid standalone create, which alone would commit, beside one thing the rule refuses: a transition of another,
    // committed identity (a placement member after genesis); a ledger record after its chain's genesis (in a unit with
    // catalog members, only a genesis ClaimFacts or Claimed is rebuilt); or an effective change registered with no
    // Placement draft for its record key (the effective changes and the Placement drafts must match one to one).
    [Theory]
    [MemberData(nameof(BesideAValidCreate))]
    public async Task AValidCreate_BesideWhatThePerKindRuleRefuses_IsRefusedAtTheCatalogCommitRefusal_AndLeavesNothing(string extra)
    {
        await using TestDatabase db = await ActivatedAsync();
        var store = new DurableEvidenceStore();
        SqlPlacementUnits units = Units(db, store);
        SqlMutationLedger ledger = Ledger(db, store, units: units);
        SqlPlacementCatalog catalog = Catalog(units);
        var fixture = new LedgerFixture(interactionKind: "create");
        QualifiedIdentity target = fixture.Identities[0];
        LedgerIntent intent = CreateIntentFor(fixture, new Target(CatalogShard, 1, 1));
        PlacementLockSet locks = CatalogLocks(fixture.Key, target, fixture.Sentinel).Union(ClaimLocks(intent));
        var committed = new IdentityRecord(CatalogTarget, CatalogKey, 1, IdentityState.Committed, ReservationOwner.Parse(new string('a', 64)));
        (PlacementLockSet chainLocks, string chainKey, PlacementLockKey chainHead) = SyntheticChain("after-genesis");
        Target chainTarget = new LedgerFixture().Target;
        switch (extra)
        {
            case "a placement member after genesis":
                await SeedCommittedIdentityAsync(db, committed);
                locks = locks.Union(CatalogLocks());
                break;
            case "a ledger member after genesis":
                (await AppendSyntheticAsync(units, chainLocks, chainHead, chainTarget, chainKey, (1, EvidenceTransitions.Dispatched)))
                    .ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
                locks = locks.Union(chainLocks);
                break;
        }

        IReadOnlyList<string> before = await RowCountsAsync(db);
        long counterBefore = await CounterAsync(db);
        int recordsBefore = store.Count(Boundary.Record);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeTrue();
            Assignment assignment = await catalog.ClaimAsync(fixture.Key, CatalogShard, 0, unit, Ct);
            await catalog.ReserveCreateAsync(target, fixture.Sentinel, fixture.Key, assignment.PlacementEpoch, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), unit, Ct);
            var drafts = new List<EvidenceDraft>();
            switch (extra)
            {
                case "a placement member after genesis":
                    await catalog.TransitionAsync(committed, IdentityState.Retired, unit, Ct);
                    break;
                case "a ledger member after genesis":
                    unit.RecordChange(new UnitChange(EvidenceStream.Ledger, chainKey, 2, EvidenceTransitions.Dispatched, chainTarget, NoFacts, chainHead));
                    drafts.Add(new EvidenceDraft(EvidenceStream.Ledger, chainKey, EvidenceTransitions.Dispatched, chainTarget, unit.ActivationId, 2, DateTimeOffset.UtcNow, NoFacts));
                    break;
                default:
                    unit.RecordEffectiveChange();
                    break;
            }

            EvidenceDraft[] evidence =
            [
                .. ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow),
                .. UnitDrafts.Of(unit).Where(draft => draft.Stream != EvidenceStream.Ledger),
                .. drafts,
            ];

            await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync(evidence, Ct));
            unit.CreatePairsMatched.ShouldBe(true, "the create's pair matches its claim");
            unit.RefusedAt.ShouldBe(SqlUnitStage.CatalogCommitRefusal, "the per-kind rule, after the appends and the attempt insert");
            unit.AllocatedCatalogFirst.ShouldBe(counterBefore + 1);
            unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
        }

        (await RowCountsAsync(db)).ShouldBe(before, "every SQL write rolled back");
        (await CounterAsync(db)).ShouldBe(counterBefore, "no version consumed");
        store.Count(Boundary.Record).ShouldBeGreaterThan(recordsBefore, "the orphan records");
    }
}
