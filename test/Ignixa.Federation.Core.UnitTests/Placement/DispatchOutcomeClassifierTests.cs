using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Shards;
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
        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification: null, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    public static TheoryData<string, int?> InteractionByStatus()
    {
        int?[] statuses = [null, 100, 101, 200, 201, 202, 203, 204, 205, 206, 207, 226, 300, 301, 302, 304, 307, 400, 401, 403, 404, 409, 410, 412, 422, 429, 500, 502, 503, 504];
        var data = new TheoryData<string, int?>();
        foreach (DispatchInteraction interaction in Enum.GetValues<DispatchInteraction>())
        {
            foreach (int? status in statuses)
            {
                data.Add(interaction.ToString(), status);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InteractionByStatus))]
    public void Uncertified_IsAppliedOnlyForTheListedSuccessStatusOfEachInteraction(string interaction, int? status)
    {
        DispatchInteraction parsed = Parse(interaction);
        bool listed = (parsed, status) switch
        {
            (DispatchInteraction.Create, 201) => true,
            (DispatchInteraction.Update or DispatchInteraction.Delete, 200 or 204) => true,
            (DispatchInteraction.Transaction, 200) => true,
            _ => false,
        };

        DispatchOutcomeClassifier.Classify(parsed, status, certification: null, Corroborating(parsed))
            .ShouldBe(listed ? DispatchFact.Applied : null);
    }

    [Theory]
    [InlineData("https://east.example/fhir/Patient/abc")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/V1.a-2")]
    [InlineData("HTTPS://East.Example/fhir/Patient/abc")]
    public void Create201_IsAppliedOnlyWhenTheLocationIsTheReservedFullUrl(string location)
    {
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, Created(location))
            .ShouldBe(DispatchFact.Applied);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example/Patient/abc")]
    [InlineData("https://evil.example/fhir/Patient/abc")]
    [InlineData("https://west.example/fhir/Patient/abc")]
    [InlineData("https://east.example.evil/fhir/Patient/abc")]
    [InlineData("https://user@east.example/fhir/Patient/abc")]
    [InlineData("https://east.example:443/fhir/Patient/abc")]
    [InlineData("http://east.example/fhir/Patient/abc")]
    [InlineData("//east.example/fhir/Patient/abc")]
    [InlineData("foo/Patient/abc")]
    [InlineData("Observation/Patient/abc")]
    [InlineData("Patient/abc")]
    [InlineData("Patient/abc/_history/1")]
    [InlineData("/fhir/Patient/abc")]
    [InlineData("https://east.example/x/fhir/Patient/abc")]
    [InlineData("https://east.example/FHIR/Patient/abc")]
    [InlineData("https://east.example/fhir/Observation/abc")]
    [InlineData("https://east.example/fhir/Patient/ABC")]
    [InlineData("https://east.example/fhir/Patient/abcd")]
    [InlineData("https://east.example/fhir/Patient/abc/")]
    [InlineData("https://east.example/fhir/Patient/abc ")]
    [InlineData("https://east.example/fhir/Patient/abc#x")]
    [InlineData("https://east.example/fhir/Patient/abc?_format=json")]
    [InlineData("https://east.example/fhir/Patient/abc/_history")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/")]
    [InlineData("https://east.example/fhir/Patient/abc/_HISTORY/2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2/")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/1/2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2#x")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2?x=1")]
    public void Create201_IsIndeterminateForAnyOtherLocation(string? location)
    {
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, Created(location))
            .ShouldBeNull();
    }

    [Fact]
    public void Create201_ChecksTheFullUrlOfTheReservedShardBase()
    {
        ShardRegistry rooted = TestShards.Create(TestShards.Shard("east", "k7q2", "https://root.example/"));

        Created("https://root.example/Patient/abc", rooted).ShouldNotBeNull();
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, Created("https://root.example/Patient/abc", rooted))
            .ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, Created("https://root.example/fhir/Patient/abc", rooted))
            .ShouldBeNull();
    }

    [Fact]
    public void Transaction200_IsIndeterminateForAPartialOrMismatchedBundle()
    {
        Transaction200([DispatchFact.Applied, DispatchFact.Applied], frozen: 2).ShouldBe(DispatchFact.Applied);

        Transaction200([DispatchFact.Applied], frozen: 2).ShouldBeNull();
        Transaction200([DispatchFact.Applied, DispatchFact.Applied, DispatchFact.Applied], frozen: 2).ShouldBeNull();
        Transaction200([DispatchFact.Applied, null], frozen: 2).ShouldBeNull();
        Transaction200([DispatchFact.Applied, DispatchFact.DefinitelyNotApplied], frozen: 2).ShouldBeNull();
        Transaction200([DispatchFact.Finished, DispatchFact.Applied], frozen: 2).ShouldBeNull();
        Transaction200([], frozen: 1).ShouldBeNull();
    }

    [Fact]
    public void Success_IsIndeterminateWithoutTheMatchingCorroboration()
    {
        DispatchCorroboration entries = DispatchCorroboration.Entries(1, [DispatchFact.Applied]);
        DispatchCorroboration created = Created("https://east.example/fhir/Patient/abc");

        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, null).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 201, null, entries).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Transaction, 200, null, null).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Transaction, 200, null, created).ShouldBeNull();
    }

    [Fact]
    public void Corroboration_RefusesInvalidInputs()
    {
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(null!, Registry, "Patient/abc"));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(Reserved, null!, "Patient/abc"));
        Exception unknownShard = Should.Throw<ArgumentException>(() =>
            DispatchCorroboration.Created(Reserved, TestShards.Create(TestShards.West()), "Patient/abc"));
        unknownShard.Message.ShouldNotContain("abc");
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchCorroboration.Entries(0, []));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(1, null!));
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

        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification, Corroborating(Parse(interaction))).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Parse(interaction), 500, certification, Corroborating(Parse(interaction))).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Parse(interaction), null, certification, Corroborating(Parse(interaction))).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Parse(interaction), 200, certification, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Update), 500)]
    [InlineData(nameof(DispatchInteraction.Delete), null)]
    [InlineData(nameof(DispatchInteraction.Transaction), 412)]
    public void IndependentNoEffectEvidence_IsDefinitelyNotAppliedForAnyNonSuccess(string interaction, int? status)
    {
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.IndependentNoEffect);

        DispatchOutcomeClassifier.Classify(Parse(interaction), status, certification, Corroborating(Parse(interaction))).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Parse(interaction), 201, certification, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    [Fact]
    public void ReadBackAndIdempotencyLookupAreNotCertificationBases()
    {
        Enum.GetValues<WholeDispatchBasis>().ShouldBe([WholeDispatchBasis.AtMostOnceRejection, WholeDispatchBasis.IndependentNoEffect]);
    }

    [Fact]
    public void Classify_RefusesUndefinedInputs()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify((DispatchInteraction)0, 200, null, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 99, null, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(DispatchInteraction.Create, 600, null, null));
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

    // east (alias k7q2): https://east.example/fhir; west (alias p9xm): https://west.example/fhir.
    private static readonly ShardRegistry Registry = TestShards.Create(TestShards.East(), TestShards.West());
    private static readonly QualifiedIdentity Reserved = new(ShardAlias.Parse("k7q2"), ResourceType.Parse("Patient"), ResourceId.Parse("abc"));

    private static DispatchInteraction Parse(string interaction) => Enum.Parse<DispatchInteraction>(interaction);

    // The corroboration a fully successful dispatch of this interaction would carry, so only the status varies.
    private static DispatchCorroboration? Corroborating(DispatchInteraction interaction) => interaction switch
    {
        DispatchInteraction.Create => Created("https://east.example/fhir/Patient/abc/_history/1"),
        DispatchInteraction.Transaction => DispatchCorroboration.Entries(2, [DispatchFact.Applied, DispatchFact.Applied]),
        _ => null,
    };

    private static DispatchCorroboration Created(string? location, ShardRegistry? registry = null) =>
        DispatchCorroboration.Created(Reserved, registry ?? Registry, location);

    private static DispatchFact? Transaction200(DispatchFact?[] entries, int frozen) =>
        DispatchOutcomeClassifier.Classify(DispatchInteraction.Transaction, 200, null, DispatchCorroboration.Entries(frozen, entries));

    private static WholeDispatchCertification Certified(WholeDispatchBasis basis) => new(Scope, basis, Hash);
}
