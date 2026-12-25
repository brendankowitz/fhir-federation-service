using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// One hand-authored gateway entry: the canonical fullUrl, the <c>source-shard</c> alias, the literal resource and
/// its search mode. Written independently of <see cref="PlacementCase.Expected"/> and of the snapshot's stored bodies,
/// so a baseline that passes is evidence rather than an echo.
/// </summary>
internal sealed record WireEntry(string FullUrl, string Alias, string Resource, string Mode = "match")
{
    public const string SourceShardUrl = "http://ignixa.io/federation/StructureDefinition/source-shard";

    public WireEntry AsInclude() => this with { Mode = "include" };

    public WireEntry WithVersion(string versionId) => Edit(resource => resource["meta"]!["versionId"] = versionId);

    /// <summary>This entry's url and alias carrying another entry's resource.</summary>
    public WireEntry WithResourceOf(WireEntry other) => this with { Resource = other.Resource };

    public WireEntry Edit(Action<JsonObject> edit)
    {
        var resource = JsonNode.Parse(Resource)!.AsObject();
        edit(resource);
        return this with { Resource = resource.ToJsonString() };
    }

    public JsonObject ToJson() => new()
    {
        ["extension"] = new JsonArray(new JsonObject { ["url"] = SourceShardUrl, ["valueString"] = Alias }),
        ["fullUrl"] = FullUrl,
        ["resource"] = JsonNode.Parse(Resource),
        ["search"] = new JsonObject { ["mode"] = Mode },
    };
}

/// <summary>
/// Literal wire answers for every judged case, as the gateway would serve them: canonical shard fullUrls, aliases,
/// versions, instants and bodies written out by hand. Each named walk is a baseline the detector must accept with no
/// findings, and the corrected twin of every mutation built from it.
/// </summary>
internal static class WireBaselines
{
    // The relative request of each judged case, written out by hand: the gateway echoes it as every page's self link.
    public const string OwnerSearch = "Patient?_id=tok-pat-east&_count=1";
    public const string CollisionSearch = "Patient?name=Orchid&_count=1";
    public const string MixedSearch = "Patient?_id=dup,tok-pat-east&_count=1";
    public const string ZaneChain = "Observation?subject:Patient.given=Zane&_count=2";
    public const string SharedInclude = "Observation?_id=tok-e-1,tok-e-2,tok-e-3&_include=Observation:subject:Patient&_count=2";
    public const string PagedInclude = "Observation?_id=tok-e-1,tok-e-2&_include=Observation:subject:Patient&_count=1";
    public const string CollisionInclude = "Observation?_id=obs-dup,obs-dup-xref&_include=Observation:subject:Patient&_count=3";
    public const string OwnerRevInclude = "Patient?_id=tok-pat-east&_revinclude=Observation:subject:Patient&_count=1";
    public const string CollisionCount = "Patient?name=Orchid&_count=0";
    public const string PagedCount = "Patient?name=Orchid&_total=accurate&_count=1";
    public const string PagedIncludeCount = "Observation?_id=tok-e-1,tok-e-2&_include=Observation:subject:Patient&_total=accurate&_count=1";

    public static readonly WireEntry EastDup = new(
        "https://east.placement.test/tenant-a/Patient/dup",
        "k7q2",
        """{"resourceType":"Patient","id":"dup","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"active":true,"name":[{"family":"Orchid","given":["Eli"]}]}""");

    public static readonly WireEntry WestDup = new(
        "https://west.placement.test/tenant-b/Patient/dup",
        "p5w8",
        """{"resourceType":"Patient","id":"dup","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"active":true,"name":[{"family":"Orchid","given":["Gus"]}]}""");

    public static readonly WireEntry EastOwner = new(
        "https://east.placement.test/tenant-a/Patient/tok-pat-east",
        "k7q2",
        """{"resourceType":"Patient","id":"tok-pat-east","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"active":true,"name":[{"family":"Quince","given":["Zane"]}]}""");

