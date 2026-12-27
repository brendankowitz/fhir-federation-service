using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// The original live holder's NotSent settles a dispatch without a fence: it completes from Dispatched and resolves
/// from Unknown, and only on the exact locked read whose sealed permit the holder consumed.
/// </summary>
public sealed class NotSentProofTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly QualifiedIdentity X = new(East, ResourceType.Parse("Patient"), ResourceId.Parse("x"));
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string LedgerKey = new('b', 64);
    private static readonly string ConsumptionHash = new('d', 64);
    private static readonly string NotSentHash = new('1', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly PermitBinding Authority = new(
        Scope, new DispatchEpoch(East, 4), ProcessIncarnation.New(), new BackendLineage(East, Guid.NewGuid(), 2), new string('f', 64));
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);

    [Fact]
    public void ResolveNotSent_TakesUnknownToResolved_AndLiftsTheBarrier()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);

        DispatchState resolved = unknown.ResolveNotSent(NotSent(unknown, holder));

        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.ResolutionBasis.ShouldBe(ResolutionBasis.HolderNotSent);
        resolved.Binding.ShouldBeSameAs(unknown.Binding);
        resolved.Blocks([X]).ShouldBeFalse();
        unknown.Blocks([X]).ShouldBeTrue();
        unknown.ResolutionBasis.ShouldBeNull();
    }

    [Fact]
    public void Complete_WithTheHoldersNotSent_Completes()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof notSent = NotSent(dispatched, holder);

        DispatchState completed = dispatched.Complete(new CompletionProof(dispatched, holder, notSent.Finished, notSent.Outcome));

        completed.Transition.ShouldBe(EvidenceTransitions.Completed);
        completed.Blocks([X]).ShouldBeFalse();
        notSent.Outcome.Fact.ShouldBe(DispatchFact.DefinitelyNotApplied);
        notSent.Outcome.Certification.ShouldBeSameAs(notSent.Certification);
        notSent.Certification.Basis.ShouldBe(WholeDispatchBasis.HolderNotSent);
        notSent.Certification.Scope.ShouldBe(Scope);
    }

    [Fact]
    public void NotSentProof_RefusesAFinishedRecordForAnotherScopeOrOfAnotherFact()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        var other = new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Scope.PermitId, Guid.NewGuid());

        Should.Throw<InvalidOperationException>(() =>
            new NotSentProof(dispatched, holder, Finished(other), NotSentHash, NotSentReason.FenceClosed));
        Should.Throw<InvalidOperationException>(() => new NotSentProof(
            dispatched, holder, new DispatchEvidence(Scope, DispatchFact.Applied, Fingerprint), NotSentHash, NotSentReason.FenceClosed));
    }

    [Fact]
    public void NotSentProof_RefusesANonHolder()
    {
        (DispatchState dispatched, _) = LiveDispatch();
        (_, ConsumedCapability otherIssuance) = LiveDispatch();
        var forged = new ConsumedCapability(Authority, ConsumptionHash, RandomNumberGenerator.GetBytes(PermitCommitment.NonceSize));

        Should.Throw<InvalidOperationException>(() => NotSent(dispatched, otherIssuance));
        Should.Throw<InvalidOperationException>(() => NotSent(dispatched, forged));
        Should.Throw<InvalidOperationException>(() => NotSent(dispatched.RecordUnknown(After, Skew), forged));
    }

    [Fact]
    public void ResolveNotSent_RefusesAProofOnAnotherLockedRead()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);
        DispatchState restored = Restore(unknown);

        Should.Throw<InvalidOperationException>(() => unknown.ResolveNotSent(NotSent(dispatched, holder)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveNotSent(NotSent(restored, holder)));
        Should.Throw<InvalidOperationException>(() => restored.ResolveNotSent(NotSent(unknown, holder)));
        Should.Throw<InvalidOperationException>(() => dispatched.ResolveNotSent(NotSent(dispatched, holder)));
        Should.Throw<ArgumentNullException>(() => unknown.ResolveNotSent(null!));

        restored.ResolveNotSent(NotSent(restored, holder)).Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void Complete_RefusesACompletionProofOnAnotherLockedRead()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState restored = Restore(dispatched);
        NotSentProof notSent = NotSent(restored, holder);

        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(restored, holder, notSent.Finished, notSent.Outcome)));

        restored.Complete(new CompletionProof(restored, holder, notSent.Finished, notSent.Outcome))
            .Transition.ShouldBe(EvidenceTransitions.Completed);
    }

    [Fact]
    public void Complete_RefusesTheHoldersNotSentBuiltOnARestoredCopyOfTheRead()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof onCopy = NotSent(Restore(dispatched), holder);

        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, onCopy.Finished, onCopy.Outcome)));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_RefusesTheHoldersNotSentBuiltOnTheUnknownSuccessor()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof onUnknown = NotSent(dispatched.RecordUnknown(After, Skew), holder);

        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, onUnknown.Finished, onUnknown.Outcome)));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_RefusesTheHoldersNotSentBesideAnotherFinishedRecord()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof notSent = NotSent(dispatched, holder);

        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), notSent.Outcome)));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_AcceptsTheHoldersNotSentOnTheSameReadWithItsOwnFinishedRecord()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof notSent = NotSent(dispatched, holder);

        DispatchState completed = dispatched.Complete(new CompletionProof(dispatched, holder, notSent.Finished, notSent.Outcome));

        completed.Transition.ShouldBe(EvidenceTransitions.Completed);
        completed.Blocks([X]).ShouldBeFalse();
    }

    [Fact]
    public void NotSentProof_RefusesALockedReadThatIsNotDispatchedOrUnknown()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState claimed = Claim();
        DispatchState completed = dispatched.Complete(
            new CompletionProof(dispatched, holder, Finished(Scope), new DispatchEvidence(Scope, DispatchFact.Applied, Fingerprint)));
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);
        DispatchState resolved = unknown.ResolveNotSent(NotSent(unknown, holder));

        Should.Throw<InvalidOperationException>(() => NotSent(claimed, holder));
        Should.Throw<InvalidOperationException>(() => NotSent(completed, holder));
        Should.Throw<InvalidOperationException>(() => NotSent(resolved, holder));
    }

    [Fact]
    public void NotSentProof_RefusesMalformedInputs()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();

        Should.Throw<ArgumentNullException>(() => new NotSentProof(null!, holder, Finished(Scope), NotSentHash, NotSentReason.FenceClosed));
        Should.Throw<ArgumentNullException>(() => new NotSentProof(dispatched, null!, Finished(Scope), NotSentHash, NotSentReason.FenceClosed));
        Should.Throw<ArgumentNullException>(() => new NotSentProof(dispatched, holder, null!, NotSentHash, NotSentReason.FenceClosed));
        Should.Throw<ArgumentNullException>(() => new NotSentProof(dispatched, holder, Finished(Scope), null!, NotSentReason.FenceClosed));
        Should.Throw<ArgumentException>(() => new NotSentProof(dispatched, holder, Finished(Scope), "abc", NotSentReason.FenceClosed));
        Should.Throw<ArgumentException>(() =>
            new NotSentProof(dispatched, holder, Finished(Scope), new string('A', 64), NotSentReason.FenceClosed));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new NotSentProof(dispatched, holder, Finished(Scope), NotSentHash, (NotSentReason)0));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new NotSentProof(dispatched, holder, Finished(Scope), NotSentHash, (NotSentReason)99));
    }

    [Theory]
    [InlineData(nameof(NotSentReason.FenceClosed))]
    [InlineData(nameof(NotSentReason.EpochMismatch))]
    [InlineData(nameof(NotSentReason.HolderAbandonedBeforeHandoff))]
    public void NotSentProof_AcceptsEachDeclaredReason(string reason)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();

        var proof = new NotSentProof(dispatched, holder, Finished(Scope), NotSentHash, Enum.Parse<NotSentReason>(reason));

        proof.Outcome.ContentHash.ShouldBe(NotSentHash);
        proof.Certification.ContentHash.ShouldBe(NotSentHash);
    }

    [Fact]
    public void Resolve_RefusesTheHoldersNotSent_WhichSettlesOnlyThroughResolveNotSent()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(), NotSent(unknown, holder).Outcome));
    }

    private static NotSentProof NotSent(DispatchState locked, ConsumedCapability holder) =>
        new(locked, holder, Finished(Scope), NotSentHash, NotSentReason.FenceClosed);

    private static DispatchEvidence Finished(DispatchScope scope) => new(scope, DispatchFact.Finished, LedgerKey);

    private static DispatchState Claim() =>
        new(new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, new Target(East, 1, 3), DispatchInteraction.Update, [X]));

    private static (DispatchState Dispatched, ConsumedCapability Holder) LiveDispatch()
    {
        DispatchState claimed = Claim();
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        return (dispatched, authorization.Permit.Consume(ConsumptionHash));
    }

    private static DispatchState Restore(DispatchState persisted) => DispatchState.Restore(
        persisted.Binding, persisted.Transition, persisted.SendDeadline, persisted.PermitCommitment, persisted.Authority);

    // A fence on East whose only member acknowledged it, listing this dispatch as possibly sent.
    private static DispatchFenceProof Fence()
    {
        var fenceId = Guid.NewGuid();
        var procedure = new FenceProcedure(fenceId, Scope.ActivationId, [Authority.Epoch], [Authority.Incarnation]);
        var acknowledgement = new EgressAcknowledgement(
            fenceId, Authority.Incarnation, Authority.Epoch.Next(), [], [Scope.DispatchId], ConsumptionHash);
        return new(procedure, [acknowledgement], [], LedgerKey);
    }
}
