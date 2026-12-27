using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ActivationShardBindingsTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly ShardAlias North = ShardAlias.Parse("north");
    private static readonly ShardId EastId = ShardId.Parse("shard-east");
    private static readonly ShardId WestId = ShardId.Parse("shard-west");
    private static readonly ShardId NorthId = ShardId.Parse("shard-north");

    [Fact]
    public void Binding_RefusesAMissingAliasOrId()
    {
        Should.Throw<ArgumentNullException>(() => new ShardAliasBinding(null!, EastId));
        Should.Throw<ArgumentNullException>(() => new ShardAliasBinding(East, null!));
    }

    [Fact]
    public void Construction_RefusesAnEmptyActivationNoBindingsOrADuplicate()
    {
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.Empty, [new(East, EastId)]));
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.NewGuid(), []));
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.NewGuid(), null!));
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), null!]));
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), new(East, WestId)]));
        Should.Throw<ArgumentException>(() => new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), new(West, EastId)]));
    }

    [Fact]
    public void Bindings_AreInOrdinalAliasOrder()
    {
        Guid activation = Guid.NewGuid();
        var bindings = new ActivationShardBindings(activation, [new(West, WestId), new(East, EastId), new(North, NorthId)]);

        bindings.ActivationId.ShouldBe(activation);
        bindings.Bindings.ShouldBe([new(East, EastId), new(North, NorthId), new(West, WestId)]);
    }

    [Fact]
    public void Verify_PassesOnlyAnAliasBoundToExactlyThatId()
    {
        var bindings = new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), new(West, WestId)]);

        bindings.Verify(East, EastId);
        Should.Throw<PlacementUnavailableException>(() => bindings.Verify(North, NorthId));
        Should.Throw<PlacementUnavailableException>(() => bindings.Verify(East, WestId));
        Should.Throw<PlacementUnavailableException>(() => bindings.Verify(East, ShardId.Parse("shard-east-2")));
    }

    [Fact]
    public void VerifyConsistentWith_AllowsAddedAndRemovedShards()
    {
        var earlier = new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), new(West, WestId)]);
        var later = new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId), new(North, NorthId)]);

        later.VerifyConsistentWith(earlier);
        earlier.VerifyConsistentWith(later);
        Should.Throw<ArgumentNullException>(() => later.VerifyConsistentWith(null!));
    }

    [Fact]
    public void VerifyConsistentWith_RefusesAnAliasReusedForAnotherId()
    {
        var earlier = new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId)]);
        var later = new ActivationShardBindings(Guid.NewGuid(), [new(East, NorthId)]);

        Should.Throw<PlacementUnavailableException>(() => later.VerifyConsistentWith(earlier));
    }

    [Fact]
    public void VerifyConsistentWith_RefusesAnIdRenamedToAnotherAlias()
    {
        var earlier = new ActivationShardBindings(Guid.NewGuid(), [new(East, EastId)]);
        var later = new ActivationShardBindings(Guid.NewGuid(), [new(North, EastId)]);

        Should.Throw<PlacementUnavailableException>(() => later.VerifyConsistentWith(earlier));
    }
}
