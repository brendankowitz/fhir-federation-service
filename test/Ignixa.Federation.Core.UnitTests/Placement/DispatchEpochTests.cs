using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class DispatchEpochTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");

    [Fact]
    public void Construction_RefusesAMissingShardOrAValueBelowOne()
    {
        Should.Throw<ArgumentNullException>(() => new DispatchEpoch(null!, 1));
        Should.Throw<ArgumentOutOfRangeException>(() => new DispatchEpoch(East, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => new DispatchEpoch(East, -1));
        Should.Throw<ArgumentOutOfRangeException>(() => new DispatchEpoch(East, long.MinValue));
        new DispatchEpoch(East, 1).Value.ShouldBe(1);
    }

    [Fact]
    public void Next_AddsOneOnTheSameShard()
    {
        DispatchEpoch next = new DispatchEpoch(East, 7).Next();

        next.ShouldBe(new DispatchEpoch(ShardAlias.Parse("east"), 8));
        Should.Throw<OverflowException>(() => new DispatchEpoch(East, long.MaxValue).Next());
    }

    [Fact]
    public void Equality_CoversShardAndValue()
    {
        var epoch = new DispatchEpoch(East, 3);

        epoch.ShouldBe(new DispatchEpoch(ShardAlias.Parse("east"), 3));
        epoch.ShouldNotBe(new DispatchEpoch(West, 3));
        epoch.ShouldNotBe(new DispatchEpoch(East, 4));
    }

    [Fact]
    public void Comparison_OrdersValuesWithinOneShard()
    {
        var older = new DispatchEpoch(East, 3);
        var newer = new DispatchEpoch(East, 4);

        older.CompareTo(newer).ShouldBeLessThan(0);
        newer.CompareTo(older).ShouldBeGreaterThan(0);
        older.CompareTo(new DispatchEpoch(East, 3)).ShouldBe(0);
        (older < newer).ShouldBeTrue();
        (older <= newer).ShouldBeTrue();
        (newer > older).ShouldBeTrue();
        (newer >= older).ShouldBeTrue();
        (older >= newer).ShouldBeFalse();
        (older <= new DispatchEpoch(East, 3)).ShouldBeTrue();
    }

    [Fact]
    public void Comparison_RefusesAnotherShardOrNullAsIncomparable()
    {
        var epoch = new DispatchEpoch(East, 3);
        var other = new DispatchEpoch(West, 4);

        Should.Throw<ArgumentException>(() => epoch.CompareTo(other));
        Should.Throw<ArgumentException>(() => epoch < other);
        Should.Throw<ArgumentException>(() => epoch >= other);
        Should.Throw<ArgumentNullException>(() => epoch.CompareTo(null));
        Should.Throw<ArgumentNullException>(() => epoch < (DispatchEpoch)null!);
        Should.Throw<ArgumentNullException>(() => (DispatchEpoch)null! > epoch);
    }
}
