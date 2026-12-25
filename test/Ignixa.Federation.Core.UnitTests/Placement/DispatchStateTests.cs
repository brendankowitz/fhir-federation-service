using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class DispatchStateTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly Target Owner = new(East, 1, 3);
    private static readonly QualifiedIdentity X = Patient("x");
    private static readonly QualifiedIdentity Y = Patient("y");
    private static readonly QualifiedIdentity Z = Patient("z");
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string LedgerKey = new('b', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);

    [Fact]
    public void Continuation_RequiresFencedReauthorizationAndPreservesTheOriginalBindingOnce()
    {
        DispatchState claimed = Claim(X);
        claimed.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(Scope, Deadline, Fingerprint, false, true));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(Scope, Deadline, Fingerprint, true, false));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(Scope, Deadline, new string('c', 64), true, true));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(OtherScope(1), Deadline, Fingerprint, true, true));
        DispatchState dispatched = claimed.Authorize(Scope, Deadline, Fingerprint, true, true);
        dispatched.Transition.ShouldBe(EvidenceTransitions.Dispatched);
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.Binding.ShouldBeSameAs(claimed.Binding);
        dispatched.Binding.Identities.Single().ShouldBe(X);
        dispatched.Binding.Target.ShouldBe(Owner);
        dispatched.Binding.Fingerprint.ShouldBe(Fingerprint);
        dispatched.Binding.AdmissionId.ShouldBe(Scope.AdmissionId);
        Should.Throw<InvalidOperationException>(() => dispatched.Authorize(OtherScope(2), Deadline, Fingerprint, true, true));
    }

    [Fact]
    public void RecordUnknown_OnlyAfterDeadlinePlusSkew_PreservesScopeAndBarriersWithoutFenceOrPermit()
    {
        DispatchState dispatched = Dispatch(X);
        Should.Throw<InvalidOperationException>(() => dispatched.RecordUnknown(Deadline, Skew));
        Should.Throw<InvalidOperationException>(() => dispatched.RecordUnknown(After.AddTicks(-1), Skew));
        Should.Throw<ArgumentOutOfRangeException>(() => dispatched.RecordUnknown(After, -Skew));
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);
        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        unknown.Binding.ShouldBeSameAs(dispatched.Binding);
        unknown.Scope.ShouldBe(Scope);
        unknown.Blocks([X]).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => unknown.Authorize(OtherScope(2), Deadline, Fingerprint, true, true));
        Should.Throw<InvalidOperationException>(() => unknown.RecordUnknown(After, Skew));
        typeof(DispatchState).GetMethod(nameof(DispatchState.RecordUnknown))!.ReturnType.ShouldBe(typeof(DispatchState));
    }

    [Fact]
    public void Resolve_AttributionOrLocalDrainAloneCannotResolveUnknown()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(null, attributableOutcome: true));
        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(Scope, ["egress"], ""));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(Scope, [], "backend"));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(OtherScope(2)), true));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope), false));
        unknown.Resolve(Fence(Scope), true).Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void LateApplied_OnlyOriginalFinishedConsumedCertifiedSuccessAndFirstResolutionWins()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        var proof = new LateAppliedProof(Scope, true, true, true, true);
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(new LateAppliedProof(Scope, false, true, true, true)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(new LateAppliedProof(Scope, true, false, true, true)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(new LateAppliedProof(Scope, true, true, false, true)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(new LateAppliedProof(Scope, true, true, true, false)));
        DispatchState resolved = unknown.ResolveLateApplied(proof);
        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => resolved.Resolve(Fence(Scope), true));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope), true).ResolveLateApplied(proof));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void LateApplied_RejectsAnyScopeMismatch(int changed)
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        var proof = new LateAppliedProof(OtherScope(changed), true, true, true, true);
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(proof));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Barrier_IgnoresLedgerKeyAndInteractionAndBlocksWholeOverlappingTransactions(bool unknown)
    {
        QualifiedIdentity[] frozen = [X, Y];
        DispatchState state = Dispatch(frozen);
        frozen[1] = Z;
        if (unknown)
        {
            state = state.RecordUnknown(After, Skew);
        }

        state.Blocks([Patient("x")]).ShouldBeTrue();
        state.Blocks([Z, Patient("y")]).ShouldBeTrue();
        state.Blocks([Z]).ShouldBeFalse();
        state.Blocks([new QualifiedIdentity(ShardAlias.Parse("p9xm"), X.Type, X.Id)]).ShouldBeFalse();
        state.Blocks([new QualifiedIdentity(East, ResourceType.Parse("Observation"), X.Id)]).ShouldBeFalse();
        Dispatch(X).Blocks([Y]).ShouldBeFalse();
        Dispatch(X).Blocks([Y, X]).ShouldBeTrue();
    }

    private static DispatchScope OtherScope(int changed) => new(
        changed == 0 ? Guid.NewGuid() : Scope.ActivationId,
        changed == 1 ? Guid.NewGuid() : Scope.AdmissionId,
        changed == 2 ? Guid.NewGuid() : Scope.PermitId,
        changed == 3 ? Guid.NewGuid() : Scope.DispatchId);

    private static DispatchFenceProof Fence(DispatchScope scope) => new(scope, ["egress"], "backend");

    private static DispatchState Claim(params QualifiedIdentity[] identities) =>
        new(new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, identities));

    private static DispatchState Dispatch(params QualifiedIdentity[] identities) =>
        Claim(identities).Authorize(Scope, Deadline, Fingerprint, true, true);

    private static QualifiedIdentity Patient(string id) => new(East, ResourceType.Parse("Patient"), ResourceId.Parse(id));
}
