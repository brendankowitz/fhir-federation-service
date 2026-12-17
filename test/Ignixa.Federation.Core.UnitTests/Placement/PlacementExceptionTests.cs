using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementExceptionTests
{
    [Theory]
    [InlineData(PlacementRejectReason.Occupied)]
    [InlineData(PlacementRejectReason.Retired)]
    [InlineData(PlacementRejectReason.KeyChanged)]
    public void Conflict_CarriesItsReasonAndNamesOnlyTheReason(PlacementRejectReason reason)
    {
        var conflict = new PlacementConflictException(reason);

        conflict.Reason.ShouldBe(reason);
        conflict.Message.ShouldBe($"Placement conflict: {reason}.");
        conflict.InnerException.ShouldBeNull();
    }

    [Fact]
    public void Conflict_RejectsAnUndefinedReason()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementConflictException((PlacementRejectReason)999))
            .ParamName.ShouldBe("reason");
    }

    [Fact]
    public void Unavailable_HasAFixedPayloadFreeMessage()
    {
        var unavailable = new PlacementUnavailableException();

        unavailable.Message.ShouldBe("The placement catalog is unavailable.");
        unavailable.InnerException.ShouldBeNull();
    }
}
