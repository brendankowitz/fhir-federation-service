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
    private static readonly Guid AdmissionId = Guid.NewGuid();

    // The dispatch being classified, and another dispatch of the same admission (a later permit and send).
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), AdmissionId, Guid.NewGuid(), Guid.NewGuid());
    private static readonly DispatchScope OtherDispatch = new(Scope.ActivationId, AdmissionId, Guid.NewGuid(), Guid.NewGuid());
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
        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), status, certification: null, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    public static TheoryData<string, int?> InteractionByStatus()
    {
        // Every HTTP status the classifier accepts, plus no response at all.
        int?[] statuses = [null, .. Enumerable.Range(100, 500).Select(status => (int?)status)];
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

        DispatchOutcomeClassifier.Classify(Scope, parsed, status, certification: null, Corroborating(parsed))
            .ShouldBe(listed ? DispatchFact.Applied : null);
    }

    [Theory]
    [InlineData("https://east.example/fhir/Patient/abc")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/V1.a-2")]
    [InlineData("HTTPS://East.Example/fhir/Patient/abc")]
    public void Create201_IsAppliedOnlyWhenTheLocationIsTheReservedFullUrl(string location)
    {
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, Created(location))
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
    [InlineData("https://east.example/fhir/Patient/abc/_history/1 2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/1\\2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/.")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/..")]
    public void Create201_IsIndeterminateForAnyOtherLocation(string? location)
    {
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, Created(location))
            .ShouldBeNull();
    }

    [Theory]
    [InlineData(".", "https://east.example/fhir/Patient/.")]
    [InlineData(".", "https://east.example/fhir/Patient/./_history/1")]
    [InlineData("..", "https://east.example/fhir/Patient/..")]
    [InlineData("..", "https://east.example/fhir/Patient/../_history/1")]
    public void ReservedDotSegmentId_IsNeverAppliedByCreate201OrATransactionCreateEntry(string id, string location)
    {
        QualifiedIdentity dotted = Patient(id);
        AdmissionBinding binding = Bind([dotted], dotted);

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null,
            DispatchCorroboration.Created(Scope, binding, dotted, Registry, location)).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null,
            DispatchCorroboration.Entries(Scope, binding, Registry, [(DispatchInteraction.Create, dotted)], [(201, location)])).ShouldBeNull();
    }

    [Fact]
    public void Create201_ChecksTheFullUrlOfTheReservedShardBase()
    {
        ShardRegistry rooted = TestShards.Create(TestShards.Shard("east", "k7q2", "https://root.example/"));

        Created("https://root.example/Patient/abc", rooted).ShouldNotBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, Created("https://root.example/Patient/abc", rooted))
            .ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, Created("https://root.example/fhir/Patient/abc", rooted))
            .ShouldBeNull();
    }

    [Theory]
    [InlineData("https://east.example:8443/fhir/Patient/abc", true)]
    [InlineData("https://east.example:8443/fhir/Patient/abc/_history/3", true)]
    [InlineData("https://east.example/fhir/Patient/abc", false)]
    [InlineData("https://east.example:443/fhir/Patient/abc", false)]
    [InlineData("https://east.example:84430/fhir/Patient/abc", false)]
    public void Create201_RequiresThePortTheCanonicalFullUrlCarries(string location, bool applied)
    {
        ShardRegistry ported = TestShards.Create(TestShards.Shard("east", "k7q2", "https://east.example:8443/fhir"));

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, Created(location, ported))
            .ShouldBe(applied ? DispatchFact.Applied : null);
    }

    [Fact]
    public void Transaction200_IsAppliedWhenEveryFrozenEntryHasItsOwnSuccess()
    {
        Transaction200(OkCreate, OkUpdate, OkDelete).ShouldBe(DispatchFact.Applied);
        Transaction200((201, "https://east.example/fhir/Patient/abc"), OkUpdate, (200, null)).ShouldBe(DispatchFact.Applied);
    }

    [Fact]
    public void Transaction200_IsIndeterminateWhenTheEntryCountDiffers()
    {
        Transaction200(OkCreate, OkUpdate).ShouldBeNull();
        Transaction200(OkCreate, OkUpdate, OkDelete, OkDelete).ShouldBeNull();
        Transaction200().ShouldBeNull();
    }

    [Theory]
    [InlineData(0, 200, null)]
    [InlineData(0, 204, null)]
    [InlineData(1, 201, "https://east.example/fhir/Patient/upd1")]
    [InlineData(1, 204, null)]
    [InlineData(2, 201, "https://east.example/fhir/Patient/del1")]
    [InlineData(2, 202, null)]
    public void Transaction200_IsIndeterminateWhenAnEntryStatusDoesNotFitItsInteraction(int entry, int status, string? location)
    {
        Transaction200(Replace(entry, (status, location))).ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Patient/abc")]
    [InlineData("https://east.example/fhir/Patient/upd1")]
    [InlineData("https://west.example/fhir/Patient/abc")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/1 2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/1\\2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/.")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/..")]
    public void Transaction200_IsIndeterminateWhenACreateEntryLocationIsNotItsReservedFullUrl(string? location)
    {
        Transaction200(Replace(0, (201, location))).ShouldBeNull();
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(1, 99)]
    [InlineData(1, 409)]
    [InlineData(2, 412)]
    [InlineData(2, 500)]
    [InlineData(2, 600)]
    public void Transaction200_IsIndeterminateWhenAnyEntryIsIndeterminate(int entry, int? status)
    {
        Transaction200(Replace(entry, (status, null))).ShouldBeNull();
    }

    [Fact]
    public void Transaction200_MatchesEntryIToFrozenEntryI()
    {
        Transaction200(OkUpdate, OkCreate, OkDelete).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, DispatchCorroboration.Entries(Scope, 
            Binding, Registry, [Frozen[1], Frozen[0], Frozen[2]], [OkCreate, OkUpdate, OkDelete])).ShouldBeNull();
    }

    [Fact]
    public void Success_IsIndeterminateWithoutTheMatchingCorroboration()
    {
        DispatchCorroboration entries = DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]);
        DispatchCorroboration created = Created("https://east.example/fhir/Patient/abc");

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, null).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, entries).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, null).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, created).ShouldBeNull();
    }

    [Fact]
    public void Corroboration_RefusesInputsThatDoNotBelongToTheDispatch()
    {
        var stranger = new QualifiedIdentity(Reserved.ShardAlias, Reserved.Type, ResourceId.Parse("zz9stranger"));

        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(Scope, null!, Reserved, Registry, "Patient/abc"));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(Scope, Binding, null!, Registry, "Patient/abc"));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(Scope, Binding, Reserved, null!, "Patient/abc"));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Created(Scope, Binding, stranger, Registry, "Patient/abc"))
            .Message.ShouldNotContain("zz9stranger");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Created(Scope, Binding, Reserved, TestShards.Create(TestShards.West()), "Patient/abc"))
            .Message.ShouldNotContain("abc");

        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(Scope, null!, Registry, Frozen, [OkCreate]));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(Scope, Binding, null!, Frozen, [OkCreate]));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, null!, [OkCreate]));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, null!));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, [], []));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, TestShards.Create(TestShards.West()), Frozen, [(500, null), (500, null), (500, null)]))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, [Frozen[0], Frozen[1]], [OkCreate, OkUpdate]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, [Frozen[0], Frozen[1], Frozen[1]], [OkCreate, OkUpdate, OkUpdate]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], (DispatchInteraction.Delete, stranger)], [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain("zz9stranger");
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], (DispatchInteraction.Transaction, Frozen[2].Reserved)], [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], ((DispatchInteraction)0, Frozen[2].Reserved)], [OkCreate, OkUpdate, OkDelete]));
    }

    [Fact]
    public void Corroboration_RefusesAScopeFromAnotherAdmission()
    {
        var foreign = new DispatchScope(Scope.ActivationId, Guid.NewGuid(), Scope.PermitId, Scope.DispatchId);

        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(null!, Binding, Reserved, Registry, OkCreate.Location));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(null!, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Created(foreign, Binding, Reserved, Registry, OkCreate.Location))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(foreign, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain("abc");
    }

    [Fact]
    public void Corroboration_RefusesACreateWhoseTargetHasNoSentinel()
    {
        AdmissionBinding unguarded = Bind(Frozen.Select(entry => entry.Reserved));

        Should.Throw<ArgumentException>(() => DispatchCorroboration.Created(Scope, unguarded, Reserved, Registry, OkCreate.Location))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, unguarded, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain("abc");
    }

    [Fact]
    public void Corroboration_AcceptsACreateWithItsSentinel()
    {
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null,
            DispatchCorroboration.Created(Scope, Binding, Reserved, Registry, OkCreate.Location)).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null,
            DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete])).ShouldBe(DispatchFact.Applied);
    }

    [Fact]
    public void Corroboration_AcceptsAnUpdateOrDeleteWithoutASentinel()
    {
        AdmissionBinding binding = Bind([Frozen[1].Reserved, Frozen[2].Reserved]);

        binding.Sentinels.ShouldBeEmpty();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null,
            DispatchCorroboration.Entries(Scope, binding, Registry, [Frozen[1], Frozen[2]], [OkUpdate, OkDelete])).ShouldBe(DispatchFact.Applied);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Entries_RefusesASentinelBoundToAnUpdateOrDelete(int entry)
    {
        // The frozen entries and the binding disagree about which entries are creates.
        AdmissionBinding binding = Bind(Frozen.Select(frozen => frozen.Reserved), Reserved, Frozen[entry].Reserved);

        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain(Frozen[entry].Reserved.Id.Value);
    }

    [Fact]
    public void CreateCorroboration_ForAnotherDispatch_IsIndeterminate()
    {
        DispatchCorroboration forOther = DispatchCorroboration.Created(OtherDispatch, Binding, Reserved, Registry, OkCreate.Location);

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Create, 201, null, forOther).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, forOther).ShouldBeNull();
    }

    [Fact]
    public void TransactionCorroboration_ForAnotherDispatch_IsIndeterminate()
    {
        DispatchCorroboration forOther = DispatchCorroboration.Entries(OtherDispatch, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]);

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Transaction, 200, null, forOther).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, forOther).ShouldBeNull();
    }

    [Fact]
    public void CertificationForAnotherDispatch_IsIndeterminate()
    {
        var forOther = new WholeDispatchCertification(OtherDispatch, WholeDispatchBasis.AtMostOnceRejection, Hash);

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Update, 412, forOther, null).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 412, forOther, null).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Transaction), 400)]
    public void SameScopeCertification_WithAForeignCorroboration_IsIndeterminate(string interaction, int status)
    {
        DispatchInteraction dispatched = Parse(interaction);
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.AtMostOnceRejection);
        DispatchCorroboration foreign = dispatched == DispatchInteraction.Create
            ? DispatchCorroboration.Created(OtherDispatch, Binding, Reserved, Registry, OkCreate.Location)
            : DispatchCorroboration.Entries(OtherDispatch, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]);

        DispatchOutcomeClassifier.Classify(Scope, dispatched, status, certification, null).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Scope, dispatched, status, certification, foreign).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 201)]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Transaction), 200)]
    [InlineData(nameof(DispatchInteraction.Transaction), 400)]
    public void ForeignCertification_WithASameScopeCorroboration_IsIndeterminate(string interaction, int status)
    {
        DispatchInteraction dispatched = Parse(interaction);
        var foreign = new WholeDispatchCertification(OtherDispatch, WholeDispatchBasis.AtMostOnceRejection, Hash);
        DispatchCorroboration corroboration = Corroborating(dispatched)!;

        DispatchOutcomeClassifier.Classify(Scope, dispatched, status, foreign, corroboration).ShouldBeNull();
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

        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), status, certification, Corroborating(Parse(interaction))).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), 500, certification, Corroborating(Parse(interaction))).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), null, certification, Corroborating(Parse(interaction))).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), 200, certification, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    [Theory]
    [InlineData(nameof(DispatchInteraction.Create), 409)]
    [InlineData(nameof(DispatchInteraction.Update), 500)]
    [InlineData(nameof(DispatchInteraction.Delete), null)]
    [InlineData(nameof(DispatchInteraction.Transaction), 412)]
    public void IndependentNoEffectEvidence_IsDefinitelyNotAppliedForAnyNonSuccess(string interaction, int? status)
    {
        WholeDispatchCertification certification = Certified(WholeDispatchBasis.IndependentNoEffect);

        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), status, certification, Corroborating(Parse(interaction))).ShouldBe(DispatchFact.DefinitelyNotApplied);
        DispatchOutcomeClassifier.Classify(Scope, Parse(interaction), 201, certification, Corroborating(Parse(interaction))).ShouldBeNull();
    }

    [Fact]
    public void ReadBackAndIdempotencyLookupAreNotCertificationBases()
    {
        Enum.GetValues<WholeDispatchBasis>().ShouldBe([WholeDispatchBasis.AtMostOnceRejection, WholeDispatchBasis.IndependentNoEffect]);
    }

    [Fact]
    public void Classify_RefusesUndefinedInputs()
    {
        Should.Throw<ArgumentNullException>(() => DispatchOutcomeClassifier.Classify(null!, DispatchInteraction.Create, 201, null, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, (DispatchInteraction)0, 200, null, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 99, null, null));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 600, null, null));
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
    private static readonly QualifiedIdentity Reserved = Patient("abc");

    // The frozen transaction: a create at the reserved ID, then a conditional update and a conditional delete.
    private static readonly (DispatchInteraction Interaction, QualifiedIdentity Reserved)[] Frozen =
        [(DispatchInteraction.Create, Reserved), (DispatchInteraction.Update, Patient("upd1")), (DispatchInteraction.Delete, Patient("del1"))];

    private static readonly AdmissionBinding Binding = Bind(Frozen.Select(entry => entry.Reserved), Reserved);

    private static readonly (int? Status, string? Location) OkCreate = (201, "https://east.example/fhir/Patient/abc/_history/1");
    private static readonly (int? Status, string? Location) OkUpdate = (200, null);
    private static readonly (int? Status, string? Location) OkDelete = (204, null);

    private static QualifiedIdentity Patient(string id) => new(ShardAlias.Parse("k7q2"), ResourceType.Parse("Patient"), ResourceId.Parse(id));

    private static DispatchInteraction Parse(string interaction) => Enum.Parse<DispatchInteraction>(interaction);

    // A binding of this admission over the identities, with a fresh sentinel for each create target.
    private static AdmissionBinding Bind(IEnumerable<QualifiedIdentity> identities, params QualifiedIdentity[] creates) => new(
        new string('a', 64),
        AdmissionId,
        new string('b', 64),
        new Target(Reserved.ShardAlias, 1, 1),
        [.. identities],
        creates.ToDictionary(target => target, _ => SentinelId.New()));

    // The corroboration a fully successful dispatch of this interaction would carry, so only the status varies.
    private static DispatchCorroboration? Corroborating(DispatchInteraction interaction) => interaction switch
    {
        DispatchInteraction.Create => Created("https://east.example/fhir/Patient/abc/_history/1"),
        DispatchInteraction.Transaction => DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]),
        _ => null,
    };

    private static DispatchCorroboration Created(string? location, ShardRegistry? registry = null) =>
        DispatchCorroboration.Created(Scope, Binding, Reserved, registry ?? Registry, location);

    private static (int? Status, string? Location)[] Replace(int entry, (int? Status, string? Location) response)
    {
        (int? Status, string? Location)[] responses = [OkCreate, OkUpdate, OkDelete];
        responses[entry] = response;
        return responses;
    }

    private static DispatchFact? Transaction200(params (int? Status, string? Location)[] responses) =>
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, responses));

    private static WholeDispatchCertification Certified(WholeDispatchBasis basis) => new(Scope, basis, Hash);
}
