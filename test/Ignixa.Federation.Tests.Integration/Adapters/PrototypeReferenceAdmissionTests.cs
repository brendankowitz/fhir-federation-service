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
    public async Task WitnessedOwners_AreAdmittedWithTheObservationReferenceView()
    {
        await using var rig = new AdapterRig();
        Witnesses(rig);
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldBe([Observation, Patient], ignoreOrder: true);
        ResourceSearchSupport[] resources = [.. admission.SearchCapabilities.Resources];
        resources.Select(r => r.Type).ShouldBe([Observation, Patient]);
        resources[0].Parameters.Select(p => p.Code).ShouldBe(["_id", "code"], "subject is a reference; status has no evidence");
        resources[0].SearchIncludes.ShouldBeEmpty("include extraction sends token _id lists, whose arity is not certified");
        resources[1].Parameters.Select(p => p.Code).ShouldBe(["_id", "given", "name"]);
        resources[1].SearchIncludes.ShouldBeEmpty("Patient:organization is advertised but not certified");
        resources[1].SearchRevIncludes.ShouldBe(["Observation:subject"]);
        admission.IsCurrent().ShouldBeTrue();
        // The relative form is measured once per queried owner, never certified; every other lookup is absolute.
        rig.East.Requests.Count(r => r.Target.Contains("subject=Patient", StringComparison.Ordinal)).ShouldBe(1);
        rig.West.Requests.Count(r => r.Target.Contains("subject=Patient", StringComparison.Ordinal)).ShouldBe(1);
        rig.East.Requests.Concat(rig.West.Requests).ShouldAllBe(r => !r.Target.Contains("_revinclude", StringComparison.Ordinal)
            && !r.Target.Contains("_include", StringComparison.Ordinal) && !r.Target.Contains("_has", StringComparison.Ordinal));
    }

    /// <summary>Witness selection searches the inventory: a later cross-owner Observation qualifies when the first does not.</summary>
    [Fact]
    public async Task OnlyALaterWitnessCombinationQualifies_AndIsStillFound()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        // East's first cross-owner witness shares its id with a west Observation, so it cannot be a unique _has terminal.
        world.West.AddObservation("e-for", null, "c-w-clash");
        world.East.AddObservation("e-for-late", $"{rig.West.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", "c-e-for-late");
        await rig.StartAsync();

        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();

        admission.ReadableResourceTypes.ShouldContain(Observation);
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
    /// A qualifying code pair and an excluded control are already among east's fully indexed rows when a later row carries
    /// more codings than the search reads: the proof stands, so the reference view is admitted, not downgraded.
    /// </summary>
    [Fact]
    public async Task ACodingHeavyRowAfterTheProof_StillAdmitsTheReferenceView()
    {
        await using var rig = new AdapterRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.AddObservation("e-many", null, [.. Enumerable.Range(0, 300).Select(i => $"c-many-{i}")]);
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
