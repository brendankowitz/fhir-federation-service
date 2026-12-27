using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class BackendLineageTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly Guid Token = Guid.NewGuid();

    [Fact]
    public void Construction_RefusesAMissingShardAnEmptyTokenOrAGenerationBelowOne()
    {
        Should.Throw<ArgumentNullException>(() => new BackendLineage(null!, Token, 1));
        Should.Throw<ArgumentException>(() => new BackendLineage(East, Guid.Empty, 1));
        Should.Throw<ArgumentOutOfRangeException>(() => new BackendLineage(East, Token, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => new BackendLineage(East, Token, -1));
    }

    [Fact]
    public void Equality_CoversShardTokenAndGeneration()
    {
        var lineage = new BackendLineage(East, Token, 3);

        lineage.ShouldBe(new BackendLineage(ShardAlias.Parse("east"), Token, 3));
        lineage.ShouldNotBe(new BackendLineage(ShardAlias.Parse("west"), Token, 3));
        lineage.ShouldNotBe(new BackendLineage(East, Guid.NewGuid(), 3));
        lineage.ShouldNotBe(new BackendLineage(East, Token, 4));
    }

    [Fact]
    public void IsSupersededBy_OnlyALaterGenerationOfTheSameLineage()
    {
        var lineage = new BackendLineage(East, Token, 3);

        lineage.IsSupersededBy(new BackendLineage(East, Token, 4)).ShouldBeTrue();
        lineage.IsSupersededBy(new BackendLineage(East, Token, 3)).ShouldBeFalse();
        lineage.IsSupersededBy(new BackendLineage(East, Token, 2)).ShouldBeFalse();
    }

    [Fact]
    public void IsSupersededBy_RefusesAnotherShardOrTokenAsIncomparable()
    {
        var lineage = new BackendLineage(East, Token, 3);

        Should.Throw<ArgumentException>(() => lineage.IsSupersededBy(new BackendLineage(ShardAlias.Parse("west"), Token, 4)));
        Should.Throw<ArgumentException>(() => lineage.IsSupersededBy(new BackendLineage(East, Guid.NewGuid(), 4)));
        Should.Throw<ArgumentNullException>(() => lineage.IsSupersededBy(null!));
    }
}
