using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ReservedIdentityTests
{
    private const string Hex = "0123456789abcdef0123456789abcdef";
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    [Fact]
    public void SentinelNew_IsACanonicalSentinelThatDiffersEachTime()
    {
        SentinelId first = SentinelId.New();
        SentinelId second = SentinelId.New();

        first.Value.Value.Length.ShouldBe(40);
        first.Value.Value.ShouldMatch("^ixfed-s-[0-9a-f]{32}$");
        ReservedIdNamespace.IsSentinel(first.Value).ShouldBeTrue();
        SentinelId.TryParse(first.Value.Value, out SentinelId? parsed).ShouldBeTrue();
        parsed.ShouldBe(first);
        second.ShouldNotBe(first);
    }

    [Fact]
    public void ControlMarkerNew_IsACanonicalMarkerThatDiffersEachTime()
    {
        ControlMarkerId first = ControlMarkerId.New();
        ControlMarkerId second = ControlMarkerId.New();

        first.Value.Value.Length.ShouldBe(40);
        first.Value.Value.ShouldMatch("^ixfed-m-[0-9a-f]{32}$");
        ReservedIdNamespace.IsControlMarker(first.Value).ShouldBeTrue();
        ControlMarkerId.TryParse(first.Value.Value, out ControlMarkerId? parsed).ShouldBeTrue();
        parsed.ShouldBe(first);
        second.ShouldNotBe(first);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ixfed-m-" + Hex)]
    [InlineData("ixfed-x-" + Hex)]
    [InlineData("IXFED-S-" + Hex)]
    [InlineData("ixfed-s-0123456789ABCDEF0123456789abcdef")]
    [InlineData("ixfed-s-" + Hex + "0")]
    [InlineData("ixfed-s-0123456789abcdef0123456789abcde")]
    [InlineData("ixfed-s-0123456789abcdef0123456789abcdeg")]
    [InlineData(Hex)]
    [InlineData(" ixfed-s-" + Hex)]
    public void SentinelTryParse_RefusesAnythingButTheCanonicalSentinelForm(string? value)
    {
        SentinelId.TryParse(value, out SentinelId? sentinel).ShouldBeFalse();
        sentinel.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ixfed-s-" + Hex)]
    [InlineData("ixfed-x-" + Hex)]
    [InlineData("IXFED-M-" + Hex)]
    [InlineData("ixfed-m-0123456789ABCDEF0123456789abcdef")]
    [InlineData("ixfed-m-" + Hex + "0")]
    [InlineData("ixfed-m-0123456789abcdef0123456789abcde")]
    [InlineData(Hex)]
    public void ControlMarkerTryParse_RefusesAnythingButTheCanonicalMarkerForm(string? value)
    {
        ControlMarkerId.TryParse(value, out ControlMarkerId? marker).ShouldBeFalse();
        marker.ShouldBeNull();
    }

    [Fact]
    public void TryParse_AcceptsTheCanonicalForms()
    {
        SentinelId.TryParse("ixfed-s-" + Hex, out SentinelId? sentinel).ShouldBeTrue();
        sentinel!.Value.ShouldBe(ResourceId.Parse("ixfed-s-" + Hex));
        ControlMarkerId.TryParse("ixfed-m-" + Hex, out ControlMarkerId? marker).ShouldBeTrue();
        marker!.Value.ShouldBe(ResourceId.Parse("ixfed-m-" + Hex));
    }

    [Fact]
    public void SentinelFor_IsBesideItsTarget()
    {
        SentinelId sentinel = SentinelId.New();
        var target = new QualifiedIdentity(East, Patient, ResourceId.Parse("p1"));

        sentinel.For(target).ShouldBe(new QualifiedIdentity(East, Patient, sentinel.Value));
        Should.Throw<ArgumentNullException>(() => sentinel.For(null!));
    }

    [Fact]
    public void ControlMarkerFor_IsOnTheNamedShardAndType()
    {
        ControlMarkerId marker = ControlMarkerId.New();

        marker.For(East, Patient).ShouldBe(new QualifiedIdentity(East, Patient, marker.Value));
        Should.Throw<ArgumentNullException>(() => marker.For(null!, Patient));
        Should.Throw<ArgumentNullException>(() => marker.For(East, null!));
    }

    [Fact]
    public void Formatting_IsRedacted()
    {
        SentinelId sentinel = SentinelId.New();
        ControlMarkerId marker = ControlMarkerId.New();

        sentinel.ToString().ShouldNotContain(sentinel.Value.Value, Case.Insensitive);
        marker.ToString().ShouldNotContain(marker.Value.Value, Case.Insensitive);
    }
}
