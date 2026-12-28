using System.Reflection;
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
    private static readonly string NotSentHash = new('1', 64);
    private static readonly string HistoryHash = new('e', 64);
    private static readonly string NoOpHash = new('c', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly DispatchEpoch Epoch = new(East, 4);
    private static readonly ProcessIncarnation Incarnation = ProcessIncarnation.New();
    private static readonly BackendLineage Lineage = new(East, Guid.NewGuid(), 2);
    private static readonly string FrozenDigest = new('f', 64);
    private static readonly PermitBinding Authority = AuthorityFor(Scope);
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);

    [Fact]
    public void Binding_CarriesEachCreateTargetsSentinelBesideIt()
    {
        SentinelId sentinel = SentinelId.New();

        var binding = new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, DispatchInteraction.Transaction, [X, Y],
            new Dictionary<QualifiedIdentity, SentinelId> { [X] = sentinel });

        binding.Interaction.ShouldBe(DispatchInteraction.Transaction);
        binding.Sentinels.Count.ShouldBe(1);
        binding.Sentinels[X].ShouldBe(sentinel);
        binding.SentinelIdentities.ShouldBe([sentinel.For(X)]);
        binding.Identities.ShouldBe([X, Y], ignoreOrder: true);
    }

    [Fact]
    public void Binding_WithoutSentinels_HasNone()
    {
        new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, DispatchInteraction.Update, [X]).Sentinels.ShouldBeEmpty();
        new AdmissionBinding(
                LedgerKey, Scope.AdmissionId, Fingerprint, Owner, DispatchInteraction.Delete, [X], new Dictionary<QualifiedIdentity, SentinelId>())
            .SentinelIdentities.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(DispatchInteraction.Update)]
    [InlineData(DispatchInteraction.Delete)]
    public void Binding_OfAStandaloneUpdateOrDelete_HoldsOneIdentityAndNoSentinel(DispatchInteraction interaction)
    {
        Bind(interaction, [X], []).Interaction.ShouldBe(interaction);

        Should.Throw<ArgumentException>(() => Bind(interaction, [X, Y], [])).ParamName.ShouldBe("identities");
        Should.Throw<ArgumentException>(() => Bind(interaction, [X], new() { [X] = SentinelId.New() })).ParamName.ShouldBe("sentinels");
    }

    [Fact]
    public void Binding_OfAStandaloneCreate_HoldsOneIdentityAndItsSentinel()
    {
        SentinelId sentinel = SentinelId.New();

        Bind(DispatchInteraction.Create, [X], new() { [X] = sentinel }).Sentinels[X].ShouldBe(sentinel);

        Should.Throw<ArgumentException>(() => Bind(DispatchInteraction.Create, [X], [])).ParamName.ShouldBe("sentinels");
        Should.Throw<ArgumentException>(() => Bind(DispatchInteraction.Create, [X, Y], new() { [X] = sentinel })).ParamName.ShouldBe("identities");
        Should.Throw<ArgumentException>(
            () => Bind(DispatchInteraction.Create, [X, Y], new() { [X] = sentinel, [Y] = SentinelId.New() })).ParamName.ShouldBe("identities");
    }

    [Fact]
    public void Binding_OfATransaction_KeepsItsInteraction_EvenWithOneEntry()
    {
        // A one-entry transaction is still a transaction: its shape alone never makes it a standalone update.
        Bind(DispatchInteraction.Transaction, [X], []).Interaction.ShouldBe(DispatchInteraction.Transaction);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void Binding_RefusesAnUndefinedInteraction(int value)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Bind((DispatchInteraction)value, [X], []));
    }

    [Fact]
    public void Binding_RefusesANullSentinelOrOneWhoseTargetIsNotBound()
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
    public void Binding_RefusesARepeatedIdentity_RatherThanCollapsingIt()
    {
        // Value equality, not reference: a second parse of the same identity is the same identity.
        Should.Throw<ArgumentException>(() => Bind([X, Patient("x")], []));
        Should.Throw<ArgumentException>(() => Bind([X, Y, X], []));
        Should.Throw<ArgumentException>(() => Bind([X, X], new() { [X] = SentinelId.New() }));
        Bind([X, Y], []).Identities.Count.ShouldBe(2);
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
        typeof(PermitCommitment).GetConstructors().ShouldBeEmpty();
        typeof(DispatchEvidence).GetConstructors().ShouldBeEmpty();
        typeof(WholeDispatchCertification).GetConstructors().ShouldBeEmpty();
        typeof(NotSentProof).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void Certification_HasOnlyAPrivateConstructor_SoOnlyItsProofTakingFactoriesBuildOne()
    {
        ConstructorInfo[] constructors = typeof(WholeDispatchCertification).GetConstructors(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        constructors.ShouldNotBeEmpty();
        constructors.ShouldAllBe(constructor => constructor.IsPrivate);
    }

    [Fact]
    public void DrainedHistory_RefusesAFenceThatDoesNotCoverTheDispatch()
    {
        DispatchState claimed = Claim(X);
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);

        Should.Throw<ArgumentException>(() =>
            WholeDispatchCertification.FromDrainedHistory(Fence(Guid.NewGuid(), Epoch.Value), unknown, HistoryHash));
        Should.Throw<ArgumentException>(() =>
            WholeDispatchCertification.FromDrainedHistory(Fence(Scope.ActivationId, Epoch.Value - 1), unknown, HistoryHash));
        Should.Throw<ArgumentException>(() => WholeDispatchCertification.FromDrainedHistory(Fence(), claimed, HistoryHash));
        Should.Throw<ArgumentException>(() =>
            WholeDispatchCertification.FromDrainedHistory(Fence(), unknown, HistoryHash.ToUpperInvariant()));
    }

    [Fact]
    public void Resolve_AcceptsDrainedHistoryOnlyWithTheFenceItWasBuiltOn()
    {
        (DispatchState unknown, ConsumedCapability holder) = LateDispatch();
        DispatchFenceProof fence = Fence();
        DispatchFenceProof another = Fence();
        DispatchEvidence drained = Drained(fence, unknown);

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(another, drained));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(fence, NotSent(unknown, holder).Outcome));
        unknown.Blocks([X]).ShouldBeTrue();
        unknown.Resolve(fence, drained).Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void Complete_RefusesDrainedHistoryNotApplied()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchEvidence drained = Drained(Fence(), dispatched);

        Should.Throw<InvalidOperationException>(() =>
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), drained)));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void WholeDispatchBasis_IsExactlyHolderNotSentAndDrainedHistory()
    {
        Enum.GetValues<WholeDispatchBasis>().ShouldBe([WholeDispatchBasis.HolderNotSent, WholeDispatchBasis.DrainedHistory]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DefinitelyNotApplied_RefusesAnotherScopesCertification(int changed)
    {
        WholeDispatchCertification foreign = NotSent(OtherScope(changed)).Certification!;

        Should.Throw<ArgumentException>(() =>
            new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Fingerprint, foreign));
    }

    [Theory]
    [InlineData((int)DispatchFact.Applied)]
    [InlineData((int)DispatchFact.Finished)]
    [InlineData((int)DispatchFact.SucceededNoChange)]
    public void OnlyDefinitelyNotApplied_CarriesACertification(int value)
    {
        var fact = (DispatchFact)value;
        (DispatchState unknown, ConsumedCapability holder) = LateDispatch();
        WholeDispatchCertification notSent = NotSent(unknown, holder).Certification;
        WholeDispatchCertification drained = Drained(Fence(), unknown).Certification!;
        bool noChange = fact == DispatchFact.SucceededNoChange;
        NoOpAttribution? attribution = noChange ? NoOpAttribution.BackendReported : null;
        string? noOpHash = noChange ? NoOpHash : null;

        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, fact, Fingerprint, notSent, attribution, noOpHash));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, fact, Fingerprint, drained, attribution, noOpHash));
        Should.NotThrow(() => new DispatchEvidence(Scope, fact, Fingerprint, null, attribution, noOpHash));
    }

    [Fact]
    public void SucceededNoChange_NeedsABackendReportedAttributionWithItsHash_AndNoOtherFactCarriesOne()
    {
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.SucceededNoChange, Fingerprint));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.SucceededNoChange, Fingerprint, null, NoOpAttribution.BackendReported, null));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.SucceededNoChange, Fingerprint, null, null, NoOpHash));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.SucceededNoChange, Fingerprint, null, NoOpAttribution.GatewayEliminated, NoOpHash));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.SucceededNoChange, Fingerprint, null, NoOpAttribution.BackendReported, NoOpHash.ToUpperInvariant()));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.Applied, Fingerprint, null, NoOpAttribution.BackendReported, NoOpHash));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.Finished, Fingerprint, null, NoOpAttribution.GatewayEliminated, null));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(
            Scope, DispatchFact.Applied, Fingerprint, null, null, NoOpHash));

        DispatchEvidence noChange = NoChange(Scope);
        noChange.NoOpAttribution.ShouldBe(NoOpAttribution.BackendReported);
        noChange.NoOpEvidenceHash.ShouldBe(NoOpHash);
        Applied(Scope).NoOpAttribution.ShouldBeNull();
        Applied(Scope).NoOpEvidenceHash.ShouldBeNull();
    }

    [Fact]
    public void Complete_AcceptsSucceededNoChange()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();

        DispatchState completed = dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), NoChange(Scope)));

        completed.Transition.ShouldBe(EvidenceTransitions.Completed);
        completed.Blocks([X]).ShouldBeFalse();
    }

    [Fact]
    public void Resolve_AndLateApplied_RefuseSucceededNoChange()
    {
        (DispatchState unknown, ConsumedCapability holder) = LateDispatch();

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(), NoChange(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, holder, Finished(Scope), NoChange(Scope))));
        unknown.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Resolution_CannotMixEvidenceFromDifferentDispatches()
    {
        (DispatchState unknown, ConsumedCapability consumed) = LateDispatch();
        DispatchScope other = OtherScope(3);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(), Applied(other)));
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
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        Should.Throw<InvalidOperationException>(() => Claim(Y).Authorize(authorization, Deadline));
        Should.Throw<InvalidOperationException>(() => Claim(X).Authorize(authorization, Deadline));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(new(claimed, Authority, new string('c', 64)), Deadline));
        Should.Throw<InvalidOperationException>(() => claimed.Authorize(new(claimed, AuthorityFor(OtherScope(1)), Fingerprint), Deadline));
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        dispatched.Transition.ShouldBe(EvidenceTransitions.Dispatched);
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.Binding.ShouldBeSameAs(claimed.Binding);
        dispatched.Binding.Identities.Single().ShouldBe(X);
        dispatched.Binding.Target.ShouldBe(Owner);
        dispatched.Binding.Fingerprint.ShouldBe(Fingerprint);
        dispatched.Binding.AdmissionId.ShouldBe(Scope.AdmissionId);
        Should.Throw<InvalidOperationException>(() => dispatched.Authorize(new(dispatched, AuthorityFor(OtherScope(2)), Fingerprint), Deadline));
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
        Should.Throw<InvalidOperationException>(() => unknown.Authorize(new(unknown, AuthorityFor(OtherScope(2)), Fingerprint), Deadline));
        Should.Throw<InvalidOperationException>(() => unknown.RecordUnknown(After, Skew));
        typeof(DispatchState).GetMethod(nameof(DispatchState.RecordUnknown))!.ReturnType.ShouldBe(typeof(DispatchState));
    }

    [Fact]
    public void Resolve_AttributionOrLocalDrainAloneCannotResolveUnknown()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(null, Applied(Scope)));
        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Guid.NewGuid(), Epoch.Value), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(Scope.ActivationId, Epoch.Value - 1), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(), Finished(Scope)));
        DispatchState applied = unknown.Resolve(Fence(), Applied(Scope));
        applied.Transition.ShouldBe(EvidenceTransitions.Resolved);
        applied.ResolutionBasis.ShouldBe(ResolutionBasis.Physical);
        DispatchFenceProof fence = Fence();
        DispatchState drained = unknown.Resolve(fence, Drained(fence, unknown));
        drained.Transition.ShouldBe(EvidenceTransitions.Resolved);
        drained.ResolutionBasis.ShouldBe(ResolutionBasis.Physical);
        unknown.ResolutionBasis.ShouldBeNull();
    }

    [Fact]
    public void LateApplied_DurableRecordsAloneCannotReleaseTheBarrier()
    {
        DispatchState unknown = Dispatch(X).RecordUnknown(After, Skew);
        Should.Throw<ArgumentException>(() => new ConsumedCapability(unknown.Authority!, ConsumptionHash, []));
        var reconstructed = new ConsumedCapability(unknown.Authority!, ConsumptionHash,
            Convert.FromHexString(unknown.PermitCommitment!.Digest));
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
        DispatchState resolved = original.ResolveLateApplied(new LateAppliedProof(original, holder, Finished(Scope), Applied(Scope)));
        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.ResolutionBasis.ShouldBe(ResolutionBasis.HolderLateApplied);
    }

    [Fact]
    public void Consumption_CannotIssueASecondWitness()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        authorization.Permit.Consume(ConsumptionHash).Matches(dispatched.PermitCommitment!).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => authorization.Permit.Consume(ConsumptionHash));
    }

    [Fact]
    public void Consumption_RejectsAMalformedHashWithoutLosingTheHoldersWitness()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        Should.Throw<ArgumentNullException>(() => authorization.Permit.Consume(null!));
        Should.Throw<ArgumentException>(() => authorization.Permit.Consume(ConsumptionHash.ToUpperInvariant()));
        Should.Throw<ArgumentException>(() => authorization.Permit.Consume(ConsumptionHash[1..]));
        authorization.Permit.Consume(ConsumptionHash).Matches(dispatched.PermitCommitment!).ShouldBeTrue();
    }

    [Fact]
    public void Authorize_IssuesAV2CommitmentBoundToTheWholeAuthority()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);

        dispatched.Authority.ShouldBe(Authority);
        dispatched.Scope.ShouldBe(Scope);
        dispatched.PermitCommitment!.Version.ShouldBe(PermitCommitmentVersion.V2);
        authorization.Permit.Consume(ConsumptionHash).Matches(dispatched.PermitCommitment).ShouldBeTrue();
    }

    [Fact]
    public void Authorize_RefusesAnAuthorityForAShardOtherThanTheTarget()
    {
        DispatchState claimed = Claim(X);
        var elsewhere = new ClaimAuthorization(claimed, AuthorityOn(ShardAlias.Parse("p9xm")), Fingerprint);

        Should.Throw<InvalidOperationException>(() => claimed.Authorize(elsewhere, Deadline));
        claimed.Transition.ShouldBe(EvidenceTransitions.Claimed);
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
            new LateAppliedProof(unknown, consumed, Finished(Scope), NotSent(unknown, consumed).Outcome)));
        DispatchState resolved = unknown.ResolveLateApplied(proof);
        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => resolved.Resolve(Fence(), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Fence(), Applied(Scope)).ResolveLateApplied(proof));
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
        NotSentProof notSent = NotSent(dispatched, holder);
        DispatchEvidence outcome = applied ? Applied(Scope) : notSent.Outcome;
        DispatchState completed = dispatched.Complete(new CompletionProof(dispatched, holder, notSent.Finished, outcome));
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
        var reconstructed = new ConsumedCapability(Authority, ConsumptionHash, Convert.FromHexString(dispatched.PermitCommitment!.Digest));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(dispatched, reconstructed, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(dispatched, different, Finished(Scope), Applied(Scope)));
        var otherProof = new CompletionProof(another, different, Finished(Scope), Applied(Scope));
        Should.Throw<InvalidOperationException>(() => dispatched.Complete(otherProof));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_IsUnreachableFromARejection_TheOperationStaysDispatched()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof notSent = NotSent(dispatched, holder);

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 412, corroboration: null, WriteProfileManifest.IgnixaPinned)
            .ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 412, corroboration: null, WriteProfileManifest.MsFhir5284)
            .ShouldBeNull();
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Fingerprint));
        dispatched.Blocks([X]).ShouldBeTrue();
        dispatched.RecordUnknown(After, Skew).Blocks([X]).ShouldBeTrue();

        dispatched.Complete(new CompletionProof(dispatched, holder, notSent.Finished, notSent.Outcome))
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
            dispatched.Complete(new CompletionProof(dispatched, holder, NotSent(Scope), NotSent(Scope))));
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
            dispatched.Complete(new CompletionProof(dispatched, holder, Finished(Scope), NotSent(other))));
        dispatched.Blocks([X]).ShouldBeTrue();
    }

    [Fact]
    public void Complete_LosesToARecordedUnknown_AfterWhichOnlyLateAppliedSettles()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        NotSentProof notSentProof = NotSent(dispatched, holder);
        DispatchEvidence notSent = notSentProof.Outcome;
        var proof = new CompletionProof(dispatched, holder, notSentProof.Finished, notSent);
        DispatchState unknown = dispatched.RecordUnknown(After, Skew);
        Should.Throw<InvalidOperationException>(() => unknown.Complete(proof));
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(unknown, holder, notSentProof.Finished, notSent));
        Should.Throw<InvalidOperationException>(() => unknown.ResolveLateApplied(
            new LateAppliedProof(unknown, holder, notSentProof.Finished, notSent)));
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
    [InlineData(EvidenceTransitions.Claimed, "authority")]
    [InlineData(EvidenceTransitions.Claimed, "deadline")]
    [InlineData(EvidenceTransitions.Claimed, "commitment")]
    [InlineData(EvidenceTransitions.Dispatched, "bare")]
    [InlineData(EvidenceTransitions.Dispatched, "authority")]
    [InlineData(EvidenceTransitions.Dispatched, "commitment")]
    [InlineData(EvidenceTransitions.Dispatched, "no-authority")]
    [InlineData(EvidenceTransitions.Dispatched, "no-deadline")]
    [InlineData(EvidenceTransitions.Dispatched, "no-commitment")]
    [InlineData(EvidenceTransitions.Dispatched, "other-admission")]
    [InlineData(EvidenceTransitions.Dispatched, "other-shard")]
    [InlineData(EvidenceTransitions.Dispatched, "offset")]
    [InlineData(EvidenceTransitions.Unknown, "bare")]
    [InlineData(EvidenceTransitions.Unknown, "no-authority")]
    [InlineData(EvidenceTransitions.Unknown, "no-deadline")]
    [InlineData(EvidenceTransitions.Unknown, "no-commitment")]
    [InlineData(EvidenceTransitions.Unknown, "other-admission")]
    [InlineData(EvidenceTransitions.Unknown, "other-shard")]
    [InlineData(EvidenceTransitions.Unknown, "offset")]
    [InlineData(EvidenceTransitions.Completed, "bare")]
    [InlineData(EvidenceTransitions.Completed, "no-authority")]
    [InlineData(EvidenceTransitions.Completed, "no-commitment")]
    [InlineData(EvidenceTransitions.Completed, "other-admission")]
    [InlineData(EvidenceTransitions.Completed, "offset")]
    [InlineData(EvidenceTransitions.Resolved, "bare")]
    [InlineData(EvidenceTransitions.Resolved, "no-authority")]
    [InlineData(EvidenceTransitions.Resolved, "no-deadline")]
    [InlineData(EvidenceTransitions.Resolved, "other-admission")]
    [InlineData(EvidenceTransitions.Resolved, "other-shard")]
    public void Restore_RejectsAnyInconsistentPersistedRecord(string transition, string defect)
    {
        PermitBinding? authority = Authority;
        DateTimeOffset? deadline = Deadline;
        PermitCommitment? commitment = PermitCommitment.Parse(2, new string('e', 64));
        switch (defect)
        {
            case "bare": (authority, deadline, commitment) = (null, null, null); break;
            case "authority": (deadline, commitment) = (null, null); break;
            case "deadline": (authority, commitment) = (null, null); break;
            case "commitment": (authority, deadline) = (null, null); break;
            case "no-authority": authority = null; break;
            case "no-deadline": deadline = null; break;
            case "no-commitment": commitment = null; break;
            case "other-admission": authority = AuthorityFor(OtherScope(1)); break;
            case "other-shard": authority = AuthorityOn(ShardAlias.Parse("p9xm")); break;
            case "offset": deadline = Deadline.ToOffset(TimeSpan.FromHours(13)); break;
        }

        Should.Throw<ArgumentException>(() =>
            DispatchState.Restore(Claim(X).Binding, transition, deadline, commitment, authority));
    }

    // A census claim's terminal (#169, Addendum 12) is not a dispatch state: Restore refuses it however it is presented,
    // so no restored state exists to authorize and a census claim can never reach Dispatched. The Claimed control
    // proves the refusal is the transition's, not the inputs'.
    [Fact]
    public void Restore_RefusesAdministered_SoACensusTerminalCanNeverBeAuthorized()
    {
        Should.Throw<ArgumentException>(() =>
                DispatchState.Restore(Claim(X).Binding, EvidenceTransitions.Administered, null, null, null))
            .Message.ShouldStartWith("Not a dispatch ledger transition.");
        Should.Throw<ArgumentException>(() => DispatchState.Restore(
                Claim(X).Binding, EvidenceTransitions.Administered, Deadline, PermitCommitment.Parse(2, new string('e', 64)), Authority))
            .Message.ShouldStartWith("Not a dispatch ledger transition.");

        DispatchState claimed = DispatchState.Restore(Claim(X).Binding, EvidenceTransitions.Claimed, null, null, null);
        claimed.Authorize(new ClaimAuthorization(claimed, Authority, Fingerprint), Deadline)
            .Transition.ShouldBe(EvidenceTransitions.Dispatched);
    }

    [Fact]
    public void Restore_ClaimedNeedsItsOwnUnitIssuedAuthorizationAndReturnsOnlyState()
    {
        DispatchState original = Claim(X);
        var stale = new ClaimAuthorization(original, Authority, Fingerprint);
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
        restored.Authorize(new ClaimAuthorization(restored, Authority, Fingerprint), Deadline)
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
        restored.Authority.ShouldBe(original.Authority);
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
            restored.Resolve(Fence(), Applied(Scope)).Blocks([X]).ShouldBeFalse();
        }

        // A restored state's basis is not yet persisted, whatever the original carried.
        restored.ResolutionBasis.ShouldBeNull();
        Restore(original.Transition == EvidenceTransitions.Unknown ? original.Resolve(Fence(), Applied(Scope)) : original)
            .ResolutionBasis.ShouldBeNull();
    }

    [Fact]
    public void Restore_OfTheExactSealedCommitmentKeepsTheLiveHoldersPaths()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState restored = Restore(dispatched);
        NotSentProof notSent = NotSent(restored, holder);
        restored.Complete(new CompletionProof(restored, holder, notSent.Finished, notSent.Outcome))
            .Transition.ShouldBe(EvidenceTransitions.Completed);
        DispatchState unknown = Restore(dispatched.RecordUnknown(After, Skew));
        unknown.ResolveLateApplied(new LateAppliedProof(unknown, holder, Finished(Scope), Applied(Scope)))
            .Transition.ShouldBe(EvidenceTransitions.Resolved);
    }

    [Fact]
    public void Restore_FabricatedCommitmentCannotBeSettledThroughTheHolderPath()
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        PermitCommitment fabricated = PermitCommitment.Parse(2, new string('e', 64));
        DispatchState unknown = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Unknown, Deadline, fabricated, Authority);
        DispatchState restored = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Dispatched, Deadline, fabricated, Authority);
        var reconstructed = new ConsumedCapability(Authority, ConsumptionHash, Convert.FromHexString(fabricated.Digest));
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
    [InlineData("epoch")]
    [InlineData("incarnation")]
    [InlineData("lineage-generation")]
    [InlineData("frozen-digest")]
    [InlineData("permit")]
    public void Restore_GenuineCommitmentUnderAnAlteredAuthorityCannotBeSettledThroughTheHolderPath(string field)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        PermitBinding altered = AlteredAuthority(field);
        DispatchState restored = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Dispatched, Deadline, dispatched.PermitCommitment, altered);
        DispatchState unknown = DispatchState.Restore(
            dispatched.Binding, EvidenceTransitions.Unknown, Deadline, dispatched.PermitCommitment, altered);
        Should.Throw<InvalidOperationException>(() =>
            new CompletionProof(restored, holder, Finished(Scope), Applied(Scope)));
        Should.Throw<InvalidOperationException>(() =>
            new LateAppliedProof(unknown, holder, Finished(Scope), Applied(Scope)));
        restored.Blocks([X]).ShouldBeTrue();
        unknown.Blocks([X]).ShouldBeTrue();
    }

    [Theory]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void Restore_TerminalStatesStayTerminalAndUnblocked(string transition)
    {
        (DispatchState dispatched, ConsumedCapability holder) = LiveDispatch();
        DispatchState restored = DispatchState.Restore(
            dispatched.Binding, transition, dispatched.SendDeadline, dispatched.PermitCommitment, dispatched.Authority);
        restored.Blocks([X]).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => restored.RecordUnknown(After, Skew));
        Should.Throw<InvalidOperationException>(() => restored.Resolve(Fence(), Applied(Scope)));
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

    private static PermitBinding AuthorityFor(DispatchScope scope) => new(scope, Epoch, Incarnation, Lineage, FrozenDigest);

    private static PermitBinding AuthorityOn(ShardAlias shard) =>
        new(Scope, new DispatchEpoch(shard, 4), Incarnation, new BackendLineage(shard, Lineage.LineageToken, 2), FrozenDigest);

    // Same admission, same shard, exactly one field different from Authority.
    private static PermitBinding AlteredAuthority(string field) => field switch
    {
        "epoch" => new(Scope, new DispatchEpoch(East, Epoch.Value + 1), Incarnation, Lineage, FrozenDigest),
        "incarnation" => new(Scope, Epoch, ProcessIncarnation.New(), Lineage, FrozenDigest),
        "lineage-generation" => new(
            Scope, Epoch, Incarnation, new BackendLineage(East, Lineage.LineageToken, Lineage.Generation + 1), FrozenDigest),
        "frozen-digest" => new(Scope, Epoch, Incarnation, Lineage, new string('c', 64)),
        "permit" => AuthorityFor(OtherScope(2)),
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    private static DispatchFenceProof Fence() => Fence(Scope.ActivationId, Epoch.Value);

    // One fence on East whose only member acknowledged it, listing this dispatch as possibly sent.
    private static DispatchFenceProof Fence(Guid activationId, long prior)
    {
        var fenceId = Guid.NewGuid();
        var procedure = new FenceProcedure(fenceId, activationId, [new DispatchEpoch(East, prior)], [Incarnation]);
        var acknowledgement = new EgressAcknowledgement(
            fenceId, Incarnation, new DispatchEpoch(East, prior + 1), [], [Scope.DispatchId], ConsumptionHash);
        return new(procedure, [acknowledgement], [], LedgerKey);
    }

    private static DispatchState Restore(DispatchState persisted) => DispatchState.Restore(
        persisted.Binding, persisted.Transition, persisted.SendDeadline, persisted.PermitCommitment, persisted.Authority);

    private static (DispatchState Dispatched, ConsumedCapability Consumed) LiveDispatch()
    {
        DispatchState claimed = Claim(X);
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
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

    private static DispatchEvidence NoChange(DispatchScope scope) =>
        new(scope, DispatchFact.SucceededNoChange, Fingerprint, null, NoOpAttribution.BackendReported, NoOpHash);

    // The live holder's NotSent DefinitelyNotApplied on this exact read.
    private static NotSentProof NotSent(DispatchState locked, ConsumedCapability holder) =>
        new(locked, holder, Finished(locked.Scope!), NotSentHash, NotSentReason.FenceClosed);

    // A holder-NotSent DefinitelyNotApplied for any scope, from a live dispatch of that scope.
    private static DispatchEvidence NotSent(DispatchScope scope)
    {
        var claimed = new DispatchState(new AdmissionBinding(LedgerKey, scope.AdmissionId, Fingerprint, Owner, DispatchInteraction.Update, [X]));
        var authorization = new ClaimAuthorization(claimed, AuthorityFor(scope), Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        return NotSent(dispatched, authorization.Permit.Consume(ConsumptionHash)).Outcome;
    }

    private static DispatchEvidence Drained(DispatchFenceProof fence, DispatchState locked) => new(
        locked.Scope!, DispatchFact.DefinitelyNotApplied, Fingerprint,
        WholeDispatchCertification.FromDrainedHistory(fence, locked, HistoryHash));

    private static DispatchState Claim(params QualifiedIdentity[] identities) =>
        new(new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, DispatchInteraction.Transaction, identities));

    // A transaction binds any count of identities and sentinels, so only the rules common to every interaction apply.
    private static AdmissionBinding Bind(QualifiedIdentity[] identities, Dictionary<QualifiedIdentity, SentinelId> sentinels) =>
        Bind(DispatchInteraction.Transaction, identities, sentinels);

    private static AdmissionBinding Bind(
        DispatchInteraction interaction, QualifiedIdentity[] identities, Dictionary<QualifiedIdentity, SentinelId> sentinels) =>
        new(LedgerKey, Scope.AdmissionId, Fingerprint, Owner, interaction, identities, sentinels);

    private static DispatchState Dispatch(params QualifiedIdentity[] identities)
    {
        DispatchState claimed = Claim(identities);
        return claimed.Authorize(new(claimed, Authority, Fingerprint), Deadline);
    }

    private static QualifiedIdentity Patient(string id) => new(East, ResourceType.Parse("Patient"), ResourceId.Parse(id));
}
