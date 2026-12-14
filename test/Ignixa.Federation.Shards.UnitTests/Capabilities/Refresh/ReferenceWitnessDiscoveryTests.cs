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

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, Passed()).Decide(run.Collisions());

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

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, Passed()).Decide(run.Collisions());

        ShouldBeTheBudgetBound(result);
    }

    /// <summary>The control for the two above: with the deadline still ahead, the same inventories prove the witnesses absent.</summary>
    [Fact]
    public async Task ADeadlineAhead_LetsTheInventoriesProveAbsence()
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, CancellationToken.None).Decide(run.Collisions());

        result.ShouldBeOfType<ReferenceWitnessDiscovery.Settled>().Outcome.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>();
    }

    /// <summary>
    /// Enumerating the owner pairs once the deadline has passed intersects no pair's Patient inventories: the deadline is
    /// observed before each pair, so an expired run does none of that quadratic work before settling.
    /// </summary>
    [Fact]
    public async Task APassedDeadline_StopsTheCollisionEnumeration_BeforeAnyPair()
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);
        ReferenceWitnessDiscovery discovery = run.Discovery(CancellationToken.None, Passed());

        discovery.TryCollisions(out _, out (ShardDescriptor A, ShardDescriptor B) stopped).ShouldBeFalse();

        discovery.PairsIntersected.ShouldBe(0);
        stopped.ShouldBe((run.East, run.North));
    }

    /// <summary>
    /// The decision reuses the pairs enumerated before the Observation inventory was read: deciding after the deadline has
    /// passed intersects no pair again, and settles on the budget bound.
    /// </summary>
    [Fact]
    public async Task APassedDeadline_DecidesWithoutIntersectingAnyPairAgain()
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);
        IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions = run.Collisions();
        ReferenceWitnessDiscovery discovery = run.Discovery(CancellationToken.None, Passed());

        ReferenceWitnessDiscovery.Result result = discovery.Decide(collisions);

        ShouldBeTheBudgetBound(result);
        discovery.PairsIntersected.ShouldBe(0);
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

        Should.Throw<OperationCanceledException>(() => run.Discovery(cancelled, cancelled).TryCollisions(out _, out _));
        Should.Throw<OperationCanceledException>(() => run.Discovery(cancelled, cancelled).Decide(run.Collisions()));
    }

    /// <summary>
    /// The caller cancels, or the deadline passes, while the last candidate id is examined: the pair it belongs to would then
    /// be proven absent. The settlement observes both, the caller's first: it throws, or settles on the budget bound.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationArrivingAtTheLastCandidate_IsObservedAtTheSettlement(bool callerCancels)
    {
        await using var run = new Run();
        TwoWitnessedPairsAndOneAbsent(run);
        IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions = run.Collisions();
        (ReferenceWitnessDiscovery discovery, CancellationTokenSource arriving) = run.CancelledAt("candidate", 3, callerCancels);

        ShouldObserve(callerCancels, () => discovery.Decide(collisions));
        arriving.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>
    /// The caller cancels, or the deadline passes, as the first owner's lists are drawn: a shape it cannot draw would then
    /// prove the witnesses absent. The settlement observes both, the caller's first.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationArrivingDuringTheDraws_IsObservedAtTheSettlement(bool callerCancels)
    {
        await using var run = new Run();
        EveryPairWitnessedByOneId(run);
        IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions = run.Collisions();
        (ReferenceWitnessDiscovery discovery, CancellationTokenSource arriving) = run.CancelledAt("draw", 1, callerCancels);

        ShouldObserve(callerCancels, () => discovery.Decide(collisions));
        arriving.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>The control for the draws: with nothing cancelled, one id per pair proves a list shape absent.</summary>
    [Fact]
    public async Task OneIdPerPair_ProvesAListShapeAbsent()
    {
        await using var run = new Run();
        EveryPairWitnessedByOneId(run);

        ReferenceWitnessDiscovery.Result result = run.Discovery(CancellationToken.None, CancellationToken.None).Decide(run.Collisions());

        result.ShouldBeOfType<ReferenceWitnessDiscovery.Settled>().Outcome.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>()
            .Missing.ShouldStartWith("reference-list");
    }

    /// <summary>
    /// The caller cancels, or the deadline passes, as the last owner pair is intersected; east and north share no Patient,
    /// which the Patient inventories alone would prove absent. That early settlement observes both, the caller's first.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationArrivingAsThePairsAreEnumerated_IsObservedAtTheEarlySettlement(bool callerCancels)
    {
        await using var run = new Run();
        run.Patients(run.East, ("e1", "Orchid"), ("ew", "Birch"));
        run.Patients(run.North, ("n1", "Orchid"), ("nw", "Birch"));
        run.Patients(run.West, ("ew", "Orchid"), ("nw", "Birch"));
        (ReferenceWitnessDiscovery discovery, CancellationTokenSource arriving) = run.CancelledAt("pair", 3, callerCancels);
        discovery.TryCollisions(out List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions, out _).ShouldBeTrue();

        ShouldObserve(callerCancels, () => discovery.SettleFromPatients(collisions)!);
        arriving.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>The control for the early settlement: with nothing cancelled, east and north are proven to share no Patient.</summary>
    [Fact]
    public async Task APairSharingNoPatient_IsProvenAbsentFromThePatientsAlone()
    {
        await using var run = new Run();
        run.Patients(run.East, ("e1", "Orchid"), ("ew", "Birch"));
        run.Patients(run.North, ("n1", "Orchid"), ("nw", "Birch"));
        run.Patients(run.West, ("ew", "Orchid"), ("nw", "Birch"));
        ReferenceWitnessDiscovery discovery = run.Discovery(CancellationToken.None, CancellationToken.None);
        discovery.TryCollisions(out List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions, out _).ShouldBeTrue();

        discovery.SettleFromPatients(collisions).ShouldNotBeNull().Outcome.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>();
    }

    private static readonly string[] WitnessedIds = ["en", "ew"];

    private static readonly string[] SharedIds = ["x"];

    // Every owner holds x and y, and stores x in every spelling under every base: every pair is witnessed by x, with y as a
    // name control, but no owner stores a reference to a second id of its own, so no list of two own Patients can be drawn.
    private static void EveryPairWitnessedByOneId(Run run)
    {
        foreach (ShardDescriptor owner in run.Owners)
        {
            run.Patients(owner, ("x", "Orchid"), ("y", "Birch"));
            run.Observations(owner, [.. SharedIds.SelectMany(id => run.EverySpelling(owner, id))]);
        }
    }

    // The caller's cancellation must throw; the deadline must settle on the budget bound, never on absence or witnesses.
    private static void ShouldObserve(bool callerCancels, Func<ReferenceWitnessDiscovery.Result> decide)
    {
        if (callerCancels)
        {
            Should.Throw<OperationCanceledException>(() => decide());
        }
        else
        {
            ShouldBeTheBudgetBound(decide());
        }
    }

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
        private readonly List<CancellationTokenSource> _sources = [];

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

        // Every owner pair as a run with its deadline ahead enumerates them, intersecting each pair once.
        public List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> Collisions()
        {
            ReferenceWitnessDiscovery live = Discovery(CancellationToken.None, CancellationToken.None);
            live.TryCollisions(out List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions, out _).ShouldBeTrue();
            live.PairsIntersected.ShouldBe(3);
            return collisions;
        }

        // A discovery whose caller cancels, or whose deadline passes, when its checkpoint is reached for the nth time.
        public (ReferenceWitnessDiscovery Discovery, CancellationTokenSource Arriving) CancelledAt(string point, int nth, bool callerCancels)
        {
            var caller = new CancellationTokenSource();
            var deadline = new CancellationTokenSource();
            _sources.Add(caller);
            _sources.Add(deadline);
            CancellationTokenSource arriving = callerCancels ? caller : deadline;
            ReferenceWitnessDiscovery discovery = Discovery(caller.Token, deadline.Token);
            int reached = 0;
            discovery.Checkpoint = at =>
            {
                if (at == point && ++reached == nth)
                {
                    arriving.Cancel();
                }
            };
            return (discovery, arriving);
        }

        // As production links them: the run's token carries the caller's cancellation as well as the deadline.
        public ReferenceWitnessDiscovery Discovery(CancellationToken caller, CancellationToken deadline)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline);
            _sources.Add(linked);
            ReferenceProbeBudget budget = ReferenceProbeBudget.ForOneRun();
            ShardCapabilitySnapshot start = _rig.Refresher.Current;
            return new ReferenceWitnessDiscovery(
                start,
                new ReferenceProbeClient(_router.ForRequest(budget), budget, _rig.Registry),
                Inventory,
                new ReferenceStep(ReferencePathTerms.InShardIdOrder(start.Descriptors)[0]),
                caller,
                linked.Token);
        }

        public async ValueTask DisposeAsync()
        {
            _router.Dispose();
            _sources.ForEach(source => source.Dispose());
            await _rig.DisposeAsync();
        }

        private static ReferenceRow Row(ShardDescriptor owner, ResourceType type, string id, string json) =>
            ReferenceRow.Read(new ShardEntry(new ResourceKey(owner.Id, type, ResourceId.Parse(id)), "1", null, Encoding.UTF8.GetBytes(json)));
    }
}