    /// <summary>The detached stage's receipted copy of <see cref="EastOwner"/>, staged a day later.</summary>
    public static readonly WireEntry StageOwner = new(
        "https://stage.placement.test/tenant-c/Patient/tok-pat-east",
        "s3t9",
        """{"resourceType":"Patient","id":"tok-pat-east","meta":{"versionId":"1","lastUpdated":"2026-12-02T00:00:00.000Z"},"active":true,"name":[{"family":"Quince","given":["Zane"]}]}""");

    public static readonly WireEntry EastTok1 = new(
        "https://east.placement.test/tenant-a/Observation/tok-e-1",
        "k7q2",
        """{"resourceType":"Observation","id":"tok-e-1","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"tok-amber"}]},"subject":{"reference":"Patient/tok-pat-east"}}""");

    public static readonly WireEntry EastTok2 = new(
        "https://east.placement.test/tenant-a/Observation/tok-e-2",
        "k7q2",
        """{"resourceType":"Observation","id":"tok-e-2","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"tok-basalt"}]},"subject":{"reference":"Patient/tok-pat-east"}}""");

    public static readonly WireEntry EastTok3 = new(
        "https://east.placement.test/tenant-a/Observation/tok-e-3",
        "k7q2",
        """{"resourceType":"Observation","id":"tok-e-3","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"tok-coral"}]},"subject":{"reference":"Patient/tok-pat-east"}}""");

    public static readonly WireEntry EastTok4 = new(
        "https://east.placement.test/tenant-a/Observation/tok-e-4",
        "k7q2",
        """{"resourceType":"Observation","id":"tok-e-4","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"tok-dune"}]},"subject":{"reference":"Patient/tok-pat-east"}}""");

    /// <summary>The detached stage's receipted copy of <see cref="EastTok1"/>.</summary>
    public static readonly WireEntry StageTok1 = new(
        "https://stage.placement.test/tenant-c/Observation/tok-e-1",
        "s3t9",
        """{"resourceType":"Observation","id":"tok-e-1","meta":{"versionId":"1","lastUpdated":"2026-12-02T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"tok-amber"}]},"subject":{"reference":"Patient/tok-pat-east"}}""");

    public static readonly WireEntry EastObsDup = new(
        "https://east.placement.test/tenant-a/Observation/obs-dup",
        "k7q2",
        """{"resourceType":"Observation","id":"obs-dup","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"Patient/dup"}}""");

    public static readonly WireEntry WestObsDup = new(
        "https://west.placement.test/tenant-b/Observation/obs-dup",
        "p5w8",
        """{"resourceType":"Observation","id":"obs-dup","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"Patient/dup"}}""");

    public static readonly WireEntry WestObsDupXref = new(
        "https://west.placement.test/tenant-b/Observation/obs-dup-xref",
        "p5w8",
        """{"resourceType":"Observation","id":"obs-dup-xref","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"https://east.placement.test/tenant-a/Patient/dup"}}""");

    /// <summary>East's relative reference to its own <c>ref-a</c>, which is not the stage-only Zane.</summary>
    public static readonly WireEntry EastRefARel = new(
        "https://east.placement.test/tenant-a/Observation/ref-a-rel",
        "k7q2",
        """{"resourceType":"Observation","id":"ref-a-rel","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"Patient/ref-a"}}""");

