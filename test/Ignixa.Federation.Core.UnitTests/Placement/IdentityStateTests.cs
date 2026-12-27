using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class IdentityStateTests
{
    private static readonly QualifiedIdentity Identity =
        new(ShardAlias.Parse("k7q2"), ResourceType.Parse("Patient"), ResourceId.Parse("A1"));

    private static readonly PlacementKey Key = PlacementKeyTests.Resource("east", "Patient", "A1");
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));

    [Fact]
    public void Values_ArePinned_BecauseTheyArePersisted()
    {
        Enum.GetValues<IdentityState>().ShouldBe(
            [IdentityState.Reserved, IdentityState.Committed, IdentityState.Retired, IdentityState.Quarantined]);
        ((int)IdentityState.Reserved).ShouldBe(0);
        ((int)IdentityState.Committed).ShouldBe(1);
        ((int)IdentityState.Retired).ShouldBe(2);
        ((int)IdentityState.Quarantined).ShouldBe(3);
    }

    [Fact]
    public void Quarantined_IsARowState_KeepingTheOriginalOwner()
    {
        var row = new IdentityRecord(Identity, Key, 1, IdentityState.Quarantined, Owner);

        row.State.ShouldBe(IdentityState.Quarantined);
        row.ReservationOwner.ShouldBe(Owner);
    }
}
