using System.Globalization;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class MarkerRegistrationTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly Guid Token = Guid.NewGuid();

    [Fact]
    public void MarkerRegistration_RefusesNullsAndAnotherShardsLog()
    {
        RegisteredMarker marker = Marker(2);
        RegisterPosition position = Position(6);

        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(null!, marker, position));
        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(East, null!, position));
        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(East, marker, null!));
        Should.Throw<ArgumentException>(() => new MarkerRegistration(West, marker, position));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 6)]
    public void MarkerRegistration_FollowsEstablishmentOrAdvance(long generation, long minimumSequence)
    {
        RegisteredMarker marker = Marker(generation);

        Should.Throw<ArgumentException>(() => new MarkerRegistration(East, marker, Position(minimumSequence - 1)));
        MarkerRegistration receipt = new(East, marker, Position(minimumSequence));
        receipt.Shard.ShouldBe(East);
        receipt.Marker.ShouldBe(marker);
        receipt.Position.ShouldBe(Position(minimumSequence));
    }

    [Fact]
    public void MarkerRegistration_ReplayIsEqualOnlyForTheSameMarkerAndPosition()
    {
        RegisteredMarker marker = Marker(2);
        MarkerRegistration receipt = new(East, marker, Position(6));
        MarkerRegistration replay = new(East, marker, Position(6));
        MarkerRegistration differentMarker = new(East, Marker(2), Position(6));
        MarkerRegistration differentPosition = new(East, marker, Position(7));

        replay.ShouldBe(receipt);
        (replay == receipt).ShouldBeTrue();
        replay.GetHashCode().ShouldBe(receipt.GetHashCode());
        differentMarker.ShouldNotBe(receipt);
        (differentMarker != receipt).ShouldBeTrue();
        differentPosition.ShouldNotBe(receipt);
        (differentPosition != receipt).ShouldBeTrue();
    }

    private static RegisteredMarker Marker(long generation) =>
        new(ControlMarkerId.New().For(East, ResourceType.Parse("Basic")), SentinelId.New(), Guid.NewGuid(), Hash(53),
            new BackendLineage(East, Token, generation));

    private static RegisterPosition Position(long sequence) => new(sequence, Hash(sequence));

    private static string Hash(long n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
