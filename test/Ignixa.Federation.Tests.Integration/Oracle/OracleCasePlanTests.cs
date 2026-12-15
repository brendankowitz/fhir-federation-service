using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Expands each container scenario into its cases: compared through the gateway, refused with an exact code and no
/// shard search, or run against an emulated Passthrough federation. Every compared expectation is checked here against
/// pages built to satisfy it exactly, so the plan and the query-blind comparator agree before any container runs.
/// </summary>
public sealed class OracleCasePlanTests
{
    private static readonly OracleBases Bases = new(
        new Dictionary<string, string> { ["east"] = "https://127.0.0.1:5101/tenant/1", ["west"] = "https://127.0.0.1:5102/" },
        "https://127.0.0.1:5100/tenant/1");

    public static TheoryData<string, int, int, int, int> TodaysCounts => new()
    {
        // scenario, compared, refused, passthrough equivalences, negative controls
        { "unique-id-colocated", 3, 5, 1, 0 },
        { "unique-id-cross-shard", 3, 5, 1, 1 },
        { "collision", 1, 5, 0, 0 },
        { "reference", 7, 7, 0, 0 },
    };

    [Theory]
    [MemberData(nameof(TodaysCounts))]
    public void TodaysSeeds_PlanTheseCases(string name, int compared, int refused, int equivalences, int negativeControls)
    {
        IReadOnlyList<OracleCase> plan = Plan(OracleScenario.All.Single(s => s.Name == name));

        plan.Count(c => c.Kind == OracleCaseKind.Compared).ShouldBe(compared);
        plan.Count(c => c.Kind == OracleCaseKind.Refused).ShouldBe(refused);
        plan.Count(c => c.Kind == OracleCaseKind.PassthroughEquivalence).ShouldBe(equivalences);
        plan.Count(c => c.Kind == OracleCaseKind.NegativeControl).ShouldBe(negativeControls);
        plan.Select(c => c.Id).ShouldBeUnique();
    }

    [Fact]
    public void TheNativeScenarioToday_ComparesChainsAndRevIncludes_AndRefusesTokenListsIncludeAndHas()
    {
        IReadOnlyList<OracleCase> plan = Plan(OracleScenario.Reference);

        Ids(plan, OracleCaseKind.Compared).ShouldBe(
            ["ref.patient.name", "ref.chain.given", "ref.chain.name", "ref.chain.name.paged", "ref.revinclude", "ref.revinclude.paged", "ref.token.1"]);
        plan.Where(c => c.Kind == OracleCaseKind.Refused).ToDictionary(c => c.Id, c => c.IssueCode).ShouldBe(new Dictionary<string, string?>
        {
            ["ref.include"] = "not-supported",
            ["ref.token.2"] = "not-supported",
            ["ref.token.3"] = "not-supported",
            ["ref.token.4"] = "not-supported",
            ["ref.patient.ids.3"] = "not-supported",
            ["ref.has"] = "not-supported",
            ["ref.chain.passthrough"] = "not-supported",
        });
        Case(plan, "ref.chain.passthrough").PassthroughHost.ShouldBeTrue();
        Case(plan, "ref.chain.given").Bound!.ExpectedFederationMatches.Count.ShouldBe(3, "east obs-dup, east ref-dup-own, west obs-dup-xref");
        Case(plan, "ref.revinclude").Bound!.IncludeRelations.Values.Sum(targets => targets.Count).ShouldBe(6);
        Case(plan, "ref.token.2").Query.ShouldBe("Observation?code=tok-amber,tok-basalt", "the token lists search the committed tok- codes");
    }

    /// <summary>
    /// The committed seeds already witness token arity, so once the switch is on the reference scenario expects
    /// certified admission and positive token-OR, <c>_include</c> and <c>_has</c> comparisons with no other edit.
    /// </summary>
    [Fact]
    public void TheCommittedSeeds_WithTheSwitchOn_ExpectCertifiedTokenListsIncludeAndHas()
    {
        OracleSeedSet seeds = OracleScenario.Reference.LoadSeeds();
        AdmissionVerdict verdict = ExpectedAdmission.ForDeployment(seeds, PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: true));

        IReadOnlyList<OracleCase> plan = OracleCasePlan.For(OracleScenario.Reference, seeds, verdict, Bases);

