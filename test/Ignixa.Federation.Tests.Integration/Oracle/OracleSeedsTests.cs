using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// The C# seed loader mirrors deploy/prototype/shards/start.py: the same grammar, the same refusals before anything is
/// rewritten, the same placeholder rewrite and the same Patients-first order. Cases are ported from start.py's tests.
/// </summary>
public sealed class OracleSeedsTests
{
    private const string EastBase = "https://localhost:1234/tenant/1";
    private const string WestBase = "https://localhost:5678";

    private static readonly Dictionary<string, string> RealBases = new() { ["east"] = EastBase, ["west"] = WestBase };

    public static TheoryData<string> OutsideTheGrammar => new()
    {
        Observation("https://fhir.contoso.com/Patient/x"),
        Observation("urn:uuid:9f0c0e0e-6c2b-4d4a-9a59-2f3c4b5d6e7f"),
        Observation("Patient/../x"),
        Observation("Patient/."),
        Observation("Group/x"),
        Observation("https://fhir-east.example.org/Patient/x/_history/1"),
        Observation("https://fhir-east.example.org//Patient/x"),
        Observation("http://fhir-east.example.org/Patient/x"),
        Observation("Patient/" + new string('x', 65)),
        Observation("Patient/x?_format=json"),
        Observation("Patient/x", """ "performer": [{"reference": "Practitioner/x"}] """),
        Observation("Patient/x", """ "performer": [{"reference": "https://fhir-east.example.org/Patient/x"}] """),
        Observation("Patient/x", """ "hasMember": [{"reference": "https://fhir.contoso.com/Observation/y"}] """),
        """{"resourceType": "Observation", "id": "o", "status": "final", "subject": {"reference": 42}}""",
        """{"resourceType": "Observation", "id": "o", "status": "final", "subject": {"display": "x"}, "focus": [{"reference": "#x"}]}""",
    };

    public static TheoryData<string> ReservedHosts => new()
    {
        "https://fhir-north.example.org/Patient/dup",
        "https://example.org/Patient/dup",
        "https://localhost/Patient/https://fhir-east.example.org/",
        "https://fhir-north.example.org:443/Patient/dup",
        "https://fhir-east.example.org:443/Patient/dup",
        "https://FHIR-NORTH.EXAMPLE.ORG/Patient/dup",
        "HTTPS://FHIR-EAST.EXAMPLE.ORG/Patient/dup",
        "https://user@fhir-north.example.org/Patient/dup",
        "https://fhir-north.example.org./Patient/dup",
        "fhir-north.example.org/Patient/dup",
        "https://shard.test/Patient/dup",
        "https://shard.invalid/Patient/dup",
        "https://fhir-east%2Eexample%2Eorg/Patient/dup",
        "https://fhir-north%2eexample%2eorg/Patient/dup",
        "https://fhir-east%2Eexample.org/Patient/dup",
        "https://fhir-east\uff0eexample\uff0eorg/Patient/dup",
        "https://fhir-east\u3002example\u3002org/Patient/dup",
        "https://xn--80ak6aa92e.com/Patient/dup",
        "https://shard\u00e9.com/Patient/dup",
        "https://shard\\host/Patient/dup",
        "https://localhost%3A1234/Patient/dup",
        "fhir-east%2Eexample%2Eorg/Patient/dup",
        "https://fhir-east\uff61example\uff61org/Patient/dup",
        "fhir-east\u3002example\u3002org/Patient/dup",
        "fhir-east\uff61example\uff61org/Patient/dup",
        "fhir-east\uff0eexample\uff0eorg/Patient/dup",
        "fhir-north\u3002EXAMPLE\uff61org",
    };

