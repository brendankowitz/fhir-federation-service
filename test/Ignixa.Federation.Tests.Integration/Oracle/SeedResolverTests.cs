using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// The seed resolver works out a search's answer from the loaded seeds alone. It is cross-checked here against every
/// hand-authored manifest answer (the answers check_fixtures.py re-derives), so the answers it derives for the native
/// scenario, which the manifest does not cover, come from a resolver that agrees with the oracle everywhere it can be checked.
/// </summary>
public sealed class SeedResolverTests
{
    private static readonly OracleBases Bases = new(
        new Dictionary<string, string> { ["east"] = "https://127.0.0.1:5101/tenant/1", ["west"] = "https://127.0.0.1:5102/" },
        "https://127.0.0.1:5100/tenant/1");

    public static TheoryData<string, string> ManifestCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            JsonNode manifest = JsonNode.Parse(File.ReadAllText(OracleFixtures.LocateManifest()))!;
            foreach (JsonObject c in manifest["cases"]!.AsArray().Select(node => node!.AsObject()))
            {
                IEnumerable<string> placements = c["placements"] is JsonArray many
                    ? many.Select(p => p!.GetValue<string>())
                    : [c["placement"]!.GetValue<string>()];
                foreach (string placement in placements)
                {
                    data.Add(c["id"]!.GetValue<string>(), placement);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ManifestCases))]
    public void EveryManifestAnswer_IsWhatTheResolverDerivesFromThePlacementSeeds(string caseId, string placement)
    {
        BoundCase bound = OracleFixtures.Bind(caseId, placement, Bases);
        OracleScenario scenario = OracleScenario.All.Single(s => s.ManifestPlacement is { } p && p.Corpus == bound.Corpus && p.Placement == placement);
        var federation = new SeedResolver(scenario.LoadSeeds(), Bases.Shards, shardLocal: bound.ChainMode == "Passthrough");

        SeedAnswer answer = federation.Resolve(SeedQuery.Parse(bound.Query));

        Func<string, string> identity = bound.Corpus == OracleCorpus.UniqueId ? TypeId : url => url;
        answer.Matches.Select(identity).ShouldBe(bound.ExpectedFederationMatches, ignoreOrder: true);
        Relations(answer, identity).ShouldBe(Sorted(bound.IncludeRelations));
        if (bound.ExpectedOracleMatches is { } oracleMatches)
        {
            var oracle = new SeedResolver(
                scenario.LoadOracleSeeds()!, new Dictionary<string, string> { ["oracle"] = Bases.Oracle! }, shardLocal: false);
            oracle.Resolve(SeedQuery.Parse(bound.Query)).Matches.Select(TypeId).ShouldBe(oracleMatches, ignoreOrder: true);
        }
    }

    [Fact]
    public void TheCollisionGivenNames_AreTheManifestsExpectedGiven()
    {
        BoundCase bound = OracleFixtures.Bind("collision.tagged-union", "per-shard", Bases);
        var resolver = new SeedResolver(OracleScenario.Collision.LoadSeeds(), Bases.Shards, shardLocal: false);

        Flat(resolver.GivenNames.Where(pair => pair.Key.EndsWith("/Patient/dup", StringComparison.Ordinal)))
            .ShouldBe(Flat(bound.ExpectedGiven));
    }

    [Fact]
    public void InTheNativeScenario_AChainResolvesEveryAbsoluteSpellingToItsOwner()
    {
        var resolver = new SeedResolver(OracleScenario.Reference.LoadSeeds(), Bases.Shards, shardLocal: false);

        SeedAnswer eli = resolver.Resolve(SeedQuery.Parse("Observation?subject:Patient.given=Eli"));

        eli.Matches.ShouldBe(
            [Url("east", "Observation/obs-dup"), Url("east", "Observation/ref-dup-own"), Url("west", "Observation/obs-dup-xref")],
            ignoreOrder: true);
    }

    [Fact]
    public void InTheNativeScenario_ARevIncludeCarriesEveryObservationNamingThatOwnersPatient()
    {
        var resolver = new SeedResolver(OracleScenario.Reference.LoadSeeds(), Bases.Shards, shardLocal: false);

        SeedAnswer answer = resolver.Resolve(SeedQuery.Parse("Patient?name=Orchid&_revinclude=Observation:subject:Patient&_count=1"));

        answer.Matches.ShouldBe([Url("east", "Patient/dup"), Url("west", "Patient/dup")], ignoreOrder: true);
        answer.IncludeRelations[Url("west", "Patient/dup")].ShouldBe(
            [Url("west", "Observation/obs-dup"), Url("east", "Observation/ref-dup-west"), Url("west", "Observation/ref-dup-own")],
            ignoreOrder: true);
    }

    [Fact]
    public void TokenListsHasAndInclude_ResolveOverTheSeeds()
    {
        OracleSeedSet seeds = OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] =
            [
                """
                [{"resourceType": "Patient", "id": "a", "name": [{"family": "Ash", "given": ["Al"]}]},
                 {"resourceType": "Observation", "id": "o1", "code": {"coding": [{"code": "tok-1"}]}, "subject": {"reference": "Patient/a"}},
                 {"resourceType": "Observation", "id": "o2", "code": {"coding": [{"code": "tok-2"}]}, "subject": {"reference": "https://fhir-west.example.org/Patient/b"}},
                 {"resourceType": "Observation", "id": "o3", "code": {"coding": [{"code": "tok-3"}]}, "subject": {"reference": "Patient/missing"}}]
                """,
            ],
            ["west"] = ["""[{"resourceType": "Patient", "id": "b", "name": [{"family": "Box"}]}]"""],
        });
        var resolver = new SeedResolver(seeds, Bases.Shards, shardLocal: false);

        resolver.Resolve(SeedQuery.Parse("Observation?code=tok-1,tok-2")).Matches
            .ShouldBe([Url("east", "Observation/o1"), Url("east", "Observation/o2")]);
        resolver.Resolve(SeedQuery.Parse("Patient?_has:Observation:subject:code=tok-2")).Matches.ShouldBe([Url("west", "Patient/b")]);
        SeedAnswer included = resolver.Resolve(SeedQuery.Parse("Observation?_include=Observation:subject:Patient&_count=2"));
        included.Matches.Count.ShouldBe(3);
        Relations(included, url => url).ShouldBe(Sorted(new Dictionary<string, IReadOnlyList<string>>
        {
            [Url("east", "Observation/o1")] = [Url("east", "Patient/a")],
            [Url("east", "Observation/o2")] = [Url("west", "Patient/b")],
        }), "a subject naming no stored Patient includes nothing");
        SeedQuery.Parse("Observation?code=a,b,c&_count=3").Arity.ShouldBe(3);
    }

    [Theory]
    [InlineData("Observation?subject:Patient.family=Orchid")]
    [InlineData("Patient?name:exact=Orchid")]
    [InlineData("Observation?_include=Observation:performer")]
    [InlineData("Encounter?_id=1")]
    [InlineData("Patient?name=Orchid&name=Eli")]
    public void AQueryOutsideTheResolversGrammar_IsRefused(string query) =>
        Should.Throw<ArgumentException>(() => SeedQuery.Parse(query));

    private static string Url(string owner, string typeId) => Bases.Shards[owner] + typeId;

    private static string TypeId(string fullUrl) => string.Join('/', fullUrl.Split('/')[^2..]);

    private static string[] Relations(SeedAnswer answer, Func<string, string> identity) =>
        Sorted(answer.IncludeRelations.ToDictionary(pair => identity(pair.Key), pair => (IReadOnlyList<string>)[.. pair.Value.Select(identity)]));

    // Each relation as one comparable line, "match => target|target", targets sorted; empty relations are dropped.
    private static string[] Sorted(IReadOnlyDictionary<string, IReadOnlyList<string>> relations) =>
        [.. relations.Where(pair => pair.Value.Count > 0)
            .Select(pair => $"{pair.Key} => {string.Join('|', pair.Value.Order(StringComparer.Ordinal))}")
            .Order(StringComparer.Ordinal)];

    private static string[] Flat(IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> pairs) =>
        [.. pairs.Select(pair => $"{pair.Key} => {string.Join('|', pair.Value)}").Order(StringComparer.Ordinal)];
}
