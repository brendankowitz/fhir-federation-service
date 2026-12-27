using Ignixa.Federation.Core.Identity;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Identity;

public sealed class ReservedIdNamespaceTests
{
    [Theory]
    [InlineData("ixfed-s-0123456789abcdef0123456789abcdef")]
    [InlineData("IXFED-S-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("Ixfed-S-1")]
    public void ASentinelId_IsReservedAndASentinel_InAnyLetterCase(string value)
    {
        ResourceId id = ResourceId.Parse(value);

        ReservedIdNamespace.IsReserved(id).ShouldBeTrue();
        ReservedIdNamespace.IsSentinel(id).ShouldBeTrue();
        ReservedIdNamespace.IsControlMarker(id).ShouldBeFalse();
    }

    [Theory]
    [InlineData("ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("IXFED-M-1")]
    public void AMarkerId_IsReservedAndNeverASentinel(string value)
    {
        ResourceId id = ResourceId.Parse(value);

        ReservedIdNamespace.IsReserved(id).ShouldBeTrue();
        ReservedIdNamespace.IsControlMarker(id).ShouldBeTrue();
        ReservedIdNamespace.IsSentinel(id).ShouldBeFalse();
    }

    [Theory]
    [InlineData("ixfed-x-1")]
    [InlineData("ixfed-")]
    [InlineData("IXFED-anything")]
    [InlineData("ixfed-s")]
    [InlineData("ixfed-m")]
    public void ARootOnlyId_IsReservedButNeitherSubNamespace(string value)
    {
        ResourceId id = ResourceId.Parse(value);

        ReservedIdNamespace.IsReserved(id).ShouldBeTrue();
        ReservedIdNamespace.IsSentinel(id).ShouldBeFalse();
        ReservedIdNamespace.IsControlMarker(id).ShouldBeFalse();
    }

    [Theory]
    [InlineData("example")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("ixfed")]
    [InlineData("ixfeds-1")]
    [InlineData("xixfed-s-1")]
    [InlineData("ix-fed-s-1")]
    public void OrdinaryIdsAndNearMisses_AreNotReserved(string value)
    {
        ResourceId id = ResourceId.Parse(value);

        ReservedIdNamespace.IsReserved(id).ShouldBeFalse();
        ReservedIdNamespace.IsSentinel(id).ShouldBeFalse();
        ReservedIdNamespace.IsControlMarker(id).ShouldBeFalse();
    }

    [Fact]
    public void ANullId_IsRefused()
    {
        Should.Throw<ArgumentNullException>(() => ReservedIdNamespace.IsReserved(null!));
        Should.Throw<ArgumentNullException>(() => ReservedIdNamespace.IsSentinel(null!));
        Should.Throw<ArgumentNullException>(() => ReservedIdNamespace.IsControlMarker(null!));
    }
}
