using System.Text;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// Discovery's decision over inventories already read, which sends nothing: once the run's deadline has passed it settles on
/// the budget bound (the Patient view, warned), at every pair and candidate, whether or not any name is classified; the
/// caller's own cancellation propagates instead.
/// </summary>
public sealed class ReferenceWitnessDiscoveryTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");

    /// <summary>
    /// Every pair shares x, but no owner stores an Observation, so every candidate is ruled out before any name is classified
    /// and the inventories, read to their end, would prove the witnesses absent. The deadline has passed, so the run settles
    /// on the budget bound rather than on absence.
    /// </summary>
    [Fact]
    public async Task APassedDeadline_SettlesOnTheBudgetBound_WhenNoCandidateReachesClassification()
    {
        await using var run = new Run();
        foreach (ShardDescriptor owner in run.Owners)
        {
            run.Patients(owner, ("x", "Orchid"), ($"other-{owner.Id.Value}", "Birch"));
            run.Observations(owner);
        }

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, Passed()).Decide();

        ShouldBeTheBudgetBound(result);
    }

    /// <summary>
    /// The first two pairs (east and north, east and west) have complete witness sets whose names are already classified, so
    /// classification reads nothing; the last pair (north and west) shares only nw, which no owner references, so it would be
    /// proven absent. The deadline has passed, so the run settles on the budget bound rather than on absence.
    /// </summary>
    [Fact]
    public async Task APassedDeadline_SettlesOnTheBudgetBound_WhenEveryNameIsAlreadyClassified()
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);

        _ = run.Inventory.Unrelated("Orchid", CancellationToken.None);

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, Passed()).Decide();

        ShouldBeTheBudgetBound(result);
    }

    /// <summary>The control for the two above: with the deadline still ahead, the same inventories prove the witnesses absent.</summary>
    [Fact]
    public async Task ADeadlineAhead_LetsTheInventoriesProveAbsence()
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, CancellationToken.None).Decide();

        result.ShouldBeOfType<ReferenceWitnessDiscovery.Settled>().Outcome.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>();
    }

    /// <summary>The caller's cancellation is never taken for the deadline: it propagates, whatever the inventories hold.</summary>
    [Fact]
    public async Task ACallerCancellation_Propagates()
    {
        await using var run = new Run();
        foreach (ShardDescriptor owner in run.Owners)
        {
            run.Patients(owner, ("x", "Orchid"), ($"other-{owner.Id.Value}", "Birch"));
            run.Observations(owner);
        }

        CancellationToken cancelled = Passed();

        Should.Throw<OperationCanceledException>(() => run.Discovery(cancelled, cancelled).Decide());
    }

    private static readonly string[] WitnessedIds = ["en", "ew"];

    // East and north share en, east and west ew, each referenced by every owner in every spelling under every base; north and
    // west share only nw, which no owner references.
    private static void TwoWitnessedPairsAndOneAbsent(Run run)
    {
        run.Patients(run.East, ("en", "Orchid"), ("ew", "Orchid"));
        run.Patients(run.North, ("en", "Orchid"), ("nw", "Orchid"));
        run.Patients(run.West, ("ew", "Orchid"), ("nw", "Orchid"));
        foreach (ShardDescriptor owner in run.Owners)
        {
            run.Observations(owner, [.. WitnessedIds.SelectMany(id => run.EverySpelling(owner, id))]);
        }
    }

    private static CancellationToken Passed() => new(canceled: true);

    private static void ShouldBeTheBudgetBound(ReferenceWitnessDiscovery.Result result) =>
        result.ShouldBeOfType<ReferenceWitnessDiscovery.Settled>().Outcome
            .ShouldBeOfType<ReferenceCertificationOutcome.NotWithinBound>().Bound.ShouldBe(InventoryEnd.Budget);

    // A three-owner registry and an inventory filled by hand, each read to its end: discovery's decision sends nothing.
    private sealed class Run : IAsyncDisposable
    {
        private readonly RefreshRig _rig = new();
        private readonly MultiShardHttpClient _router;

        public Run()
        {
            _router = PrototypeRig.Route(_rig.Registry);
            Inventory = new ReferenceInventory(_rig.Registry);
        }

        public ReferenceInventory Inventory { get; }

        public ShardDescriptor East => _rig.East;

        public ShardDescriptor West => _rig.West;

        public ShardDescriptor North => _rig.North;

        public IEnumerable<ShardDescriptor> Owners => _rig.Registry.Shards;

        public void Patients(ShardDescriptor owner, params (string Id, string Family)[] patients) =>
            Inventory.Patients[owner.Id] = new ShardInventory(
                [.. patients.Select(p => Row(owner, Patient, p.Id, $$"""{"resourceType":"Patient","id":"{{p.Id}}","name":[{"family":"{{p.Family}}"}]}"""))],
                InventoryEnd.Complete);

        public void Observations(ShardDescriptor owner, params string[] subjects) =>
            Inventory.Observations[owner.Id] = new ShardInventory(
                [.. subjects.Select((subject, i) => Row(owner, Observation, $"o{i}", $$$"""{"resourceType":"Observation","id":"o{{{i}}}","subject":{"reference":"{{{subject}}}"}}"""))],
                InventoryEnd.Complete);

        // The id on source in every spelling class under every registered base: relative, and each owner's absolute URL.
        public IEnumerable<string> EverySpelling(ShardDescriptor source, string id) =>
            [$"Patient/{id}", .. Owners.Select(owner => _rig.Registry.FullUrl(new ResourceKey(owner.Id, Patient, ResourceId.Parse(id))))];

        public ReferenceWitnessDiscovery Discovery(CancellationToken caller, CancellationToken deadline)
        {
            ReferenceProbeBudget budget = ReferenceProbeBudget.ForOneRun();
            ShardCapabilitySnapshot start = _rig.Refresher.Current;
            return new ReferenceWitnessDiscovery(
                start,
                new ReferenceProbeClient(_router.ForRequest(budget), budget, _rig.Registry),
                Inventory,
                new ReferenceStep(ReferencePathTerms.InShardIdOrder(start.Descriptors)[0]),
                caller,
                deadline);
        }

        public async ValueTask DisposeAsync()
        {
            _router.Dispose();
            await _rig.DisposeAsync();
        }

        private static ReferenceRow Row(ShardDescriptor owner, ResourceType type, string id, string json) =>
            ReferenceRow.Read(new ShardEntry(new ResourceKey(owner.Id, type, ResourceId.Parse(id)), "1", null, Encoding.UTF8.GetBytes(json)));
    }
}
