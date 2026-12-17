using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ReservationOwnerTests
{
    private static readonly string Owner = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    [Fact]
    public void Parse_AcceptsExactly32BytesOfLowercaseHex()
    {
        ReservationOwner.Parse(Owner).Value.ShouldBe(Owner);
    }

    [Fact]
    public void Owners_CompareByValue()
    {
        ReservationOwner.Parse(Owner).ShouldBe(ReservationOwner.Parse(Owner));
        ReservationOwner.Parse(Owner).ShouldNotBe(ReservationOwner.Parse(new string('0', 64)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000ab")]
    [InlineData("ABCDEF0000000000000000000000000000000000000000000000000000000000")]
    [InlineData("g000000000000000000000000000000000000000000000000000000000000000")]
    public void Parse_RejectsAnythingButCanonical32Bytes(string value)
    {
        Should.Throw<ArgumentException>(() => ReservationOwner.Parse(value));
    }

    [Fact]
    public void Parse_RejectsNull()
    {
        Should.Throw<ArgumentNullException>(() => ReservationOwner.Parse(null!));
    }

    [Fact]
    public void ToString_DoesNotRevealTheOwner()
    {
        ReservationOwner.Parse(Owner).ToString().ShouldNotContain(Owner);
    }
}
