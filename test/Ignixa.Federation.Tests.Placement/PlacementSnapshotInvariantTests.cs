using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// An invalid placement is refused at construction with a message naming the broken fact, so a broken fixture can never
/// pass as an empty or partial query. Each variant changes one fact of a valid named snapshot.
/// </summary>
public sealed class PlacementSnapshotInvariantTests
{
    private static readonly Dictionary<string, (Func<PlacementSnapshot> Build, string Fragment)> Variants = new(StringComparer.Ordinal)
    {
        ["duplicate shard id"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { Id = "east" } : s)), "Two shards share id 'east'"),
        ["duplicate alias"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { Alias = "k7q2" } : s)), "Two shards share alias 'k7q2'"),
        ["duplicate client base"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { ClientBase = PlacementFixtures.East.ClientBase } : s)), "Two shards share client base"),
        ["non-canonical base"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "east" ? s with { ClientBase = "HTTPS://East.placement.test/tenant-a" } : s)), "is not canonical"),
        ["duplicate backing id"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e0", "west", "https://x.native.test/", BackingRole.Staged)]), "Two backings share id 'e0'"),
        ["duplicate native base"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("x0", "west", "https://e0.native.test/", BackingRole.Staged)]), "Two backings share native base"),
        ["backing of unknown shard"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("x0", "nowhere", "https://x.native.test/", BackingRole.Staged)]), "unknown shard 'nowhere'"),
        ["two serving backings"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", BackingRole.Serving)]), "Published shard 'east' must have exactly one serving backing"),
        ["unpublished serving"] = (() => Rebuild(PlacementFixtures.Detached, backings: Backings(PlacementFixtures.Detached, b => b.Id == "s0" ? b with { Role = BackingRole.Serving } : b)), "Unpublished shard 'stage'"),
        ["published staged"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", BackingRole.Staged)]), "Published shard 'east' must have no staged backing"),
        ["copy on unknown backing"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("x9", "east", "Patient/dup")]), "unknown backing 'x9'"),
        ["copy stored twice"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("e0", "east", "Patient/dup") with { VersionId = "2" }]), "Backing 'e0' holds Patient/dup twice"),
        ["unaccounted serving copy"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("w0", "east", "Patient/east-only")]), "w0:Patient/east-only@1 on serving backing 'w0' is unaccounted"),
        ["declared live row deleted"] = (() => Rebuild(PlacementFixtures.Detached, copies: PlacementFixtures.Detached.Copies.Where(c => !(c.Backing == "e0" && c.Id == "ref-b-rel"))), "Declared live row east:Observation/ref-b-rel@1 has no physical row on backing 'e0'."),
        ["live row declared at another version"] = (() => Rebuild(PlacementFixtures.Detached, live: PlacementFixtures.Detached.LiveRows.Select(r => r.Key.Id == "east-only" ? r with { VersionId = "2" } : r)), "Declared live row east:Patient/east-only@2 has no physical row on backing 'e0'."),
        ["live row declared twice"] = (() => Rebuild(PlacementFixtures.Detached, live: [.. PlacementFixtures.Detached.LiveRows, PlacementFixtures.Detached.LiveRows[0]]), "is declared live twice"),
        ["live row on an unpublished shard"] = (() => Rebuild(PlacementFixtures.Detached, live: [.. PlacementFixtures.Detached.LiveRows, new LiveRow(ResourceKey.Parse("stage:Patient/tok-pat-east"), "1")]), "Declared live row stage:Patient/tok-pat-east@1 is not on a published shard."),
        ["undeclared serving row"] = (() => Rebuild(PlacementFixtures.Detached, live: PlacementFixtures.Detached.LiveRows.Where(r => r.Key.ToString() != "east:Patient/dup")), "Copy e0:Patient/dup@1 on serving backing 'e0' is unaccounted: no live row is declared for it."),
        ["mismatched destination version"] = (() => Rebuild(PlacementFixtures.Detached, copies: Copies(PlacementFixtures.Detached, c => c.Backing == "s0" && c.Id == "tok-pat-east" ? c with { VersionId = "2" } : c)), "destination s0:Patient/tok-pat-east@1 is not a stored row"),
        ["receipt source missing"] = (() => Rebuild(PlacementFixtures.Detached, receipts: Receipts(PlacementFixtures.Detached, r => r.Source.Id == "east-only" ? r with { Source = r.Source with { VersionId = "2" } } : r)), "source e0:Patient/east-only@2 is not a stored row"),
        ["receipt marker mismatch"] = (() => Rebuild(PlacementFixtures.Detached, copies: Copies(PlacementFixtures.Detached, c => c.Backing == "s0" && c.Id == "east-only" ? c with { Seed = Renamed(c.Seed, "Fern") } : c)), "markers differ"),
        ["destination in two receipts"] = (() => Rebuild(PlacementFixtures.Detached, receipts: [.. PlacementFixtures.Detached.Receipts, PlacementFixtures.Detached.Receipts[0]]), "is the destination of more than one receipt"),
        ["self receipt"] = (() => Rebuild(PlacementFixtures.Detached, receipts: [.. PlacementFixtures.Detached.Receipts, new CopyReceipt(new("e0", "Patient", "dup", "1"), new("e0", "Patient", "dup", "1"))]), "from itself"),
        ["receipt cycle"] = (() => Rebuild(PlacementFixtures.Detached, receipts: [.. PlacementFixtures.Detached.Receipts, new CopyReceipt(new("e0", "Patient", "east-only", "1"), new("s0", "Patient", "east-only", "1"))]), "Receipts form a cycle"),
        ["dangling relative edge"] = (() => WithoutTokOwner(), "east:Observation/tok-e-1 references east:Patient/tok-pat-east, which is not live"),
        ["dangling absolute edge"] = (() => WithoutWest(), "east:Observation/ref-dup-west references west:Patient/dup, which is not live"),
    };

    public static TheoryData<string> VariantNames => [.. Variants.Keys];

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void InvalidSnapshot_IsRefusedAtConstruction_NamingTheBrokenFact(string variant)
    {
        (Func<PlacementSnapshot> build, string fragment) = Variants[variant];

        ArgumentException refused = Should.Throw<ArgumentException>(build);

        refused.Message.ShouldContain(fragment, Case.Sensitive);
    }

    [Fact]
    public void EveryNamedSnapshot_IsValid()
    {
        PlacementSnapshot[] named =
        [
            PlacementFixtures.Detached, PlacementFixtures.StageOnlyPatient,
        ];

        named.ShouldAllBe(snapshot => snapshot.Live.Any());
    }

    // The tok owner Patient is gone from east with its live row and its stage receipt; its relative Observations still name it.
    private static PlacementSnapshot WithoutTokOwner()
    {
        PlacementSnapshot detached = PlacementFixtures.Detached;
        return Rebuild(
            detached,
            copies: detached.Copies.Where(c => !(c.Backing == "e0" && c.Type == "Patient" && c.Id == "tok-pat-east")),
            live: detached.LiveRows.Where(r => r.Key.ToString() != "east:Patient/tok-pat-east"),
            receipts: detached.Receipts.Where(r => !(r.Source.Type == "Patient" && r.Source.Id == "tok-pat-east")));
    }

    // East's absolute reference to west's dup crosses to a shard this placement does not have.
    private static PlacementSnapshot WithoutWest()
    {
        PlacementSnapshot detached = PlacementFixtures.Detached;
        return Rebuild(
            detached,
            shards: detached.Shards.Where(s => s.Id != "west"),
            backings: detached.Backings.Where(b => b.ShardId != "west"),
            copies: detached.Copies.Where(c => c.Backing != "w0"),
            live: detached.LiveRows.Where(r => r.Key.Shard != "west"));
    }

    private static PhysicalCopy Row(string backing, string owner, string key)
    {
        SeedResource seed = OracleScenario.Reference.LoadSeeds().Owners[owner].Single(s => s.Key == key);
        return new PhysicalCopy(backing, seed, "1", PlacementFixtures.SeededAt);
    }

    private static SeedResource Renamed(SeedResource seed, string family)
    {
        var body = (JsonObject)seed.Body.DeepClone();
        body["name"]![0]!["family"] = family;
        return seed with { Body = body };
    }

    private static IEnumerable<FixtureShard> Shards(PlacementSnapshot s, Func<FixtureShard, FixtureShard> map) => s.Shards.Select(map);

    private static IEnumerable<PhysicalBacking> Backings(PlacementSnapshot s, Func<PhysicalBacking, PhysicalBacking> map) => s.Backings.Select(map);

    private static IEnumerable<PhysicalCopy> Copies(PlacementSnapshot s, Func<PhysicalCopy, PhysicalCopy> map) => s.Copies.Select(map);

    private static IEnumerable<CopyReceipt> Receipts(PlacementSnapshot s, Func<CopyReceipt, CopyReceipt> map) => s.Receipts.Select(map);

    private static PlacementSnapshot Rebuild(
        PlacementSnapshot s,
        IEnumerable<FixtureShard>? shards = null,
        IEnumerable<PhysicalBacking>? backings = null,
        IEnumerable<PhysicalCopy>? copies = null,
        IEnumerable<LiveRow>? live = null,
        IEnumerable<CopyReceipt>? receipts = null) =>
        new(
            [.. shards ?? s.Shards],
            [.. backings ?? s.Backings],
            [.. copies ?? s.Copies],
            [.. live ?? s.LiveRows],
            [.. receipts ?? s.Receipts]);
}
