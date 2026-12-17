using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// The named placements, each an explicit decision over the committed reference scenario (collision then reference, per
/// owner, <see cref="OracleScenario.Reference"/>): which shard is public, which backing it publishes, where each unit
/// lives and which receipts and retirements exist. A wrong host is an observation judged against these, never a state.
/// </summary>
internal static class PlacementFixtures
{
    /// <summary>The offline gateway root every judged page's next link must stay under.</summary>
    public const string GatewayRoot = "https://gateway.placement.test/fhir";

    /// <summary>The migrating unit: east's Quince Patient and its four relative Observations.</summary>
    public const string TokEastUnit = "tok-east";

    public const string StageCopyMove = "stage-copy";

    public const string SameUrlMove = "same-url";

    public const string RelocateMove = "relocate-tok";

    public static readonly DateTimeOffset SeededAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static readonly DateTimeOffset StagedAt = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    public static readonly DateTimeOffset RelocatedAt = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    public static readonly FixtureShard East = new("east", "k7q2", "https://east.placement.test/tenant-a/", 0, Published: true);

    public static readonly FixtureShard West = new("west", "p5w8", "https://west.placement.test/tenant-b/", 1, Published: true);

    /// <summary>The detached candidate: populated, ordinal reserved, absent from public membership.</summary>
    public static readonly FixtureShard Stage = new("stage", "s3t9", "https://stage.placement.test/tenant-c/", 2, Published: false);

    /// <summary>The fresh shard the relocated unit moves to.</summary>
    public static readonly FixtureShard Dest = new("dest", "d4n6", "https://dest.placement.test/tenant-d/", 3, Published: true);

    public static readonly FixtureShard CandidateOne = new("d1", "c1x4", "https://d1.placement.test/tenant-e/", 2, Published: false);

    public static readonly FixtureShard CandidateTwo = new("d2", "c2x5", "https://d2.placement.test/tenant-f/", 3, Published: false);

    /// <summary>The overlap units: U is the migrating unit, V and W two single-Patient units on east.</summary>
    public static readonly (string U, string V, string W) OverlapUnits = (TokEastUnit, "east/Patient/east-only", "east/Patient/ref-a");

    /// <summary>The six east rows the stage holds deep copies of; never <c>dup</c>.</summary>
    public static readonly IReadOnlyList<string> StageCopied =
        ["Patient/east-only", "Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"];

    private static readonly HashSet<string> TokEastKeys =
        new HashSet<string>(["Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"], StringComparer.Ordinal);

    private static readonly OracleSeedSet Seeds = OracleScenario.Reference.LoadSeeds();

    private static readonly PhysicalBacking E0 = new("e0", East.Id, "https://e0.native.test/", 1, BackingRole.Serving);

    private static readonly PhysicalBacking W0 = new("w0", West.Id, "https://w0.native.test/", 1, BackingRole.Serving);

    private static readonly PhysicalBacking S0 = new("s0", Stage.Id, "https://s0.native.test/", 1, BackingRole.Staged);

    private static readonly PhysicalBacking D0 = new("d0", Dest.Id, "https://d0.native.test/", 1, BackingRole.Serving);

    /// <summary>Gets east and west public with every committed row live, and stage populated with six receipted copies but unpublished. Both <c>Patient/dup</c> keys stay live.</summary>
    public static PlacementSnapshot Detached { get; } = BuildDetached(stageOnlyPatient: false);

    /// <summary>Gets <see cref="Detached"/> plus a stage-only Patient <c>ref-a</c> named Zane, with no receipt: a chain resolved through it is wrong.</summary>
    public static PlacementSnapshot StageOnlyPatient { get; } = BuildDetached(stageOnlyPatient: true);

    /// <summary>Gets east served by backing e0 and west, before a same-URL replacement.</summary>
    public static PlacementSnapshot SameUrlBefore { get; } = new(
        "g1", [East, West], [E0, W0], Units(), [.. CopiesOf(E0, "east", SeededAt), .. CopiesOf(W0, "west", SeededAt)], EastAndWest(), [], []);

    /// <summary>
    /// Gets the same public shard after its backing is replaced: e1 (epoch +1) serves, e0 is retained and unreachable,
    /// alias, base, ordinal, versions, instants and markers unchanged; receipts map each e1 row to e0 at the same key, no retired keys.
    /// </summary>
    public static PlacementSnapshot SameUrlAfter { get; } = BuildSameUrlAfter();

    /// <summary>
    /// Gets the migrating unit moved whole to the fresh dest shard. East's base now publishes e1 (epoch +1), holding only
    /// the staying rows, each receipted from e0 at the same key; e0 is retained, unreachable, and still holds the old
    /// bytes of the retired east keys, which only diagnose an old-key leak. The unrelated collision pair is untouched.
    /// </summary>
    public static PlacementSnapshot Relocated { get; } = BuildRelocated();

    /// <summary>Gets east and west public with two unpublished candidates reserving ordinals 2 and 3 and empty staged backings; move requests are judged later.</summary>
    public static PlacementSnapshot Overlap { get; } = new(
        "o1",
        [East, West, CandidateOne, CandidateTwo],
        [E0, W0, new("d1s", CandidateOne.Id, "https://d1s.native.test/", 1, BackingRole.Staged), new("d2s", CandidateTwo.Id, "https://d2s.native.test/", 1, BackingRole.Staged)],
        Units(),
        [.. CopiesOf(E0, "east", SeededAt), .. CopiesOf(W0, "west", SeededAt)],
        EastAndWest(),
        [],
        []);