        verdict.State.ShouldBe(OracleAdmission.TokenCertified);
        Ids(plan, OracleCaseKind.Compared).ShouldBe(
        [
            "ref.patient.name", "ref.chain.given", "ref.chain.name", "ref.chain.name.paged", "ref.revinclude", "ref.revinclude.paged",
            "ref.include", "ref.token.1", "ref.token.2", "ref.token.3", "ref.patient.ids.3", "ref.has",
        ]);
        plan.Where(c => c.Kind == OracleCaseKind.Refused).ToDictionary(c => c.Id, c => c.IssueCode).ShouldBe(new Dictionary<string, string?>
        {
            ["ref.token.4"] = "too-costly",
            ["ref.chain.passthrough"] = "not-supported",
        });
        Case(plan, "ref.token.2").Bound!.ExpectedFederationMatches.Count.ShouldBe(4, "tok-amber and tok-basalt on each owner");
        Case(plan, "ref.token.3").Bound!.ExpectedFederationMatches.Count.ShouldBe(6, "three tok codes on each owner");
        Case(plan, "ref.has").Bound!.ExpectedFederationMatches.ShouldBe(
            [Bases.Shards["east"] + "Patient/tok-pat-east", Bases.Shards["west"] + "Patient/tok-pat-west"], ignoreOrder: true);
        Case(plan, "ref.include").Bound!.IncludeRelations.Count.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void TheUniqueIdPlacements_CompareThePatientSearches_AndRefuseEveryChainAndInclude()
    {
        IReadOnlyList<OracleCase> plan = Plan(OracleScenario.UniqueIdCrossShard);

        Ids(plan, OracleCaseKind.Compared).ShouldBe(["uid.patient.name", "uid.patient.given", "uid.patient.id"]);
        plan.Where(c => c.Kind == OracleCaseKind.Refused).ShouldAllBe(c => c.Status == 400 && c.IssueCode == "not-supported");
        Ids(plan, OracleCaseKind.Refused).ShouldBe(
            ["chain.cross-shard.passthrough-control", "chain.cross-shard.distributed", "include.forward", "include.forward.unpaged", "include.reverse"],
            ignoreOrder: true);
        Case(plan, "uid.patient.id").Bound!.ExpectedFederationMatches.ShouldBe(["Patient/p-willow"]);
        Case(plan, "uid.patient.id").Bound!.ExpectedOracleMatches.ShouldBe(["Patient/p-willow"]);
    }

    [Fact]
    public void AColdHost_RefusesEveryGatewayCaseAsTransient_ButStillRunsTheNativeControls()
    {
        OracleSeedSet seeds = OracleScenario.UniqueIdCrossShard.LoadSeeds();
        IReadOnlyList<OracleCase> plan = OracleCasePlan.For(
            OracleScenario.UniqueIdCrossShard, seeds, new AdmissionVerdict(OracleAdmission.Cold, "patient-replay", null), Bases);

        plan.Where(c => c.Kind == OracleCaseKind.Refused).ShouldAllBe(c => c.Status == 503 && c.IssueCode == "transient");
        plan.Where(c => c.Kind != OracleCaseKind.Refused).Select(c => c.Id).ShouldBe(
            ["chain.cross-shard.passthrough-control.emulated", "chain.cross-shard.passthrough-control.vs-distributed"]);
    }

    [Fact]
    public void AV1BShapedSupplement_WithTheSwitchOff_KeepsTheReferenceViewAndItsExactRefusals()
    {
        OracleSeedSet seeds = ExpectedAdmissionTests.WithSupplement(ExpectedAdmissionTests.TokenSupplement("east"), ExpectedAdmissionTests.TokenSupplement("west"));

        IReadOnlyList<OracleCase> plan = OracleCasePlan.For(
            OracleScenario.Reference, seeds, ExpectedAdmission.ForDeployment(seeds, PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: false)), Bases);

