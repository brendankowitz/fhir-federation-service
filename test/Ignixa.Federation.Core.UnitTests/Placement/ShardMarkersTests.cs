using System.Globalization;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ShardMarkersTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly ResourceType Basic = ResourceType.Parse("Basic");
    private static readonly Guid Token = Guid.NewGuid();

    [Fact]
    public void Marker_CarriesItsRegisteredFields()
    {
        QualifiedIdentity identity = ControlMarkerId.New().For(East, Basic);
        SentinelId sentinel = SentinelId.New();
        Guid nonce = Guid.NewGuid();
        BackendLineage lineage = new(East, Token, 2);

        RegisteredMarker marker = new(identity, sentinel, nonce, Hash(1), lineage);

        marker.Marker.ShouldBe(identity);
        marker.Sentinel.ShouldBe(sentinel);
        marker.Nonce.ShouldBe(nonce);
        marker.ContentDigest.ShouldBe(Hash(1));
        marker.Lineage.ShouldBe(lineage);
    }

    [Fact]
    public void Marker_RefusesANonMarkerIdOrAnotherShard()
    {
        BackendLineage lineage = new(East, Token, 2);
        ControlMarkerId id = ControlMarkerId.New();

        Should.Throw<ArgumentException>(() => new RegisteredMarker(
            new QualifiedIdentity(East, Basic, ResourceId.Parse("b1")), SentinelId.New(), Guid.NewGuid(), Hash(1), lineage));
        Should.Throw<ArgumentException>(() => new RegisteredMarker(
            SentinelId.New().For(new QualifiedIdentity(East, Basic, ResourceId.Parse("b1"))), SentinelId.New(), Guid.NewGuid(), Hash(1), lineage));
        Should.Throw<ArgumentException>(() => new RegisteredMarker(
            new QualifiedIdentity(East, Basic, ResourceId.Parse(id.Value.Value.ToUpperInvariant())), SentinelId.New(), Guid.NewGuid(), Hash(1), lineage));
        Should.Throw<ArgumentException>(() => new RegisteredMarker(id.For(West, Basic), SentinelId.New(), Guid.NewGuid(), Hash(1), lineage));
    }

    [Fact]
    public void Marker_RefusesAnEmptyNonceAMalformedDigestOrMissingParts()
    {
        BackendLineage lineage = new(East, Token, 2);
        QualifiedIdentity identity = ControlMarkerId.New().For(East, Basic);

        Should.Throw<ArgumentException>(() => new RegisteredMarker(identity, SentinelId.New(), Guid.Empty, Hash(1), lineage));
        Should.Throw<ArgumentException>(() => new RegisteredMarker(identity, SentinelId.New(), Guid.NewGuid(), "digest", lineage));
        Should.Throw<ArgumentNullException>(() => new RegisteredMarker(null!, SentinelId.New(), Guid.NewGuid(), Hash(1), lineage));
        Should.Throw<ArgumentNullException>(() => new RegisteredMarker(identity, null!, Guid.NewGuid(), Hash(1), lineage));
        Should.Throw<ArgumentNullException>(() => new RegisteredMarker(identity, SentinelId.New(), Guid.NewGuid(), Hash(1), null!));
    }

    [Fact]
    public void Markers_MayBeEmpty()
    {
        ShardMarkers markers = new(East, null, []);

        markers.Current.ShouldBeNull();
        markers.Retired.ShouldBeEmpty();
        markers.Exempts(ControlMarkerId.New().For(East, Basic)).ShouldBeFalse();
    }

    [Fact]
    public void Markers_RefuseRetiredMarkersWithoutACurrentOne()
    {
        Should.Throw<ArgumentException>(() => new ShardMarkers(East, null, [Marker(2)]));
    }

    [Fact]
    public void Markers_RefuseAMarkerOfAnotherShardOrToken()
    {
        RegisteredMarker west = new(ControlMarkerId.New().For(West, Basic), SentinelId.New(), Guid.NewGuid(), Hash(1), new BackendLineage(West, Token, 3));
        RegisteredMarker otherToken = new(ControlMarkerId.New().For(East, Basic), SentinelId.New(), Guid.NewGuid(), Hash(1), new BackendLineage(East, Guid.NewGuid(), 3));

        Should.Throw<ArgumentException>(() => new ShardMarkers(East, west, []));
        Should.Throw<ArgumentException>(() => new ShardMarkers(East, otherToken, [Marker(2)]));
    }

    [Fact]
    public void Markers_RefuseGenerationsThatDoNotStrictlyIncrease()
    {
        Should.Throw<ArgumentException>(() => new ShardMarkers(East, Marker(3), [Marker(2), Marker(2)]));
        Should.Throw<ArgumentException>(() => new ShardMarkers(East, Marker(2), [Marker(3)]));
        Should.Throw<ArgumentException>(() => new ShardMarkers(East, Marker(2), [Marker(2)]));
    }

    [Fact]
    public void Markers_RefuseAReusedMarkerId()
    {
        QualifiedIdentity identity = ControlMarkerId.New().For(East, Basic);
        RegisteredMarker retired = new(identity, SentinelId.New(), Guid.NewGuid(), Hash(1), new BackendLineage(East, Token, 2));
        RegisteredMarker current = new(identity, SentinelId.New(), Guid.NewGuid(), Hash(2), new BackendLineage(East, Token, 3));

        Should.Throw<ArgumentException>(() => new ShardMarkers(East, current, [retired]));
    }

    [Fact]
    public void Markers_RefuseNulls()
    {
        Should.Throw<ArgumentNullException>(() => new ShardMarkers(null!, Marker(2), []));
        Should.Throw<ArgumentNullException>(() => new ShardMarkers(East, Marker(2), null!));
        Should.Throw<ArgumentNullException>(() => new ShardMarkers(East, Marker(3), [null!]));
    }

    [Fact]
    public void Exempts_ExactlyTheCurrentAndRetiredMarkers()
    {
        RegisteredMarker first = Marker(2);
        RegisteredMarker second = Marker(3);
        RegisteredMarker current = Marker(5);
        ShardMarkers markers = new(East, current, [first, second]);

        markers.Exempts(current.Marker).ShouldBeTrue();
        markers.Exempts(first.Marker).ShouldBeTrue();
        markers.Exempts(second.Marker).ShouldBeTrue();
        markers.Exempts(ControlMarkerId.New().For(East, Basic)).ShouldBeFalse();
        markers.Exempts(new QualifiedIdentity(West, Basic, current.Marker.Id)).ShouldBeFalse();
        markers.Exempts(new QualifiedIdentity(East, ResourceType.Parse("Patient"), current.Marker.Id)).ShouldBeFalse();
        markers.Exempts(new QualifiedIdentity(East, Basic, ResourceId.Parse(current.Marker.Id.Value.ToUpperInvariant()))).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => markers.Exempts(null!));
    }

    private static RegisteredMarker Marker(long generation) =>
        new(ControlMarkerId.New().For(East, Basic), SentinelId.New(), Guid.NewGuid(), Hash((int)generation), new BackendLineage(East, Token, generation));

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
