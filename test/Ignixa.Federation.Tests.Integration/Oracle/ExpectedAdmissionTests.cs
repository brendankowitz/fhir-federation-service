using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// The admission each scenario must reach, derived from its seeds by a predicate written here, never from the gateway. A
/// v1-B-shaped token supplement flips the native scenario to token certification with no code change.
/// </summary>
public sealed class ExpectedAdmissionTests
{
    /// <summary>
    /// Every owner of the unique-id placements holds two Patients, so the replay probe can redeem a cursor; their ids are
    /// unique across owners, so no reference witness exists and only the Patient view is admitted.
    /// </summary>
    [Fact]
    public void TheUniqueIdPlacements_ShareNoPatientId_SoOnlyThePatientViewIsAdmitted()
    {
        ExpectedAdmission.Derive(OracleScenario.UniqueIdColocated.LoadSeeds()).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "shared-patient", null));
        ExpectedAdmission.Derive(OracleScenario.UniqueIdCrossShard.LoadSeeds()).State.ShouldBe(OracleAdmission.PatientOnly);
    }

    /// <summary>An owner with one Patient gives the replay probe's sorted first page no cursor to redeem: the host stays cold.</summary>
    [Fact]
    public void AnOwnerWithOnePatient_LeavesTheHostCold() =>
        ExpectedAdmission.Derive(OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] = ["""[{"resourceType": "Patient", "id": "a", "name": [{"family": "Ash"}]}, {"resourceType": "Patient", "id": "b", "name": [{"family": "Box"}]}]"""],
            ["west"] = ["""[{"resourceType": "Patient", "id": "c", "name": [{"family": "Cox"}]}]"""],
        })).ShouldBe(new AdmissionVerdict(OracleAdmission.Cold, "patient-replay", null));

    [Fact]
    public void TwoOwnersWithTwoPatientsAndNoSharedId_AdmitThePatientView() =>
        ExpectedAdmission.Derive(OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] = ["""[{"resourceType": "Patient", "id": "a", "name": [{"family": "Ash"}]}, {"resourceType": "Patient", "id": "b", "name": [{"family": "Box"}]}]"""],
            ["west"] = ["""[{"resourceType": "Patient", "id": "c", "name": [{"family": "Cox"}]}, {"resourceType": "Patient", "id": "d", "name": [{"family": "Dew"}]}]"""],
        })).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "shared-patient", null));

    [Fact]
    public void TheCollisionCorpusAlone_LacksTheAbsoluteSpellings_SoOnlyThePatientViewIsAdmitted() =>
        ExpectedAdmission.Derive(OracleScenario.Collision.LoadSeeds()).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "witness-set", null));

    /// <summary>The committed seeds carry v1-B's token supplement, so the seeds alone certify token arity.</summary>
    [Fact]
    public void TheNativeCorpora_WitnessTokenArity()
    {
        ExpectedAdmission.Derive(OracleScenario.Reference.LoadSeeds()).ShouldBe(new AdmissionVerdict(OracleAdmission.TokenCertified, "certified", "dup"));
    }

    /// <summary>The pinned images' declarations don't qualify while the switch is off, so the deployment keeps the reference view.</summary>
    [Fact]
    public void TheNativeCorpora_OnThePinnedImages_KeepTheReferenceViewWhileTheSwitchIsOff()
    {
        ExpectedAdmission.ForDeployment(OracleScenario.Reference.LoadSeeds(), PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: false))
            .ShouldBe(new AdmissionVerdict(OracleAdmission.Reference, "include-declaration", "dup"));
        ExpectedAdmission.ForDeployment(OracleScenario.Reference.LoadSeeds(), PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: true))
            .ShouldBe(new AdmissionVerdict(OracleAdmission.TokenCertified, "certified", "dup"));
    }

    [Fact]
    public void TheNativeCorporaWithoutTheTokenSupplement_CertifyTheReferencePaths_ButNotTokenArity()
    {
        AdmissionVerdict verdict = ExpectedAdmission.Derive(WithoutTokenSupplement());

        verdict.State.ShouldBe(OracleAdmission.Reference);
        verdict.WitnessId.ShouldBe("dup");
        verdict.Reason.ShouldBe("token-list Patient._id on east", "east holds four Patients, one short of four arms and a control");
    }

    [Fact]
    public void AV1BShapedTokenSupplement_FlipsTheNativeScenarioToTokenCertification()
    {
        AdmissionVerdict verdict = ExpectedAdmission.Derive(WithSupplement(TokenSupplement("east"), TokenSupplement("west")));

        verdict.ShouldBe(new AdmissionVerdict(OracleAdmission.TokenCertified, "certified", "dup"));
    }

    /// <summary>Token certification also needs every owner's include declaration to qualify; the seeds alone are not enough.</summary>
    [Theory]
    [InlineData(true, nameof(OracleAdmission.TokenCertified), "certified")]
    [InlineData(false, nameof(OracleAdmission.Reference), "include-declaration")]
    public void ADeploymentCertifiesTokenArity_OnlyWhenItsIncludeDeclarationsQualify(bool qualify, string state, string reason) =>
        ExpectedAdmission.ForDeployment(WithSupplement(TokenSupplement("east"), TokenSupplement("west")), qualify)
            .ShouldBe(new AdmissionVerdict(Enum.Parse<OracleAdmission>(state), reason, "dup"));

    [Fact]
    public void QualifyingDeclarations_DoNotCertifySeedsThatLackTokenWitnesses() =>
        ExpectedAdmission.ForDeployment(WithoutTokenSupplement(), includeDeclarationsQualify: true).State.ShouldBe(OracleAdmission.Reference);

    [Fact]
    public void ASupplementWithOnlyTwoTokenCodesOnOneOwner_KeepsTheReferenceView()
    {
        string east = TokenSupplement("east", codes: 2);

        AdmissionVerdict verdict = ExpectedAdmission.Derive(WithSupplement(east, TokenSupplement("west")));

        verdict.ShouldBe(new AdmissionVerdict(OracleAdmission.Reference, "token-list Observation.code on east", "dup"));
    }

    [Fact]
    public void ASupplementWithoutItsPatient_KeepsTheReferenceView() =>
        ExpectedAdmission.Derive(WithSupplement(TokenSupplement("east", patient: false), TokenSupplement("west")))
            .ShouldBe(new AdmissionVerdict(OracleAdmission.Reference, "token-list Patient._id on east", "dup"));

    [Fact]
    public void FewerThanThreeFullyStoredIdsOnAnOwner_LeaveOnlyThePatientView()
    {
        OracleSeedSet seeds = Without(OracleScenario.Reference.LoadSeeds(), "east", "Observation/ref-dup-own");

        ExpectedAdmission.Derive(seeds).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "reference-lists", null));
    }

    [Fact]
    public void AnotherPatientMatchingTheWitnessName_LeavesOnlyThePatientView()
    {
        OracleSeedSet seeds = With(OracleScenario.Reference.LoadSeeds(), "east", """{"resourceType": "Patient", "id": "p-orchid", "name": [{"family": "Orchid", "given": ["Ada"]}]}""");

        ExpectedAdmission.Derive(seeds).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "same-id-control", null));
    }

    [Fact]
    public void AWitnessNameNoOtherPatientIsClearlyUnrelatedTo_LeavesOnlyThePatientView()
    {
        OracleSeedSet seeds = OracleScenario.Reference.LoadSeeds();
        foreach (string owner in new[] { "east", "west" })
        {
            foreach (SeedResource patient in seeds.Owners[owner].Where(r => r.Type == "Patient" && r.Id != "dup"))
            {
                patient.Body["name"] = JsonNode.Parse("""[{"family": "Orchidaceae", "given": ["Orrin"]}]""");
            }
        }

        ExpectedAdmission.Derive(seeds).ShouldBe(new AdmissionVerdict(OracleAdmission.PatientOnly, "discriminating-name", null));
    }

    /// <summary>
    /// A supplement Observation that loses its <c>tok-</c> prefix while a baseline Observation gains one keeps the count of
    /// prefixed resources at ten; stripping must still refuse, so the base corpus never silently loses a baseline row.
    /// </summary>
    [Fact]
    public void StrippingTheTokenSupplement_RefusesASubstitutedId_EvenWhenTheCountIsUnchanged()
    {
        OracleSeedSet seeds = OracleScenario.Reference.LoadSeeds();
        Rename(seeds, "east", "tok-e-2", "obs-e-2");
        Rename(seeds, "east", "ref-a-rel", "tok-a-rel");
        OracleSeedSet substituted = OracleSeedSet.FromJson(seeds.Owners.ToDictionary(
            pair => pair.Key, pair => (IReadOnlyList<string>)[Document(pair.Value.Select(r => r.Body))]));
        substituted.Owners.Values.SelectMany(resources => resources).Count(r => r.Id.StartsWith("tok-", StringComparison.Ordinal)).ShouldBe(10);

        Should.Throw<ShouldAssertException>(() => WithoutTokenSupplement(substituted));
    }

    [Fact]
    public void AnInventoryAboveTheProbeBound_IsNotModelled()
    {
        string patients = string.Join(',', Enumerable.Range(0, 65).Select(i => $$"""{"resourceType": "Patient", "id": "p{{i}}", "name": [{"family": "Ash"}]}"""));

        Should.Throw<NotSupportedException>(() => ExpectedAdmission.Derive(OracleSeedSet.FromJson(new Dictionary<string, IReadOnlyList<string>>
        {
            ["east"] = [$"[{patients}]"],
            ["west"] = ["[]"],
        })));
    }

    /// <summary>
    /// A v1-B-shaped supplement for one owner: one more Patient (five in all) and four Observations, each with its own
    /// <c>tok-</c> code in the oracle code system; the committed <c>oracle-code</c> Observations are the control.
    /// </summary>
    internal static string TokenSupplement(string owner, int codes = 4, bool patient = true)
    {
        var resources = new List<string>();
        if (patient)
        {
            resources.Add($$"""{"resourceType": "Patient", "id": "tok-{{owner}}", "active": true, "name": [{"family": "Spruce", "given": ["Tia"]}]}""");
        }

        string subject = patient ? $"Patient/tok-{owner}" : "Patient/ref-a";
        resources.AddRange(Enumerable.Range(1, codes).Select(i =>
            $$$"""{"resourceType": "Observation", "id": "tok-{{{owner}}}-{{{i}}}", "status": "final", "code": {"coding": [{"system": "{{{OracleSeedGrammar.OracleCodeSystem}}}", "code": "tok-{{{i}}}"}]}, "subject": {"reference": "{{{subject}}}"}}"""));
        return $"[{string.Join(',', resources)}]";
    }

    /// <summary>
    /// The native corpora without v1-B's committed token supplement (every resource whose id starts <c>tok-</c>), plus
    /// <paramref name="east"/> and <paramref name="west"/> appended per owner, as v1-B appended to seeds/reference.
    /// </summary>
    internal static OracleSeedSet WithSupplement(string east, string west) =>
        OracleSeedSet.FromJson(WithoutTokenSupplement().Owners.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)[Document(pair.Value.Select(r => r.Body)), pair.Key == "east" ? east : west]));

    /// <summary>The native corpora as they were before v1-B: the committed seeds without the <c>tok-</c> resources.</summary>
    internal static OracleSeedSet WithoutTokenSupplement() => WithoutTokenSupplement(OracleScenario.Reference.LoadSeeds());

    // v1-B's committed supplement, exactly: the tok- resources must be these and only these, so a renamed supplement row
    // or a baseline row gaining the prefix fails here instead of silently changing the base corpus.
    private static readonly string[] TokenSupplementResources =
    [
        "east Patient/tok-pat-east", "east Observation/tok-e-1", "east Observation/tok-e-2", "east Observation/tok-e-3", "east Observation/tok-e-4",
        "west Patient/tok-pat-west", "west Observation/tok-w-1", "west Observation/tok-w-2", "west Observation/tok-w-3", "west Observation/tok-w-4",
    ];

    private static OracleSeedSet WithoutTokenSupplement(OracleSeedSet seeds)
    {
        seeds.Owners.SelectMany(pair => pair.Value.Where(r => r.Id.StartsWith("tok-", StringComparison.Ordinal)).Select(r => $"{pair.Key} {r.Type}/{r.Id}"))
            .ShouldBe(TokenSupplementResources, ignoreOrder: true, "v1-B's supplement: a Patient and four token Observations per owner");
        return OracleSeedSet.FromJson(seeds.Owners.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)[Document(pair.Value.Where(r => !r.Id.StartsWith("tok-", StringComparison.Ordinal)).Select(r => r.Body))]));
    }

    private static OracleSeedSet With(OracleSeedSet seeds, string owner, string resource) =>
        OracleSeedSet.FromJson(seeds.Owners.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)[Document(pair.Value.Select(r => r.Body)), pair.Key == owner ? $"[{resource}]" : "[]"]));

    private static OracleSeedSet Without(OracleSeedSet seeds, string owner, string key) =>
        OracleSeedSet.FromJson(seeds.Owners.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)[Document(pair.Value.Where(r => pair.Key != owner || r.Key != key).Select(r => r.Body))]));

    private static void Rename(OracleSeedSet seeds, string owner, string from, string to) =>
        seeds.Owners[owner].Single(r => r.Id == from).Body["id"] = to;

    private static string Document(IEnumerable<JsonObject> resources) => new JsonArray([.. resources.Select(r => r.DeepClone())]).ToJsonString();
}
