using System.Reflection;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// Monotonic resolution settles an Unknown dispatch without a fence, and only on a certified write capability of the
/// profile the proof was read under, on the lineage the permit was authorized against, for this binding.
/// </summary>
public sealed class MonotonicResolutionTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("m3p8");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly QualifiedIdentity Updatee = new(East, Patient, ResourceId.Parse("upd1"));
    private static readonly QualifiedIdentity Created = new(East, Patient, ResourceId.Parse("new1"));
    private static readonly QualifiedIdentity Deletee = new(East, Patient, ResourceId.Parse("del1"));
    private static readonly QualifiedIdentity SecondUpdatee = new(East, Patient, ResourceId.Parse("upd2"));
    private static readonly QualifiedIdentity Stranger = new(East, Patient, ResourceId.Parse("other"));
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string LedgerKey = new('b', 64);
    private static readonly string ConsumptionHash = new('d', 64);
    private static readonly string Evidence = new('e', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly BackendLineage Lineage = new(East, Guid.NewGuid(), 2);
    private static readonly PermitBinding Authority = new(
        Scope, new DispatchEpoch(East, 4), ProcessIncarnation.New(), Lineage, new string('f', 64));
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);
    private static readonly WriteProfileManifest Certified =
        WriteProfileManifest.IgnixaPinned.Certify(WriteCapability.MonotonicIfMatchUpdateApplied, Evidence);

    [Fact]
    public void Resolve_OnACertifiedCapability_ResolvesAsMonotonic_AndLiftsTheBarrier()
    {
        DispatchState unknown = Unknown();

        DispatchState resolved = unknown.Resolve(Proof(), Lineage, Certified);

        resolved.Transition.ShouldBe(EvidenceTransitions.Resolved);
        resolved.ResolutionBasis.ShouldBe(ResolutionBasis.Monotonic);
        resolved.Binding.ShouldBeSameAs(unknown.Binding);
        resolved.Blocks([Updatee]).ShouldBeFalse();
        unknown.Blocks([Updatee]).ShouldBeTrue();
        unknown.ResolutionBasis.ShouldBeNull();
    }

    [Fact]
    public void Resolve_OnARestoredUnknown_NeedsNoHolder()
    {
        DispatchState restored = Restore(Unknown());

        restored.Resolve(Proof(), Lineage, Certified).ResolutionBasis.ShouldBe(ResolutionBasis.Monotonic);
    }

    [Theory]
    [InlineData("next-generation")]
    [InlineData("previous-generation")]
    [InlineData("other-token")]
    [InlineData("other-shard")]
    public void Resolve_RefusesACurrentLineageOtherThanTheAuthorized(string change)
    {
        BackendLineage current = change switch
        {
            "next-generation" => new(East, Lineage.LineageToken, Lineage.Generation + 1),
            "previous-generation" => new(East, Lineage.LineageToken, Lineage.Generation - 1),
            "other-token" => new(East, Guid.NewGuid(), Lineage.Generation),
            _ => new(West, Lineage.LineageToken, Lineage.Generation),
        };

        Should.Throw<InvalidOperationException>(() => Unknown().Resolve(Proof(), current, Certified));
    }

    [Fact]
    public void Resolve_RefusesAProofReadOnAnotherLineage_EvenWhenCurrentMatchesIt()
    {
        var restoredBackend = new BackendLineage(East, Guid.NewGuid(), Lineage.Generation);

        Should.Throw<InvalidOperationException>(
            () => Unknown().Resolve(Proof(lineage: restoredBackend), restoredBackend, Certified));
        Should.Throw<InvalidOperationException>(
            () => Unknown().Resolve(Proof(lineage: restoredBackend), Lineage, Certified));
    }

    [Fact]
    public void Resolve_RefusesEveryProfileThatDoesNotCertifyTheCapability()
    {
        DispatchState unknown = Unknown();

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Proof(), Lineage, WriteProfileManifest.IgnixaPinned));
        Should.Throw<InvalidOperationException>(
            () => unknown.Resolve(Proof(pin: WriteProfileManifest.MsFhir5284.Pin), Lineage, WriteProfileManifest.MsFhir5284));

        // Certifying another capability certifies nothing for this one.
        WriteProfileManifest deleteOnly = WriteProfileManifest
            .Declare(Certified.Pin, [WriteCapability.Delete, WriteCapability.MonotonicIfMatchUpdateApplied])
            .Certify(WriteCapability.Delete, Evidence);
        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Proof(), Lineage, deleteOnly));
    }

    [Fact]
    public void Resolve_RefusesAProofReadUnderAnotherPin()
    {
        WriteProfileManifest otherBuild = WriteProfileManifest
            .Declare("ignixa@0000beef", [WriteCapability.MonotonicIfMatchUpdateApplied])
            .Certify(WriteCapability.MonotonicIfMatchUpdateApplied, Evidence);

        Should.Throw<InvalidOperationException>(() => Unknown().Resolve(Proof(), Lineage, otherBuild));
        Should.Throw<InvalidOperationException>(() => Unknown().Resolve(Proof(pin: otherBuild.Pin), Lineage, Certified));
    }

    [Fact]
    public void Resolve_RefusesATargetOutsideTheBindingOrACreateTarget()
    {
        Should.Throw<InvalidOperationException>(() => Unknown().Resolve(Proof(target: Stranger), Lineage, Certified));

        DispatchState create = Unknown([Created], withSentinel: Created, interaction: DispatchInteraction.Create);
        Should.Throw<InvalidOperationException>(() => create.Resolve(Proof(target: Created), Lineage, Certified));
    }

    // A delete of the proof's target is not an update of it: the frozen interaction, not the identity, decides.
    [Fact]
    public void Resolve_RefusesAStandaloneDeleteOfTheTarget()
    {
        DispatchState delete = Unknown([Updatee], interaction: DispatchInteraction.Delete);

        Should.Throw<InvalidOperationException>(() => delete.Resolve(Proof(), Lineage, Certified));
        delete.Transition.ShouldBe(EvidenceTransitions.Unknown);
    }

    // A transaction with one update entry is still a transaction: its top-level response is not the update's, so the
    // capability certified for a standalone conditional update proves nothing about it, fresh or restored.
    [Fact]
    public void Resolve_RefusesAOneEntryTransaction_AndTheStateStaysUnknown()
    {
        DispatchState unknown = Unknown([Updatee], interaction: DispatchInteraction.Transaction);

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Proof(), Lineage, Certified));
        Should.Throw<InvalidOperationException>(() => Restore(unknown).Resolve(Proof(), Lineage, Certified));

        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        unknown.ResolutionBasis.ShouldBeNull();
        unknown.Blocks([Updatee]).ShouldBeTrue();
    }

    // A transaction's binding records no interaction per entry, so one update's successor proves nothing about a sibling
    // entry: a delete (Q-P2 leaves its success indeterminate) or another update that never applied. Only a proof of every
    // frozen entry's effect could settle these; certifying the single-update capability must not.
    [Theory]
    [InlineData("update-and-delete")]
    [InlineData("update-and-update")]
    [InlineData("update-and-create")]
    public void Resolve_RefusesAMultiIdentityBinding_AndTheStateStaysUnknown(string shape)
    {
        DispatchState unknown = shape switch
        {
            "update-and-delete" => Unknown([Updatee, Deletee], interaction: DispatchInteraction.Transaction),
            "update-and-update" => Unknown([Updatee, SecondUpdatee], interaction: DispatchInteraction.Transaction),
            _ => Unknown([Updatee, Created], withSentinel: Created, interaction: DispatchInteraction.Transaction),
        };

        Should.Throw<InvalidOperationException>(() => unknown.Resolve(Proof(), Lineage, Certified));

        unknown.Transition.ShouldBe(EvidenceTransitions.Unknown);
        unknown.ResolutionBasis.ShouldBeNull();
        unknown.Blocks([Updatee]).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => Restore(unknown).Resolve(Proof(), Lineage, Certified));
    }

    [Fact]
    public void Resolve_RefusesAProofForAnotherDispatch()
    {
        var other = new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Scope.PermitId, Guid.NewGuid());

        Should.Throw<InvalidOperationException>(() => Unknown().Resolve(Proof(scope: other), Lineage, Certified));
    }

    [Theory]
    [InlineData(EvidenceTransitions.Claimed)]
    [InlineData(EvidenceTransitions.Dispatched)]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void Resolve_IsRefusedOutsideUnknown(string transition)
    {
        DispatchState state = transition == EvidenceTransitions.Claimed ? Claim() : Restore(Unknown(), transition);

        state.Transition.ShouldBe(transition);
        Should.Throw<InvalidOperationException>(() => state.Resolve(Proof(), Lineage, Certified));
    }

    [Fact]
    public void Resolve_RefusesAnAlreadyResolvedState()
    {
        DispatchState resolved = Unknown().Resolve(Proof(), Lineage, Certified);

        Should.Throw<InvalidOperationException>(() => resolved.Resolve(Proof(), Lineage, Certified));
    }

    [Fact]
    public void Resolve_RefusesNullArguments()
    {
        DispatchState unknown = Unknown();

        Should.Throw<ArgumentNullException>(() => unknown.Resolve(null!, Lineage, Certified));
        Should.Throw<ArgumentNullException>(() => unknown.Resolve(Proof(), null!, Certified));
        Should.Throw<ArgumentNullException>(() => unknown.Resolve(Proof(), Lineage, null!));
    }

    [Fact]
    public void Proof_RefusesAnExpectedVersionThatIsNotAnId_AndMalformedHashes()
    {
        Should.Throw<ArgumentException>(() => Proof(expectedVersion: "W/\"1\""));
        Should.Throw<ArgumentNullException>(() => Proof(expectedVersion: null!));
        Should.Throw<ArgumentException>(() => new IfMatchUpdateApplied(
            Scope, Lineage, Certified.Pin, "nothex", Updatee, "1", Evidence, Evidence));
        Should.Throw<ArgumentException>(() => new IfMatchUpdateApplied(
            Scope, Lineage, Certified.Pin, Evidence, Updatee, "1", "nothex", Evidence));
        Should.Throw<ArgumentException>(() => new IfMatchUpdateApplied(
            Scope, Lineage, Certified.Pin, Evidence, Updatee, "1", Evidence, "nothex"));
    }

    [Fact]
    public void ConsumedCondition_IsAuditOnly_NoTransitionAcceptsIt()
    {
        var evidence = new ConditionConsumedEvidence(Scope, Updatee, "1", Evidence);
        evidence.ExpectedVersion.ShouldBe("1");

        typeof(DispatchState)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .SelectMany(method => method.GetParameters())
            .Where(parameter => typeof(ConditionConsumedEvidence).IsAssignableFrom(parameter.ParameterType))
            .ShouldBeEmpty();
        typeof(ConditionConsumedEvidence).IsAssignableTo(typeof(MonotonicDispatchProof)).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => new ConditionConsumedEvidence(Scope, Updatee, "W/\"1\"", Evidence));
    }

    [Fact]
    public void ResolutionBasis_NamesExactlyTheFourCertifiedBases() =>
        Enum.GetValues<ResolutionBasis>().ShouldBe([
            ResolutionBasis.Physical,
            ResolutionBasis.Monotonic,
            ResolutionBasis.HolderNotSent,
            ResolutionBasis.HolderLateApplied,
        ]);

    [Fact]
    public void MonotonicProofs_HaveNoPublicConstructor()
    {
        typeof(MonotonicDispatchProof).GetConstructors().ShouldBeEmpty();
        typeof(IfMatchUpdateApplied).GetConstructors().ShouldBeEmpty();
        typeof(ConditionConsumedEvidence).GetConstructors().ShouldBeEmpty();
    }

    private static IfMatchUpdateApplied Proof(
        DispatchScope? scope = null,
        BackendLineage? lineage = null,
        string? pin = null,
        QualifiedIdentity? target = null,
        string expectedVersion = "1") =>
        new(scope ?? Scope, lineage ?? Lineage, pin ?? Certified.Pin, Evidence, target ?? Updatee, expectedVersion, Evidence, Evidence);

    // A single conditional update by default: the only binding an IfMatchUpdateApplied proof can settle.
    private static DispatchState Claim(
        IReadOnlyList<QualifiedIdentity>? identities = null,
        QualifiedIdentity? withSentinel = null,
        DispatchInteraction interaction = DispatchInteraction.Update) =>
        new(new AdmissionBinding(
            LedgerKey, Scope.AdmissionId, Fingerprint, new Target(East, 1, 3), interaction, identities ?? [Updatee],
            withSentinel is null ? null : new Dictionary<QualifiedIdentity, SentinelId> { [withSentinel] = SentinelId.New() }));

    private static DispatchState Unknown(
        IReadOnlyList<QualifiedIdentity>? identities = null,
        QualifiedIdentity? withSentinel = null,
        DispatchInteraction interaction = DispatchInteraction.Update)
    {
        DispatchState claimed = Claim(identities, withSentinel, interaction);
        var authorization = new ClaimAuthorization(claimed, Authority, Fingerprint);
        DispatchState dispatched = claimed.Authorize(authorization, Deadline);
        authorization.Permit.Consume(ConsumptionHash);
        return dispatched.RecordUnknown(After, Skew);
    }

    private static DispatchState Restore(DispatchState persisted, string? transition = null) => DispatchState.Restore(
        persisted.Binding, transition ?? persisted.Transition, persisted.SendDeadline, persisted.PermitCommitment, persisted.Authority);
}
