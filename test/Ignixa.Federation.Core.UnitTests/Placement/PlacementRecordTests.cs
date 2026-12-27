using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementRecordTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceId A1 = ResourceId.Parse("A1");
    private static readonly PlacementKey Key = PlacementKeyTests.Resource("east", "Patient", "A1");
    private static readonly PlacementKey Partition = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));
    private static readonly QualifiedIdentity Identity = new(East, Patient, A1);
    private static readonly string RegistryVersion = new('0', 64);
    private static readonly ActivationVersion Baseline = new(Guid.NewGuid(), 0);

    [Fact]
    public void QualifiedIdentity_IncludesTheShardInEquality()
    {
        new QualifiedIdentity(East, Patient, A1).ShouldBe(Identity);
        new QualifiedIdentity(West, Patient, A1).ShouldNotBe(Identity);
    }

    [Fact]
    public void QualifiedIdentity_RejectsNulls()
    {
        Should.Throw<ArgumentNullException>(() => new QualifiedIdentity(null!, Patient, A1));
        Should.Throw<ArgumentNullException>(() => new QualifiedIdentity(East, null!, A1));
        Should.Throw<ArgumentNullException>(() => new QualifiedIdentity(East, Patient, null!));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    [InlineData(1, -1)]
    public void Assignment_RequiresPositiveEpochAndVersion(long epoch, long version)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new Assignment(Key, East, epoch, version));
    }

    [Fact]
    public void Assignment_RejectsNulls()
    {
        Should.Throw<ArgumentNullException>(() => new Assignment(null!, East, 1, 1));
        Should.Throw<ArgumentNullException>(() => new Assignment(Key, null!, 1, 1));
    }

    [Fact]
    public void IdentityRecord_AcceptsItsOwnResourceKeyOrAPartitionKey()
    {
        new IdentityRecord(Identity, Key, 1, IdentityState.Committed, Owner).PlacementKey.ShouldBe(Key);
        new IdentityRecord(Identity, Partition, 1, IdentityState.Reserved, Owner).PlacementKey.ShouldBe(Partition);
    }

    [Theory]
    [InlineData("Patient", "A2")]
    [InlineData("Observation", "A1")]
    public void IdentityRecord_RejectsAResourceKeyForAnotherResource(string type, string id)
    {
        Should.Throw<ArgumentException>(() =>
            new IdentityRecord(Identity, PlacementKeyTests.Resource("east", type, id), 1, IdentityState.Committed, Owner));
    }

    [Fact]
    public void IdentityRecord_RejectsANonPositiveEpochAnUndefinedStateAndNulls()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new IdentityRecord(Identity, Key, 0, IdentityState.Committed, Owner));
        Should.Throw<ArgumentOutOfRangeException>(() => new IdentityRecord(Identity, Key, 1, (IdentityState)4, Owner));
        Should.Throw<ArgumentNullException>(() => new IdentityRecord(null!, Key, 1, IdentityState.Committed, Owner));
        Should.Throw<ArgumentNullException>(() => new IdentityRecord(Identity, null!, 1, IdentityState.Committed, Owner));
        Should.Throw<ArgumentNullException>(() => new IdentityRecord(Identity, Key, 1, IdentityState.Committed, null!));
    }

    [Fact]
    public void IdentityRecord_HoldsACanonicalSentinelOnlyAsReserved()
    {
        QualifiedIdentity sentinel = SentinelId.New().For(Identity);

        new IdentityRecord(sentinel, Partition, 1, IdentityState.Reserved, Owner).Identity.ShouldBe(sentinel);
        Should.Throw<ArgumentException>(() => new IdentityRecord(sentinel, Partition, 1, IdentityState.Committed, Owner))
            .ParamName.ShouldBe("Identity");
        Should.Throw<ArgumentException>(() => new IdentityRecord(sentinel, Partition, 1, IdentityState.Retired, Owner))
            .ParamName.ShouldBe("Identity");
        Should.Throw<ArgumentException>(() => new IdentityRecord(sentinel, Partition, 1, IdentityState.Quarantined, Owner))
            .ParamName.ShouldBe("Identity");
    }

    [Fact]
    public void IdentityRecord_AcceptsASentinelRowCarryingItsTargetsResourceKey()
    {
        QualifiedIdentity sentinel = SentinelId.New().For(Identity);

        new IdentityRecord(sentinel, Key, 1, IdentityState.Reserved, Owner).PlacementKey.ShouldBe(Key);
    }

    [Theory]
    [InlineData("Observation", "A1")]
    [InlineData("Encounter", "A1")]
    public void IdentityRecord_RefusesASentinelRowWhoseResourceKeyNamesAnotherType(string type, string id)
    {
        QualifiedIdentity sentinel = SentinelId.New().For(Identity);

        Should.Throw<ArgumentException>(() => new IdentityRecord(
                sentinel, PlacementKeyTests.Resource("east", type, id), 1, IdentityState.Reserved, Owner))
            .ParamName.ShouldBe("PlacementKey");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ixfed-s-0123456789abcdef0123456789abcdef")]
    [InlineData("ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("ixfed-x")]
    public void IdentityRecord_RefusesASentinelRowWhoseResourceKeyNamesAReservedRootId(string? id)
    {
        QualifiedIdentity sentinel = SentinelId.New().For(Identity);
        string keyId = id ?? sentinel.Id.Value;

        Should.Throw<ArgumentException>(() => new IdentityRecord(
                sentinel, PlacementKeyTests.Resource("east", "Patient", keyId), 1, IdentityState.Reserved, Owner))
            .ParamName.ShouldBe("PlacementKey");
    }

    [Theory]
    [InlineData("Patient", "A2")]
    [InlineData("Observation", "A1")]
    [InlineData("Patient", "ixfed-s-0123456789abcdef0123456789abcdef")]
    public void IdentityRecord_RefusesAnOrdinaryRowCarryingAForeignResourceKey(string type, string id)
    {
        Should.Throw<ArgumentException>(() =>
                new IdentityRecord(Identity, PlacementKeyTests.Resource("east", type, id), 1, IdentityState.Reserved, Owner))
            .ParamName.ShouldBe("PlacementKey");
    }

    [Theory]
    [InlineData("ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("ixfed-x-0123456789abcdef0123456789abcdef")]
    [InlineData("ixfed-")]
    [InlineData("IXFED-S-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("ixfed-s-0123456789ABCDEF0123456789abcdef")]
    [InlineData("ixfed-s-0123456789abcdef")]
    public void IdentityRecord_RefusesAnyOtherReservedIdEvenAsReserved(string id)
    {
        var reserved = new QualifiedIdentity(East, Patient, ResourceId.Parse(id));

        Should.Throw<ArgumentException>(() => new IdentityRecord(reserved, Partition, 1, IdentityState.Reserved, Owner))
            .ParamName.ShouldBe("Identity");
    }

    [Theory]
    [InlineData(IdentityState.Reserved)]
    [InlineData(IdentityState.Committed)]
    [InlineData(IdentityState.Retired)]
    public void IdentityRecord_AcceptsAnOrdinaryIdInEveryState(IdentityState state)
    {
        new IdentityRecord(Identity, Key, 1, state, Owner).State.ShouldBe(state);
    }

    [Fact]
    public void CreatePlacement_AcceptsItsOwnResourceKeyOrAPartitionKey()
    {
        new CreatePlacement(Patient, A1, Key, RequestedShard: null).Key.ShouldBe(Key);
        new CreatePlacement(Patient, A1, Partition, East).RequestedShard.ShouldBe(East);
    }

    [Fact]
    public void CreatePlacement_RejectsAResourceKeyForAnotherResource()
    {
        Should.Throw<ArgumentException>(() =>
            new CreatePlacement(Patient, ResourceId.Parse("A2"), Key, RequestedShard: null));
    }

    [Fact]
    public void CreatePlacement_RejectsNulls()
    {
        Should.Throw<ArgumentNullException>(() => new CreatePlacement(null!, A1, Key, null));
        Should.Throw<ArgumentNullException>(() => new CreatePlacement(Patient, null!, Key, null));
        Should.Throw<ArgumentNullException>(() => new CreatePlacement(Patient, A1, null!, null));
    }

    [Fact]
    public void ReplacePlacement_RejectsAResourceKeyForAnotherResource()
    {
        Should.Throw<ArgumentException>(() =>
            new ReplacePlacement(new QualifiedIdentity(East, Patient, ResourceId.Parse("A2")), Key));
    }

    [Fact]
    public void ReplaceAndDelete_RejectNulls()
    {
        Should.Throw<ArgumentNullException>(() => new ReplacePlacement(null!, Key));
        Should.Throw<ArgumentNullException>(() => new ReplacePlacement(Identity, null!));
        Should.Throw<ArgumentNullException>(() => new DeletePlacement(null!));
    }

    [Fact]
    public void Inputs_CompareByValue()
    {
        new DeletePlacement(Identity).ShouldBe(new DeletePlacement(new QualifiedIdentity(East, Patient, A1)));
        new DeletePlacement(Identity).ShouldNotBe(new DeletePlacement(new QualifiedIdentity(West, Patient, A1)));
        new CreatePlacement(Patient, A1, Key, East).ShouldNotBe(new CreatePlacement(Patient, A1, Key, null));
    }

    [Fact]
    public void Snapshot_CopiesItsCollections()
    {
        var assignments = new List<Assignment> { new(Key, East, 1, 1) };
        var identities = new List<IdentityRecord> { new(Identity, Key, 1, IdentityState.Committed, Owner) };
        var snapshot = new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, new DeletePlacement(Identity), assignments, identities);
        snapshot.CatalogVersion.ShouldBe(Baseline);

        assignments.Clear();
        identities.Clear();

        snapshot.Assignments.ShouldHaveSingleItem();
        snapshot.Identities.ShouldHaveSingleItem();
        snapshot.Assignments.ShouldNotBeAssignableTo<List<Assignment>>();
        snapshot.Assignments.ShouldNotBeAssignableTo<Assignment[]>();
        snapshot.Identities.ShouldNotBeAssignableTo<IdentityRecord[]>();
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000", 0, 1, 0)]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000", 1, 0, 0)]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000", 1, 1, -1)]
    public void Snapshot_RejectsOutOfRangeVersions(string registryVersion, long generation, int policyVersion, long catalogVersion)
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new RoutingSnapshot(registryVersion, generation, policyVersion, new ActivationVersion(Baseline.ActivationId, catalogVersion),
                new DeletePlacement(Identity), [], []));
    }

    [Theory]
    [InlineData("")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("A000000000000000000000000000000000000000000000000000000000000000")]
    public void Snapshot_RejectsANonCanonicalRegistryVersion(string registryVersion)
    {
        Should.Throw<ArgumentException>(() =>
            new RoutingSnapshot(registryVersion, 1, 1, Baseline, new DeletePlacement(Identity), [], []));
    }

    [Fact]
    public void Snapshot_RejectsNullsAndNullElements()
    {
        var query = new DeletePlacement(Identity);
        Should.Throw<ArgumentNullException>(() => new RoutingSnapshot(null!, 1, 1, Baseline, query, [], []));
        Should.Throw<ArgumentNullException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, null!, query, [], []));
        Should.Throw<ArgumentNullException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, null!, [], []));
        Should.Throw<ArgumentNullException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, query, null!, []));
        Should.Throw<ArgumentNullException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, query, [], null!));
        Should.Throw<ArgumentException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, query, [null!], []));
        Should.Throw<ArgumentException>(() => new RoutingSnapshot(RegistryVersion, 1, 1, Baseline, query, [], [null!]));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Target_RequiresPositiveGenerationAndEpoch(long generation, long epoch)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new Target(East, generation, epoch));
    }

    [Fact]
    public void Target_RejectsANullShard()
    {
        Should.Throw<ArgumentNullException>(() => new Target(null!, 1, 1));
    }

    [Fact]
    public void Reject_RejectsAnUndefinedReason()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new Reject((PlacementRejectReason)999));
    }
}
