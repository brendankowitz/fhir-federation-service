using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// The prototype catalog's reference-path certification over scripted witness owners at the real transport: the witnessed
/// view is admitted, no witness candidate keeps today's Patient view, and every broken witness behavior refuses the whole
/// admission rather than publishing part of it.
/// </summary>
public sealed class PrototypeReferenceAdmissionTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WitnessedOwners_AreAdmittedWithTheFullView()
    {
        await using var rig = new AdapterRig();
        Witnesses(rig);
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldBe([Observation, Patient], ignoreOrder: true);
        ResourceSearchSupport[] resources = [.. admission.SearchCapabilities.Resources];
        resources.Select(r => r.Type).ShouldBe([Observation, Patient]);
        resources[0].Parameters.Select(p => p.Code).ShouldBe(["_id", "code"], "subject is a reference; status has no evidence");
        resources[0].SearchIncludes.ShouldBe(["Observation:subject:Patient"], "the typed include, once token lists are certified; the untyped one is never kept");
        resources[1].Parameters.Select(p => p.Code).ShouldBe(["_id", "given", "name"]);
        resources[1].SearchIncludes.ShouldBeEmpty("Patient:organization is advertised but not certified");
        resources[1].SearchRevIncludes.ShouldBe(["Observation:subject"]);
        PrototypeReferenceThreeOwnerTests.TokenListsAreCertified(admission.SearchCapabilities).ShouldBeTrue();
        admission.IsCurrent().ShouldBeTrue();
        // The relative form is measured once per queried owner, never certified; every other lookup is absolute.
        rig.East.Requests.Count(r => r.Target.Contains("subject=Patient", StringComparison.Ordinal)).ShouldBe(1);
        rig.West.Requests.Count(r => r.Target.Contains("subject=Patient", StringComparison.Ordinal)).ShouldBe(1);
        rig.East.Requests.Concat(rig.West.Requests).ShouldAllBe(r => !r.Target.Contains("_revinclude", StringComparison.Ordinal)
            && !r.Target.Contains("_include", StringComparison.Ordinal) && !r.Target.Contains("_has", StringComparison.Ordinal));
    }

    /// <summary>
    /// Witness selection searches every colliding Patient id: both owners also hold <c>aa-early</c>, which sorts before the
    /// shared id but has none of the reference spellings a witness needs, so it is skipped and the later <c>shared</c> is
    /// the witness. Every relative-form measurement, sent once per owner for the witness pair's id, names <c>shared</c>.
    /// </summary>
    [Fact]
    public async Task OnlyALaterCollidingId_HasTheWitnesses_AndIsStillFound()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.AddPatient("aa-early", "Early", "Ea");
        world.West.AddPatient("aa-early", "Early", "We");
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldContain(Observation);
        Shards.UnitTests.Http.RecordedRequest[] relative = [.. rig.East.Requests.Concat(rig.West.Requests).Where(r => r.Target.Contains("subject=Patient", StringComparison.Ordinal))];
        relative.Length.ShouldBe(2);
        relative.ShouldAllBe(r => r.Target.Contains(ReferenceWitnessWorld.SharedId, StringComparison.Ordinal) && !r.Target.Contains("aa-early", StringComparison.Ordinal));
    }

    /// <summary>
    /// Both owners hold <c>aa-early</c>, which sorts before the shared id and has every reference spelling a witness needs,
    /// but its names are a bare O and every Patient's names start with O, so no inventoried Patient is one a search for its
    /// name must leave out. The shared Patients' name, Orchid, has such Patients (OBirch, say), so the later <c>shared</c>
    /// is preferred as the witness: the view is certified, and no forward-chain name search sends the bare O.
    /// </summary>
    [Fact]
    public async Task ALaterCandidateWhoseNameDiscriminates_IsPreferredOverAnEarlierOne()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        foreach (WitnessOwner owner in new[] { world.East, world.West })
        {
            for (int i = 0; i < owner.Patients.Count; i++)
            {
                StoredPatient patient = owner.Patients[i];
                owner.Patients[i] = patient with
                {
                    Family = patient.Id == ReferenceWitnessWorld.SharedId ? patient.Family : "O" + patient.Family,
                    Given = "O" + patient.Given,
                };
            }

            owner.AddPatient("aa-early", "O", "O");
            owner.AddObservation($"{owner.Name}-early-rel", "Patient/aa-early", $"c-{owner.Name}-early-rel");
            owner.AddObservation($"{owner.Name}-early-own", $"{owner.BaseUrl}/Patient/aa-early", $"c-{owner.Name}-early-own");
            owner.AddObservation($"{owner.Name}-early-for", $"{owner.Partner!.BaseUrl}/Patient/aa-early", $"c-{owner.Name}-early-for");
        }

        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldContain(Observation);
        Shards.UnitTests.Http.RecordedRequest[] requests = [.. rig.East.Requests.Concat(rig.West.Requests)];
        requests.ShouldContain(r => r.Target.Contains($"name={ReferenceWitnessWorld.SharedFamily}", StringComparison.Ordinal));
        requests.ShouldNotContain(r => r.Target.Contains("name=O&", StringComparison.Ordinal) || r.Target.EndsWith("name=O", StringComparison.Ordinal));
    }
    /// <summary>A name read from a witness is FHIR-escaped before it is sent or planned: a comma is not an OR list.</summary>
    [Fact]
    public async Task ACommaBearingSharedFamilyName_IsProbedAsOneValue()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = new ReferenceWitnessWorld(rig.East, rig.West).Seed("Smith,Jr");
        rig.Override = world.Answer;
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldContain(Observation);
        rig.East.Requests.ShouldContain(r => r.Target.Contains("name=Smith%5C%2CJr", StringComparison.Ordinal));
    }

    /// <summary>
    /// Filtered searches that write the same resources with reordered members, whitespace and escaped characters still match
    /// the inventory: results are compared structurally, not byte for byte.
    /// </summary>
    [Fact]
    public async Task ReserializedFilteredResults_StillMatchTheInventory()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.ReformatsFilteredBodies = true;
        world.West.ReformatsFilteredBodies = true;
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldContain(Observation);
    }

    /// <summary>
    /// West matches a list of exactly two of east's Patients by id alone. A served revinclude page with two of east's
    /// Patients sharing ids with Patients west references under another base would overmatch, so every arm of every list
    /// must have such an excluded same-id row: the admission must not certify.
    /// </summary>
    [Fact]
    public async Task ASourceThatIgnoresTheBaseForTwoOfOneForeignBase_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.West.IgnoresTheBaseForTwoOfOneForeignBase = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }

    /// <summary>
    /// East stores ids a1 to a3 only as absolute references, under its own base and west's, sorting before every other id,
    /// and its backend adds its own relative rows naming the same ids to any list of three of west's Patients. A list of
    /// west's a1 to a3 would pass, since east stores no relative row for them to over-match; the served page of west's
    /// shared, x2 and x3 would then also return east's relative rows. Every excluded control must be stored in every
    /// spelling class its owner's lookup matches, east's own in both, so the a-ids are never drawn and the admission must
    /// not certify.
    /// </summary>
    [Fact]
    public async Task ASourceAddingLocalRelativeRowsOnlyToAllForeignTriples_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        foreach (string id in (string[])["a1", "a2", "a3"])
        {
            world.East.AddObservation($"e-{id}", $"{rig.East.BaseUrl}/Patient/{id}", $"c-e-{id}");
            world.East.AddObservation($"e-w-{id}", $"{rig.West.BaseUrl}/Patient/{id}", $"c-e-w-{id}");
        }

        world.East.AddsLocalRelativeMatchesToAllForeignTriples = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        (admission?.ReadableResourceTypes.Length ?? 0).ShouldBeLessThan(2, $"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }
    /// <summary>
    /// East's backend drops its own relative rows from a list of three only when the list's first arm is east's Patient and
    /// the third is the same id under west's base. The served builders put east first, then west's arms by id, so for
    /// own=F1,F1 the shared-id partner is second or third depending on how its id sorts against the other: a served page
    /// can produce either. Every wire arrangement is verified, so the admission must not certify.
    /// </summary>
    [Fact]
    public async Task ASourceThatDropsAnArmOnlyInOneWireArrangement_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.DropsOwnRelativeWhenTheSharedPartnerIsThird = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        (admission?.ReadableResourceTypes.Length ?? 0).ShouldBeLessThan(2, $"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }
    /// <summary>
    /// East stores ids a1 to a3 only as absolute references, under its own base and west's, and they sort before every other
    /// id; east's backend never matches a stored relative reference in a list of three. A served revinclude page of three
    /// matches would silently miss east's relative rows, so every own arm of every list must have a positive in both own
    /// spellings: the a-ids are never arms, the lists of three carry relative rows, and the admission must not certify.
    /// </summary>
    [Fact]
    public async Task ASourceDroppingRelativeMatchesOnlyInTriples_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        foreach (string id in (string[])["a1", "a2", "a3"])
        {
            world.East.AddObservation($"e-{id}", $"{rig.East.BaseUrl}/Patient/{id}", $"c-e-{id}");
            world.East.AddObservation($"e-w-{id}", $"{rig.West.BaseUrl}/Patient/{id}", $"c-e-w-{id}");
        }

        world.East.DropsRelativeMatchesInTriples = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        (admission?.ReadableResourceTypes.Length ?? 0).ShouldBeLessThan(2, $"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }
    /// <summary>
    /// West answers every list in full unless it has three alternatives, where it keeps one alternative per bare id. A served
    /// revinclude page with the shared Patient of both owners and one more Patient sends west exactly such a triple, so
    /// every source is verified with triples naming one id under two bases: the admission must not certify.
    /// </summary>
    [Fact]
    public async Task ASourceThatMergesArmsSharingAnIdInATriple_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.West.MergesArmsSharingAnIdInATriple = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }
    /// <summary>
    /// West honours singleton and pair lookups but ignores the third arm of any longer list. A served revinclude page of three
    /// matches would silently miss includes on west, so the admission must not certify: every source is sent lists of three.
    /// </summary>
    [Fact]
    public async Task ASourceThatIgnoresTheThirdArmOfATriple_IsNotCertified()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.West.DropsThirdReferenceArm = true;
        await rig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
    }

    [Fact]
    public async Task NoCollidingPatient_AdmitsExactlyThePatientView_WithoutAnyObservationIo()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.Patients.RemoveAll(p => p.Id == ReferenceWitnessWorld.SharedId);
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldBe([Patient]);
        admission.SearchCapabilities.Resources.ShouldHaveSingleItem().Parameters.Select(p => p.Code).ShouldBe(["_id", "given", "name"]);
        rig.East.Requests.Concat(rig.West.Requests).ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal));
    }

    /// <summary>An unusable first redemption ends the replay probe at once: the cursor is not redeemed a second time.</summary>
    [Fact]
    public async Task AnUnusableFirstReplayRedemption_EndsTheProbeWithoutASecondRedemption()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.EmptiesSortedRedemptions = true;
        await rig.StartAsync();

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        world.East.SortedRedemptions.ShouldBe(1);
    }

    [Fact]
    public async Task EvidenceReplacedDuringTheReferenceProbes_RefusesTheAdmission()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        int triggered = 0;
        world.BeforeHead = (_, request) => request.Target.Contains("subject=", StringComparison.Ordinal) && Interlocked.Exchange(ref triggered, 1) == 0
            ? _ => rig.RefreshAsync()
            : null;
        await rig.StartAsync();
        // The run starts a minute before the next sweep, so the refresh it waits for lands well within its own deadline.
        rig.Clock.Advance(TimeSpan.FromMinutes(9));

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        triggered.ShouldBe(1);
        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull("the new evidence is admitted on its own");
    }

    private static ReferenceWitnessWorld Witnesses(AdapterRig rig)
    {
        ReferenceWitnessWorld world = new ReferenceWitnessWorld(rig.East, rig.West).Seed();
        rig.Override = world.Answer;
        return world;
    }
}
