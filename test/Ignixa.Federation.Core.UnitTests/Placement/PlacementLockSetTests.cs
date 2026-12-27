using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>The declared lock set K: immutable, deduplicated, canonically ordered, one key lineage, never empty.</summary>
public sealed class PlacementLockSetTests
{
    private static readonly PlacementLockKey Ledger = PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, 'f');
    private static readonly PlacementLockKey PlacementLow = PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, '0');
    private static readonly PlacementLockKey PlacementHigh = PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, 'a');
    private static readonly PlacementLockKey Identity = PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, '1');
    private static readonly PlacementLockKey Head = PlacementKeyProtectorTests.Parse(PlacementLockClass.EvidenceHead, '0');
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");

    [Fact]
    public void Create_DeduplicatesAndOrdersByClassThenOrdinal()
    {
        PlacementLockSet set = PlacementLockSet.Create(
            [Head, PlacementHigh, Identity, Ledger, PlacementLow, PlacementHigh, PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, 'f')]);

        set.Keys.ShouldBe([Ledger, PlacementLow, PlacementHigh, Identity, Head]);
        set.KeyId.ShouldBe(Ledger.KeyId);
    }

    [Fact]
    public void Create_RefusesEmptyNullAndMixedKeyIds()
    {
        Should.Throw<ArgumentException>(() => PlacementLockSet.Create([]));
        Should.Throw<ArgumentNullException>(() => PlacementLockSet.Create(null!));
        Should.Throw<ArgumentException>(() => PlacementLockSet.Create([Ledger, null!]));
        Should.Throw<ArgumentException>(() => PlacementLockSet.Create(
            [Ledger, PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, '0', "other-lineage")]));
    }

    [Fact]
    public void Create_CopiesItsInput()
    {
        var source = new List<PlacementLockKey> { PlacementLow };
        PlacementLockSet set = PlacementLockSet.Create(source);

        source.Add(Head);

        set.Keys.ShouldBe([PlacementLow]);
        set.Keys.ShouldBeAssignableTo<IReadOnlyList<PlacementLockKey>>();
        (set.Keys as IList<PlacementLockKey>)?.IsReadOnly.ShouldBeTrue();
    }

    [Fact]
    public void Covers_IsExactMembership()
    {
        PlacementLockSet set = PlacementLockSet.Create([PlacementLow, Identity]);

        set.Covers(PlacementLow).ShouldBeTrue();
        set.Covers(PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, '1')).ShouldBeTrue();
        set.Covers(PlacementHigh).ShouldBeFalse();
        set.Covers(PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, '0')).ShouldBeFalse();
        set.Covers(PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, '0', "other-lineage")).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => set.Covers(null!));
    }

    [Fact]
    public void Union_IsNormalizedAndRefusesAMixedKeyId()
    {
        PlacementLockSet left = PlacementLockSet.Create([Head, PlacementLow]);
        PlacementLockSet right = PlacementLockSet.Create([PlacementLow, Ledger]);

        left.Union(right).Keys.ShouldBe([Ledger, PlacementLow, Head]);
        left.Union(left).ShouldBe(left);
        Should.Throw<ArgumentNullException>(() => left.Union(null!));
        Should.Throw<ArgumentException>(() => left.Union(
            PlacementLockSet.Create([PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, '0', "other-lineage")])));
    }

    [Fact]
    public void Equality_IsByCanonicalMembership()
    {
        PlacementLockSet set = PlacementLockSet.Create([Head, PlacementLow]);
        PlacementLockSet same = PlacementLockSet.Create([PlacementLow, Head, PlacementLow]);

        set.ShouldBe(same);
        set.GetHashCode().ShouldBe(same.GetHashCode());
        set.ShouldNotBe(PlacementLockSet.Create([PlacementLow]));
        set.ShouldNotBe<PlacementLockSet?>(null);
        set.Equals("not a set").ShouldBeFalse();
        set.ToString().ShouldNotContain(PlacementLow.Keyed);
    }

    [Fact]
    public void LockSet_HasNoPublicConstructor()
    {
        typeof(PlacementLockSet).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void WideningRequired_CarriesTheUnionAndNoKeysInItsMessage()
    {
        PlacementLockSet held = PlacementLockSet.Create([PlacementLow]);

        var error = new PlacementLockWideningRequiredException(held, [Identity, PlacementLow]);

        error.Required.ShouldBe(PlacementLockSet.Create([PlacementLow, Identity]));
        error.RequiredStages.ShouldBeNull();
        error.Message.ShouldNotContain(Identity.Keyed);
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public void WideningRequired_CarriesTheUnionOfDeclaredAndDiscoveredStages()
    {
        PlacementLockSet held = PlacementLockSet.Create([PlacementLow]);
        PlacementControlStages declared = PlacementControlStages.ForAuthorization(East);
        PlacementControlStages discovered = PlacementControlStages.ForFenceInitiation([West]);

        var error = new PlacementLockWideningRequiredException(held, declared, [Identity], discovered);

        error.Required.ShouldBe(PlacementLockSet.Create([PlacementLow, Identity]));
        error.RequiredStages.ShouldBe(declared.Union(discovered));
        error.Message.ShouldNotContain(Identity.Keyed);
        error.Message.ShouldNotContain("west");
    }

    [Fact]
    public void WideningRequired_AcceptsStagesWithoutKeysAndKeysWithoutStages()
    {
        PlacementLockSet held = PlacementLockSet.Create([PlacementLow]);
        PlacementControlStages declared = PlacementControlStages.ForAuthorization(East);

        // Stronger M on a shard already held, no new key: K is unchanged and the stages widen.
        var stronger = new PlacementLockWideningRequiredException(held, declared, [], PlacementControlStages.ForMembershipChange([East]));
        stronger.Required.ShouldBe(held);
        stronger.RequiredStages.ShouldBe(PlacementControlStages.ForMembershipChange([East]));

        // A K-only unit that discovers it needs stages: they become the required stages.
        var promoted = new PlacementLockWideningRequiredException(held, null, [PlacementLow], declared);
        promoted.Required.ShouldBe(held);
        promoted.RequiredStages.ShouldBe(declared);

        // New keys with no discovered stage keep the declared stages.
        var keysOnly = new PlacementLockWideningRequiredException(held, declared, [Head], null);
        keysOnly.Required.ShouldBe(PlacementLockSet.Create([PlacementLow, Head]));
        keysOnly.RequiredStages.ShouldBe(declared);
    }

    [Fact]
    public void WideningRequired_RefusesStagesThatWidenNothing()
    {
        PlacementLockSet held = PlacementLockSet.Create([PlacementLow]);
        PlacementControlStages declared = PlacementControlStages.ForMembershipChange([East, West]);

        // Shared E on east is already held in a mode at least as strong, and so is shared M.
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(
            held, declared, [PlacementLow], PlacementControlStages.ForAuthorization(East)));
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, declared, [], declared))
            .ParamName.ShouldBe("discoveredStages");
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, declared, [PlacementLow], null))
            .ParamName.ShouldBe("discovered");
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, declared, [], null));
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, null, [], null));
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(
            held, null, [null!], PlacementControlStages.ForAuthorization(East)));
        Should.Throw<ArgumentNullException>(() => new PlacementLockWideningRequiredException(null!, declared, [Head], null));
        Should.Throw<ArgumentNullException>(() => new PlacementLockWideningRequiredException(held, declared, null!, null));
    }

    [Fact]
    public void WideningRequired_RefusesNothingNewAndMixedKeyIds()
    {
        PlacementLockSet held = PlacementLockSet.Create([PlacementLow, Identity]);

        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, [PlacementLow]));
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(held, []));
        Should.Throw<ArgumentNullException>(() => new PlacementLockWideningRequiredException(null!, [Head]));
        Should.Throw<ArgumentNullException>(() => new PlacementLockWideningRequiredException(held, null!));
        Should.Throw<ArgumentException>(() => new PlacementLockWideningRequiredException(
            held, [PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, '0', "other-lineage")]));
    }
}
