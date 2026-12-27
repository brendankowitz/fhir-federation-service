using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ReservedCreateTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");
    private static readonly PlacementKey Partition = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));
    private static readonly ReservationOwner OtherOwner = ReservationOwner.Parse(new string('b', 64));
    private static readonly QualifiedIdentity Target = new(East, Patient, ResourceId.Parse("A1"));
    private static readonly SentinelId Sentinel = SentinelId.New();

    [Fact]
    public void Constructor_AcceptsAReservedPairUnderOneOwnerEpochAndPartitionKey()
    {
        IdentityRecord target = Reserved(Target);
        IdentityRecord sentinel = Reserved(Sentinel.For(Target));

        var pair = new ReservedCreate(target, sentinel);

        pair.Target.ShouldBe(target);
        pair.Sentinel.ShouldBe(sentinel);
    }

    [Fact]
    public void Constructor_AcceptsAResourceKeyedPairThatSharesTheTargetsKey()
    {
        PlacementKey key = PlacementKeyTests.Resource("east", "Patient", "A1");
        var target = new IdentityRecord(Target, key, 3, IdentityState.Reserved, Owner);
        var sentinel = new IdentityRecord(Sentinel.For(Target), key, 3, IdentityState.Reserved, Owner);

        var pair = new ReservedCreate(target, sentinel);

        pair.Sentinel.PlacementKey.ShouldBe(pair.Target.PlacementKey);
    }

    [Fact]
    public void Constructor_RefusesAResourceKeyedPairWhoseKeysDiffer()
    {
        var target = new IdentityRecord(Target, PlacementKeyTests.Resource("east", "Patient", "A1"), 3, IdentityState.Reserved, Owner);
        var sentinel = new IdentityRecord(
            Sentinel.For(Target), PlacementKeyTests.Resource("east", "Patient", "A2"), 3, IdentityState.Reserved, Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(target, sentinel)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesAPartitionKeyedSentinelBesideAResourceKeyedTarget()
    {
        var target = new IdentityRecord(Target, PlacementKeyTests.Resource("east", "Patient", "A1"), 3, IdentityState.Reserved, Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(target, Reserved(Sentinel.For(Target)))).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesNulls()
    {
        IdentityRecord row = Reserved(Target);

        Should.Throw<ArgumentNullException>(() => new ReservedCreate(null!, row)).ParamName.ShouldBe("target");
        Should.Throw<ArgumentNullException>(() => new ReservedCreate(row, null!)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesATargetInTheReservedRoot()
    {
        QualifiedIdentity sentinelAsTarget = Sentinel.For(Target);

        Should.Throw<ArgumentException>(() => new ReservedCreate(
                Reserved(sentinelAsTarget),
                Reserved(SentinelId.New().For(sentinelAsTarget))))
            .ParamName.ShouldBe("target");
    }

    [Theory]
    [InlineData(IdentityState.Committed)]
    [InlineData(IdentityState.Retired)]
    [InlineData(IdentityState.Quarantined)]
    public void Constructor_RefusesATargetThatIsNotReserved(IdentityState state)
    {
        var target = new IdentityRecord(Target, Partition, 3, state, Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(target, Reserved(Sentinel.For(Target))))
            .ParamName.ShouldBe("target");
    }

    [Fact]
    public void Constructor_RefusesASentinelOnAnotherShard()
    {
        IdentityRecord sentinel = Reserved(Sentinel.For(new QualifiedIdentity(West, Patient, Target.Id)));

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), sentinel)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesASentinelOfAnotherType()
    {
        IdentityRecord sentinel = Reserved(Sentinel.For(new QualifiedIdentity(East, Observation, Target.Id)));

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), sentinel)).ParamName.ShouldBe("sentinel");
    }

    [Theory]
    [InlineData(IdentityState.Reserved)]
    [InlineData(IdentityState.Committed)]
    public void Constructor_RefusesAnOrdinaryRowAsTheSentinel(IdentityState state)
    {
        var ordinary = new IdentityRecord(new QualifiedIdentity(East, Patient, ResourceId.Parse("A2")), Partition, 3, state, Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), ordinary)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesTheTargetAsItsOwnSentinel()
    {
        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), Reserved(Target))).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesAnotherOwnersSentinel()
    {
        var sentinel = new IdentityRecord(Sentinel.For(Target), Partition, 3, IdentityState.Reserved, OtherOwner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), sentinel)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesASentinelFromAnotherPlacementEpoch()
    {
        var sentinel = new IdentityRecord(Sentinel.For(Target), Partition, 4, IdentityState.Reserved, Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), sentinel)).ParamName.ShouldBe("sentinel");
    }

    [Fact]
    public void Constructor_RefusesASentinelUnderAnotherPartitionKey()
    {
        var sentinel = new IdentityRecord(
            Sentinel.For(Target),
            PlacementKey.CreatePartition(PlacementScope.Parse("west")),
            3,
            IdentityState.Reserved,
            Owner);

        Should.Throw<ArgumentException>(() => new ReservedCreate(Reserved(Target), sentinel)).ParamName.ShouldBe("sentinel");
    }

    private static IdentityRecord Reserved(QualifiedIdentity identity) =>
        new(identity, Partition, 3, IdentityState.Reserved, Owner);
}