    /// <summary>Gets <c>offline.search.mixed</c>: the two unrelated <c>dup</c>s and the owner, one per page.</summary>
    public static IReadOnlyList<ObservedPage> SearchMixed => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner]);

    /// <summary>Gets <c>offline.count.owner</c> as a fully literal count-only Bundle: one owner, no entries, no paging.</summary>
    public static IReadOnlyList<ObservedPage> CountOwner =>
    [
        new(200, """
            {"resourceType":"Bundle","type":"searchset","total":1,
             "link":[{"relation":"self","url":"https://gateway.placement.test/fhir/Patient?_id=tok-pat-east&_summary=count"}]}
            """),
    ];

    /// <summary>
    /// Gets <c>placement.chain.distributed</c> as a fully literal Bundle: east's relative and absolute hits on its own Eli and
    /// west's absolute hit on east's Eli, on one page with no next.
    /// </summary>
    public static IReadOnlyList<ObservedPage> ChainDistributed =>
    [
        new(200, """
            {"resourceType":"Bundle","type":"searchset",
             "link":[{"relation":"self","url":"https://gateway.placement.test/fhir/Observation?subject:Patient.given=Eli"}],
             "entry":[
              {"extension":[{"url":"http://ignixa.io/federation/StructureDefinition/source-shard","valueString":"k7q2"}],
               "fullUrl":"https://east.placement.test/tenant-a/Observation/obs-dup",
               "resource":{"resourceType":"Observation","id":"obs-dup","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"Patient/dup"}},
               "search":{"mode":"match"}},
              {"extension":[{"url":"http://ignixa.io/federation/StructureDefinition/source-shard","valueString":"k7q2"}],
               "fullUrl":"https://east.placement.test/tenant-a/Observation/ref-dup-own",
               "resource":{"resourceType":"Observation","id":"ref-dup-own","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"https://east.placement.test/tenant-a/Patient/dup"}},
               "search":{"mode":"match"}},
              {"extension":[{"url":"http://ignixa.io/federation/StructureDefinition/source-shard","valueString":"p5w8"}],
               "fullUrl":"https://west.placement.test/tenant-b/Observation/obs-dup-xref",
               "resource":{"resourceType":"Observation","id":"obs-dup-xref","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"status":"final","code":{"coding":[{"system":"https://example.org/fhir/CodeSystem/oracle","code":"oracle-code"}]},"subject":{"reference":"https://east.placement.test/tenant-a/Patient/dup"}},
               "search":{"mode":"match"}}
             ]}
            """),
    ];

    /// <summary>
    /// The continuation token a walk's page <paramref name="page"/> serves in its <c>next</c> link. It is distinctive, so
    /// a finding detail that echoes a token is caught even without the <c>ct=</c> around it.
    /// </summary>
    public static string Cursor(int page) => $"zq7k{page}";

    /// <summary>
    /// The gateway pages answering <paramref name="query"/>, a case's relative request, for <paramref name="pages"/> in
    /// order: every page's self link is <c>{root}/{query}</c>, each nonterminal page N links <c>next</c> to
    /// <c>{root}/{type}?ct=</c><see cref="Cursor"/>(N), the last has none, and <paramref name="total"/> is written on every page when given.
    /// </summary>
    public static IReadOnlyList<ObservedPage> Walk(string query, params WireEntry[][] pages) => WalkWithTotal(query, null, pages);

    public static IReadOnlyList<ObservedPage> WalkWithTotal(string query, long? total, params WireEntry[][] pages) =>
    [
        .. pages.Select((entries, index) =>
        {
            string type = query.Split('?')[0];
            var links = new JsonArray(Link("self", $"{PlacementFixtures.GatewayRoot}/{query}"));
            if (index < pages.Length - 1)
            {
                links.Add(Link("next", $"{PlacementFixtures.GatewayRoot}/{type}?ct={Cursor(index + 1)}"));
            }

            var bundle = new JsonObject { ["resourceType"] = "Bundle", ["type"] = "searchset" };
            if (total is { } count)
            {
                bundle["total"] = count;
            }

            bundle["link"] = links;
            if (entries.Length > 0)
            {
                bundle["entry"] = new JsonArray([.. entries.Select(entry => entry.ToJson())]);
            }

            return new ObservedPage(200, bundle.ToJsonString());
        }),
    ];

    /// <summary>A copy of the walk with page <paramref name="page"/> (1-based) parsed, edited and re-serialized.</summary>
    public static IReadOnlyList<ObservedPage> EditPage(this IReadOnlyList<ObservedPage> pages, int page, Action<JsonObject> edit) =>
    [
        .. pages.Select((observed, index) =>
        {
            if (index != page - 1)
            {
                return observed;
            }

            var bundle = JsonNode.Parse(observed.Body)!.AsObject();
            edit(bundle);
            return observed with { Body = bundle.ToJsonString() };
        }),
    ];

    private static JsonObject Link(string relation, string url) => new() { ["relation"] = relation, ["url"] = url };
}
