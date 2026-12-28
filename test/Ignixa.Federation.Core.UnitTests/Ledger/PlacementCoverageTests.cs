using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// Part 1's exact supported placement-genesis coverage (#164, Addendum 13), for CreatePair entries: every placement genesis of a
/// unit is explained by exactly one winning create in the same manifest, each create explains its two Reserved members and
/// an Assigned member exactly when its key's assignment was created in the unit, and a created assignment serving several
/// entries is explained once, by the lowest. The matcher (<c>PlacementCoverage</c>) is internal to the unit rebuild, so
/// it is observed through <see cref="ClaimEvidence.RebuildUnit"/>.
/// </summary>
public sealed class PlacementCoverageTests
{
    private static readonly PlacementKey Shared = PlacementKey.CreatePartition(PlacementScope.Parse("fixture"));

    [Fact]
    public void OneCreatedAssignment_ServingSeveralEntries_IsExplainedOnce_AndRestoredOnce()
    {
        UnitClaim[] creates = [UnitClaim.Create("1", key: Shared), UnitClaim.Create("2", key: Shared), UnitClaim.Create("3", key: Shared)];
        var unit = new SealedUnit(creates) { AssignedHere = [Shared] };

        RebuiltUnit rebuilt = RebuildUnitTests.Rebuild(unit.Commit(), unit.Protector);

        // One Assigned genesis, ahead of the lowest entry's pair, then three pairs: seven catalog members.
        rebuilt.Assignments.ShouldBe([new Assignment(Shared, UnitClaim.Alias, 1, 1)]);
        rebuilt.Pairs.ShouldBe([.. creates.Select(create => create.Pair())]);
        rebuilt.CatalogVersions.Count.ShouldBe(7);
        rebuilt.MinimumCatalogCounter.ShouldBe(unit.CatalogFirst + 6);
    }

    [Fact]
    public void OneCreatedAssignment_WhoseLaterEntryPinsAnotherShard_IsRefused()
    {
        // The lowest entry explains the Assigned genesis; a later entry under the same created key must pin the same
        // fresh assignment, so one on another shard has no genesis to explain its placement.
        UnitClaim[] creates = [UnitClaim.Create("1", key: Shared), UnitClaim.Create("2", new Target(ShardAlias.Parse("m3x9"), 1, 1), Shared)];

        RebuildUnitTests.ShouldBeRefused(new SealedUnit(creates) { AssignedHere = [Shared] });
    }

    [Fact]
    public void OneCreatedAssignment_WhoseLaterEntryPinsAnotherEpoch_IsRefused()
    {
        UnitClaim[] creates = [UnitClaim.Create("1", key: Shared), UnitClaim.Create("2", new Target(UnitClaim.Alias, 1, 2), Shared)];

        RebuildUnitTests.ShouldBeRefused(new SealedUnit(creates) { AssignedHere = [Shared] });
    }

    [Fact]
    public void AReferenceToAnExistingAssignment_HasNoGenesis_AndPasses()
    {
        // One create claims its key's assignment in the unit; the other references an assignment an earlier unit made.
        UnitClaim fresh = UnitClaim.Create("1");
        UnitClaim existing = UnitClaim.Create("2", new Target(UnitClaim.Alias, 3, 7));
        var unit = new SealedUnit(fresh, existing) { AssignedHere = [fresh.PlacementKey] };

        RebuiltUnit rebuilt = RebuildUnitTests.Rebuild(unit.Commit(), unit.Protector);

        rebuilt.Assignments.ShouldBe([new Assignment(fresh.PlacementKey, UnitClaim.Alias, 1, 1)]);
        rebuilt.Pairs.ShouldBe([fresh.Pair(), existing.Pair()]);
        rebuilt.CatalogVersions.Count.ShouldBe(5);
    }