    /// <summary>The committed unit of a seed row: the migrating unit, or the row alone.</summary>
    public static string UnitOf(SeedResource seed) =>
        seed.Owner == East.Id && TokEastKeys.Contains(seed.Key) ? TokEastUnit : $"{seed.Owner}/{seed.Key}";

    private static PlacementSnapshot BuildDetached(bool stageOnlyPatient)
    {
        PhysicalCopy[] east = [.. CopiesOf(E0, "east", SeededAt)];
        PhysicalCopy[] stage = [.. CopiesOf(S0, "east", StagedAt, StageCopied.Contains)];
        var units = Units();
        List<PhysicalCopy> copies = [.. east, .. CopiesOf(W0, "west", SeededAt), .. stage];
        if (stageOnlyPatient)
        {
            var ghost = new SeedResource(
                Stage.Id,
                "Patient",
                "ref-a",
                JsonNode.Parse("""{"resourceType": "Patient", "id": "ref-a", "active": true, "name": [{"family": "Birch", "given": ["Zane"]}]}""")!.AsObject());
            units[UnitOf(ghost)] = Stage.Id;
            copies.Add(new PhysicalCopy(S0.Id, ghost, "1", StagedAt, UnitOf(ghost)));
        }

        return new PlacementSnapshot(
            stageOnlyPatient ? "g1-adversarial" : "g1",
            [East, West, Stage],
            [E0, W0, S0],
            units,
            copies,
            EastAndWest(),
            [.. Receipts(StageCopyMove, stage, east)],
            []);
    }

    private static PlacementSnapshot BuildSameUrlAfter()
    {
        var e1 = new PhysicalBacking("e1", East.Id, "https://e1.native.test/", E0.Epoch + 1, BackingRole.Serving);
        PhysicalCopy[] old = [.. CopiesOf(E0 with { Role = BackingRole.Retained }, "east", SeededAt)];
        PhysicalCopy[] current = [.. CopiesOf(e1, "east", SeededAt)];
        return new PlacementSnapshot(
            "g2",
            [East, West],
            [E0 with { Role = BackingRole.Retained }, e1, W0],
            Units(),
            [.. old, .. current, .. CopiesOf(W0, "west", SeededAt)],
            EastAndWest(),
            [.. Receipts(SameUrlMove, current, old)],
            []);
    }

    private static PlacementSnapshot BuildRelocated()
    {
        PhysicalBacking retained = E0 with { Role = BackingRole.Retained };
        var e1 = new PhysicalBacking("e1", East.Id, "https://e1.native.test/", E0.Epoch + 1, BackingRole.Serving);
        PhysicalCopy[] old = [.. CopiesOf(retained, "east", SeededAt)];
        PhysicalCopy[] staying = [.. CopiesOf(e1, "east", SeededAt, key => !TokEastKeys.Contains(key))];
        PhysicalCopy[] moved = [.. CopiesOf(D0, "east", RelocatedAt, TokEastKeys.Contains)];
        var units = Units();
        units[TokEastUnit] = Dest.Id;
        return new PlacementSnapshot(
            "r1",
            [East, West, Dest],
            [retained, e1, W0, D0],
            units,
            [.. old, .. staying, .. CopiesOf(W0, "west", SeededAt), .. moved],
            [.. Declared(East.Id, "east", key => !TokEastKeys.Contains(key)), .. Declared(West.Id, "west"), .. Declared(Dest.Id, "east", TokEastKeys.Contains)],
            [.. Receipts(RelocateMove, staying, old), .. Receipts(RelocateMove, moved, old)],
            [.. moved.Select(copy => new RetiredKey(new ResourceKey(East.Id, copy.Type, copy.Id), RelocateMove))]);
    }

    private static IEnumerable<PhysicalCopy> CopiesOf(PhysicalBacking backing, string owner, DateTimeOffset at, Func<string, bool>? where = null) =>
        Seeds.Owners[owner].Where(seed => where?.Invoke(seed.Key) ?? true).Select(seed => new PhysicalCopy(backing.Id, seed, "1", at, UnitOf(seed)));

    /// <summary>Declares the owner's committed seed rows live at version 1 under <paramref name="shard"/>, independently of any physical row.</summary>
    private static IEnumerable<LiveRow> Declared(string shard, string owner, Func<string, bool>? where = null) =>
        Seeds.Owners[owner].Where(seed => where?.Invoke(seed.Key) ?? true).Select(seed => new LiveRow(new ResourceKey(shard, seed.Type, seed.Id), "1"));

    private static LiveRow[] EastAndWest() => [.. Declared(East.Id, "east"), .. Declared(West.Id, "west")];

    private static IEnumerable<CopyReceipt> Receipts(string moveId, IEnumerable<PhysicalCopy> destinations, IReadOnlyList<PhysicalCopy> sources) =>
        destinations.Select(destination => new CopyReceipt(
            moveId, destination.Locator, sources.Single(source => source.Type == destination.Type && source.Id == destination.Id).Locator));

    private static Dictionary<string, string> Units() =>
        Seeds.Owners.Values.SelectMany(seeds => seeds).GroupBy(UnitOf, StringComparer.Ordinal)
            .ToDictionary(unit => unit.Key, unit => unit.First().Owner, StringComparer.Ordinal);
}