        plan.Where(c => c.Kind == OracleCaseKind.Refused).Select(c => c.Id).ShouldBe(
            ["ref.include", "ref.token.2", "ref.token.3", "ref.token.4", "ref.patient.ids.3", "ref.has", "ref.chain.passthrough"], ignoreOrder: true);
        plan.Where(c => c.Kind == OracleCaseKind.Refused).ShouldAllBe(c => c.Status == 400 && c.IssueCode == "not-supported");
    }

    [Fact]
    public void AV1BShapedSupplement_WithTheSwitchOn_TurnsTokenListsIncludeAndHasIntoPositiveComparisons()
    {
        OracleSeedSet seeds = ExpectedAdmissionTests.WithSupplement(ExpectedAdmissionTests.TokenSupplement("east"), ExpectedAdmissionTests.TokenSupplement("west"));

        IReadOnlyList<OracleCase> plan = OracleCasePlan.For(
            OracleScenario.Reference, seeds, ExpectedAdmission.ForDeployment(seeds, PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: true)), Bases);

        Ids(plan, OracleCaseKind.Compared).ShouldBe(
        [
            "ref.patient.name", "ref.chain.given", "ref.chain.name", "ref.chain.name.paged", "ref.revinclude", "ref.revinclude.paged",
            "ref.include", "ref.token.1", "ref.token.2", "ref.token.3", "ref.patient.ids.3", "ref.has",
        ]);
        plan.Where(c => c.Kind == OracleCaseKind.Refused).ToDictionary(c => c.Id, c => c.IssueCode).ShouldBe(new Dictionary<string, string?>
        {
            ["ref.token.4"] = "too-costly",
            ["ref.chain.passthrough"] = "not-supported",
        });
        Case(plan, "ref.token.1").Query.ShouldBe("Observation?code=oracle-code&_count=5");
        Case(plan, "ref.token.2").Query.ShouldBe("Observation?code=tok-1,tok-2");
        Case(plan, "ref.token.3").Bound!.ExpectedFederationMatches.Count.ShouldBe(6, "three tok codes on each owner");
        Case(plan, "ref.has").Bound!.ExpectedFederationMatches.ShouldBe(
            [Bases.Shards["east"] + "Patient/tok-east", Bases.Shards["west"] + "Patient/tok-west"], ignoreOrder: true);
        Case(plan, "ref.include").Bound!.IncludeRelations.Count.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// A comparison that expects nothing passes against a gateway that returns nothing, so every case counted as compared
    /// (or as a Passthrough equivalence) must expect a match; only a case labelled as an absent value may expect none.
    /// </summary>
    [Fact]
    public void EveryComparedCase_ExpectsAMatch_AndOnlyAbsentValueCasesExpectNone()
    {
        OracleSeedSet supplemented = ExpectedAdmissionTests.WithSupplement(ExpectedAdmissionTests.TokenSupplement("east"), ExpectedAdmissionTests.TokenSupplement("west"));
        IEnumerable<OracleCase> plans = OracleScenario.All.SelectMany(Plan)
            .Concat(OracleCasePlan.For(OracleScenario.Reference, supplemented, ExpectedAdmission.ForDeployment(supplemented, includeDeclarationsQualify: true), Bases))
            .Concat(OracleCasePlan.For(OracleScenario.Reference, supplemented, ExpectedAdmission.ForDeployment(supplemented, includeDeclarationsQualify: false), Bases));

        OracleCase[] list = [.. plans];
        list.Where(c => c.Kind is OracleCaseKind.Compared or OracleCaseKind.PassthroughEquivalence && c.Bound!.ExpectedFederationMatches.Count == 0)
            .Select(c => c.Id).ShouldBeEmpty("compared cases that expect no match");
        list.Where(c => c.Kind == OracleCaseKind.AbsentValue && c.Bound!.ExpectedFederationMatches.Count > 0)
            .Select(c => c.Id).ShouldBeEmpty("absent-value cases that expect a match");
    }

    [Fact]
    public void TheArityOneTokenCase_SearchesAPresentCode_AndTheAbsentCodeIsItsOwnLabelledCase()
    {
        IReadOnlyList<OracleCase> plan = Plan(OracleScenario.Reference);

        OracleCase present = Case(plan, "ref.token.1");
        present.Query.ShouldBe("Observation?code=oracle-code&_count=5");
        present.Kind.ShouldBe(OracleCaseKind.Compared);
        present.Bound!.ExpectedFederationMatches.Count.ShouldBe(18, "18 of the 26 committed native Observations carry oracle-code; the 8 tok- Observations carry only their tok- code");
        OracleCase absent = Case(plan, "ref.token.absent");
        absent.Kind.ShouldBe(OracleCaseKind.AbsentValue);
        absent.Query.ShouldBe("Observation?code=tok-absent");
    }

    [Fact]
    public void TheCrossShardNegativeControl_ExpectsExactlyTheMissedCrossShardMatch()
    {
        OracleCase control = Case(Plan(OracleScenario.UniqueIdCrossShard), "chain.cross-shard.passthrough-control.vs-distributed");

        control.Kind.ShouldBe(OracleCaseKind.NegativeControl);
        control.Bound!.Id.ShouldBe("chain.cross-shard.distributed");
        control.ExpectedFailures.ShouldBe(["[chain.cross-shard.distributed] federation: missing match Observation/obs-orchid-2 (returned 0, expected 1)"]);
    }

    [Fact]
    public void EveryPlannedQuery_IsInTheResolversGrammar_AndRefusalsCarryNoExpectation()
    {
        foreach (OracleScenario scenario in OracleScenario.All)
        {
            foreach (OracleCase c in Plan(scenario))
            {
                _ = SeedQuery.Parse(c.Query);
                if (c.Kind == OracleCaseKind.Refused)
                {
                    c.IssueCode.ShouldNotBeNull(c.Id);
                    c.Bound.ShouldBeNull(c.Id);
                }
                else
                {
                    c.Bound.ShouldNotBeNull(c.Id);
                }
            }
        }
    }

    /// <summary>Pages built to satisfy each expectation pass the comparator, so plan and comparator agree offline.</summary>
    [Fact]
    public void PagesThatMeetEachComparedExpectation_PassTheComparator()
    {
        OracleSeedSet supplemented = ExpectedAdmissionTests.WithSupplement(ExpectedAdmissionTests.TokenSupplement("east"), ExpectedAdmissionTests.TokenSupplement("west"));
        IEnumerable<OracleCase> compared = OracleScenario.All.SelectMany(Plan)
            .Concat(OracleCasePlan.For(OracleScenario.Reference, supplemented, ExpectedAdmission.ForDeployment(supplemented, includeDeclarationsQualify: true), Bases))
            .Where(c => c.Kind is OracleCaseKind.Compared or OracleCaseKind.PassthroughEquivalence);

        foreach (OracleCase c in compared)
        {
            BoundCase bound = c.Bound!;
            OraclePageComparator.Compare(bound, PerfectPages(bound, bound.ShardBases, bound.ExpectedFederationMatches), bound.OracleBase is { } oracle ? PerfectPages(bound, [oracle], bound.ExpectedOracleMatches!) : null)
                .ShouldBeEmpty(c.Id);
        }
    }

    private static IReadOnlyList<OracleCase> Plan(OracleScenario scenario)
    {
        OracleSeedSet seeds = scenario.LoadSeeds();
        return OracleCasePlan.For(scenario, seeds, ExpectedAdmission.ForDeployment(seeds, PinnedImageCapabilities.DeploymentQualifies()), Bases);
    }

    private static OracleCase Case(IReadOnlyList<OracleCase> plan, string id) => plan.Single(c => c.Id == id);

    private static string[] Ids(IReadOnlyList<OracleCase> plan, OracleCaseKind kind) => [.. plan.Where(c => c.Kind == kind).Select(c => c.Id)];

    // One match per page when the case has a count (else all on one page), with exactly the includes each page needs.
    private static List<JsonNode> PerfectPages(BoundCase bound, IReadOnlyList<SeededBase> bases, IReadOnlyList<string> matches)
    {
        int size = bound.Count ?? Math.Max(1, matches.Count);
        List<string[]> chunks = [.. matches.Chunk(size)];
        if (chunks.Count == 0)
        {
            chunks.Add([]);
        }

        var pages = new List<JsonNode>();
        for (int index = 0; index < chunks.Count; index++)
        {
            var entries = new JsonArray();
            foreach (string match in chunks[index])
            {
                entries.Add(Entry(bound, bases, match, "match"));
            }

            foreach (string include in chunks[index].SelectMany(match => bound.IncludeRelations.GetValueOrDefault(match) ?? []).Distinct().Except(chunks[index]))
            {
                entries.Add(Entry(bound, bases, include, "include"));
            }

            var page = new JsonObject { ["resourceType"] = "Bundle", ["type"] = "searchset", ["entry"] = entries };
            if (index < chunks.Count - 1)
            {
                page["link"] = new JsonArray(new JsonObject { ["relation"] = "next", ["url"] = $"https://gateway.example.test/next/{index}" });
            }

            pages.Add(page);
        }

        return pages;
    }

    private static JsonObject Entry(BoundCase bound, IReadOnlyList<SeededBase> bases, string identity, string mode)
    {
        string fullUrl = bound.Corpus == OracleCorpus.Collision ? identity : bases.First(b => b.Seeded.Contains(identity)).BaseUrl + identity;
        string[] typeId = fullUrl.Split('/')[^2..];
        var resource = new JsonObject { ["resourceType"] = typeId[0], ["id"] = typeId[1] };
        if (bound.ExpectedGiven.GetValueOrDefault(fullUrl) is { } given)
        {
            resource["name"] = new JsonArray(new JsonObject { ["given"] = new JsonArray([.. given.Select(g => (JsonNode)g)]) });
        }

        return new JsonObject { ["fullUrl"] = fullUrl, ["resource"] = resource, ["search"] = new JsonObject { ["mode"] = mode } };
    }
}
