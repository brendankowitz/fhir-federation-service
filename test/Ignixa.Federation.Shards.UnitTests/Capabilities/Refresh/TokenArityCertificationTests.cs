using System.Text;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// The token stage's witness discovery, before any token probe: from complete inventories it finds every owner's token
/// lists and every reference witness's reverse-chain terminal, or settles why not, with no I/O. Missing witnesses keep the
/// reference view; once the run's deadline has passed it settles on the budget bound instead, never on witnesses; the caller's
/// cancellation propagates.
/// </summary>
public sealed class TokenArityCertificationTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");

    [Fact]
    public async Task CompleteInventories_GiveEveryOwnerItsTokenListsAndEveryWitnessATerminal()
    {
        await using var run = new Run();
        run.Complete();

        var (lists, terminals, missing) = run.Certification(CancellationToken.None, CancellationToken.None).Discover(run.Witnesses());

        missing.ShouldBeNull();
        lists.ShouldNotBeNull().Keys.ShouldBe(run.Owners.Select(owner => owner.Id), ignoreOrder: true);
        lists[run.East.Id].Select(list => list.Parameter.Label).ShouldBe(["token-list Patient._id", "token-list Observation._id", "token-list Observation.code"]);
        lists[run.East.Id].ShouldAllBe(list => list.Arms.Length == TokenListRule.Arms);
        terminals.ShouldNotBeNull().Values.ShouldBe(["east-for", "west-for"], ignoreOrder: true);
    }

    /// <summary>The first owner in shard-id order with too few Patients is named against its partner, for the Patient _id list.</summary>
    [Fact]
    public async Task AnOwnerWithTooFewPatients_IsMissingItsPatientIdList()
    {
        await using var run = new Run();
        run.Complete(westPatients: 4);

        var (_, _, missing) = run.Certification(CancellationToken.None, CancellationToken.None).Discover(run.Witnesses());

        ReferenceCertificationOutcome.NoWitnesses absent = missing.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>();
        (absent.Owner, absent.Other, absent.Missing).ShouldBe((run.West, run.East, "token-list Patient._id"));
    }

    /// <summary>Every Observation carrying the same code proves no code list: the code list is missing.</summary>
    [Fact]
    public async Task OneSharedCode_IsMissingTheCodeList()
    {
        await using var run = new Run();
        run.Complete(sharedCode: true);

        var (_, _, missing) = run.Certification(CancellationToken.None, CancellationToken.None).Discover(run.Witnesses());

        missing.ShouldBeOfType<ReferenceCertificationOutcome.NoWitnesses>().Missing.ShouldBe("token-list Observation.code");
    }

    [Fact]
    public async Task APassedDeadline_SettlesOnTheBudgetBound_NotOnWitnesses()
    {
        await using var run = new Run();
        run.Complete();

        var (lists, _, missing) = run.Certification(CancellationToken.None, new CancellationToken(canceled: true)).Discover(run.Witnesses());

        lists.ShouldBeNull();
        missing.ShouldBeOfType<ReferenceCertificationOutcome.NotWithinBound>().Bound.ShouldBe(InventoryEnd.Budget);
    }

    [Fact]
    public async Task ACallerCancellation_Propagates()
    {
        await using var run = new Run();
        run.Complete();
        var cancelled = new CancellationToken(canceled: true);

        Should.Throw<OperationCanceledException>(() => run.Certification(cancelled, cancelled).Discover(run.Witnesses()));
    }

    // Three owners, each with a complete hand-filled inventory; east and west are the witness pair, north is east's partner.
    private sealed class Run : IAsyncDisposable
    {
        private readonly RefreshRig _rig = new();
        private readonly MultiShardHttpClient _router;
        private readonly ReferenceInventory _inventory;

        public Run()
        {
            _router = PrototypeRig.Route(_rig.Registry);
            _inventory = new ReferenceInventory(_rig.Registry);
        }

        public ShardDescriptor East => _rig.East;

        public ShardDescriptor West => _rig.West;

        public IEnumerable<ShardDescriptor> Owners => _rig.Registry.Shards;

        // Five Patients (the shared one first) and six Observations with their own codes on every owner, unless told otherwise;
        // each owner's first Observation stores its partner's absolute spelling of the shared Patient.
        public void Complete(int westPatients = 5, bool sharedCode = false)
        {
            foreach (ShardDescriptor owner in Owners)
            {
                int patients = owner == West ? westPatients : 5;
                string partnerUrl = _rig.Registry.FullUrl(new ResourceKey((owner == West ? East : West).Id, Patient, ResourceId.Parse("x")));
                _inventory.Patients[owner.Id] = new ShardInventory(
                    [.. Enumerable.Range(0, patients).Select(i => i == 0 ? "x" : $"{owner.Id.Value}-p{i}")
                        .Select(id => Row(owner, Patient, id, $$"""{"resourceType":"Patient","id":"{{id}}","name":[{"family":"F{{id}}"}]}"""))],
                    InventoryEnd.Complete);
                _inventory.Observations[owner.Id] = new ShardInventory(
                    [.. Enumerable.Range(0, 6).Select(i => (Id: i == 0 ? $"{owner.Id.Value}-for" : $"{owner.Id.Value}-o{i}", Subject: i == 0 ? partnerUrl : "Patient/x", Code: sharedCode ? "c" : $"c{i}"))
                        .Select(o => Row(owner, Observation, o.Id, $$$"""{"resourceType":"Observation","id":"{{{o.Id}}}","code":{"coding":[{"code":"{{{o.Code}}}"}]},"subject":{"reference":"{{{o.Subject}}}"}}"""))],
                    InventoryEnd.Complete);
            }
        }

        public ReferenceWitnessSet Witnesses()
        {
            var east = new ReferenceWitness(East, West, ResourceId.Parse("x"), "Fx");
            var west = new ReferenceWitness(West, East, ResourceId.Parse("x"), "Fx");
            return new ReferenceWitnessSet([(east, west)], Owners.ToDictionary(owner => owner.Id, owner => owner == East ? West : East), new Dictionary<ShardId, IReadOnlyList<(ReferenceListPattern, ResourceKey[])>>());
        }

        public TokenArityCertification Certification(CancellationToken caller, CancellationToken deadline)
        {
            ReferenceProbeBudget budget = ReferenceProbeBudget.ForOneRun();
            ShardCapabilitySnapshot start = _rig.Refresher.Current;
            return new TokenArityCertification(
                _router,
                new ReferenceProbeClient(_router.ForRequest(budget), budget, _rig.Registry),
                start,
                _inventory,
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
