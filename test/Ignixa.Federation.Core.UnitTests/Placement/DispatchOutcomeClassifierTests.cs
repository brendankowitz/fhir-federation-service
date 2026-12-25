using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// A rejection status alone never proves a dispatch had no effect: DefinitelyNotApplied needs a whole-dispatch
/// certification, and everything else that is not success is indeterminate.
/// </summary>
public sealed class DispatchOutcomeClassifierTests
{
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly string Hash = new('e', 64);

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Create), 412)]
    [InlineData(nameof(DispatchInteraction.Update), 412)]
    [InlineData(nameof(DispatchInteraction.Delete), 404)]
    [InlineData(nameof(DispatchInteraction.Delete), 410)]
    [InlineData(nameof(DispatchInteraction.Delete), 412)]
    [InlineData(nameof(DispatchInteraction.Transaction), 400)]
    [InlineData(nameof(DispatchInteraction.Transaction), 409)]
    [InlineData(nameof(DispatchInteraction.Transaction), 412)]
    [InlineData(nameof(DispatchInteraction.Transaction), 422)]
    [InlineData(nameof(DispatchInteraction.Create), 500)]
    [InlineData(nameof(DispatchInteraction.Update), 503)]
    [InlineData(nameof(DispatchInteraction.Create), null)]
    [InlineData(nameof(DispatchInteraction.Delete), null)]
    public void RejectionOrNoResponseWithoutCertification_IsIndeterminate(string interaction, int? status)
    {
        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification: null).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 201)]
    [InlineData(nameof(DispatchInteraction.Create), 200)]
    [InlineData(nameof(DispatchInteraction.Update), 200)]
    [InlineData(nameof(DispatchInteraction.Delete), 204)]
    [InlineData(nameof(DispatchInteraction.Delete), 200)]
    [InlineData(nameof(DispatchInteraction.Transaction), 200)]
    public void CompletedSuccess_IsApplied(string interaction, int status)
    {
        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification: null).ShouldBe(DispatchFact.Applied);
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create))]
    [InlineData(nameof(DispatchInteraction.Update))]
    [InlineData(nameof(DispatchInteraction.Delete))]
    [InlineData(nameof(DispatchInteraction.Transaction))]
    public void AcceptedForLaterProcessing_IsIndeterminate(string interaction)
    {
        DispatchOutcomeClassifier.Classify(Parse(interaction), 202, certification: null).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Create), 412)]
    [InlineData(nameof(DispatchInteraction.Update), 412)]
    [InlineData(nameof(DispatchInteraction.Delete), 404)]
    [InlineData(nameof(DispatchInteraction.Delete), 410)]
    [InlineData(nameof(DispatchInteraction.Transaction), 400)]
    public void CertifiedAtMostOnceRejection_IsDefinitelyNotAppliedOnlyForARejection(string interaction, int status)
    {
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.AtMostOnceRejection);

        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Parse(interaction), 500, certification).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Parse(interaction), null, certification).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Parse(interaction), 200, certification).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Update), 500)]
    [InlineData(nameof(DispatchInteraction.Delete), null)]
    [InlineData(nameof(DispatchInteraction.Transaction), 412)]
    public void IndependentNoEffectEvidence_IsDefinitelyNotAppliedForAnyNonSuccess(string interaction, int? status)
    {
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.IndependentNoEffect);

        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Parse(interaction), 201, certification).ShouldBeNull();
    }

    [Fact]
    public void ReadBackAndIdempotencyLookupAreNotCertificationBases()
    {
        Enum.GetValues<WholeDispatchBasis>().ShouldBe([WholeDispatchBasis.AtMostOnceRejection, WholeDispatchBasis.IndependentNoEffect]);
    }

    [Fact]
    public void Classify_RefusesUndefinedInputs()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify((DispatchInteraction)0, 200, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 99, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 600, null));
    }

    [Fact]
    public void Certification_IsInternallyConstructedAndBoundToOneDispatch()
    {
        typeof(WholeDispatchCertification).GetConstructors().ShouldBeEmpty();
        Should.Throw<ArgumentNullException>(() => new WholeDispatchCertification(null!, WholeDispatchBasis.IndependentNoEffect, Hash));
        Should.Throw<ArgumentOutOfRangeException>(() => new WholeDispatchCertification(Scope, (WholeDispatchBasis)0, Hash));
        Should.Throw<ArgumentException>(() => new WholeDispatchCertification(Scope, WholeDispatchBasis.IndependentNoEffect, "abc"));
    }

    [Fact]
    public void DefinitelyNotAppliedEvidence_RequiresAMatchingCertification()
    {
        var other = new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Scope.PermitId, Guid.NewGuid());

        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Hash));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Hash,
            new WholeDispatchCertification(other, WholeDispatchBasis.IndependentNoEffect, Hash)));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.Applied, Hash, Certified(WholeDispatchBasis.IndependentNoEffect)));
        Should.Throw<ArgumentException>(() => new DispatchEvidence(Scope, DispatchFact.Finished, Hash, Certified(WholeDispatchBasis.AtMostOnceRejection)));
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.AtMostOnceRejection);
        var certified = new DispatchEvidence(Scope, DispatchFact.DefinitelyNotApplied, Hash, certification);
        certified.IsDefinite.ShouldBeTrue();
        certified.Certification.ShouldBeSameAs(certification);
        new DispatchEvidence(Scope, DispatchFact.Applied, Hash).Certification.ShouldBeNull();
    }

    private static DispatchInteraction Parse(string interaction) => Enum.Parse<DispatchInteraction>(interaction);

    private static WholeDispatchCertification Certified(WholeDispatchBasis basis) => new(Scope, basis, Hash);
}
