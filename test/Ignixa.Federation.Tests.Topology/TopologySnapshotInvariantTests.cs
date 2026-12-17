using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;
using Ignixa.Federation.Tests.Topology.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Topology;

/// <summary>
/// An invalid topology is refused at construction with a message naming the broken fact, so a broken fixture can never
/// pass as an empty or partial query. Each variant changes one fact of a valid named snapshot.
/// </summary>
public sealed class TopologySnapshotInvariantTests
{
    private static readonly Dictionary<string, (Func<TopologySnapshot> Build, string Fragment)> Variants = new(StringComparer.Ordinal)
    {
        ["empty generation"] = (() => Rebuild(TopologyFixtures.Detached, generation: string.Empty), "generation"),
        ["duplicate shard id"] = (() => Rebuild(TopologyFixtures.Detached, shards: Shards(TopologyFixtures.Detached, s => s.Id == "stage" ? s with { Id = "east" } : s)), "Two shards share id 'east'"),
        ["duplicate alias"] = (() => Rebuild(TopologyFixtures.Detached, shards: Shards(TopologyFixtures.Detached, s => s.Id == "stage" ? s with { Alias = "k7q2" } : s)), "Two shards share alias 'k7q2'"),
        ["duplicate ordinal"] = (() => Rebuild(TopologyFixtures.Detached, shards: Shards(TopologyFixtures.Detached, s => s.Id == "stage" ? s with { Ordinal = 1 } : s)), "Two shards share ordinal '1'"),
        ["duplicate client base"] = (() => Rebuild(TopologyFixtures.Detached, shards: Shards(TopologyFixtures.Detached, s => s.Id == "stage" ? s with { ClientBase = TopologyFixtures.East.ClientBase } : s)), "Two shards share client base"),
        ["non-canonical base"] = (() => Rebuild(TopologyFixtures.Detached, shards: Shards(TopologyFixtures.Detached, s => s.Id == "east" ? s with { ClientBase = "HTTPS://East.topology.test/tenant-a" } : s)), "is not canonical"),
        ["duplicate backing id"] = (() => Rebuild(TopologyFixtures.Detached, backings: [.. TopologyFixtures.Detached.Backings, new PhysicalBacking("e0", "west", "https://x.native.test/", 1, BackingRole.Retained)]), "Two backings share id 'e0'"),
        ["duplicate native base"] = (() => Rebuild(TopologyFixtures.Detached, backings: [.. TopologyFixtures.Detached.Backings, new PhysicalBacking("x0", "west", "https://e0.native.test/", 1, BackingRole.Retained)]), "Two backings share native base"),
        ["backing of unknown shard"] = (() => Rebuild(TopologyFixtures.Detached, backings: [.. TopologyFixtures.Detached.Backings, new PhysicalBacking("x0", "nowhere", "https://x.native.test/", 1, BackingRole.Retained)]), "unknown shard 'nowhere'"),
        ["two serving backings"] = (() => Rebuild(TopologyFixtures.Detached, backings: [.. TopologyFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", 2, BackingRole.Serving)]), "Published shard 'east' must have exactly one serving backing"),
        ["unpublished serving"] = (() => Rebuild(TopologyFixtures.Detached, backings: Backings(TopologyFixtures.Detached, b => b.Id == "s0" ? b with { Role = BackingRole.Serving } : b)), "Unpublished shard 'stage'"),
        ["published staged"] = (() => Rebuild(TopologyFixtures.Detached, backings: [.. TopologyFixtures.Detached.Backings, new PhysicalBacking("e9", "east", "https://e9.native.test/", 2, BackingRole.Staged)]), "Published shard 'east' must have no staged backing"),
        ["copy on unknown backing"] = (() => Rebuild(TopologyFixtures.Detached, copies: [.. TopologyFixtures.Detached.Copies, Row("x9", "east", "Patient/dup")]), "unknown backing 'x9'"),
        ["copy stored twice"] = (() => Rebuild(TopologyFixtures.Detached, copies: [.. TopologyFixtures.Detached.Copies, Row("e0", "east", "Patient/dup") with { VersionId = "2" }]), "Backing 'e0' holds Patient/dup twice"),
        ["undeclared unit"] = (() => Rebuild(TopologyFixtures.Detached, copies: Copies(TopologyFixtures.Detached, c => c.Backing == "e0" && c.Id == "dup" ? c with { Unit = "nowhere" } : c)), "undeclared unit 'nowhere'"),
        ["unit owned by unknown shard"] = (() => Rebuild(TopologyFixtures.Detached, units: Units(TopologyFixtures.Detached, ("east/Patient/dup", "nowhere"))), "unknown shard 'nowhere'"),
        ["unaccounted serving copy"] = (() => Rebuild(TopologyFixtures.Detached, copies: [.. TopologyFixtures.Detached.Copies, Row("w0", "east", "Patient/east-only")]), "w0:Patient/east-only@1 on serving backing 'w0' is unaccounted"),
        ["retired row left on the serving backing"] = (() => Rebuild(TopologyFixtures.Relocated, copies: [.. TopologyFixtures.Relocated.Copies, Row("e1", "east", "Patient/tok-pat-east")]), "Copy e1:Patient/tok-pat-east@1 on serving backing 'e1' is unaccounted: unit 'tok-east' is owned by 'dest'."),
        ["published unit without live row"] = (() => WithoutEastOnly(), "Unit 'east/Patient/east-only' of published shard 'east' has no live row"),
        ["declared live row deleted with its receipt and tombstone"] = (() => WithoutTokE4(), "Declared live row dest:Observation/tok-e-4@1 has no physical row on backing 'd0'."),
        ["live row declared at another version"] = (() => Rebuild(TopologyFixtures.Detached, live: TopologyFixtures.Detached.LiveRows.Select(r => r.Key.Id == "east-only" ? r with { VersionId = "2" } : r)), "Declared live row east:Patient/east-only@2 has no physical row on backing 'e0'."),
        ["live row declared twice"] = (() => Rebuild(TopologyFixtures.Detached, live: [.. TopologyFixtures.Detached.LiveRows, TopologyFixtures.Detached.LiveRows[0]]), "is declared live twice"),
        ["live row on an unpublished shard"] = (() => Rebuild(TopologyFixtures.Detached, live: [.. TopologyFixtures.Detached.LiveRows, new LiveRow(ResourceKey.Parse("stage:Patient/tok-pat-east"), "1")]), "Declared live row stage:Patient/tok-pat-east@1 is not on a published shard."),
        ["retired key declared live"] = (() => Rebuild(TopologyFixtures.Relocated, live: [.. TopologyFixtures.Relocated.LiveRows, new LiveRow(ResourceKey.Parse("east:Patient/tok-pat-east"), "1")]), "Retired key east:Patient/tok-pat-east is declared live."),
        ["undeclared serving row"] = (() => Rebuild(TopologyFixtures.Detached, live: TopologyFixtures.Detached.LiveRows.Where(r => r.Key.ToString() != "east:Patient/dup")), "Copy e0:Patient/dup@1 on serving backing 'e0' is unaccounted: no live row is declared for it."),
        ["mismatched destination version"] = (() => Rebuild(TopologyFixtures.Relocated, copies: Copies(TopologyFixtures.Relocated, c => c.Backing == "d0" && c.Id == "tok-pat-east" ? c with { VersionId = "2" } : c)), "destination d0:Patient/tok-pat-east@1 is not a stored row"),
        ["occupied target"] = (() => OccupiedTarget(), "copies d0:Patient/tok-pat-east@1 in unit 'dest/Patient/tok-pat-east' from e0:Patient/tok-pat-east@1 in unit 'tok-east'"),
        ["receipt source missing"] = (() => Rebuild(TopologyFixtures.Detached, receipts: Receipts(TopologyFixtures.Detached, r => r.Source.Id == "east-only" ? r with { Source = r.Source with { VersionId = "2" } } : r)), "source e0:Patient/east-only@2 is not a stored row"),
        ["receipt marker mismatch"] = (() => Rebuild(TopologyFixtures.Detached, copies: Copies(TopologyFixtures.Detached, c => c.Backing == "s0" && c.Id == "east-only" ? c with { Seed = Renamed(c.Seed, "Fern") } : c)), "markers differ"),
        ["destination in two receipts"] = (() => Rebuild(TopologyFixtures.Detached, receipts: [.. TopologyFixtures.Detached.Receipts, TopologyFixtures.Detached.Receipts[0] with { MoveId = "again" }]), "is the destination of more than one receipt"),
        ["self receipt"] = (() => Rebuild(TopologyFixtures.Detached, receipts: [.. TopologyFixtures.Detached.Receipts, new CopyReceipt("self", new("e0", "Patient", "dup", "1"), new("e0", "Patient", "dup", "1"))]), "from itself"),
        ["receipt cycle"] = (() => Rebuild(TopologyFixtures.SameUrlAfter, receipts: [.. TopologyFixtures.SameUrlAfter.Receipts, new CopyReceipt("back", new("e0", "Patient", "dup", "1"), new("e1", "Patient", "dup", "1"))]), "cycle"),
        ["empty move id"] = (() => Rebuild(TopologyFixtures.Detached, receipts: Receipts(TopologyFixtures.Detached, r => r with { MoveId = string.Empty })), "empty move id"),
        ["retired key on unknown shard"] = (() => Rebuild(TopologyFixtures.Relocated, retired: [.. TopologyFixtures.Relocated.Retired, new RetiredKey(ResourceKey.Parse("nowhere:Patient/dup"), TopologyFixtures.RelocateMove)]), "unknown shard 'nowhere'"),
        ["retired key without receipt"] = (() => Rebuild(TopologyFixtures.Relocated, retired: [.. TopologyFixtures.Relocated.Retired, new RetiredKey(ResourceKey.Parse("east:Patient/dup"), TopologyFixtures.RelocateMove)]), "east:Patient/dup is retired by 'relocate-tok' without a receipt moving it to another key"),
        ["tombstone for unchanged key"] = (() => Rebuild(TopologyFixtures.SameUrlAfter, retired: [new RetiredKey(ResourceKey.Parse("east:Patient/dup"), TopologyFixtures.SameUrlMove)]), "east:Patient/dup is retired by 'same-url' without a receipt moving it to another key"),
        ["retired key reuse"] = (() => RetiredReuse(), "Retired key east:Patient/tok-pat-east is live"),
        ["dangling relative edge"] = (() => SplitUnit(), "east:Observation/tok-e-1 references east:Patient/tok-pat-east, which is not live"),
        ["dangling absolute edge"] = (() => WithoutWest(), "east:Observation/ref-dup-west references west:Patient/dup, which is not live"),
    };

    public static TheoryData<string> VariantNames => [.. Variants.Keys];

    [Theory]
    [MemberData(nameof(VariantNames))]
    public void InvalidSnapshot_IsRefusedAtConstruction_NamingTheBrokenFact(string variant)
    {
        (Func<TopologySnapshot> build, string fragment) = Variants[variant];

        ArgumentException refused = Should.Throw<ArgumentException>(build);

        refused.Message.ShouldContain(fragment, Case.Sensitive);
    }

    [Fact]
    public void EveryNamedSnapshot_IsValid()
    {
        TopologySnapshot[] named =
        [
            TopologyFixtures.Detached, TopologyFixtures.StageOnlyPatient, TopologyFixtures.SameUrlBefore,
            TopologyFixtures.SameUrlAfter, TopologyFixtures.Relocated, TopologyFixtures.Overlap,
        ];

        named.ShouldAllBe(snapshot => snapshot.Live.Any());
    }

    private static TopologySnapshot WithoutEastOnly()
    {
        TopologySnapshot detached = TopologyFixtures.Detached;
        return Rebuild(
            detached,
            copies: detached.Copies.Where(c => c.Id != "east-only"),
            live: detached.LiveRows.Where(r => r.Key.Id != "east-only"),
            receipts: detached.Receipts.Where(r => r.Source.Id != "east-only"));
    }

    // tok-e-4 vanishes from both backings with its receipt and tombstone; the unit still has four live rows.
    private static TopologySnapshot WithoutTokE4()
    {
        TopologySnapshot relocated = TopologyFixtures.Relocated;
        return Rebuild(
            relocated,
            copies: relocated.Copies.Where(c => c.Id != "tok-e-4"),
            receipts: relocated.Receipts.Where(r => r.Source.Id != "tok-e-4"),
            retired: relocated.Retired.Where(r => r.Key.Id != "tok-e-4"));
    }

    // Dest already holds its own Patient/tok-pat-east when the move claims to have copied east's there.
    private static TopologySnapshot OccupiedTarget()
    {
        TopologySnapshot relocated = TopologyFixtures.Relocated;
        return Rebuild(
            relocated,
            units: Units(relocated, ("dest/Patient/tok-pat-east", "dest")),
            copies: Copies(relocated, c => c.Backing == "d0" && c.Id == "tok-pat-east" ? c with { Unit = "dest/Patient/tok-pat-east" } : c));
    }

    // The replacement east backing serves the retired key again, in a unit east owns.
    private static TopologySnapshot RetiredReuse()
    {
        TopologySnapshot relocated = TopologyFixtures.Relocated;
        return Rebuild(
            relocated,
            units: Units(relocated, ("east/Patient/tok-pat-east", "east")),
            copies: [.. relocated.Copies, Row("e1", "east", "Patient/tok-pat-east") with { Unit = "east/Patient/tok-pat-east" }]);
    }

    // Only the Patient moves; its relative Observations stay on east's replacement backing and name a key that is no longer live.
    private static TopologySnapshot SplitUnit()
    {
        TopologySnapshot relocated = TopologyFixtures.Relocated;
        PhysicalCopy[] staying = [.. relocated.Copies.Where(c => c.Backing == "e0" && c.Unit == TopologyFixtures.TokEastUnit && c.Type == "Observation")];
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

    // East's absolute reference to west's dup crosses to a shard this topology does not have.
    private static TopologySnapshot WithoutWest()
    {
        TopologySnapshot before = TopologyFixtures.SameUrlBefore;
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
        return new PhysicalCopy(backing, seed, "1", TopologyFixtures.SeededAt, TopologyFixtures.UnitOf(seed));
    }

    private static SeedResource Renamed(SeedResource seed, string family)
    {
        var body = (JsonObject)seed.Body.DeepClone();
        body["name"]![0]!["family"] = family;
        return seed with { Body = body };
    }

    private static IEnumerable<FixtureShard> Shards(TopologySnapshot s, Func<FixtureShard, FixtureShard> map) => s.Shards.Select(map);

    private static IEnumerable<PhysicalBacking> Backings(TopologySnapshot s, Func<PhysicalBacking, PhysicalBacking> map) => s.Backings.Select(map);

    private static IEnumerable<PhysicalCopy> Copies(TopologySnapshot s, Func<PhysicalCopy, PhysicalCopy> map) => s.Copies.Select(map);

    private static IEnumerable<CopyReceipt> Receipts(TopologySnapshot s, Func<CopyReceipt, CopyReceipt> map) => s.Receipts.Select(map);

    private static Dictionary<string, string> Units(TopologySnapshot s, params (string Unit, string Owner)[] set)
    {
        var units = s.Units.ToDictionary(StringComparer.Ordinal);
        foreach ((string unit, string owner) in set)
        {
            units[unit] = owner;
        }

        return units;
    }

    private static TopologySnapshot Rebuild(
        TopologySnapshot s,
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
