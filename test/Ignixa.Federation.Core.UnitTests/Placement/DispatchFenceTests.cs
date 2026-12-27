using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// Checks the dispatch-fence values: the fence procedure, egress membership, acknowledgements, termination evidence and
/// the completed <see cref="DispatchFenceProof"/>, including which dispatches a proof covers.
/// </summary>
public sealed class DispatchFenceTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly string Hash = new('a', 64);
    private static readonly string OtherHash = new('b', 64);
    private static readonly Guid FenceId = Guid.NewGuid();
    private static readonly Guid ActivationId = Guid.NewGuid();
    private static readonly ProcessIncarnation Alpha = ProcessIncarnation.New();
    private static readonly ProcessIncarnation Beta = ProcessIncarnation.New();
    private static readonly DispatchEpoch EastPrior = new(East, 4);
    private static readonly DispatchEpoch WestPrior = new(West, 9);
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);

    [Fact]
    public void ShardFence_IsClosedExactlyWhileAFenceHoldsIt()
    {
        var open = new ShardDispatchFence(EastPrior, null);
        var closed = new ShardDispatchFence(EastPrior.Next(), FenceId);

        open.IsClosed.ShouldBeFalse();
        open.Shard.ShouldBe(East);
        closed.IsClosed.ShouldBeTrue();
        closed.ClosedByFence.ShouldBe(FenceId);
        Should.Throw<ArgumentException>(() => new ShardDispatchFence(EastPrior, Guid.Empty));
        Should.Throw<ArgumentNullException>(() => new ShardDispatchFence(null!, null));
    }

    [Fact]
    public void EgressMember_CarriesATerminationHashExactlyWhenRemoved()
    {
        new EgressMember(Alpha, "aks-node-1/abc", ActivationId, EgressMemberState.Joined, null)
            .TerminationEvidenceHash.ShouldBeNull();
        new EgressMember(Alpha, "aks-node-1/abc", ActivationId, EgressMemberState.Removed, Hash)
            .TerminationEvidenceHash.ShouldBe(Hash);

        Should.Throw<ArgumentException>(() => new EgressMember(Alpha, "i", ActivationId, EgressMemberState.Removed, null));
        Should.Throw<ArgumentException>(() => new EgressMember(Alpha, "i", ActivationId, EgressMemberState.Joined, Hash));
        Should.Throw<ArgumentException>(() => new EgressMember(Alpha, "i", ActivationId, EgressMemberState.Removed, "not-a-hash"));
        Should.Throw<ArgumentOutOfRangeException>(() => new EgressMember(Alpha, "i", ActivationId, default, null));
        Should.Throw<ArgumentException>(() => new EgressMember(Alpha, " ", ActivationId, EgressMemberState.Joined, null));
        Should.Throw<ArgumentException>(() => new EgressMember(Alpha, "i", Guid.Empty, EgressMemberState.Joined, null));
    }

    // Test 22.
    [Fact]
    public void FenceProcedure_RefusesADuplicateShardAnEmptySnapshotOrAnEmptyId()
    {
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [EastPrior, new DispatchEpoch(East, 7)], [Alpha]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [], [Alpha]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [EastPrior], []));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [EastPrior], [Alpha, Alpha]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [EastPrior, null!], [Alpha]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, ActivationId, [EastPrior], [Alpha, null!]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(Guid.Empty, ActivationId, [EastPrior], [Alpha]));
        Should.Throw<ArgumentException>(() => new FenceProcedure(FenceId, Guid.Empty, [EastPrior], [Alpha]));
    }

    [Fact]
    public void FenceProcedure_HoldsPriorEpochsInCanonicalShardOrder()
    {
        var procedure = new FenceProcedure(FenceId, ActivationId, [WestPrior, EastPrior], [Beta, Alpha]);

        procedure.Prior.ShouldBe([EastPrior, WestPrior]);
        procedure.MembershipSnapshot.ShouldBe([Alpha, Beta], ignoreOrder: true);
    }

    // Test 23.
    [Fact]
    public void Proof_RefusesASnapshotMemberThatIsMissingOrAccountedForTwice()
    {
        FenceProcedure procedure = Procedure([EastPrior], Alpha, Beta);

        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior.Next())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next()), Ack(Alpha, EastPrior.Next()), Ack(Beta, EastPrior.Next())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next()), Ack(Beta, EastPrior.Next())], [End(Alpha)], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Beta, EastPrior.Next())], [End(Alpha), End(Alpha)], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [], [], Hash));

        var proof = new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior.Next())], [End(Beta)], Hash);
        proof.Acknowledgements.Single().Incarnation.ShouldBe(Alpha);
        proof.Terminations.Single().Incarnation.ShouldBe(Beta);
    }

    [Fact]
    public void Proof_RefusesEvidenceFromAProcessOutsideTheSnapshot()
    {
        FenceProcedure procedure = Procedure([EastPrior], Alpha);
        ProcessIncarnation outsider = ProcessIncarnation.New();

        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next()), Ack(outsider, EastPrior.Next())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next())], [End(outsider)], Hash));
    }

    [Fact]
    public void Proof_RefusesAnAcknowledgementForAnotherFenceOrOfTheWrongEpoch()
    {
        FenceProcedure procedure = Procedure([EastPrior], Alpha);

        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next(), Guid.NewGuid())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior)], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior.Next().Next())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [Ack(Alpha, WestPrior.Next())], [], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior.Next())], [], "drained"));
    }

    [Fact]
    public void Proof_OverSeveralShards_NeedsEachUnterminatedMemberAcknowledgedOnEveryShard()
    {
        FenceProcedure procedure = Procedure([EastPrior, WestPrior], Alpha, Beta);

        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next())], [End(Beta)], Hash));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(
            procedure, [Ack(Alpha, EastPrior.Next()), Ack(Alpha, WestPrior.Next()), Ack(Beta, EastPrior.Next())], [], Hash));

        new DispatchFenceProof(procedure, [Ack(Alpha, EastPrior.Next()), Ack(Alpha, WestPrior.Next())], [End(Beta)], Hash)
            .Acknowledgements.Count.ShouldBe(2);
    }

    // Test 24.
    [Fact]
    public void Acknowledgement_RefusesOverlappingListsADuplicateDispatchOrAMalformedHash()
    {
        Guid dispatch = Guid.NewGuid();
        Guid other = Guid.NewGuid();

        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [dispatch], [other, dispatch], Hash));
        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [dispatch, dispatch], [], Hash));
        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [], [other, other], Hash));
        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [Guid.Empty], [], Hash));
        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [], [], Hash.ToUpperInvariant()));
        Should.Throw<ArgumentException>(() => new EgressAcknowledgement(Guid.Empty, Alpha, EastPrior.Next(), [], [], Hash));

        var acknowledgement = new EgressAcknowledgement(FenceId, Alpha, EastPrior.Next(), [dispatch], [other], Hash);
        acknowledgement.NotSent.ShouldBe([dispatch]);
        acknowledgement.PossiblySent.ShouldBe([other]);
    }

    [Fact]
    public void Termination_RefusesVmssWithoutAnOperatorApproval()
    {
        Should.Throw<ArgumentException>(() => new TerminationEvidence(Alpha, TerminationPlatform.VmssInstance, Hash, null));
        Should.Throw<ArgumentException>(() => new TerminationEvidence(Alpha, TerminationPlatform.VmssInstance, Hash, "approved"));
        Should.Throw<ArgumentException>(() => new TerminationEvidence(Alpha, TerminationPlatform.AksContainer, "terminated", null));
        Should.Throw<ArgumentOutOfRangeException>(() => new TerminationEvidence(Alpha, default, Hash, null));

        new TerminationEvidence(Alpha, TerminationPlatform.VmssInstance, Hash, OtherHash).OperatorApprovalHash.ShouldBe(OtherHash);
        new TerminationEvidence(Alpha, TerminationPlatform.AksContainer, Hash, null).OperatorApprovalHash.ShouldBeNull();
    }

    // Test 25. Every state is a distinct admission, permit and dispatch: one fence covers all of an activation's
    // dispatches on a fenced shard by epoch, not by identity.
    [Theory]
    [InlineData("at-prior", true)]
    [InlineData("below-prior", true)]
    [InlineData("second-fenced-shard-at-its-prior", true)]
    [InlineData("above-prior", false)]
    [InlineData("second-fenced-shard-above-its-prior", false)]
    [InlineData("unfenced-shard", false)]
    [InlineData("another-activation", false)]
    [InlineData("no-authority", false)]
    public void Covers_OnlyAnAuthorityOfTheActivationAtOrBelowItsFencedShardsPriorEpoch(string dispatch, bool covered)
    {
        DispatchFenceProof eastOnly = Proof([EastPrior]);
        DispatchFenceProof eastAndWest = Proof([EastPrior, WestPrior]);

        (DispatchFenceProof proof, DispatchState state) = dispatch switch
        {
            "at-prior" => (eastOnly, Dispatched(ActivationId, EastPrior)),
            "below-prior" => (eastOnly, Dispatched(ActivationId, new DispatchEpoch(East, 1))),
            "second-fenced-shard-at-its-prior" => (eastAndWest, Dispatched(ActivationId, WestPrior)),
            "above-prior" => (eastOnly, Dispatched(ActivationId, EastPrior.Next())),
            "second-fenced-shard-above-its-prior" => (eastAndWest, Dispatched(ActivationId, WestPrior.Next())),
            "unfenced-shard" => (eastOnly, Dispatched(ActivationId, new DispatchEpoch(West, EastPrior.Value))),
            "another-activation" => (eastOnly, Dispatched(Guid.NewGuid(), EastPrior)),
            "no-authority" => (eastOnly, Claimed(East)),
            _ => throw new ArgumentOutOfRangeException(nameof(dispatch), dispatch, null),
        };

        proof.Covers(state).ShouldBe(covered);
    }

    private static FenceProcedure Procedure(DispatchEpoch[] prior, params ProcessIncarnation[] members) =>
        new(FenceId, ActivationId, prior, members);

    // A fence whose only member, Alpha, acknowledged it on every fenced shard.
    private static DispatchFenceProof Proof(DispatchEpoch[] prior) =>
        new(Procedure(prior, Alpha), [.. prior.Select(epoch => Ack(Alpha, epoch.Next()))], [], Hash);

    private static EgressAcknowledgement Ack(ProcessIncarnation member, DispatchEpoch installed, Guid? fenceId = null) =>
        new(fenceId ?? FenceId, member, installed, [], [], Hash);

    private static TerminationEvidence End(ProcessIncarnation member) =>
        new(member, TerminationPlatform.AksContainer, Hash, null);

    private static DispatchState Claimed(ShardAlias shard)
    {
        var identity = new QualifiedIdentity(shard, ResourceType.Parse("Patient"), ResourceId.Parse("x"));
        return new DispatchState(new AdmissionBinding(Hash, Guid.NewGuid(), Hash, new Target(shard, 1, 3), DispatchInteraction.Update, [identity]));
    }

    private static DispatchState Dispatched(Guid activationId, DispatchEpoch epoch)
    {
        DispatchState claimed = Claimed(epoch.Shard);
        var scope = new DispatchScope(activationId, claimed.Binding.AdmissionId, Guid.NewGuid(), Guid.NewGuid());
        var authority = new PermitBinding(scope, epoch, Alpha, new BackendLineage(epoch.Shard, Guid.NewGuid(), 1), Hash);
        return claimed.Authorize(new ClaimAuthorization(claimed, authority, Hash), Deadline);
    }
}
