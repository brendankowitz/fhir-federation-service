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
        resources[0].SearchIncludes.ShouldBe(["Observation:subject:Patient"]);
        resources[1].Parameters.Select(p => p.Code).ShouldBe(["_id", "given", "name"]);
        resources[1].SearchIncludes.ShouldBeEmpty("Patient:organization is advertised but not certified");
        resources[1].SearchRevIncludes.ShouldBe(["Observation:subject"]);
        admission.IsCurrent().ShouldBeTrue();
        // The lookup forms the gateway emits are absolute only; a relative reference value is never sent.
        rig.East.Requests.Concat(rig.West.Requests)
            .ShouldAllBe(r => !r.Target.Contains("subject=Patient%2F", StringComparison.Ordinal) && !r.Target.Contains("subject=Patient/", StringComparison.Ordinal));
        rig.East.Requests.Concat(rig.West.Requests).ShouldAllBe(r => !r.Target.Contains("_revinclude", StringComparison.Ordinal)
            && !r.Target.Contains("_include", StringComparison.Ordinal) && !r.Target.Contains("_has", StringComparison.Ordinal));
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
