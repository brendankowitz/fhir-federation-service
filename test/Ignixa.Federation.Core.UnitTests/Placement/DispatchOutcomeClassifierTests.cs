using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// A response status alone never proves a dispatch had no effect: the classifier yields Applied from a matching
/// corroboration, or for a delete from a certified Delete capability, or nothing. DefinitelyNotApplied comes only from
/// the holder's NotSent or drained history.
/// </summary>
public sealed class DispatchOutcomeClassifierTests
{
    private static readonly Guid AdmissionId = Guid.NewGuid();

    // The dispatch being classified, and another dispatch of the same admission (a later permit and send).
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), AdmissionId, Guid.NewGuid(), Guid.NewGuid());
    private static readonly DispatchScope OtherDispatch = new(Scope.ActivationId, AdmissionId, Guid.NewGuid(), Guid.NewGuid());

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
    [InlineData(nameof(DispatchInteraction.Update), null)]
    [InlineData(nameof(DispatchInteraction.Delete), null)]
    [InlineData(nameof(DispatchInteraction.Transaction), null)]
    public void RejectionOrNoResponse_IsIndeterminateOnEveryProfile(string interaction, int? status)
    {
        DispatchInteraction parsed = Parse(interaction);
        foreach ((string name, WriteProfileManifest profile) in Profiles)
        {
            DispatchOutcomeClassifier.Classify(Scope, parsed, status, Corroborating(parsed), profile).ShouldBeNull(name);
        }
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
    public void Classify_IsAppliedOnlyForTheListedSuccessOfEachInteraction_AndNeverDefinitelyNotApplied(string interaction, int? status)
    {
        DispatchInteraction parsed = Parse(interaction);
        foreach ((string name, WriteProfileManifest profile) in Profiles)
        {
            // The frozen transaction holds a delete entry, so it too needs a certified Delete capability.
            bool deletes = profile.IsCertified(WriteCapability.Delete);
            bool listed = (parsed, status) switch
            {
                (DispatchInteraction.Create, 201) => true,
                (DispatchInteraction.Update, 200 or 204) => true,
                (DispatchInteraction.Delete, 200 or 204) => deletes,
                (DispatchInteraction.Transaction, 200) => deletes,
                _ => false,
            };

            DispatchOutcomeClassifier.Classify(Scope, parsed, status, Corroborating(parsed), profile)
                .ShouldBe(listed ? DispatchFact.Applied : null, name);
        }
    }

    [Theory]
    [InlineData(nameof(WriteProfileManifest.IgnixaPinned), 200, false)]
    [InlineData(nameof(WriteProfileManifest.IgnixaPinned), 204, false)]
    [InlineData(nameof(WriteProfileManifest.MsFhir5284), 200, false)]
    [InlineData(nameof(WriteProfileManifest.MsFhir5284), 204, false)]
    [InlineData(nameof(DeleteCandidate), 200, false)]
    [InlineData(nameof(DeleteCandidate), 204, false)]
    [InlineData(nameof(MonotonicCertified), 200, false)]
    [InlineData(nameof(MonotonicCertified), 204, false)]
    [InlineData(nameof(DeleteCertified), 200, true)]
    [InlineData(nameof(DeleteCertified), 204, true)]
    public void DeleteSuccess_AloneOrAsATransactionEntry_IsAppliedOnlyUnderACertifiedDeleteCapability(string profile, int status, bool applied)
    {
        WriteProfileManifest manifest = Profiles.Single(entry => entry.Name == profile).Profile;
        DispatchCorroboration entries = DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, Replace(2, (status, null, null)));

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Delete, status, null, manifest)
            .ShouldBe(applied ? DispatchFact.Applied : null);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, entries, manifest)
            .ShouldBe(applied ? DispatchFact.Applied : null);
    }

    [Fact]
    public void Transaction200_WithoutADeleteEntry_NeedsNoDeleteCapability()
    {
        (DispatchInteraction, QualifiedIdentity, string?)[] frozen = [Frozen[0], Frozen[1]];
        AdmissionBinding binding = Bind([Frozen[0].Reserved, Frozen[1].Reserved], Reserved);

        foreach ((string name, WriteProfileManifest profile) in Profiles)
        {
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200,
                DispatchCorroboration.Entries(Scope, binding, Registry, frozen, [OkCreate, OkUpdate]), profile)
                .ShouldBe(DispatchFact.Applied, name);
        }
    }

    [Theory]
    [InlineData("W/\"2\"", true)]
    [InlineData("\"2\"", true)]
    [InlineData("W/\"V1.a-2\"", true)]
    [InlineData("W/\"1\"", false)]
    [InlineData("\"1\"", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("2", false)]
    [InlineData("W/2", false)]
    [InlineData("w/\"2\"", false)]
    [InlineData(" W/\"2\"", false)]
    [InlineData("W/\"2\" ", false)]
    [InlineData("W/ \"2\"", false)]
    [InlineData("\"", false)]
    [InlineData("\"\"", false)]
    [InlineData("W/\"2", false)]
    [InlineData("W/\"2 3\"", false)]
    [InlineData("W/\".\"", false)]
    [InlineData("W/\"..\"", false)]
    [InlineData("W/\"2\", W/\"3\"", false)]
    public void Update_IsAppliedOnlyWhenTheETagNamesAVersionOtherThanTheIfMatchVersion(string? etag, bool applied)
    {
        DispatchCorroboration updated = DispatchCorroboration.Updated(Scope, Binding, Updatee, "1", etag);

        foreach (int status in new[] { 200, 204 })
        {
            foreach ((string name, WriteProfileManifest profile) in Profiles)
            {
                DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, status, updated, profile)
                    .ShouldBe(applied ? DispatchFact.Applied : null, $"{status} {name}");
            }
        }
    }

    [Theory]
    [InlineData("W/\"2\"", true)]
    [InlineData("\"2\"", true)]
    [InlineData("W/\"1\"", false)]
    [InlineData("\"1\"", false)]
    [InlineData(null, false)]
    [InlineData("2", false)]
    [InlineData("W/\"..\"", false)]
    public void Transaction200_UpdateEntryIsAppliedOnlyWhenItsETagNamesANewVersion(string? etag, bool applied)
    {
        Transaction200(Replace(1, (200, null, etag))).ShouldBe(applied ? DispatchFact.Applied : null);
    }

    [Theory]
    [InlineData("https://east.example/fhir/Patient/abc")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/2")]
    [InlineData("https://east.example/fhir/Patient/abc/_history/V1.a-2")]
    [InlineData("HTTPS://East.Example/fhir/Patient/abc")]
    public void Create201_IsAppliedOnlyWhenTheLocationIsTheReservedFullUrl(string location)
    {
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, Created(location), Pinned)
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
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, Created(location), Pinned)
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

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201,
            DispatchCorroboration.Created(Scope, binding, dotted, Registry, location), Pinned).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200,
            DispatchCorroboration.Entries(Scope, binding, Registry, [(DispatchInteraction.Create, dotted, null)], [(201, location, null)]), Pinned)
            .ShouldBeNull();
    }

    [Fact]
    public void Create201_ChecksTheFullUrlOfTheReservedShardBase()
    {
        ShardRegistry rooted = TestShards.Create(TestShards.Shard("east", "k7q2", "https://root.example/"));

        Created("https://root.example/Patient/abc", rooted).ShouldNotBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, Created("https://root.example/Patient/abc", rooted), Pinned)
            .ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, Created("https://root.example/fhir/Patient/abc", rooted), Pinned)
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

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, Created(location, ported), Pinned)
            .ShouldBe(applied ? DispatchFact.Applied : null);
    }

    [Fact]
    public void Transaction200_IsAppliedWhenEveryFrozenEntryHasItsOwnSuccess()
    {
        Transaction200(OkCreate, OkUpdate, OkDelete).ShouldBe(DispatchFact.Applied);
        Transaction200((201, "https://east.example/fhir/Patient/abc", null), (200, null, "\"7\""), (200, null, null))
            .ShouldBe(DispatchFact.Applied);
    }

    [Fact]
    public void Transaction200_IsIndeterminateWhenTheEntryCountDiffers()
    {
        Transaction200(OkCreate, OkUpdate).ShouldBeNull();
        Transaction200(OkCreate, OkUpdate, OkDelete, OkDelete).ShouldBeNull();
        Transaction200().ShouldBeNull();
    }

    [Theory]
    [InlineData(0, 200, null, null)]
    [InlineData(0, 204, null, null)]
    [InlineData(1, 201, "https://east.example/fhir/Patient/upd1", "W/\"2\"")]
    [InlineData(1, 204, null, "W/\"2\"")]
    [InlineData(1, 204, null, null)]
    [InlineData(2, 201, "https://east.example/fhir/Patient/del1", null)]
    [InlineData(2, 202, null, null)]
    public void Transaction200_IsIndeterminateWhenAnEntryStatusDoesNotFitItsInteraction(int entry, int status, string? location, string? etag)
    {
        Transaction200(Replace(entry, (status, location, etag))).ShouldBeNull();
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
        Transaction200(Replace(0, (201, location, null))).ShouldBeNull();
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
        Transaction200(Replace(entry, (status, null, "W/\"2\""))).ShouldBeNull();
    }

    [Fact]
    public void Transaction200_MatchesEntryIToFrozenEntryI()
    {
        Transaction200(OkUpdate, OkCreate, OkDelete).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, DispatchCorroboration.Entries(Scope,
            Binding, Registry, [Frozen[1], Frozen[0], Frozen[2]], [OkCreate, OkUpdate, OkDelete]), DeleteCertified).ShouldBeNull();
    }

    [Fact]
    public void Success_IsIndeterminateWithoutTheMatchingCorroboration()
    {
        DispatchCorroboration entries = DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]);
        DispatchCorroboration created = Created("https://east.example/fhir/Patient/abc");
        DispatchCorroboration updated = DispatchCorroboration.Updated(Scope, Binding, Updatee, "1", "W/\"2\"");

        foreach ((string name, WriteProfileManifest profile) in Profiles)
        {
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, entries, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, updated, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 200, null, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 204, null, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 200, created, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 200, entries, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, null, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, created, profile).ShouldBeNull(name);
            DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, updated, profile).ShouldBeNull(name);
        }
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
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, TestShards.Create(TestShards.West()), Frozen,
            [(500, null, null), (500, null, null), (500, null, null)]))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, [Frozen[0], Frozen[1]], [OkCreate, OkUpdate]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry, [Frozen[0], Frozen[1], Frozen[1]], [OkCreate, OkUpdate, OkUpdate]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], (DispatchInteraction.Delete, stranger, null)], [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain("zz9stranger");
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], (DispatchInteraction.Transaction, Frozen[2].Reserved, null)], [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], ((DispatchInteraction)0, Frozen[2].Reserved, null)], [OkCreate, OkUpdate, OkDelete]));

        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Updated(Scope, null!, Updatee, "1", "W/\"2\""));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Updated(Scope, Binding, null!, "1", "W/\"2\""));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Updated(Scope, Binding, Updatee, null!, "W/\"2\""));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Updated(Scope, Binding, stranger, "1", "W/\"2\""))
            .Message.ShouldNotContain("zz9stranger");
    }

    [Fact]
    public void Corroboration_RefusesAScopeFromAnotherAdmission()
    {
        var foreign = new DispatchScope(Scope.ActivationId, Guid.NewGuid(), Scope.PermitId, Scope.DispatchId);

        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Created(null!, Binding, Reserved, Registry, OkCreate.Location));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Entries(null!, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentNullException>(() => DispatchCorroboration.Updated(null!, Binding, Updatee, "1", OkUpdate.ETag));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Created(foreign, Binding, Reserved, Registry, OkCreate.Location))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(foreign, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]))
            .Message.ShouldNotContain("abc");
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Updated(foreign, Binding, Updatee, "1", OkUpdate.ETag))
            .Message.ShouldNotContain("upd1");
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
    public void Corroboration_RefusesAnUpdateWhoseTargetHasASentinel()
    {
        // The reserved create target carries a sentinel, so an update of it disagrees with the binding.
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Updated(Scope, Binding, Reserved, "1", OkUpdate.ETag))
            .Message.ShouldNotContain("abc");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("W/\"1\"")]
    [InlineData("\"1\"")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("1 2")]
    public void Corroboration_RefusesAnIfMatchVersionThatIsNotAnId(string expectedVersion)
    {
        // An ETag-form If-Match could never equal the response version, so it would attribute every success.
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Updated(Scope, Binding, Updatee, expectedVersion, OkUpdate.ETag));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], (DispatchInteraction.Update, Updatee, expectedVersion), Frozen[2]], [OkCreate, OkUpdate, OkDelete]));
    }

    [Fact]
    public void Entries_RefusesAMissingIfMatchVersionOnAnUpdateAndOneOnAnyOtherEntry()
    {
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], (DispatchInteraction.Update, Updatee, null), Frozen[2]], [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [(DispatchInteraction.Create, Reserved, "1"), Frozen[1], Frozen[2]], [OkCreate, OkUpdate, OkDelete]));
        Should.Throw<ArgumentException>(() => DispatchCorroboration.Entries(Scope, Binding, Registry,
            [Frozen[0], Frozen[1], (DispatchInteraction.Delete, Frozen[2].Reserved, "1")], [OkCreate, OkUpdate, OkDelete]));
    }

    [Fact]
    public void Corroboration_AcceptsACreateWithItsSentinel()
    {
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201,
            DispatchCorroboration.Created(Scope, Binding, Reserved, Registry, OkCreate.Location), Pinned).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200,
            DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]), DeleteCertified)
            .ShouldBe(DispatchFact.Applied);
    }

    [Fact]
    public void Corroboration_AcceptsAnUpdateOrDeleteWithoutASentinel_AndTheDeleteStillNeedsTheCapability()
    {
        AdmissionBinding binding = Bind([Frozen[1].Reserved, Frozen[2].Reserved]);
        DispatchCorroboration entries = DispatchCorroboration.Entries(Scope, binding, Registry, [Frozen[1], Frozen[2]], [OkUpdate, OkDelete]);

        binding.Sentinels.ShouldBeEmpty();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 200,
            DispatchCorroboration.Updated(Scope, binding, Updatee, "1", OkUpdate.ETag), Pinned).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, entries, DeleteCertified).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, entries, Pinned).ShouldBeNull();
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, entries, WriteProfileManifest.MsFhir5284).ShouldBeNull();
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

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Create, 201, forOther, Pinned).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, forOther, Pinned).ShouldBeNull();
    }

    [Fact]
    public void UpdateCorroboration_ForAnotherDispatch_IsIndeterminate()
    {
        DispatchCorroboration forOther = DispatchCorroboration.Updated(OtherDispatch, Binding, Updatee, "1", OkUpdate.ETag);

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Update, 200, forOther, Pinned).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Update, 200, forOther, Pinned).ShouldBeNull();
    }

    [Fact]
    public void TransactionCorroboration_ForAnotherDispatch_IsIndeterminate()
    {
        DispatchCorroboration forOther = DispatchCorroboration.Entries(OtherDispatch, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]);

        DispatchOutcomeClassifier.Classify(OtherDispatch, DispatchInteraction.Transaction, 200, forOther, DeleteCertified).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200, forOther, DeleteCertified).ShouldBeNull();
    }

    [Fact]
    public void AnyCorroborationForAnotherDispatch_TaintsADeleteSuccessToo()
    {
        DispatchCorroboration forOther = DispatchCorroboration.Created(OtherDispatch, Binding, Reserved, Registry, OkCreate.Location);

        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Delete, 204, null, DeleteCertified).ShouldBe(DispatchFact.Applied);
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Delete, 204, forOther, DeleteCertified).ShouldBeNull();
    }

    [Fact]
    public void Classify_RefusesUndefinedInputs()
    {
        Should.Throw<ArgumentNullException>(() => DispatchOutcomeClassifier.Classify(null!, DispatchInteraction.Create, 201, null, Pinned));
        Should.Throw<ArgumentNullException>(() => DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 201, null, null!));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, (DispatchInteraction)0, 200, null, Pinned));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 99, null, Pinned));
        Should.Throw<ArgumentOutOfRangeException>(() => DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Create, 600, null, Pinned));
    }

    // east (alias k7q2): https://east.example/fhir; west (alias p9xm): https://west.example/fhir.
    private static readonly ShardRegistry Registry = TestShards.Create(TestShards.East(), TestShards.West());
    private static readonly QualifiedIdentity Reserved = Patient("abc");
    private static readonly QualifiedIdentity Updatee = Patient("upd1");

    // The frozen transaction: a create at the reserved ID, then a conditional update at version 1 and a conditional delete.
    private static readonly (DispatchInteraction Interaction, QualifiedIdentity Reserved, string? ExpectedVersion)[] Frozen =
        [(DispatchInteraction.Create, Reserved, null), (DispatchInteraction.Update, Updatee, "1"), (DispatchInteraction.Delete, Patient("del1"), null)];

    private static readonly AdmissionBinding Binding = Bind(Frozen.Select(entry => entry.Reserved), Reserved);

    private static readonly (int? Status, string? Location, string? ETag) OkCreate = (201, "https://east.example/fhir/Patient/abc/_history/1", null);
    private static readonly (int? Status, string? Location, string? ETag) OkUpdate = (200, null, "W/\"2\"");
    private static readonly (int? Status, string? Location, string? ETag) OkDelete = (204, null, null);

    private static readonly string EvidenceHash = new('e', 64);

    // Both declared profiles leave Delete undeclared; the rest are test profiles raised through the internal route.
    private static readonly WriteProfileManifest Pinned = WriteProfileManifest.IgnixaPinned;
    private static readonly WriteProfileManifest DeleteCandidate = WriteProfileManifest.Declare("test@1", [WriteCapability.Delete]);
    private static readonly WriteProfileManifest DeleteCertified = DeleteCandidate.Certify(WriteCapability.Delete, EvidenceHash);
    private static readonly WriteProfileManifest MonotonicCertified =
        WriteProfileManifest.IgnixaPinned.Certify(WriteCapability.MonotonicIfMatchUpdateApplied, EvidenceHash);

    private static readonly (string Name, WriteProfileManifest Profile)[] Profiles =
    [
        (nameof(WriteProfileManifest.IgnixaPinned), WriteProfileManifest.IgnixaPinned),
        (nameof(WriteProfileManifest.MsFhir5284), WriteProfileManifest.MsFhir5284),
        (nameof(DeleteCandidate), DeleteCandidate),
        (nameof(MonotonicCertified), MonotonicCertified),
        (nameof(DeleteCertified), DeleteCertified),
    ];

    private static QualifiedIdentity Patient(string id) => new(ShardAlias.Parse("k7q2"), ResourceType.Parse("Patient"), ResourceId.Parse(id));

    private static DispatchInteraction Parse(string interaction) => Enum.Parse<DispatchInteraction>(interaction);

    // A binding of this admission over the identities, with a fresh sentinel for each create target.
    private static AdmissionBinding Bind(IEnumerable<QualifiedIdentity> identities, params QualifiedIdentity[] creates) => new(
        new string('a', 64),
        AdmissionId,
        new string('b', 64),
        new Target(Reserved.ShardAlias, 1, 1),
        DispatchInteraction.Transaction,
        [.. identities],
        creates.ToDictionary(target => target, _ => SentinelId.New()));

    // The corroboration a fully successful dispatch of this interaction would carry, so only the status varies.
    private static DispatchCorroboration? Corroborating(DispatchInteraction interaction) => interaction switch
    {
        DispatchInteraction.Create => Created("https://east.example/fhir/Patient/abc/_history/1"),
        DispatchInteraction.Update => DispatchCorroboration.Updated(Scope, Binding, Updatee, "1", OkUpdate.ETag),
        DispatchInteraction.Transaction => DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, [OkCreate, OkUpdate, OkDelete]),
        _ => null,
    };

    private static DispatchCorroboration Created(string? location, ShardRegistry? registry = null) =>
        DispatchCorroboration.Created(Scope, Binding, Reserved, registry ?? Registry, location);

    private static (int? Status, string? Location, string? ETag)[] Replace(int entry, (int? Status, string? Location, string? ETag) response)
    {
        (int? Status, string? Location, string? ETag)[] responses = [OkCreate, OkUpdate, OkDelete];
        responses[entry] = response;
        return responses;
    }

    // Under a profile that certifies Delete, so only the entries decide; the delete gate has its own tests.
    private static DispatchFact? Transaction200(params (int? Status, string? Location, string? ETag)[] responses) =>
        DispatchOutcomeClassifier.Classify(Scope, DispatchInteraction.Transaction, 200,
            DispatchCorroboration.Entries(Scope, Binding, Registry, Frozen, responses), DeleteCertified);
}
