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

    /// <summary>Each name is classified once per run: a second call for it reads no row and returns the same answer.</summary>
    [Fact]
    public async Task Unrelated_ClassifiesEachNameOncePerRun()
    {
        await using var rig = new RefreshRig();
        ReferenceInventory inventory = Inventory(rig, "Birch");

        IReadOnlySet<ResourceKey> first = inventory.Unrelated("Orchid", CancellationToken.None);

        inventory.Unrelated("Orchid", new CancellationToken(canceled: true)).ShouldBeSameAs(first);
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
