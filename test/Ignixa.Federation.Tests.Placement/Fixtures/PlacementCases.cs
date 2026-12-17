namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// The fixed case inventory. <see cref="Live"/> and <see cref="Refusals"/> are the 13 rows the Docker scenario runs, in
/// design order; <see cref="Offline"/> are baselines only offline mutations can exercise. Every answer is pinned by
/// hand and cross-checked against the resolver when the case is built.
/// </summary>
internal static class PlacementCases
{
    private const string OwnerPatient = "Patient?_id=tok-pat-east";

    private const string EastTok = "east:Patient/tok-pat-east";

    private static readonly string[] TokObservations =
        ["east:Observation/tok-e-1", "east:Observation/tok-e-2", "east:Observation/tok-e-3", "east:Observation/tok-e-4"];

    public static IReadOnlyList<PlacementCase> Live { get; } =
    [
        Case("placement.search.owner", OwnerPatient + "&_count=1", PlacementFixtures.Detached, [EastTok]),
        Case(
            "placement.search.leak",
            OwnerPatient + "&_count=1",
            PlacementFixtures.Detached,
            [EastTok],
            host: Host.Leak,
            findings:
            [
                new Finding(Surface.Search, FindingReason.DuplicateAuthoritativeCopy, null, ResourceKey.Parse("stage:Patient/tok-pat-east"), ResourceKey.Parse(EastTok), 1, 2),
            ]),
        Case("placement.search.collision", "Patient?name=Orchid&_count=1", PlacementFixtures.Detached, ["east:Patient/dup", "west:Patient/dup"]),
        Case(
            "placement.include.paged",
            "Observation?_id=tok-e-1,tok-e-2&_include=Observation:subject:Patient&_count=1",
            PlacementFixtures.Detached,
            ["east:Observation/tok-e-1", "east:Observation/tok-e-2"],
            [("east:Observation/tok-e-1", EastTok), ("east:Observation/tok-e-2", EastTok)]),
        Case(
            "placement.include.collision",
            "Observation?_id=obs-dup,obs-dup-xref&_include=Observation:subject:Patient&_count=3",
            PlacementFixtures.Detached,
            ["east:Observation/obs-dup", "west:Observation/obs-dup", "west:Observation/obs-dup-xref"],
            [
                ("east:Observation/obs-dup", "east:Patient/dup"),
                ("west:Observation/obs-dup", "west:Patient/dup"),
                ("west:Observation/obs-dup-xref", "east:Patient/dup"),
            ]),
        Case(
            "placement.revinclude.owner",
            OwnerPatient + "&_revinclude=Observation:subject:Patient&_count=1",
            PlacementFixtures.Detached,
            [EastTok],
            [.. TokObservations.Select(observation => (EastTok, observation))]),
        Case("placement.chain.local", "Observation?subject:Patient.given=Zane&_count=2", PlacementFixtures.Detached, TokObservations),
        Case(
            "placement.chain.distributed",
            "Observation?subject:Patient.given=Eli",
            PlacementFixtures.Detached,
            ["east:Observation/obs-dup", "east:Observation/ref-dup-own", "west:Observation/obs-dup-xref"]),
    ];

    public static IReadOnlyList<RefusalCase> Refusals { get; } =
    [
        new("placement.count.zero", "/" + OwnerPatient + "&_count=0", 400, "not-supported"),
        new("placement.count.summary", "/" + OwnerPatient + "&_summary=count", 400, "not-supported"),
        new("placement.count.total-accurate", "/" + OwnerPatient + "&_total=accurate", 400, "not-supported"),
        new("placement.count.total-estimate", "/" + OwnerPatient + "&_total=estimate", 400, "not-supported"),
        new("placement.export.disabled", "/$export", 501, "not-supported"),
    ];

    public static IReadOnlyList<PlacementCase> Offline { get; } =
    [
        // Three pages: two unrelated dup identities and the owner Patient, whose stage copy is receipted.
        Case(
            "offline.search.mixed",
            "Patient?_id=dup,tok-pat-east&_count=1",
            PlacementFixtures.Detached,
            ["east:Patient/dup", "west:Patient/dup", EastTok]),
        Case("offline.search.relocated", OwnerPatient + "&_count=1", PlacementFixtures.Relocated, ["dest:Patient/tok-pat-east"]),

        // The shared owner Patient is included twice on page 1 (two matches) and again on page 2.
        Case(
            "offline.include.shared",
            "Observation?_id=tok-e-1,tok-e-2,tok-e-3&_include=Observation:subject:Patient&_count=2",
            PlacementFixtures.Detached,
            [.. TokObservations.Take(3)],
            [.. TokObservations.Take(3).Select(observation => (observation, EastTok))]),
        Case("offline.chain.stage-only-patient", "Observation?subject:Patient.given=Zane&_count=2", PlacementFixtures.StageOnlyPatient, TokObservations),
        Case("offline.count.moved", OwnerPatient + "&_summary=count", PlacementFixtures.Detached, [EastTok], companion: LiveCase("placement.search.owner")),
        Case("offline.count.collisions", "Patient?name=Orchid&_count=0", PlacementFixtures.Detached, ["east:Patient/dup", "west:Patient/dup"], companion: LiveCase("placement.search.collision")),
        Case("offline.count.paged", "Patient?name=Orchid&_total=accurate&_count=1", PlacementFixtures.Detached, ["east:Patient/dup", "west:Patient/dup"]),

        // A total-bearing walk that also requests includes: the total and each page's edges are both judged.
        Case(
            "offline.count.include-paged",
            "Observation?_id=tok-e-1,tok-e-2&_include=Observation:subject:Patient&_total=accurate&_count=1",
            PlacementFixtures.Detached,
            ["east:Observation/tok-e-1", "east:Observation/tok-e-2"],
            [("east:Observation/tok-e-1", EastTok), ("east:Observation/tok-e-2", EastTok)]),
    ];

    public static PlacementCase Get(string id) => Live.Concat(Offline).Single(@case => @case.Id == id);

    // Offline is initialized after Live, so its companions resolve against Live alone.
    private static PlacementCase LiveCase(string id) => Live.Single(@case => @case.Id == id);

    private static PlacementCase Case(
        string id,
        string query,
        PlacementSnapshot snapshot,
        IEnumerable<string> matches,
        IEnumerable<(string Match, string Target)>? edges = null,
        Host host = Host.Public,
        IReadOnlyList<Finding>? findings = null,
        PlacementCase? companion = null) =>
        new(
            id,
            host,
            query,
            snapshot,
            new ExpectedAnswer(
                [.. matches.Select(ResourceKey.Parse)],
                [.. (edges ?? []).Select(edge => new IncludeEdge(ResourceKey.Parse(edge.Match), ResourceKey.Parse(edge.Target)))]),
            findings ?? [],
            companion);
}
