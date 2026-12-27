using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementControlStagesTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly ShardAlias North = ShardAlias.Parse("north");

    [Fact]
    public void ForAuthorization_TakesSharedMembershipAndSharedEpochOnTheTarget()
    {
        PlacementControlStages stages = PlacementControlStages.ForAuthorization(East);

        stages.Membership.ShouldBe(PlacementStageMode.Shared);
        stages.Epochs.Select(e => (e.Shard, e.Mode)).ShouldBe([(East, PlacementStageMode.Shared)]);
    }

    [Fact]
    public void ForMembershipChange_TakesExclusiveMembershipAndSharedEpochOnEachMemberShard()
    {
        PlacementControlStages stages = PlacementControlStages.ForMembershipChange([West, East]);

        stages.Membership.ShouldBe(PlacementStageMode.Exclusive);
        stages.Epochs.Select(e => (e.Shard, e.Mode)).ShouldBe([(East, PlacementStageMode.Shared), (West, PlacementStageMode.Shared)]);
    }

    [Fact]
    public void ForFenceInitiation_TakesExclusiveMembershipAndExclusiveEpochOnEachAffectedShard()
    {
        PlacementControlStages stages = PlacementControlStages.ForFenceInitiation([West, East]);

        stages.Membership.ShouldBe(PlacementStageMode.Exclusive);
        stages.Epochs.Select(e => (e.Shard, e.Mode)).ShouldBe([(East, PlacementStageMode.Exclusive), (West, PlacementStageMode.Exclusive)]);
    }

    [Fact]
    public void Epochs_AreInOrdinalShardOrderRegardlessOfInputOrderAndDuplicatesCollapse()
    {
        ShardAlias hyphen = ShardAlias.Parse("a-z");
        ShardAlias digit = ShardAlias.Parse("a0");
        ShardAlias underscore = ShardAlias.Parse("a_b");
        PlacementControlStages forward = PlacementControlStages.ForMembershipChange([hyphen, digit, underscore, East, North, West]);
        PlacementControlStages shuffled = PlacementControlStages.ForMembershipChange([West, underscore, East, West, North, hyphen, East, digit]);

        // Ordinal: '-' < '0' < '_' < letters, where a culture-aware comparison would ignore the hyphen.
        forward.Epochs.Select(e => e.Shard).ShouldBe([hyphen, digit, underscore, East, North, West]);
        shuffled.ShouldBe(forward);
        shuffled.GetHashCode().ShouldBe(forward.GetHashCode());
    }

    [Fact]
    public void Union_KeepsEveryStageInItsStrongerModeInCanonicalOrder()
    {
        PlacementControlStages authorization = PlacementControlStages.ForAuthorization(West);
        PlacementControlStages membership = PlacementControlStages.ForMembershipChange([East, West]);
        PlacementControlStages fence = PlacementControlStages.ForFenceInitiation([West]);

        PlacementControlStages union = authorization.Union(membership).Union(fence);

        union.Membership.ShouldBe(PlacementStageMode.Exclusive);
        union.Epochs.Select(e => (e.Shard, e.Mode)).ShouldBe([(East, PlacementStageMode.Shared), (West, PlacementStageMode.Exclusive)]);
        fence.Union(authorization).ShouldBe(fence);
        authorization.Union(fence).ShouldBe(fence);
        authorization.Union(authorization).ShouldBe(authorization);
        membership.Union(authorization).ShouldBe(authorization.Union(membership));
    }

    [Fact]
    public void Combine_TreatsNullAsNoStage()
    {
        PlacementControlStages authorization = PlacementControlStages.ForAuthorization(West);
        PlacementControlStages membership = PlacementControlStages.ForMembershipChange([East]);

        PlacementControlStages.Combine(null, null).ShouldBeNull();
        PlacementControlStages.Combine(authorization, null).ShouldBeSameAs(authorization);
        PlacementControlStages.Combine(null, authorization).ShouldBeSameAs(authorization);
        PlacementControlStages.Combine(authorization, membership).ShouldBe(authorization.Union(membership));
    }

    [Fact]
    public void Union_NeverWeakensAStageOfEitherSide()
    {
        PlacementControlStages fence = PlacementControlStages.ForFenceInitiation([East]);
        PlacementControlStages authorization = PlacementControlStages.ForAuthorization(East);

        fence.Union(authorization).Membership.ShouldBe(PlacementStageMode.Exclusive);
        fence.Union(authorization).Epochs.Single().Mode.ShouldBe(PlacementStageMode.Exclusive);
        Should.Throw<ArgumentNullException>(() => fence.Union(null!));
    }

    [Fact]
    public void Factories_RefuseAnEmptyOrMissingShardSet()
    {
        Should.Throw<ArgumentNullException>(() => PlacementControlStages.ForAuthorization(null!));
        Should.Throw<ArgumentNullException>(() => PlacementControlStages.ForMembershipChange(null!));
        Should.Throw<ArgumentNullException>(() => PlacementControlStages.ForFenceInitiation(null!));
        Should.Throw<ArgumentException>(() => PlacementControlStages.ForMembershipChange([]));
        Should.Throw<ArgumentException>(() => PlacementControlStages.ForFenceInitiation([]));
        Should.Throw<ArgumentException>(() => PlacementControlStages.ForMembershipChange([East, null!]));
        Should.Throw<ArgumentException>(() => PlacementControlStages.ForFenceInitiation([null!]));
    }

    [Fact]
    public void Equality_DistinguishesModesAndShards()
    {
        PlacementControlStages membership = PlacementControlStages.ForMembershipChange([East]);

        membership.ShouldBe(PlacementControlStages.ForMembershipChange([ShardAlias.Parse("east")]));
        membership.ShouldNotBe(PlacementControlStages.ForFenceInitiation([East]));
        membership.ShouldNotBe(PlacementControlStages.ForMembershipChange([West]));
        membership.ShouldNotBe(PlacementControlStages.ForMembershipChange([East, West]));
        membership.ShouldNotBe(PlacementControlStages.ForAuthorization(East));
        membership.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Epochs_CannotBeMutatedThroughTheList()
    {
        PlacementControlStages stages = PlacementControlStages.ForMembershipChange([East, West]);

        Should.Throw<NotSupportedException>(() => ((IList<PlacementEpochStage>)stages.Epochs)[0] = stages.Epochs[1]);
        stages.Epochs[0].Shard.ShouldBe(East);
    }
}
