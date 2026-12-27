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
    private static readonly string ConsumptionHash = new('d', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);

    [Fact]
    public void Binding_CarriesEachCreateTargetsSentinelBesideIt()
    {
        SentinelId sentinel = SentinelId.New();

        var binding = new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, [X, Y],
            new Dictionary<QualifiedIdentity, SentinelId> { [X] = sentinel });

        binding.Sentinels.Count.ShouldBe(1);
        binding.Sentinels[X].ShouldBe(sentinel);
        binding.SentinelIdentities.ShouldBe([sentinel.For(X)]);
        binding.Identities.ShouldBe([X, Y], ignoreOrder: true);
    }

    [Fact]
    public void Binding_WithoutSentinels_HasNone()
    {
        new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, [X]).Sentinels.ShouldBeEmpty();
        new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, [X], new Dictionary<QualifiedIdentity, SentinelId>())
            .SentinelIdentities.ShouldBeEmpty();
    }

    [Fact]
    public void Binding_RefusesAMissingSentinelOrOneWhoseTargetIsNotBound()
    {
        Should.Throw<ArgumentException>(() => Bind([X], new() { [Y] = SentinelId.New() }));
        Should.Throw<ArgumentException>(() => Bind([X], new() { [X] = null! }));
    }

    [Fact]
    public void Binding_RefusesTheSameSentinelForTwoTargets()
    {
        SentinelId sentinel = SentinelId.New();

        Should.Throw<ArgumentException>(() => Bind([X, Y], new() { [X] = sentinel, [Y] = sentinel }));
    }

    [Fact]
    public void Binding_RefusesASentinelThatIsAlsoABoundIdentity()
    {
        SentinelId sentinel = SentinelId.New();

        // Refused as a reserved identity before the overlap is even considered: a sentinel is never a bound identity.
        Should.Throw<ArgumentException>(() => Bind([X, sentinel.For(X)], new() { [X] = sentinel }));
    }

    [Theory]
    [InlineData("ixfed-s-0123456789abcdef0123456789abcdef")]
    [InlineData("ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("IXFED-S-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("ixfed-anything")]
    public void Binding_RefusesAnIdentityInTheReservedNamespace(string id)
    {
        ArgumentException failure = Should.Throw<ArgumentException>(() => Bind([X, Patient(id)], []));

        failure.Message.ShouldNotContain(id, Case.Insensitive);
    }

    [Fact]
    public void RecoveryActor_CannotConstructResolutionProofsFromIdentifiersOrAssertions()
    {
        typeof(DispatchFenceProof).GetConstructors().ShouldBeEmpty();
        typeof(LateAppliedProof).GetConstructors().ShouldBeEmpty();
        typeof(CompletionProof).GetConstructors().ShouldBeEmpty();
        typeof(ConsumedCapability).GetConstructors().ShouldBeEmpty();
        typeof(ClaimAuthorization).GetConstructors().ShouldBeEmpty();
        typeof(DispatchEvidence).GetConstructors().ShouldBeEmpty();
        typeof(WholeDispatchCertification).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void Resolution_CannotMixEvidenceFromDifferentDispatches()
    {
        (DispatchState unknown, ConsumedCapability consumed) = LateDispatch();
        DispatchScope other = OtherScope(3);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope), Applied(other)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, consumed, Finished(other), Applied(Scope))));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, consumed, Finished(Scope), Applied(other))));
        unknown.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Continuation_RequiresFencedReauthorizationAndPreservesTheOriginalBindingOnce()
    {
        DispatchState claimed = Claim(X);
        claimed.Blocks([X]).ShouldBeFalse();
        var authorization = new ClaimAuthorization(claimed, Scope, Fingerprint);
        Should.Throw<InvalidOperationException>(() => Claim(Y).Authorize(authorization, Deadline));
        Should.Throw<InvalidOperationException>(() => Claim(X).Authorize(authorization, Deadline));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(new(claimed, Scope, new string('c', 64)), Deadline));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(new(claimed, OtherScope(1), Fingerprint), Deadline));
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        dispatched.Transition.ShouldBe(EvidenceTransitions.Dispatched);
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.Binding.ShouldBeSameAs(claimed.Binding);
        dispatched.Binding.Identities.Single().ShouldBe(X);
        dispatched.Binding.Target.ShouldBe(Owner);
        dispatched.Binding.Fingerprint.ShouldBe(Fingerprint);
        dispatched.Binding.AdmissionId.ShouldBe(Scope.AdmissionId);
        Should.Throw<InvalidOperationException>(() => dispatched.Authorize(new(dispatched, OtherScope(2), Fingerprint), Deadline));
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
        unknown.PermitCommitment.ShouldBe(dispatched.PermitCommitment);
        unknown.Blocks([X]).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => unknown.Authorize(new(unknown, OtherScope(2), Fingerprint), Deadline));
        Should.Throw<InvalidOperationException>(() => unknown.RecordUnknown(After, Skew));
        typeof(DispatchState).GetMethod(nameof(DispatchState.RecordUnknown))!.ReturnType.ShouldBe(typeof(DispatchState));
    }

    [Fact]
    public void Resolve_AttributionOrLocalDrainAloneCannotResolveUnknown()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(null, Applied(Scope)));
        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(Scope, [LedgerKey], ""));
        Should.Throw<ArgumentException>(() => new DispatchFenceProof(Scope, [], Fingerprint));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(OtherScope(2)), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope), Finished(Scope)));
        unknown.Resolve(Fence(Scope), Applied(Scope)).Transition.ShouldBe(EvidenceTransitions.Resolved);
        unknown.Resolve(Fence(Scope), NotApplied(Scope)).Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void LateApplied_DurableRecordsAloneCannotReleaseTheBarrier()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        Should.Throw<ArgumentException>(() => new ConsumedCapability(unknown.Scope!, ConsumptionHash, []));
        var reconstructed = new ConsumedCapability(unknown.Scope!, ConsumptionHash,
            Convert.FromHexString(unknown.PermitCommitment!));
        Should.Throw<InvalidOperationException>(() =>
            new LateAppliedProof(unknown, reconstructed, Finished(Scope), Applied(Scope)));
        unknown.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void LateApplied_AnotherIssuanceForIdenticalIdsCannotStandInForTheHolder()
    {
        (DispatchState original, ConsumedCapability holder) = LateDispatch();
        (DispatchState another, ConsumedCapability different) = LateDispatch();
        original.PermitCommitment.ShouldNotBe(another.PermitCommitment);
        Should.Throw<InvalidOperationException>(() =>
            new LateAppliedProof(original, different, Finished(Scope), Applied(Scope)));
        var otherProof = new LateAppliedProof(another, different, Finished(Scope), Applied(Scope));
        Should.Throw<InvalidOperationException>(() => original.ResolveLateApplied(otherProof));
        original.Blocks([X]).ShouldBeTrue();
        original.ResolveLateApplied(new LateAppliedProof(original, holder, Finished(Scope), Applied(Scope)))
            .Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void Consumption_CannotIssueASecondWitness()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Scope, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        authorization.Permit.Consume(ConsumptionHash).Matches(dispatched.PermitCommitment!).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => authorization.Permit.Consume(ConsumptionHash));
    }

    [Fact]
    public void Consumption_RejectsAMalformedHashWithoutLosingTheHoldersWitness()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Scope, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        Should.Throw<ArgumentNullException>(() => authorization.Permit.Consume(null!));
        Should.Throw<ArgumentException>(() => authorization.Permit.Consume(ConsumptionHash.ToUpperInvariant()));
        Should.Throw<ArgumentException>(() => authorization.Permit.Consume(ConsumptionHash[1..]));
        authorization.Permit.Consume(ConsumptionHash).Matches(dispatched.PermitCommitment!).ShouldBeTrue();
    }

    [Fact]
    public void PermitCommitment_MatchesCanonicalV1VectorOnlyForTheExactScope()
    {
        var scope = new DispatchScope(
            Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"),
            Guid.Parse("10111213-1415-1617-1819-1a1b1c1d1e1f"),
            Guid.Parse("20212223-2425-2627-2829-2a2b2c2d2e2f"),
            Guid.Parse("30313233-3435-3637-3839-3a3b3c3d3e3f"));
        byte[] nonce = Enumerable.Range(64, 32).Select(i => (byte)i).ToArray();
        const string Expected = "df3faadaa58235e90c90a0aec5ba21b0533e7188f55cbb6a434d5fbca1268380";
        new ConsumedCapability(scope, ConsumptionHash, nonce).Matches(Expected).ShouldBeTrue();
        var other = new DispatchScope(scope.ActivationId, scope.AdmissionId, scope.DispatchId, scope.PermitId);
        new ConsumedCapability(other, ConsumptionHash, nonce).Matches(Expected).ShouldBeFalse();
    }

    [Fact]
    public void LateApplied_OnlyOriginalFinishedConsumedCertifiedSuccessAndFirstResolutionWins()
    {
        (DispatchState unknown, ConsumedCapability consumed) = LateDispatch();
        var proof = new LateAppliedProof(unknown, consumed, Finished(Scope), Applied(Scope));
        Should.Throw<ArgumentNullException>(() => new LateAppliedProof(unknown, null!, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, consumed, Applied(Scope), Applied(Scope))));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, consumed, Finished(Scope), NotApplied(Scope))));
        DispatchState resolved = unknown.ResolveLateApplied(proof);
        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => resolved.Resolve(Fence(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope), Applied(Scope)).ResolveLateApplied(proof));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void LateApplied_RejectsAnyScopeMismatch(int changed)
    {
        (DispatchState unknown, ConsumedCapability holder) = LateDispatch();
        DispatchScope other = OtherScope(changed);
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, holder, Finished(other), Applied(other))));
        unknown.Blocks([X]).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Complete_LiveHoldersFinishedDefiniteOutcomeEndsTheOperationAndLiftsTheBarrier(bool applied)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchEvidence outcome = applied ? Applied(Scope) : NotApplied(Scope);
        DispatchState completed = dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), outcome));
        completed.Transition.ShouldBe(EvidenceTransitions.Completed);
        completed.Blocks([X]).ShouldBeFalse();
        completed.Binding.ShouldBeSameAs(dispatched.Binding);
        completed.Scope.ShouldBe(Scope);
        completed.SendDeadline.ShouldBe(dispatched.SendDeadline);
        completed.PermitCommitment.ShouldBe(dispatched.PermitCommitment);
    }

    [Fact]
    public void Complete_RecoveryOrAnotherIssuanceWithoutTheHoldersNonceCannotComplete()
    {
        (DispatchState dispatched, _) = LiveDispatch();
        (DispatchState another, ConsumedCapability different) = LiveDispatch();
        var reconstructed = new ConsumedCapability(Scope, ConsumptionHash, Convert.FromHexString(dispatched.PermitCommitment!));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(dispatched, reconstructed, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(dispatched, different, Finished(Scope), Applied(Scope)));
        var otherProof = new CompletionProof(another, different, Finished(Scope), Applied(Scope));
        Should.Throw<InvalidOperationException>(() => dispatched.Complete(otherProof));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_IsUnreachableFromAnUncertifiedRejection_TheOperationStaysDispatched()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchFact? fact = DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 412, certification: null, corroboration: null);

        fact.ShouldBeNull();
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Fingerprint));
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.RecordUnknown(After, Skew).Blocks([X]).ShouldBeTrue();

        var certification = new WholeDispatchCertification(Scope, WholeDispatchBasis.AtMostOnceRejection, Fingerprint);
        DispatchFact certified = DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 412, certification, corroboration: null)!.Value;
        dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope),
                new DispatchEvidence(Scope, certified, Fingerprint, certification)))
            .Blocks([X]).ShouldBeFalse();
    }

    [Fact]
    public void Complete_RequiresAFinishedRecordAndADefiniteOutcome_IndeterminateResultsStayDispatched()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        Should.Throw<ArgumentNullException>(() => new CompletionProof(dispatched, holder, null!, Applied(Scope)));
        Should.Throw<ArgumentNullException>(() => new CompletionProof(dispatched, holder, Finished(Scope), null!));
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Applied(Scope), Applied(Scope))));
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, NotApplied(Scope), NotApplied(Scope))));
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), Finished(Scope))));
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.RecordUnknown(After, Skew).Blocks([X]).ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Complete_RejectsAnyScopeMismatch(int changed)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchScope other = OtherScope(changed);
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(other), Applied(Scope))));
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), Applied(other))));
        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), NotApplied(other))));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_LosesToARecordedUnknown_AfterWhichOnlyLateAppliedSettles()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        var proof = new CompletionProof(dispatched, holder, Finished(Scope), NotApplied(Scope));
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);
        Should.Throw<InvalidOperationException>(() => unknown.Complete(proof));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(unknown, holder, Finished(Scope), NotApplied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, holder, Finished(Scope), NotApplied(Scope))));
        unknown.Blocks([X]).ShouldBeTrue();
        unknown.ResolveLateApplied(new LateAppliedProof(unknown, holder, Finished(Scope), Applied(Scope)))
            .Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Theory]
    [InlineData("", "bare")]
    [InlineData("", "full")]
    [InlineData("Assigned", "full")]
    [InlineData("Reserved", "full")]
    [InlineData("Committed", "full")]
    [InlineData("Retired", "bare")]
    [InlineData("Bogus", "full")]
    [InlineData("claimed", "bare")]
    [InlineData("Dispatched ", "full")]
    [InlineData(EvidenceTransitions.Claimed, "full")]
    [InlineData(EvidenceTransitions.Claimed, "scope")]
    [InlineData(EvidenceTransitions.Claimed, "deadline")]
    [InlineData(EvidenceTransitions.Claimed, "commitment")]
    [InlineData(EvidenceTransitions.Dispatched, "bare")]
    [InlineData(EvidenceTransitions.Dispatched, "no-scope")]
    [InlineData(EvidenceTransitions.Dispatched, "no-deadline")]
    [InlineData(EvidenceTransitions.Dispatched, "no-commitment")]
    [InlineData(EvidenceTransitions.Dispatched, "other-admission")]
    [InlineData(EvidenceTransitions.Dispatched, "offset")]
    [InlineData(EvidenceTransitions.Dispatched, "upper")]
    [InlineData(EvidenceTransitions.Dispatched, "short")]
    [InlineData(EvidenceTransitions.Dispatched, "long")]
    [InlineData(EvidenceTransitions.Dispatched, "nonhex")]
    [InlineData(EvidenceTransitions.Unknown, "bare")]
    [InlineData(EvidenceTransitions.Unknown, "no-scope")]
    [InlineData(EvidenceTransitions.Unknown, "no-deadline")]
    [InlineData(EvidenceTransitions.Unknown, "no-commitment")]
    [InlineData(EvidenceTransitions.Unknown, "other-admission")]
    [InlineData(EvidenceTransitions.Unknown, "offset")]
    [InlineData(EvidenceTransitions.Unknown, "upper")]
    [InlineData(EvidenceTransitions.Completed, "bare")]
    [InlineData(EvidenceTransitions.Completed, "no-commitment")]
    [InlineData(EvidenceTransitions.Completed, "other-admission")]
    [InlineData(EvidenceTransitions.Completed, "offset")]
    [InlineData(EvidenceTransitions.Completed, "short")]
    [InlineData(EvidenceTransitions.Resolved, "bare")]
    [InlineData(EvidenceTransitions.Resolved, "no-scope")]
    [InlineData(EvidenceTransitions.Resolved, "no-deadline")]
    [InlineData(EvidenceTransitions.Resolved, "other-admission")]
    [InlineData(EvidenceTransitions.Resolved, "nonhex")]
    public void Restore_RejectsAnyInconsistentPersistedRecord(string transition, string defect)
    {
        DispatchScope? scope = Scope;
        DateTimeOffset? deadline = Deadline;
        string? commitment = new('e', 64);
        switch (defect)
        {
            case "bare": (scope, deadline, commitment) = (null, null, null); break;
            case "scope": (deadline, commitment) = (null, null); break;
            case "deadline": (scope, commitment) = (null, null); break;
            case "commitment": (scope, deadline) = (null, null); break;
            case "no-scope": scope = null; break;
            case "no-deadline": deadline = null; break;
            case "no-commitment": commitment = null; break;
            case "other-admission": scope = OtherScope(1); break;
            case "offset": deadline = Deadline.ToOffset(TimeSpan.FromHours(13)); break;
            case "upper": commitment = new('E', 64); break;
            case "short": commitment = new('e', 63); break;
            case "long": commitment = new('e', 66); break;
            case "nonhex": commitment = new('g', 64); break;
        }

        Should.Throw<ArgumentException>(() =>
            DispatchState.Restore(Claim(X).Binding, transition, scope, deadline, commitment));
    }

    [Fact]
    public void Restore_ClaimedNeedsItsOwnUnitIssuedAuthorizationAndReturnsOnlyState()
    {
        DispatchState original = Claim(X);
        var stale = new ClaimAuthorization(original, Scope, Fingerprint);
        Should.Throw<ArgumentNullException>(() =>
            DispatchState.Restore(null!, EvidenceTransitions.Claimed, null, null, null));
        Should.Throw<ArgumentNullException>(() => DispatchState.Restore(original.Binding, null!, null, null, null));
        DispatchState restored = DispatchState.Restore(original.Binding, EvidenceTransitions.Claimed, null, null, null);
        restored.Transition.ShouldBe(EvidenceTransitions.Claimed);
        restored.Binding.ShouldBeSameAs(original.Binding);
        restored.Scope.ShouldBeNull();
        restored.SendDeadline.ShouldBeNull();
        restored.PermitCommitment.ShouldBeNull();
        restored.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => restored.Authorize(stale, Deadline));
        restored.Authorize(new ClaimAuthorization(restored, Scope, Fingerprint), Deadline)
            .Transition.ShouldBe(EvidenceTransitions.Dispatched);
        typeof(DispatchState).GetMethod(nameof(DispatchState.Restore))!.ReturnType.ShouldBe(typeof(DispatchState));
    }

    [Theory]
    [InlineData(EvidenceTransitions.Dispatched)]
    [InlineData(EvidenceTransitions.Unknown)]
    public void Restore_PersistedDispatchedOrUnknownBlocksAndProceedsExactlyLikeTheOriginal(string transition)
    {
        DispatchState original = Dispatch(X, Y);
        if (transition == EvidenceTransitions.Unknown)
        {
            original = original.RecordUnknown(After, Skew);
        }

        DispatchState restored = Restore(original);
        restored.Transition.ShouldBe(transition);
        restored.Binding.ShouldBeSameAs(original.Binding);
        restored.Scope.ShouldBe(original.Scope);
        restored.SendDeadline.ShouldBe(original.SendDeadline);
        restored.PermitCommitment.ShouldBe(original.PermitCommitment);
        QualifiedIdentity[][] probes =
        [
            [X], [Y], [Z], [Z, Patient("y")],
            [new QualifiedIdentity(ShardAlias.Parse("p9xm"), X.Type, X.Id)],
            [new QualifiedIdentity(East, ResourceType.Parse("Observation"), X.Id)],
        ];
        foreach (QualifiedIdentity[] probe in probes)
        {
            restored.Blocks(probe).ShouldBe(original.Blocks(probe));
        }

        restored.Blocks([X]).ShouldBeTrue();
        if (transition == EvidenceTransitions.Dispatched)
        {
            Should.Throw<InvalidOperationException>(() => restored.RecordUnknown(Deadline, Skew));
            restored.RecordUnknown(After, Skew).Blocks([Y]).ShouldBeTrue();
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => restored.Resolve(null, Applied(Scope)));
            restored.Resolve(Fence(Scope), Applied(Scope)).Blocks([X]).ShouldBeFalse();
        }
    }

    [Fact]
    public void Restore_OfTheExactSealedCommitmentKeepsTheLiveHoldersPaths()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState restored = Restore(dispatched);
        restored.Complete(new CompletionProof(restored, holder, Finished(Scope), NotApplied(Scope)))
            .Transition.ShouldBe(EvidenceTransitions.Completed);
        DispatchState unknown = Restore(dispatched.RecordUnknown(After, Skew));
        unknown.ResolveLateApplied(new LateAppliedProof(unknown, holder, Finished(Scope), Applied(Scope)))
            .Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void Restore_FabricatedCommitmentCannotBeSettledThroughTheHolderPath()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        string fabricated = new('e', 64);
        DispatchState unknown = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Unknown, Scope, Deadline, fabricated);
        DispatchState restored = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Dispatched, Scope, Deadline, fabricated);
        var reconstructed = new ConsumedCapability(Scope, ConsumptionHash, Convert.FromHexString(fabricated));
        Should.Throw<InvalidOperationException>(() =>
            new LateAppliedProof(unknown, holder, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            new LateAppliedProof(unknown, reconstructed, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(restored, holder, Finished(Scope), Applied(Scope)));
        unknown.Blocks([X]).ShouldBeTrue();
        restored.Blocks([X]).ShouldBeTrue();
    }

    [Theory]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void Restore_TerminalStatesStayTerminalAndUnblocked(string transition)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState restored = DispatchState.Restore(
            dispatched.Binding, transition, Scope, dispatched.SendDeadline, dispatched.PermitCommitment);
        restored.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => restored.RecordUnknown(After, Skew));
        Should.Throw<InvalidOperationException>(() => restored.Resolve(Fence(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            restored.Complete(new CompletionProof(dispatched, holder, Finished(Scope), Applied(Scope))));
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

    private static DispatchFenceProof Fence(DispatchScope scope) => new(scope, [LedgerKey], Fingerprint);

    private static DispatchState Restore(DispatchState persisted) => DispatchState.Restore(
        persisted.Binding, persisted.Transition, persisted.Scope, persisted.SendDeadline, persisted.PermitCommitment);

    private static (DispatchState Dispatched, ConsumedCapability Consumed) LiveDispatch()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Scope, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        return (dispatched, authorization.Permit.Consume(ConsumptionHash));
    }

    private static (DispatchState Unknown, ConsumedCapability Consumed) LateDispatch()
    {
        (DispatchState dispatched, ConsumedCapability consumed) = LiveDispatch();
        return (dispatched.RecordUnknown(After, Skew), consumed);
    }

    private static DispatchEvidence Finished(DispatchScope scope) => new(scope, DispatchFact.Finished, LedgerKey);

    private static DispatchEvidence Applied(DispatchScope scope) => new(scope, DispatchFact.Applied, Fingerprint);

    private static DispatchEvidence NotApplied(DispatchScope scope) => new(
        scope, DispatchFact.DefinitelyNotApplied, Fingerprint,
        new WholeDispatchCertification(scope, WholeDispatchBasis.AtMostOnceRejection, Fingerprint));

    private static DispatchState Claim(params QualifiedIdentity[] identities) =>
        new(new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, identities));

    private static AdmissionBinding Bind(QualifiedIdentity[] identities, Dictionary<QualifiedIdentity, SentinelId> sentinels) =>
        new(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, identities, sentinels);

    private static DispatchState Dispatch(params QualifiedIdentity[] identities)
    {
        DispatchState claimed = Claim(identities);
        return claimed.Authorize(new(claimed, Scope, Fingerprint), Deadline);
    }

    private static QualifiedIdentity Patient(string id) => new(East, ResourceType.Parse("Patient"), ResourceId.Parse(id));
}
