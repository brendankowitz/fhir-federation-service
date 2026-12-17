using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The named placements pin exactly the facts the detector and the later container scenario rely on: who is public,
/// which backing serves, which rows are live, and the only receipts that explain the other rows.
/// </summary>
public sealed class PlacementSnapshotTests
{
    private static readonly ResourceKey EastDup = ResourceKey.Parse("east:Patient/dup");
    private static readonly ResourceKey WestDup = ResourceKey.Parse("west:Patient/dup");

    [Fact]
    public void Detached_PublishesEastAndWestOnly_AndStageIsAnUnpublishedCandidate()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        snapshot.Shards.Where(shard => shard.Published).Select(shard => (shard.Id, shard.Alias))
            .ShouldBe([("east", "k7q2"), ("west", "p5w8")]);
        FixtureShard stage = snapshot.Shard("stage");
        (stage.Alias, stage.Published).ShouldBe(("s3t9", false));
        snapshot.Addressed(stage).Role.ShouldBe(BackingRole.Staged);
    }

    [Fact]
    public void Detached_StageHoldsExactlySixReceiptedCopies_NoneLive()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        PhysicalCopy[] staged = [.. snapshot.Copies.Where(copy => copy.Backing == "s0")];
        staged.Select(copy => copy.Seed.Key).ShouldBe(
            ["Patient/east-only", "Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"],
            ignoreOrder: true);
        staged.ShouldAllBe(copy => !snapshot.IsLive(copy));
        foreach (PhysicalCopy copy in staged)
        {
            CopyReceipt receipt = snapshot.ReceiptFor(copy).ShouldNotBeNull();
            receipt.Source.ShouldBe(new CopyLocator("e0", copy.Type, copy.Id, "1"));
            snapshot.KeyOf(receipt.Source).ShouldBe(new ResourceKey("east", copy.Type, copy.Id));
            snapshot.Marker(copy).ShouldBe(snapshot.Marker(snapshot.CopyAt(receipt.Source).ShouldNotBeNull()));
            copy.LastUpdated.ShouldBe(PlacementFixtures.StagedAt);
        }
    }

    [Fact]
    public void Detached_BothDupsLive_EqualVersionAndInstantWithoutAReceipt_AreTwoIdentities()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        PhysicalCopy east = snapshot.LiveAt(EastDup).ShouldNotBeNull();
        PhysicalCopy west = snapshot.LiveAt(WestDup).ShouldNotBeNull();
        (east.VersionId, east.LastUpdated).ShouldBe((west.VersionId, west.LastUpdated));
        snapshot.ReceiptFor(east).ShouldBeNull();
        snapshot.ReceiptFor(west).ShouldBeNull();
        snapshot.Marker(east).ShouldBe("Patient Orchid,Eli");
        snapshot.Marker(west).ShouldBe("Patient Orchid,Gus");
    }

    [Fact]
    public void Detached_AuthoritativeSeeds_AreExactlyTheCommittedEastAndWestRows()
    {
        OracleSeedSet committed = OracleScenario.Reference.LoadSeeds();

        OracleSeedSet live = PlacementFixtures.Detached.AuthoritativeSeeds();

        live.Owners.Keys.ShouldBe(["east", "west"], ignoreOrder: true);
        foreach ((string owner, IReadOnlyList<SeedResource> rows) in committed.Owners)
        {
            live.Owners[owner].Select(row => row.Key).ShouldBe(rows.Select(row => row.Key), ignoreOrder: true);
        }
    }

    [Fact]
    public void Detached_ResolverOverTheLiveProjection_FindsBothOrchidsAsDistinctOwnerIdentities()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;
        var resolver = new SeedResolver(snapshot.AuthoritativeSeeds(), snapshot.Bases, shardLocal: false);

        SeedAnswer answer = resolver.Resolve(SeedQuery.Parse("Patient?name=Orchid"));

        answer.Matches.Select(url => snapshot.Resolve(url)).ShouldBe([EastDup, WestDup], ignoreOrder: true);
    }

    [Fact]
    public void StoredBody_BindsPlaceholderSubjectsToThePublicBase()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        snapshot.Marker(snapshot.LiveAt(ResourceKey.Parse("west:Observation/obs-dup-xref"))!)
            .ShouldBe("Observation oracle-code -> https://east.placement.test/tenant-a/Patient/dup");
        snapshot.Marker(snapshot.LiveAt(ResourceKey.Parse("east:Observation/tok-e-1"))!)
            .ShouldBe("Observation tok-amber -> Patient/tok-pat-east");
    }

    [Fact]
    public void Resolve_NamesTheShardOfTheLongestBase_AndExactlyTypeAndId()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        snapshot.Resolve("https://east.placement.test/tenant-a/Patient/dup").ShouldBe(EastDup);
        snapshot.Resolve("https://stage.placement.test/tenant-c/Patient/tok-pat-east").ShouldBe(ResourceKey.Parse("stage:Patient/tok-pat-east"));
        snapshot.Resolve("https://east.placement.test/tenant-a/Patient/dup/_history/1").ShouldBeNull();
        snapshot.Resolve("https://east.placement.test/tenant-b/Patient/dup").ShouldBeNull();
        snapshot.Resolve("https://north.placement.test/tenant-d/Patient/dup").ShouldBeNull();
    }

    [Fact]
    public void Snapshot_OwnsItsInputs_SoChangingThemAfterConstructionChangesNothing()
    {
        PlacementSnapshot source = PlacementFixtures.Detached;
        ResourceKey ownerKey = ResourceKey.Parse("east:Patient/tok-pat-east");
        JsonObject inputBody = (JsonObject)source.LiveAt(ownerKey)!.Seed.Body.DeepClone();
        List<FixtureShard> shards = [.. source.Shards];
        List<PhysicalBacking> backings = [.. source.Backings];
        List<PhysicalCopy> copies =
        [
            .. source.Copies.Select(copy => copy.Backing == "e0" && copy.Id == "tok-pat-east"
                ? copy with { Seed = copy.Seed with { Body = inputBody } }
                : copy with { Seed = copy.Seed with { Body = (JsonObject)copy.Seed.Body.DeepClone() } }),
        ];
        List<LiveRow> live = [.. source.LiveRows];
        List<CopyReceipt> receipts = [.. source.Receipts];
        var snapshot = new PlacementSnapshot(shards, backings, copies, live, receipts);
        string marker = snapshot.Marker(snapshot.LiveAt(ownerKey)!);
        string family = snapshot.Stored(snapshot.LiveAt(ownerKey)!)["name"]![0]!["family"]!.GetValue<string>();
        family.ShouldNotBe("Mutated");

        inputBody["name"]![0]!["family"] = "Mutated";
        snapshot.LiveAt(ownerKey)!.Seed.Body["name"]![0]!["family"] = "Mutated";
        receipts.Add(new CopyReceipt(new("w0", "Patient", "dup", "1"), new("e0", "Patient", "dup", "1")));
        shards.Clear();
        backings.Clear();
        copies.Clear();
        live.Clear();

        snapshot.Marker(snapshot.LiveAt(ownerKey)!).ShouldBe(marker);
        snapshot.Stored(snapshot.LiveAt(ownerKey)!)["name"]![0]!["family"]!.GetValue<string>().ShouldBe(family);
        (snapshot.Shards.Count, snapshot.Backings.Count, snapshot.Copies.Count, snapshot.LiveRows.Count, snapshot.Receipts.Count)
            .ShouldBe((3, 3, source.Copies.Count, source.LiveRows.Count, source.Receipts.Count));
        snapshot.Live.Count().ShouldBe(source.Live.Count());
    }

    [Fact]
    public void BaseMap_CannotBeChangedThroughTheSnapshot()
    {
        PlacementSnapshot source = PlacementFixtures.Detached;
        var snapshot = new PlacementSnapshot(source.Shards, source.Backings, source.Copies, source.LiveRows, source.Receipts);
        var map = snapshot.Bases as IDictionary<string, string>;

        if (map is not null)
        {
            Should.Throw<NotSupportedException>(() => map["east"] = "https://north.placement.test/tenant-a/");
        }

        snapshot.Bases["east"].ShouldBe("https://east.placement.test/tenant-a/");
        new SeedResolver(snapshot.AuthoritativeSeeds(), snapshot.Bases, shardLocal: false).Resolve(SeedQuery.Parse("Patient?name=Orchid"))
            .Matches.Select(url => snapshot.Resolve(url)).ShouldBe([EastDup, WestDup], ignoreOrder: true);
    }

    [Fact]
    public void StageOnlyPatient_IsAStagedRowWithNoReceipt_OwnedByTheUnpublishedStage()
    {
        PlacementSnapshot snapshot = PlacementFixtures.StageOnlyPatient;

        PhysicalCopy ghost = snapshot.CopyAt("s0", "Patient", "ref-a").ShouldNotBeNull();
        snapshot.ReceiptFor(ghost).ShouldBeNull();
        snapshot.IsLive(ghost).ShouldBeFalse();
        snapshot.Backing(ghost.Backing).ShardId.ShouldBe("stage");
        snapshot.Marker(ghost).ShouldBe("Patient Birch,Zane");
        snapshot.AuthoritativeSeeds().Owners.Keys.ShouldBe(["east", "west"], ignoreOrder: true);
    }
}
