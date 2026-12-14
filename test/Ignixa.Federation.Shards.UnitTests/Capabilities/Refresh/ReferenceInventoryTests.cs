using System.Text;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>Which inventoried Patients a forward-chain name must leave out, classified over every row of a run.</summary>
public sealed class ReferenceInventoryTests
{
    /// <summary>
    /// The classification runs synchronously over every inventoried row, so it observes the run's token before each one: a
    /// cancelled token stops it before any row is read, and nothing is kept, so a later call still classifies every row.
    /// </summary>
    [Fact]
    public async Task Unrelated_ObservesCancellation_AndKeepsNothingCancelled()
    {
        await using var rig = new RefreshRig();
        ReferenceInventory inventory = Inventory(rig, "Birch");

        Should.Throw<OperationCanceledException>(() => inventory.Unrelated("Orchid", new CancellationToken(canceled: true)));

        inventory.Unrelated("Orchid", CancellationToken.None).ShouldHaveSingleItem().Id.Value.ShouldBe("p");
    }

    /// <summary>Each name is classified once per run: a second call for it returns the same answer.</summary>
    [Fact]
    public async Task Unrelated_ClassifiesEachNameOncePerRun()
    {
        await using var rig = new RefreshRig();
        ReferenceInventory inventory = Inventory(rig, "Birch");

        IReadOnlySet<ResourceKey> first = inventory.Unrelated("Orchid", CancellationToken.None);

        inventory.Unrelated("Orchid", CancellationToken.None).ShouldBeSameAs(first);
        inventory.ClassifiedNames.ShouldBe(1);
    }

    /// <summary>The token is observed before the cache too: a name already classified still throws once cancelled.</summary>
    [Fact]
    public async Task ACachedName_StillObservesCancellation()
    {
        await using var rig = new RefreshRig();
        ReferenceInventory inventory = Inventory(rig, "Birch");
        _ = inventory.Unrelated("Orchid", CancellationToken.None);

        Should.Throw<OperationCanceledException>(() => inventory.Unrelated("Orchid", new CancellationToken(canceled: true)));
    }

    /// <summary>
    /// A name past the length ceiling discriminates nothing, so it is unrelated to no Patient, decided before the name is
    /// hashed or kept: every such name gets the same empty answer and the run's cache is untouched. Cancellation still comes
    /// first.
    /// </summary>
    [Fact]
    public async Task AnOverlengthName_IsUnrelatedToNothing_AndIsNeverKept()
    {
        await using var rig = new RefreshRig();
        ReferenceInventory inventory = Inventory(rig, "Birch");
        string overlength = "Q" + new string('x', ReferenceRow.MaxNameLength);

        IReadOnlySet<ResourceKey> none = inventory.Unrelated(overlength, CancellationToken.None);

        none.ShouldBeEmpty();
        inventory.Unrelated(overlength + "y", CancellationToken.None).ShouldBeSameAs(none);
        inventory.ClassifiedNames.ShouldBe(0);
        Should.Throw<OperationCanceledException>(() => inventory.Unrelated(overlength, new CancellationToken(canceled: true)));
    }

    private static ReferenceInventory Inventory(RefreshRig rig, string family)
    {
        var inventory = new ReferenceInventory(rig.Registry);
        string json = $$"""{"resourceType":"Patient","id":"p","name":[{"family":"{{family}}"}]}""";
        var key = new ResourceKey(rig.East.Id, ResourceType.Parse("Patient"), ResourceId.Parse("p"));
        inventory.Patients[rig.East.Id] = new ShardInventory([ReferenceRow.Read(new ShardEntry(key, "1", null, Encoding.UTF8.GetBytes(json)))], InventoryEnd.Complete);
        return inventory;
    }
}
