using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// The named placements, each an explicit decision over the committed reference scenario (collision then reference, per
/// owner, <see cref="OracleScenario.Reference"/>): which shard is public, which backing it publishes, which rows are live
/// and which receipts explain the staged copies. A wrong host is an observation judged against these, never a state.
/// </summary>
internal static class PlacementFixtures
{
    /// <summary>The offline gateway root every judged page's next link must stay under.</summary>
    public const string GatewayRoot = "https://gateway.placement.test/fhir";

    public static readonly DateTimeOffset SeededAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static readonly DateTimeOffset StagedAt = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    public static readonly FixtureShard East = new("east", "k7q2", "https://east.placement.test/tenant-a/", Published: true);

    public static readonly FixtureShard West = new("west", "p5w8", "https://west.placement.test/tenant-b/", Published: true);

    /// <summary>The detached candidate: populated, absent from public membership.</summary>
    public static readonly FixtureShard Stage = new("stage", "s3t9", "https://stage.placement.test/tenant-c/", Published: false);

    /// <summary>The six east rows the stage holds deep copies of; never <c>dup</c>.</summary>
    public static readonly IReadOnlyList<string> StageCopied =
        ["Patient/east-only", "Patient/tok-pat-east", "Observation/tok-e-1", "Observation/tok-e-2", "Observation/tok-e-3", "Observation/tok-e-4"];

    private static readonly OracleSeedSet Seeds = OracleScenario.Reference.LoadSeeds();

    private static readonly PhysicalBacking E0 = new("e0", East.Id, "https://e0.native.test/", BackingRole.Serving);

    private static readonly PhysicalBacking W0 = new("w0", West.Id, "https://w0.native.test/", BackingRole.Serving);

    private static readonly PhysicalBacking S0 = new("s0", Stage.Id, "https://s0.native.test/", BackingRole.Staged);

    /// <summary>Gets east and west public with every committed row live, and stage populated with six receipted copies but unpublished. Both <c>Patient/dup</c> keys stay live.</summary>
    public static PlacementSnapshot Detached { get; } = BuildDetached(stageOnlyPatient: false);

    /// <summary>Gets <see cref="Detached"/> plus a stage-only Patient <c>ref-a</c> named Zane, with no receipt: a chain resolved through it is wrong.</summary>
    public static PlacementSnapshot StageOnlyPatient { get; } = BuildDetached(stageOnlyPatient: true);

    private static PlacementSnapshot BuildDetached(bool stageOnlyPatient)
    {
        PhysicalCopy[] east = [.. CopiesOf(E0, "east", SeededAt)];
        PhysicalCopy[] stage = [.. CopiesOf(S0, "east", StagedAt, StageCopied.Contains)];
        List<PhysicalCopy> copies = [.. east, .. CopiesOf(W0, "west", SeededAt), .. stage];
        if (stageOnlyPatient)
        {
            var ghost = new SeedResource(
                Stage.Id,
                "Patient",
                "ref-a",
                JsonNode.Parse("""{"resourceType": "Patient", "id": "ref-a", "active": true, "name": [{"family": "Birch", "given": ["Zane"]}]}""")!.AsObject());
            copies.Add(new PhysicalCopy(S0.Id, ghost, "1", StagedAt));
        }

        return new PlacementSnapshot(
            [East, West, Stage],
            [E0, W0, S0],
            copies,
            [.. Declared(East.Id, "east"), .. Declared(West.Id, "west")],
            [.. Receipts(stage, east)]);
    }

    private static IEnumerable<PhysicalCopy> CopiesOf(PhysicalBacking backing, string owner, DateTimeOffset at, Func<string, bool>? where = null) =>
        Seeds.Owners[owner].Where(seed => where?.Invoke(seed.Key) ?? true).Select(seed => new PhysicalCopy(backing.Id, seed, "1", at));

    /// <summary>Declares the owner's committed seed rows live at version 1 under <paramref name="shard"/>, independently of any physical row.</summary>
    private static IEnumerable<LiveRow> Declared(string shard, string owner) =>
        Seeds.Owners[owner].Select(seed => new LiveRow(new ResourceKey(shard, seed.Type, seed.Id), "1"));

    private static IEnumerable<CopyReceipt> Receipts(IEnumerable<PhysicalCopy> destinations, IReadOnlyList<PhysicalCopy> sources) =>
        destinations.Select(destination => new CopyReceipt(
            destination.Locator, sources.Single(source => source.Type == destination.Type && source.Id == destination.Id).Locator));
}
