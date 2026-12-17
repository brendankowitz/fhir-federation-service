using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The named placements pin exactly the facts the detector and the later container scenario rely on: who is public,
/// which backing serves, which rows are live, and the only receipts and retirements that explain the other rows.
/// </summary>
public sealed class PlacementSnapshotTests
{
    private static readonly ResourceKey EastDup = ResourceKey.Parse("east:Patient/dup");
    private static readonly ResourceKey WestDup = ResourceKey.Parse("west:Patient/dup");

    [Fact]
    public void Detached_PublishesEastAndWestOnly_AndStageReservesOrdinalTwo()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Detached;

        snapshot.Shards.Where(shard => shard.Published).Select(shard => (shard.Id, shard.Alias, shard.Ordinal))
            .ShouldBe([("east", "k7q2", 0), ("west", "p5w8", 1)]);
        FixtureShard stage = snapshot.Shard("stage");
        (stage.Alias, stage.Ordinal, stage.Published).ShouldBe(("s3t9", 2, false));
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
            receipt.MoveId.ShouldBe(PlacementFixtures.StageCopyMove);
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
        snapshot.Resolve("https://dest.placement.test/tenant-d/Patient/dup").ShouldBeNull();
    }

    [Fact]
    public void SameUrl_SwapsTheBackingOnly_PreservingEveryPublicFactAndRowMetadata()
    {
        PlacementSnapshot before = PlacementFixtures.SameUrlBefore;
        PlacementSnapshot after = PlacementFixtures.SameUrlAfter;

        after.Generation.ShouldNotBe(before.Generation);
        after.Shard("east").ShouldBe(before.Shard("east"));
        PhysicalBacking old = before.Addressed(before.Shard("east"));
        PhysicalBacking current = after.Addressed(after.Shard("east"));
        (old.Id, current.Id, current.Epoch).ShouldBe(("e0", "e1", old.Epoch + 1));
        after.Backing("e0").Role.ShouldBe(BackingRole.Retained);
        after.Retired.ShouldBeEmpty();

        before.Live.Select(copy => (before.KeyOf(copy), copy.VersionId, copy.LastUpdated, before.Marker(copy)))
            .ShouldBe(after.Live.Select(copy => (after.KeyOf(copy), copy.VersionId, copy.LastUpdated, after.Marker(copy))), ignoreOrder: true);
        after.Copies.Where(copy => copy.Backing == "e0").ShouldAllBe(copy => !after.IsLive(copy));
        foreach (PhysicalCopy copy in after.Copies.Where(copy => copy.Backing == "e1"))
        {
            CopyReceipt receipt = after.ReceiptFor(copy).ShouldNotBeNull();
            (receipt.MoveId, receipt.Source.Backing).ShouldBe((PlacementFixtures.SameUrlMove, "e0"));
            after.KeyOf(receipt.Source).ShouldBe(after.KeyOf(copy));
        }
    }

    [Fact]
    public void Relocated_MovesTheWholeUnitToDest_RetiresTheEastKeys_AndKeepsTheirBytesAndTheCollisionPair()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Relocated;

        snapshot.Units[PlacementFixtures.TokEastUnit].ShouldBe("dest");
        snapshot.Shard("dest").ClientBase.ShouldNotBe(snapshot.Shard("east").ClientBase);
        snapshot.LiveRows.Where(row => row.Key.Shard == "dest").Select(row => row.ToString()).ShouldBe(
            [
                "dest:Patient/tok-pat-east@1", "dest:Observation/tok-e-1@1", "dest:Observation/tok-e-2@1", "dest:Observation/tok-e-3@1",
                "dest:Observation/tok-e-4@1",
            ],
            ignoreOrder: true);
        foreach (string key in (string[])["Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"])
        {
            ResourceKey old = ResourceKey.Parse("east:" + key);
            ResourceKey moved = ResourceKey.Parse("dest:" + key);
            PhysicalCopy live = snapshot.LiveAt(moved).ShouldNotBeNull();
            (live.VersionId, live.LastUpdated).ShouldBe(("1", PlacementFixtures.RelocatedAt));
            snapshot.LiveAt(old).ShouldBeNull();
            snapshot.Retirement(old).ShouldBe(new RetiredKey(old, PlacementFixtures.RelocateMove));
            PhysicalCopy retained = snapshot.CopyAt("e0", old.Type, old.Id).ShouldNotBeNull();
            snapshot.ReceiptFor(live).ShouldBe(new CopyReceipt(PlacementFixtures.RelocateMove, live.Locator, retained.Locator));
        }

        snapshot.LiveAt(EastDup).ShouldNotBeNull();
        snapshot.LiveAt(WestDup).ShouldNotBeNull();
        snapshot.LiveAt(ResourceKey.Parse("east:Patient/east-only")).ShouldNotBeNull();
    }

    [Fact]
    public void Relocated_PublishesAReplacementEastBacking_HoldingOnlyTheStayingRows_AndRetainsTheOldOne()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Relocated;
        string[] relocated = ["Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"];
        string[] staying =
        [
            "Patient/dup", "Patient/east-only", "Observation/obs-dup", "Patient/ref-a", "Patient/ref-b", "Observation/ref-dup-own",
            "Observation/ref-dup-west", "Observation/ref-a-rel", "Observation/ref-a-own", "Observation/ref-a-west", "Observation/ref-b-rel",
            "Observation/ref-b-own", "Observation/ref-b-west",
        ];

        PhysicalBacking serving = snapshot.Addressed(snapshot.Shard("east"));
        (serving.Id, serving.Epoch, serving.Role).ShouldBe(("e1", 2, BackingRole.Serving));
        snapshot.Backing("e0").Role.ShouldBe(BackingRole.Retained);
        snapshot.Copies.Where(copy => copy.Backing == "e1").Select(copy => $"{copy.Type}/{copy.Id}").ShouldBe(staying, ignoreOrder: true);
        snapshot.Copies.Where(copy => copy.Backing == "e0").Select(copy => $"{copy.Type}/{copy.Id}").ShouldBe([.. staying, .. relocated], ignoreOrder: true);
        snapshot.Copies.Where(copy => copy.Backing == "e0").ShouldAllBe(copy => !snapshot.IsLive(copy));
        foreach (PhysicalCopy copy in snapshot.Copies.Where(copy => copy.Backing == "e1"))
        {
            snapshot.IsLive(copy).ShouldBeTrue();
            snapshot.ReceiptFor(copy).ShouldBe(new CopyReceipt(PlacementFixtures.RelocateMove, copy.Locator, new CopyLocator("e0", copy.Type, copy.Id, "1")));
        }
    }

    [Fact]
    public void Snapshot_OwnsItsInputs_SoChangingThemAfterConstructionChangesNothing()
    {
        PlacementSnapshot source = PlacementFixtures.SameUrlBefore;
        ResourceKey ownerKey = ResourceKey.Parse("east:Patient/tok-pat-east");
        JsonObject inputBody = (JsonObject)source.LiveAt(ownerKey)!.Seed.Body.DeepClone();
        List<FixtureShard> shards = [.. source.Shards];
        List<PhysicalBacking> backings = [.. source.Backings];
        Dictionary<string, string> units = source.Units.ToDictionary(StringComparer.Ordinal);
        List<PhysicalCopy> copies =
        [
            .. source.Copies.Select(copy => copy.Backing == "e0" && copy.Id == "tok-pat-east"
                ? copy with { Seed = copy.Seed with { Body = inputBody } }
                : copy with { Seed = copy.Seed with { Body = (JsonObject)copy.Seed.Body.DeepClone() } }),
        ];
        List<LiveRow> live = [.. source.LiveRows];
        List<CopyReceipt> receipts = [];
        List<RetiredKey> retired = [];
        var snapshot = new PlacementSnapshot("g1-owned", shards, backings, units, copies, live, receipts, retired);
        string marker = snapshot.Marker(snapshot.LiveAt(ownerKey)!);
        string family = snapshot.Stored(snapshot.LiveAt(ownerKey)!)["name"]![0]!["family"]!.GetValue<string>();
        family.ShouldNotBe("Mutated");

        inputBody["name"]![0]!["family"] = "Mutated";
        snapshot.LiveAt(ownerKey)!.Seed.Body["name"]![0]!["family"] = "Mutated";
        units[PlacementFixtures.TokEastUnit] = "west";
        receipts.Add(new CopyReceipt("late", new("w0", "Patient", "dup", "1"), new("e0", "Patient", "dup", "1")));
        retired.Add(new RetiredKey(ResourceKey.Parse("east:Patient/dup"), "late"));
        shards.Clear();
        backings.Clear();
        copies.Clear();
        live.Clear();

        snapshot.Marker(snapshot.LiveAt(ownerKey)!).ShouldBe(marker);
        snapshot.Stored(snapshot.LiveAt(ownerKey)!)["name"]![0]!["family"]!.GetValue<string>().ShouldBe(family);
        snapshot.Units[PlacementFixtures.TokEastUnit].ShouldBe("east");
        (snapshot.Shards.Count, snapshot.Backings.Count, snapshot.Copies.Count, snapshot.LiveRows.Count, snapshot.Receipts.Count, snapshot.Retired.Count)
            .ShouldBe((2, 2, source.Copies.Count, source.LiveRows.Count, 0, 0));
        snapshot.Live.Count().ShouldBe(source.Live.Count());
    }

    [Fact]
    public void BaseMap_CannotBeChangedThroughTheSnapshot()
    {
        PlacementSnapshot source = PlacementFixtures.Detached;
        var snapshot = new PlacementSnapshot("g1-bases", source.Shards, source.Backings, source.Units, source.Copies, source.LiveRows, source.Receipts, source.Retired);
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
    public void Overlap_HasTwoUnpublishedCandidatesWithReservedOrdinals_AndThreeDistinctEastUnits()
    {
        PlacementSnapshot snapshot = PlacementFixtures.Overlap;

        snapshot.Shards.Where(shard => !shard.Published).Select(shard => (shard.Id, shard.Ordinal)).ShouldBe([("d1", 2), ("d2", 3)]);
        snapshot.Copies.ShouldAllBe(copy => snapshot.Backing(copy.Backing).ShardId == "east" || snapshot.Backing(copy.Backing).ShardId == "west");
        (string u, string v, string w) = PlacementFixtures.OverlapUnits;
        new[] { u, v, w }.Distinct().Count().ShouldBe(3);
        new[] { u, v, w }.ShouldAllBe(unit => snapshot.Units[unit] == "east");
        snapshot.Live.Count(copy => copy.Unit == u).ShouldBe(5);
    }

    [Fact]
    public void StageOnlyPatient_IsAStagedRowWithNoReceipt_OwnedByTheUnpublishedStage()
    {
        PlacementSnapshot snapshot = PlacementFixtures.StageOnlyPatient;

        PhysicalCopy ghost = snapshot.CopyAt("s0", "Patient", "ref-a").ShouldNotBeNull();
        snapshot.ReceiptFor(ghost).ShouldBeNull();
        snapshot.IsLive(ghost).ShouldBeFalse();
        snapshot.Units[ghost.Unit].ShouldBe("stage");
        snapshot.Marker(ghost).ShouldBe("Patient Birch,Zane");
        snapshot.AuthoritativeSeeds().Owners.Keys.ShouldBe(["east", "west"], ignoreOrder: true);
    }
}
