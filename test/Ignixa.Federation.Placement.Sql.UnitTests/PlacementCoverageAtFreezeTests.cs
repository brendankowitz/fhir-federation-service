using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// A3.3c-2c-1: the unit's freeze-time placement coverage. Its placement geneses must be exactly what the pairs its winning
/// claims owe derive (<see cref="PlacementCoverage.Match"/>, the rule a rebuild applies), so a unit commits only what a
/// rebuild restores. The changes here are fabricated, through the same Core derivations the catalog records with.
/// </summary>
public sealed class PlacementCoverageAtFreezeTests
{
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-identity.1");
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly PlacementKey Key = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));
    private static readonly ReservationOwner OtherOwner = ReservationOwner.Parse(new string('b', 64));

    [Fact]
    public void AFreshCreate_ItsAssignedAndBothReserved_IsCovered()
    {
        ReservedCreate pair = Pair(East, "p1", 1);

        UnitChanges.PlacementCovered(Keys, [pair], [Assigned(Key, East), .. Reserved(pair)]).ShouldBeTrue();
    }

    [Fact]
    public void ACreateUnderAnExistingKey_WithNoAssigned_IsCovered()
    {
        // The key's assignment already exists at epoch 3: the unit reserves under it and writes no Assigned.
        ReservedCreate pair = Pair(East, "p1", 3);

        UnitChanges.PlacementCovered(Keys, [pair], Reserved(pair)).ShouldBeTrue();
    }

    [Fact]
    public void TwoCreatesUnderOneKey_OnDifferentShards_AreRefused()
    {
        ReservedCreate east = Pair(East, "p1", 1);
        ReservedCreate west = Pair(West, "p2", 1, OtherOwner);

        UnitChanges.PlacementCovered(Keys, [east, west], [.. Reserved(east), .. Reserved(west)]).ShouldBeFalse();
    }

    [Fact]
    public void TwoCreatesUnderOneKey_AtDifferentEpochs_AreRefused()
    {
        ReservedCreate first = Pair(East, "p1", 2);
        ReservedCreate second = Pair(East, "p2", 3, OtherOwner);

        UnitChanges.PlacementCovered(Keys, [first, second], [.. Reserved(first), .. Reserved(second)]).ShouldBeFalse();
    }

    [Fact]
    public void AnAssigned_BesideACommonEpochOf2_IsRefused()
    {
        // A create that pins epoch 2 placed under an assignment that already existed, so the unit cannot have created it.
        ReservedCreate pair = Pair(East, "p1", 2);

        UnitChanges.PlacementCovered(Keys, [pair], [Assigned(Key, East), .. Reserved(pair)]).ShouldBeFalse();
    }

    [Fact]
    public void AStandaloneAssigned_IsRefused()
    {
        UnitChanges.PlacementCovered(Keys, [], [Assigned(Key, East)]).ShouldBeFalse();
    }

    [Fact]
    public void AReservationNoClaimOwes_IsRefused()
    {
        ReservedCreate pair = Pair(East, "p1", 3);

        UnitChanges.PlacementCovered(Keys, [], Reserved(pair)).ShouldBeFalse();
    }

    [Fact]
    public void AnOwedPairWithNoReservation_IsRefused()
    {
        UnitChanges.PlacementCovered(Keys, [Pair(East, "p1", 3)], []).ShouldBeFalse();
    }

    [Fact]
    public void AGenesisCarryingAProviderFact_IsRefused()
    {
        // A rebuild accepts a placement genesis with no fact but the unit binding (RebuildUnit.PlacementGenesis), and the
        // binding is added when drafts are bound, so a registered genesis must carry no provider fact at all.
        ReservedCreate pair = Pair(East, "p1", 3);
        UnitChange[] reserved = Reserved(pair);
        UnitChange withFact = reserved[0] with { Facts = new Dictionary<string, string> { ["extra"] = "1" } };

        UnitChanges.PlacementCovered(Keys, [pair], Reserved(pair)).ShouldBeTrue("the same pair, fact-free, is covered");
        UnitChanges.PlacementCovered(Keys, [pair], [withFact, reserved[1]]).ShouldBeFalse();
    }

    [Fact]
    public void LedgerChangesAndPlacementChangesAfterGenesis_AreNotGeneses()
    {
        // A transition (sequence 2) is no genesis, so coverage leaves it to the catalog commit refusal; a ledger change is
        // never a placement member. A unit with only these owes nothing and is covered.
        UnitChange transition = Change(EvidenceStream.Placement, new string('d', 64), 2, EvidenceTransitions.Committed, new Target(East, 1, 1));
        UnitChange ledger = Change(EvidenceStream.Ledger, new string('e', 64), 1, EvidenceTransitions.Claimed, new Target(East, 1, 1));

        UnitChanges.PlacementCovered(Keys, [], [transition, ledger]).ShouldBeTrue();
    }

    private static ReservedCreate Pair(ShardAlias shard, string id, long epoch, ReservationOwner? owner = null) =>
        CreateEvidence.Pair(new QualifiedIdentity(shard, Patient, ResourceId.Parse(id)), SentinelId.New(), Key, epoch, owner ?? Owner);

    private static UnitChange Assigned(PlacementKey key, ShardAlias shard) => Genesis(CreateEvidence.Assigned(Keys, key, shard));

    private static UnitChange[] Reserved(ReservedCreate pair)
    {
        (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(Keys, pair);
        return [Genesis(target), Genesis(sentinel)];
    }

    private static UnitChange Genesis(GenesisChange genesis) =>
        Change(EvidenceStream.Placement, genesis.RecordKey, 1, genesis.Transition, genesis.Target);

    private static UnitChange Change(EvidenceStream stream, string recordKey, long sequence, string transition, Target target) => new(
        stream,
        recordKey,
        sequence,
        transition,
        target,
        new Dictionary<string, string>(),
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.EvidenceHead, recordKey, Keys.KeyId));
}
