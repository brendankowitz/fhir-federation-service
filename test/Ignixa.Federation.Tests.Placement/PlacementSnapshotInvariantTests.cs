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
        ["empty generation"] = (() => Rebuild(PlacementFixtures.Detached, generation: string.Empty), "generation"),
        ["duplicate shard id"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { Id = "east" } : s)), "Two shards share id 'east'"),
        ["duplicate alias"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { Alias = "k7q2" } : s)), "Two shards share alias 'k7q2'"),
        ["duplicate ordinal"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { Ordinal = 1 } : s)), "Two shards share ordinal '1'"),
        ["duplicate client base"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "stage" ? s with { ClientBase = PlacementFixtures.East.ClientBase } : s)), "Two shards share client base"),
        ["non-canonical base"] = (() => Rebuild(PlacementFixtures.Detached, shards: Shards(PlacementFixtures.Detached, s => s.Id == "east" ? s with { ClientBase = "HTTPS://East.placement.test/tenant-a" } : s)), "is not canonical"),
        ["duplicate backing id"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e0", "west", "https://x.native.test/", 1, BackingRole.Retained)]), "Two backings share id 'e0'"),
        ["duplicate native base"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("x0", "west", "https://e0.native.test/", 1, BackingRole.Retained)]), "Two backings share native base"),
        ["backing of unknown shard"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("x0", "nowhere", "https://x.native.test/", 1, BackingRole.Retained)]), "unknown shard 'nowhere'"),
        ["two serving backings"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", 2, BackingRole.Serving)]), "Published shard 'east' must have exactly one serving backing"),
        ["unpublished serving"] = (() => Rebuild(PlacementFixtures.Detached, backings: Backings(PlacementFixtures.Detached, b => b.Id == "s0" ? b with { Role = BackingRole.Serving } : b)), "Unpublished shard 'stage'"),
        ["published staged"] = (() => Rebuild(PlacementFixtures.Detached, backings: [.. PlacementFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", 2, BackingRole.Staged)]), "Published shard 'east' must have no staged backing"),
        ["copy on unknown backing"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("x9", "east", "Patient/dup")]), "unknown backing 'x9'"),
        ["copy stored twice"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("e0", "east", "Patient/dup") with { VersionId = "2" }]), "Backing 'e0' holds Patient/dup twice"),
        ["undeclared unit"] = (() => Rebuild(PlacementFixtures.Detached, copies: Copies(PlacementFixtures.Detached, c => c.Backing == "e0" && c.Id == "dup" ? c with { Unit = "nowhere" } : c)), "undeclared unit 'nowhere'"),
        ["unit owned by unknown shard"] = (() => Rebuild(PlacementFixtures.Detached, units: Units(PlacementFixtures.Detached, ("east/Patient/dup", "nowhere"))), "unknown shard 'nowhere'"),
        ["unaccounted serving copy"] = (() => Rebuild(PlacementFixtures.Detached, copies: [.. PlacementFixtures.Detached.Copies, Row("w0", "east", "Patient/east-only")]), "w0:Patient/east-only@1 on serving backing 'w0' is unaccounted"),
        ["retired row left on the serving backing"] = (() => Rebuild(PlacementFixtures.Relocated, copies: [.. PlacementFixtures.Relocated.Copies, Row("e1", "east", "Patient/tok-pat-east")]), "Copy e1:Patient/tok-pat-east@1 on serving backing 'e1' is unaccounted: unit 'tok-east' is owned by 'dest'."),
        ["published unit without live row"] = (() => WithoutEastOnly(), "Unit 'east/Patient/east-only' of published shard 'east' has no live row"),
        ["declared live row deleted with its receipt and tombstone"] = (() => WithoutTokE4(), "Declared live row dest:Observation/tok-e-4@1 has no physical row on backing 'd0'."),
        ["live row declared at another version"] = (() => Rebuild(PlacementFixtures.Detached, live: PlacementFixtures.Detached.LiveRows.Select(r => r.Key.Id == "east-only" ? r with { VersionId = "2" } : r)), "Declared live row east:Patient/east-only@2 has no physical row on backing 'e0'."),
        ["live row declared twice"] = (() => Rebuild(PlacementFixtures.Detached, live: [.. PlacementFixtures.Detached.LiveRows, PlacementFixtures.Detached.LiveRows[0]]), "is declared live twice"),
        ["live row on an unpublished shard"] = (() => Rebuild(PlacementFixtures.Detached, live: [.. PlacementFixtures.Detached.LiveRows, new LiveRow(ResourceKey.Parse("stage:Patient/tok-pat-east"), "1")]), "Declared live row stage:Patient/tok-pat-east@1 is not on a published shard."),
        ["retired key declared live"] = (() => Rebuild(PlacementFixtures.Relocated, live: [.. PlacementFixtures.Relocated.LiveRows, new LiveRow(ResourceKey.Parse("east:Patient/tok-pat-east"), "1")]), "Retired key east:Patient/tok-pat-east is declared live."),
        ["undeclared serving row"] = (() => Rebuild(PlacementFixtures.Detached, live: PlacementFixtures.Detached.LiveRows.Where(r => r.Key.ToString() != "east:Patient/dup")), "Copy e0:Patient/dup@1 on serving backing 'e0' is unaccounted: no live row is declared for it."),
        ["mismatched destination version"] = (() => Rebuild(PlacementFixtures.Relocated, copies: Copies(PlacementFixtures.Relocated, c => c.Backing == "d0" && c.Id == "tok-pat-east" ? c with { VersionId = "2" } : c)), "destination d0:Patient/tok-pat-east@1 is not a stored row"),
        ["occupied target"] = (() => OccupiedTarget(), "copies d0:Patient/tok-pat-east@1 in unit 'dest/Patient/tok-pat-east' from e0:Patient/tok-pat-east@1 in unit 'tok-east'"),
        ["receipt source missing"] = (() => Rebuild(PlacementFixtures.Detached, receipts: Receipts(PlacementFixtures.Detached, r => r.Source.Id == "east-only" ? r with { Source = r.Source with { VersionId = "2" } } : r)), "source e0:Patient/east-only@2 is not a stored row"),
        ["receipt marker mismatch"] = (() => Rebuild(PlacementFixtures.Detached, copies: Copies(PlacementFixtures.Detached, c => c.Backing == "s0" && c.Id == "east-only" ? c with { Seed = Renamed(c.Seed, "Fern") } : c)), "markers differ"),
        ["destination in two receipts"] = (() => Rebuild(PlacementFixtures.Detached, receipts: [.. PlacementFixtures.Detached.Receipts, PlacementFixtures.Detached.Receipts[0] with { MoveId = "again" }]), "is the destination of more than one receipt"),
        ["self receipt"] = (() => Rebuild(PlacementFixtures.Detached, receipts: [.. PlacementFixtures.Detached.Receipts, new CopyReceipt("self", new("e0", "Patient", "dup", "1"), new("e0", "Patient", "dup", "1"))]), "from itself"),
        ["receipt cycle"] = (() => Rebuild(PlacementFixtures.SameUrlAfter, receipts: [.. PlacementFixtures.SameUrlAfter.Receipts, new CopyReceipt("back", new("e0", "Patient", "dup", "1"), new("e1", "Patient", "dup", "1"))]), "cycle"),
        ["empty move id"] = (() => Rebuild(PlacementFixtures.Detached, receipts: Receipts(PlacementFixtures.Detached, r => r with { MoveId = string.Empty })), "empty move id"),
        ["retired key on unknown shard"] = (() => Rebuild(PlacementFixtures.Relocated, retired: [.. PlacementFixtures.Relocated.Retired, new RetiredKey(ResourceKey.Parse("nowhere:Patient/dup"), PlacementFixtures.RelocateMove)]), "unknown shard 'nowhere'"),
        ["retired key without receipt"] = (() => Rebuild(PlacementFixtures.Relocated, retired: [.. PlacementFixtures.Relocated.Retired, new RetiredKey(ResourceKey.Parse("east:Patient/dup"), PlacementFixtures.RelocateMove)]), "east:Patient/dup is retired by 'relocate-tok' without a receipt moving it to another key"),
        ["tombstone for unchanged key"] = (() => Rebuild(PlacementFixtures.SameUrlAfter, retired: [new RetiredKey(ResourceKey.Parse("east:Patient/dup"), PlacementFixtures.SameUrlMove)]), "east:Patient/dup is retired by 'same-url' without a receipt moving it to another key"),
        ["retired key reuse"] = (() => RetiredReuse(), "Retired key east:Patient/tok-pat-east is live"),
        ["dangling relative edge"] = (() => SplitUnit(), "east:Observation/tok-e-1 references east:Patient/tok-pat-east, which is not live"),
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
            PlacementFixtures.Detached, PlacementFixtures.StageOnlyPatient, PlacementFixtures.SameUrlBefore,
            PlacementFixtures.SameUrlAfter, PlacementFixtures.Relocated, PlacementFixtures.Overlap,
        ];

        named.ShouldAllBe(snapshot => snapshot.Live.Any());
    }

    private static PlacementSnapshot WithoutEastOnly()
    {
        PlacementSnapshot detached = PlacementFixtures.Detached;
        return Rebuild(
            detached,
            copies: detached.Copies.Where(c => c.Id != "east-only"),
            live: detached.LiveRows.Where(r => r.Key.Id != "east-only"),
            receipts: detached.Receipts.Where(r => r.Source.Id != "east-only"));
    }

    // tok-e-4 vanishes from both backings with its receipt and tombstone; the unit still has four live rows.
    private static PlacementSnapshot WithoutTokE4()
    {
        PlacementSnapshot relocated = PlacementFixtures.Relocated;
        return Rebuild(
            relocated,
            copies: relocated.Copies.Where(c => c.Id != "tok-e-4"),
            receipts: relocated.Receipts.Where(r => r.Source.Id != "tok-e-4"),
            retired: relocated.Retired.Where(r => r.Key.Id != "tok-e-4"));
    }

    // Dest already holds its own Patient/tok-pat-east when the move claims to have copied east's there.
    private static PlacementSnapshot OccupiedTarget()
    {
        PlacementSnapshot relocated = PlacementFixtures.Relocated;
        return Rebuild(
            relocated,
            units: Units(relocated, ("dest/Patient/tok-pat-east", "dest")),
            copies: Copies(relocated, c => c.Backing == "d0" && c.Id == "tok-pat-east" ? c with { Unit = "dest/Patient/tok-pat-east" } : c));
    }

    // The replacement east backing serves the retired key again, in a unit east owns.
    private static PlacementSnapshot RetiredReuse()
    {
        PlacementSnapshot relocated = PlacementFixtures.Relocated;
        return Rebuild(
            relocated,
            units: Units(relocated, ("east/Patient/tok-pat-east", "east")),
            copies: [.. relocated.Copies, Row("e1", "east", "Patient/tok-pat-east") with { Unit = "east/Patient/tok-pat-east" }]);
    }

    // Only the Patient moves; its relative Observations stay on east's replacement backing and name a key that is no longer live.
    private static PlacementSnapshot SplitUnit()
    {
        PlacementSnapshot relocated = PlacementFixtures.Relocated;
        PhysicalCopy[] staying = [.. relocated.Copies.Where(c => c.Backing == "e0" && c.Unit == PlacementFixtures.TokEastUnit && c.Type == "Observation")];
        return Rebuild(
            relocated,
            units: Units(relocated, ("east/tok-observations", "east")),
            copies: relocated.Copies
                .Where(c => !(c.Backing == "d0" && c.Type == "Observation"))
                .Concat(staying.Select(c => c with { Backing = "e1", Unit = "east/tok-observations" })),
            live: relocated.LiveRows.Select(r => r.Key is { Shard: "dest", Type: "Observation" } ? r with { Key = r.Key with { Shard = "east" } } : r),
            receipts: relocated.Receipts.Where(r => !(r.Destination.Backing == "d0" && r.Destination.Type == "Observation")),
            retired: relocated.Retired.Where(r => r.Key.Type == "Patient"));
    }

    // East's absolute reference to west's dup crosses to a shard this placement does not have.
    private static PlacementSnapshot WithoutWest()
    {
        PlacementSnapshot before = PlacementFixtures.SameUrlBefore;
        return Rebuild(
            before,
            shards: before.Shards.Where(s => s.Id != "west"),
            backings: before.Backings.Where(b => b.ShardId != "west"),
            units: before.Units.Where(u => u.Value != "west").ToDictionary(StringComparer.Ordinal),
            copies: before.Copies.Where(c => c.Backing != "w0"),
            live: before.LiveRows.Where(r => r.Key.Shard != "west"));
    }

    private static PhysicalCopy Row(string backing, string owner, string key)
    {
        SeedResource seed = OracleScenario.Reference.LoadSeeds().Owners[owner].Single(s => s.Key == key);
        return new PhysicalCopy(backing, seed, "1", PlacementFixtures.SeededAt, PlacementFixtures.UnitOf(seed));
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

    private static Dictionary<string, string> Units(PlacementSnapshot s, params (string Unit, string Owner)[] set)
    {
        var units = s.Units.ToDictionary(StringComparer.Ordinal);
        foreach ((string unit, string owner) in set)
        {
            units[unit] = owner;
        }

        return units;
    }

    private static PlacementSnapshot Rebuild(
        PlacementSnapshot s,
        string? generation = null,
        IEnumerable<FixtureShard>? shards = null,
        IEnumerable<PhysicalBacking>? backings = null,
        IReadOnlyDictionary<string, string>? units = null,
        IEnumerable<PhysicalCopy>? copies = null,
        IEnumerable<LiveRow>? live = null,
        IEnumerable<CopyReceipt>? receipts = null,
        IEnumerable<RetiredKey>? retired = null) =>
        new(
            generation ?? s.Generation,
            [.. shards ?? s.Shards],
            [.. backings ?? s.Backings],
            units ?? s.Units,
            [.. copies ?? s.Copies],
            [.. live ?? s.LiveRows],
            [.. receipts ?? s.Receipts],
            [.. retired ?? s.Retired]);
}