    [Fact]
    public void TwoEntriesUnderOneExistingKey_AtTheSameShardAndEpoch_Pass()
    {
        // No genesis: both pin the one existing assignment the unit held the lock of, at its epoch, which need not be 1.
        UnitClaim[] creates = [UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7), Shared), UnitClaim.Create("2", new Target(UnitClaim.Alias, 3, 7), Shared)];
        var unit = new SealedUnit(creates);

        RebuiltUnit rebuilt = RebuildUnitTests.Rebuild(unit.Commit(), unit.Protector);

        rebuilt.Assignments.ShouldBeEmpty();
        rebuilt.Pairs.ShouldBe([.. creates.Select(create => create.Pair())]);
    }

    [Fact]
    public void TwoEntriesUnderOneExistingKey_OnDifferentShards_AreRefused()
    {
        // No single existing assignment explains both: reserving under it checks its alias (CatalogRules.DecideReserve).
        UnitClaim[] creates = [UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7), Shared), UnitClaim.Create("2", new Target(ShardAlias.Parse("m3x9"), 3, 7), Shared)];

        RebuildUnitTests.ShouldBeRefused(new SealedUnit(creates));
    }

    [Fact]
    public void TwoEntriesUnderOneExistingKey_AtDifferentEpochs_AreRefused()
    {
        // No single existing assignment explains both: reserving under it returns its one epoch.
        UnitClaim[] creates = [UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7), Shared), UnitClaim.Create("2", new Target(UnitClaim.Alias, 3, 8), Shared)];

        RebuildUnitTests.ShouldBeRefused(new SealedUnit(creates));
    }

    [Fact]
    public void AnAssignedGenesisNamingNoEntrysKey_IsRefused()
    {
        UnitClaim create = UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7));
        PlacementKey other = UnitClaim.Create("9").PlacementKey;
        var unit = new SealedUnit(create)
        {
            Placements = changes => [PlacementChange.Of(CreateEvidence.Assigned(LedgerFixture.Keys, other, UnitClaim.Alias)), .. changes],
        };

        RebuildUnitTests.ShouldBeRefused(unit);
    }

    [Fact]
    public void AnAssignedGenesisForAKeyWhoseEntriesPinAnExistingAssignment_IsRefused()
    {
        // The genesis names the entry's key, but the entry pins epoch 7 of an existing assignment, not a fresh one.
        UnitClaim create = UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7));

        RebuildUnitTests.ShouldBeRefused(new SealedUnit(create) { AssignedHere = [create.PlacementKey] });
    }

    [Fact]
    public void ARegisteredGenesis_IsRefusedUntilPart2()
    {
        // Beside a complete create: a Registered genesis on another identity's chain. Any Registered is refused, whatever
        // entries the unit has, until Part 2 brings the Register codec and its coverage.
        UnitClaim create = UnitClaim.Create("1");
        ReservedCreate stranger = UnitClaim.Create("9").Pair();
        GenesisChange reserved = CreateEvidence.Reserved(LedgerFixture.Keys, stranger).Target;
        var registered = new GenesisChange(reserved.RecordKey, EvidenceTransitions.Registered, reserved.Target);
        var unit = new SealedUnit(create)
        {
            AssignedHere = [create.PlacementKey],
            Placements = changes => [.. changes, PlacementChange.Of(registered)],
        };

        RebuildUnitTests.ShouldBeRefused(unit);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("sentinel")]
    public void TwoCreatesReservingOneIdentityOrSentinel_AreRefused(string shared)
    {
        // Two creates under their own ledger keys that would reserve one identity, or one sentinel: the catalog holds each
        // once ([placement].[Identity] and [placement].[CreatePair] keys), so the unit could not be restored. Their two
        // Reserved records of the shared chain cannot both be geneses of one manifest, so the unit holds one, and the
        // second create has no genesis of its own to explain its pair.
        var at = new Target(UnitClaim.Alias, 3, 7);
        var first = new UnitClaim(new LedgerFixture("1", "create"), at);
        var second = new UnitClaim(
            shared == "identity" ? new LedgerFixture("2", "create", resource: "1") : new LedgerFixture("2", "create", sentinel: first.Fixture.Sentinel), at);
        var unit = new SealedUnit(first, second) { Placements = changes => changes.DistinctBy(change => change.RecordKey) };
        unit.Commit().DecodedManifest.CatalogMutations.Count.ShouldBe(3);
        var alone = new SealedUnit(second);
        RebuildUnitTests.Rebuild(alone.Commit(), alone.Protector).Pairs.ShouldBe([second.Pair()]);

        RebuildUnitTests.ShouldBeRefused(unit);
    }

    [Fact]
    public void ACreateWithNoPlacementGenesisAtAll_IsRefused()
    {
        // The claim facts name a pair the unit's catalog never reserved.
        RebuildUnitTests.ShouldBeRefused(new SealedUnit(UnitClaim.Create("1")) { Placements = _ => [] });
    }
}