    public static TheoryData<string> CodeSystemMisuse => new()
    {
        Observation(OracleSeedGrammar.OracleCodeSystem + "/Patient/dup", """ "code": {"coding": [{"system": "https://example.org/fhir/CodeSystem/oracle", "code": "oracle-code"}]} """),
        Observation("https://example.org/fhir/CodeSystem/Patient/dup"),
        Observation("Patient/dup", """ "identifier": [{"system": "https://example.org/fhir/CodeSystem/oracle", "value": "x"}] """),
        Observation("Patient/dup", """ "code": {"coding": [{"system": "https://example.org/fhir/CodeSystem/oracle/https://fhir-north.example.org/x"}]} """),
        Observation("Patient/dup", """ "code": {"coding": [{"system": "https://example.org/fhir/CodeSystem/other"}]} """),
        Observation("Patient/dup", """ "note": [{"text": "https://fhir-east.example.org/x"}] """),
    };

    [Theory]
    [MemberData(nameof(OutsideTheGrammar))]
    public void AReferenceOutsideTheSeedGrammar_FailsTheLoad(string resource)
    {
        InvalidDataException refused = Should.Throw<InvalidDataException>(() => Load(east: [Patient("p"), resource]));

        refused.Message.ShouldContain("east Observation/o");
    }

    [Theory]
    [MemberData(nameof(ReservedHosts))]
    public void AReservedOrHiddenHost_FailsTheLoad(string reference) =>
        Should.Throw<InvalidDataException>(() => Load(east: [Observation(reference)]));

    [Theory]
    [MemberData(nameof(CodeSystemMisuse))]
    public void TheOracleCodeSystem_IsAllowedOnlyAsACodingSystem(string resource) =>
        Should.Throw<InvalidDataException>(() => Load(east: [resource]));

    [Fact]
    public void ReferencesInTheGrammar_AndTheCodeSystemAsACodingSystem_Load()
    {
        string[] legal =
        [
            Patient("p"),
            Observation("Patient/p", """ "code": {"coding": [{"system": "https://example.org/fhir/CodeSystem/oracle", "code": "oracle-code"}]} """),
            Observation("https://fhir-east.example.org/Patient/p", id: "o2"),
            Observation("https://fhir-west.example.org/Patient/a-b.c", id: "o3"),
        ];

        OracleSeedSet seeds = Load(east: legal, west: legal);

        seeds.Owners["east"].Select(r => r.Key).ShouldBe(["Patient/p", "Observation/o", "Observation/o2", "Observation/o3"]);
    }

    [Fact]
    public void AnInvalidWestSeed_FailsTheLoad_BeforeAnyEastSubjectIsRewritten()
    {
        // The loader validates everything first; a failed load returns nothing that could be planned.
        Should.Throw<InvalidDataException>(() => Load(
                east: [Observation("https://fhir-east.example.org/Patient/p")],
                west: [Observation("Patient/p", """ "hasMember": [{"reference": "https://fhir.contoso.com/Observation/y"}] """)]))
            .Message.ShouldContain("west Observation/o");
    }

