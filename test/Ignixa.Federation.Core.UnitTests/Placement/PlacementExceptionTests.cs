using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementExceptionTests
{
    private static readonly PlacementRejectReason[] Allowed =
    [
        PlacementRejectReason.Occupied,
        PlacementRejectReason.KeyChanged,
        PlacementRejectReason.MissingIdentity,
        PlacementRejectReason.ShardMismatch,
        PlacementRejectReason.Retired,
    ];

    public static TheoryData<PlacementRejectReason> AllowedReasons => new(Allowed);

    public static TheoryData<PlacementRejectReason> DisallowedDefinedReasons =>
        new(Enum.GetValues<PlacementRejectReason>().Except(Allowed));

    [Theory]
    [MemberData(nameof(AllowedReasons))]
    public void Conflict_CarriesItsReasonAndNamesOnlyTheReason(PlacementRejectReason reason)
    {
        var conflict = new PlacementConflictException(reason);

        conflict.Reason.ShouldBe(reason);
        conflict.Message.ShouldBe($"Placement conflict: {reason}.");
        conflict.InnerException.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(DisallowedDefinedReasons))]
    public void Conflict_RejectsEveryDefinedReasonOutsideTheAllowlist(PlacementRejectReason reason)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementConflictException(reason))
            .ParamName.ShouldBe("reason");
    }

    [Fact]
    public void Conflict_RejectsAnUndefinedReason()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementConflictException((PlacementRejectReason)999))
            .ParamName.ShouldBe("reason");
    }

    [Fact]
    public void RejectReason_PinsTheUnknownShardSplit()
    {
        ((int)PlacementRejectReason.UnknownShard).ShouldBe(3);
        ((int)PlacementRejectReason.UnknownRequestedShard).ShouldBe(15);
    }

    [Fact]
    public void Unavailable_HasAFixedPayloadFreeMessage()
    {
        var unavailable = new PlacementUnavailableException();

        unavailable.Message.ShouldBe("The placement catalog is unavailable.");
        unavailable.InnerException.ShouldBeNull();
    }
}