    [Fact]
    public void AResourceTwoCorporaDefineForOneOwner_FailsTheLoad_ButNotAcrossOwners()
    {
        Should.Throw<InvalidDataException>(() => OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] = [$"[{Observation("Patient/dup")}]", $"[{Observation("Patient/dup")}]"],
            ["west"] = ["[]"],
        })).Message.ShouldContain("Observation/o");

        Load(east: [Observation("Patient/dup")], west: [Observation("Patient/dup")]).Owners["west"].Count.ShouldBe(1);
    }

    [Fact]
    public void ThePlan_PutsEveryPatientBeforeAnyObservation_AndRewritesOnlyPlaceholderSubjects()
    {
        OracleSeedSet seeds = OracleScenario.Reference.LoadSeeds();

        IReadOnlyList<(string Owner, JsonObject Resource)> plan = seeds.PutOrder(RealBases);

        plan.Select(put => (string)put.Resource["resourceType"]!).ShouldBe(
            [.. plan.Select(put => (string)put.Resource["resourceType"]!).OrderBy(type => type != "Patient")],
            "every Patient on every owner precedes every Observation");
        Subject(plan, "west", "obs-dup-xref").ShouldBe(EastBase + "/Patient/dup");
        Subject(plan, "east", "ref-dup-own").ShouldBe(EastBase + "/Patient/dup");
        Subject(plan, "east", "ref-dup-west").ShouldBe(WestBase + "/Patient/dup");
        Subject(plan, "west", "ref-dup-own").ShouldBe(WestBase + "/Patient/dup");
        Subject(plan, "east", "obs-dup").ShouldBe("Patient/dup");
        plan.Select(put => put.Resource.ToJsonString().Replace(OracleSeedGrammar.OracleCodeSystem, string.Empty, StringComparison.Ordinal))
            .ShouldAllBe(json => !json.Contains("example.org/", StringComparison.Ordinal));
        seeds.Owners["west"].Single(r => r.Key == "Observation/obs-dup-xref").Subject
            .ShouldBe("https://fhir-east.example.org/Patient/dup", "planning copies; the loaded seeds stay as committed");
    }

    [Fact]
    public void TheNativeScenario_LoadsTheCollisionCorpusThenTheReferenceSupplement_AsStartPyDoes()
    {
        string startPy = File.ReadAllText(Path.Combine(OracleFixtures.FixtureDirectory, "..", "..", "..", "deploy", "prototype", "shards", "start.py"));
        Match corpora = Regex.Match(startPy, @"^CORPORA = \((?<list>[^)]*)\)", RegexOptions.Multiline);

        corpora.Success.ShouldBeTrue("start.py declares CORPORA");
        Regex.Matches(corpora.Groups["list"].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value)
            .ShouldBe(OracleScenario.NativeCorpora, "the reference scenario must load what the native launcher loads");
        OracleScenario.Reference.ShardFiles["east"].ShouldBe(["seeds/collision/east.json", "seeds/reference/east.json"]);
        OracleScenario.Reference.ShardFiles["west"].ShouldBe(["seeds/collision/west.json", "seeds/reference/west.json"]);
    }

    [Fact]
    public void TheOraclePlacements_ComeFromTheManifest()
    {
        OracleScenario.UniqueIdColocated.ShardFiles["east"].ShouldBe(["seeds/unique-id/colocated/east.json"]);
        OracleScenario.UniqueIdCrossShard.ShardFiles["west"].ShouldBe(["seeds/unique-id/cross-shard/west.json"]);
        OracleScenario.UniqueIdCrossShard.OracleFile.ShouldBe("seeds/unique-id/oracle.json");
        OracleScenario.Collision.ShardFiles["east"].ShouldBe(["seeds/collision/east.json"]);
        OracleScenario.Collision.OracleFile.ShouldBeNull();
        OracleScenario.All.Select(s => s.Name).ShouldBe(["unique-id-colocated", "unique-id-cross-shard", "collision", "reference"]);
    }

    [Fact]
    public void EveryCommittedScenario_LoadsUnderTheGrammar()
    {
        foreach (OracleScenario scenario in OracleScenario.All)
        {
            scenario.LoadSeeds().Owners.Keys.ShouldBe(["east", "west"], scenario.Name);
        }

        OracleScenario.UniqueIdColocated.LoadOracleSeeds().ShouldNotBeNull().Owners["oracle"].Count.ShouldBe(5);
    }

    private static string? Subject(IReadOnlyList<(string Owner, JsonObject Resource)> plan, string owner, string id) =>
        (string?)plan.Single(put => put.Owner == owner && (string?)put.Resource["id"] == id).Resource["subject"]!["reference"];

    private static OracleSeedSet Load(string[]? east = null, string[]? west = null) =>
        OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] = [$"[{string.Join(',', east ?? [])}]"],
            ["west"] = [$"[{string.Join(',', west ?? [])}]"],
        });

    private static string Patient(string id) => $$"""{"resourceType": "Patient", "id": "{{id}}", "name": [{"family": "Birch"}]}""";

    private static string Observation(string reference, string? extra = null, string id = "o") =>
        $$"""{"resourceType": "Observation", "id": "{{id}}", "status": "final", "subject": {"reference": {{JsonValue.Create(reference)!.ToJsonString()}}}{{(extra is null ? string.Empty : "," + extra)}}}""";
}
