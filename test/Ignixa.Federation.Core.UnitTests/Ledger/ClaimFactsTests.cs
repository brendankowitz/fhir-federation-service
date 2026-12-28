using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// A claim's protected facts (#118): the plaintext framing is strict and bounded and ends with the replay-fact image
/// (#152), the sealed payload is bound to its claim-facts record, activation, admission and key version, and the facts
/// never hold a raw reference or a dispatch epoch.
/// </summary>
public sealed class ClaimFactsTests
{
    private static readonly TestReplayFactProtector Protector = new(currentKeyVersion: 2, 1);
    private static readonly string RecordKey = new('a', 64);
    private static readonly Guid ActivationId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly LedgerFixture Fixture = new();

    [Fact]
    public void TheFraming_RoundTripsEveryField_AcrossSeveralEntries()
    {
        ClaimFacts facts = Facts(entries: 3);
        LedgerReplayFacts image = Image(facts);

        (ClaimFacts decoded, LedgerReplayFacts decodedImage) = ClaimFacts.Decode(facts.Encode(image));

        decoded.AdmissionId.ShouldBe(facts.AdmissionId);
        decoded.InteractionKind.ShouldBe(facts.InteractionKind);
        decoded.IdentityMap.ShouldBe(facts.IdentityMap);
        decoded.Targets.ShouldBe(facts.Targets);
        decoded.Expectations.ShouldBe(facts.Expectations);
        decoded.Encode(decodedImage).ShouldBe(facts.Encode(image));
        decodedImage.ClaimFactsHash.ShouldBeNull();
        decodedImage.EncodeImage().ShouldBe(image.EncodeImage());
    }

    // #151: the lists are read-only views over private copies, so a caller cannot cast one back to its array
    // and replace a validated entry after construction (and after a claim was built or a record verified from them).
    [Fact]
    public void TheLists_CannotBeChangedThroughTheirInterfaces()
    {
        ClaimFacts facts = Facts(entries: 2);
        IdentityMapEntry first = facts.IdentityMap[0];

        facts.IdentityMap.ShouldNotBeAssignableTo<IdentityMapEntry[]>();
        facts.Targets.ShouldNotBeAssignableTo<ClaimTarget[]>();
        facts.Expectations.ShouldNotBeAssignableTo<ClaimExpectation[]>();
        Should.Throw<NotSupportedException>(() => ((IList<IdentityMapEntry>)facts.IdentityMap)[0] = facts.IdentityMap[1]);
        Should.Throw<NotSupportedException>(() => ((IList<ClaimTarget>)facts.Targets)[0] = facts.Targets[1]);
        Should.Throw<NotSupportedException>(() => ((IList<ClaimExpectation>)facts.Expectations)[0] = facts.Expectations[1]);
        facts.IdentityMap[0].ShouldBe(first);
    }

    // #118 follow-up: no record of the claim facts prints a value it protects. An expectation's version id
    // is redacted; an identity map entry prints its identity through QualifiedIdentity's redacted form.
    [Fact]
    public void TheClaimFactsRecords_NeverPrintAProtectedValue()
    {
        ClaimExpectation.IfMatch(3, "secret-version.7").ToString().ShouldNotContain("secret-version.7");
        ClaimExpectation.IfMatch(3, "secret-version.7").ToString().ShouldContain("<redacted>");
        ClaimExpectation.None(3).ToString().ShouldContain("Kind = None");
        Map(0, 1, "secret-patient-id").ToString().ShouldNotContain("secret-patient-id");
        Facts(entries: 2).ToString().ShouldNotContain("p0");
    }

    [Fact]
    public void TheFraming_IsStrict()
    {
        ClaimFacts facts = Facts(entries: 2);
        byte[] encoded = facts.Encode(Image(facts));

        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode([.. encoded, 0]));
        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(encoded.AsSpan(0, encoded.Length - 1)));
        byte[] otherVersion = [.. encoded];
        otherVersion[12].ShouldBe((byte)1, "the version byte follows the magic (4-byte length + 4 bytes) and its own 4-byte length");
        otherVersion[12] = 2;
        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(otherVersion));
    }

    [Fact]
    public void EntriesMustBeInOrder_AndUnique()
    {
        IdentityMapEntry first = Map(0, 0, "p0");
        IdentityMapEntry second = Map(1, 0, "p1");

        Should.Throw<ArgumentException>(() => Facts(map: [second, first]));
        Should.Throw<ArgumentException>(() => Facts(map: [first, first]));
        Should.Throw<ArgumentException>(() => new ClaimFacts(
            Guid.NewGuid(), "update", [first], [new ClaimTarget(0, Target), new ClaimTarget(0, Target)], [ClaimExpectation.None(0)], []));
        Should.Throw<ArgumentException>(() => new ClaimFacts(
            Guid.NewGuid(), "update", [first], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0), ClaimExpectation.None(0)], []));
    }

    [Fact]
    public void AThousandEntriesAreAccepted_AndOneMoreIsRefused_WithinTheOneMibPlaintextBound()
    {
        ClaimFacts largest = Facts(entries: ClaimFacts.MaxEntries, longIds: true);
        largest.Encode(Image(largest)).Length.ShouldBeLessThanOrEqualTo(ProtectedPayload.MaxPlaintextBytes, "the image of 1,000 identities included");

        Should.Throw<ArgumentException>(() => Facts(entries: ClaimFacts.MaxEntries + 1));
    }

    // #151: the cap is on the identity map's elements in total, references included. Every element here is
    // valid on its own (entry 0, positions 0 to 1,000), so only the total of 1,001 elements can refuse it.
    [Fact]
    public void AMapOfMoreThanAThousandElements_WithValidEntriesAndPositions_IsRefused()
    {
        IdentityMapEntry[] map = [.. Enumerable.Range(0, ClaimFacts.MaxEntries + 1).Select(position => Map(0, position, "p" + position))];

        Should.Throw<ArgumentException>(() => new ClaimFacts(Guid.NewGuid(), "update", map, [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)], []));
        _ = new ClaimFacts(Guid.NewGuid(), "update", map[..ClaimFacts.MaxEntries], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)], []);
    }

    // #151: a decoded list count above MaxEntries is refused when it is read, before any of its items is
    // parsed, so an oversized payload costs nothing to refuse. Here 1,001 well-formed identities follow the count.
    [Fact]
    public void ADecodedListCountOverTheCap_IsRefusedBeforeItsItemsAreParsed()
    {
        static byte[] BigEndian(uint value)
        {
            byte[] bytes = new byte[sizeof(uint)];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }

        var fields = new List<byte[]> { "ICFP"u8.ToArray(), new byte[] { 1 }, Guid.NewGuid().ToByteArray(bigEndian: true), "update"u8.ToArray(), BigEndian(ClaimFacts.MaxEntries + 1) };
        for (uint position = 0; position <= ClaimFacts.MaxEntries; position++)
        {
            fields.AddRange([BigEndian(0), BigEndian(position), Encoding.ASCII.GetBytes(Target.ShardAlias.Value), "Patient"u8.ToArray(), Encoding.ASCII.GetBytes("p" + position)]);
        }

        byte[] bytes = PlacementFraming.Frame([.. fields]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(bytes));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBeLessThan(32 * 1024, "the count is refused before 1,001 identities are parsed");
    }

    public static TheoryData<string> AssociatedDataParts => ["recordKey", "activationId", "admissionId", "keyVersion"];

    // The payload opens only under the record key, activation, admission and key version it was sealed for; the label and
    // transition are fixed by the codec.
    [Theory]
    [MemberData(nameof(AssociatedDataParts))]
    public void APayloadOpens_OnlyUnderTheAssociatedDataItWasSealedFor(string changed)
    {
        ClaimFacts facts = Facts(entries: 1);
        LedgerReplayFacts image = Image(facts);
        ProtectedPayload payload = facts.Seal(Protector, RecordKey, ActivationId, image);
        (ClaimFacts opened, LedgerReplayFacts openedImage) = ClaimFacts.Open(Protector, payload, RecordKey, ActivationId, facts.AdmissionId);
        opened.Encode(openedImage).ShouldBe(facts.Encode(image));

        Should.Throw<CryptographicException>(() => changed switch
        {
            "recordKey" => ClaimFacts.Open(Protector, payload, new string('c', 64), ActivationId, facts.AdmissionId),
            "activationId" => ClaimFacts.Open(Protector, payload, RecordKey, Guid.NewGuid(), facts.AdmissionId),
            "admissionId" => ClaimFacts.Open(Protector, payload, RecordKey, ActivationId, Guid.NewGuid()),
            _ => ClaimFacts.Open(Protector, Relabel(payload, keyVersion: 1), RecordKey, ActivationId, facts.AdmissionId),
        });
    }

    // Addendum 11, T1 and the rulings: the associated data is the record binding (label, transition, record key,
    // activation ID, admission ID) followed by the service-segment frame (scope, key ID, key version, segment index and
    // count). Pinned as hex so a reordering or a dropped field fails here, not in a store.
    [Fact]
    public void TheAssociatedData_IsTheKnownAnswer()
    {
        string expected =
            "0000001f49676e6978612e46656465726174696f6e2f636c61696d46616374732f7631"
            + "0000000a436c61696d4661637473"
            + "00000040" + string.Concat(Enumerable.Repeat("61", 64))
            + "0000001011111111222233334444555555555555"
            + "000000108d0b9e542f6c4c6f9f345e0f1b5d6a01"
            + "0000000773657276696365"
            + "0000000773657276696365"
            + "0000000400000002"
            + "0000000400000000"
            + "0000000400000001";

        byte[] associatedData = ClaimFacts.AssociatedData(RecordKey, ActivationId, Guid.Parse("8d0b9e54-2f6c-4c6f-9f34-5e0f1b5d6a01"), 2);

        Convert.ToHexStringLower(associatedData).ShouldBe(expected);
    }

    // The protector sees that same associated data on seal and on open.
    [Fact]
    public void SealAndOpen_PassTheProtectorTheFullAssociatedData()
    {
        ClaimFacts facts = Facts(entries: 1);
        var protector = new CountingProtector(keyVersion: 2);

        ProtectedPayload payload = facts.Seal(protector, RecordKey, ActivationId, Image(facts));
        ClaimFacts.Open(protector, payload, RecordKey, ActivationId, facts.AdmissionId);

        byte[] expected = ClaimFacts.AssociatedData(RecordKey, ActivationId, facts.AdmissionId, 2);
        protector.AssociatedData.Count.ShouldBe(2);
        protector.AssociatedData[0].ShouldBe(expected);
        protector.AssociatedData[1].ShouldBe(expected);
    }

    // #152, design §3: the image travels inside the one claim-facts encryption, so a claim costs exactly two protector
    // calls (the claim facts and the SQL copy of the replay facts), and the SQL copy is the opened image plus the hash.
    [Fact]
    public void AClaim_SealsExactlyTwice_AndTheOpenedImageWithTheHashIsTheSqlCopy()
    {
        ClaimFacts facts = Facts(entries: 3);
        LedgerReplayFacts replay = Image(facts);
        var protector = new CountingProtector(keyVersion: 2);

        ProtectedPayload payload = facts.Seal(protector, RecordKey, ActivationId, replay);
        LedgerReplayFacts sqlCopy = replay.WithClaimFactsHash(payload.ComputePayloadHash());
        sqlCopy.Seal(protector, Fixture.LedgerKey, Target);

        protector.Seals.ShouldBe(2);
        (_, LedgerReplayFacts image) = ClaimFacts.Open(protector, payload, RecordKey, ActivationId, facts.AdmissionId);
        image.WithClaimFactsHash(payload.ComputePayloadHash()).Encode().ShouldBe(sqlCopy.Encode());
    }

    // Seal refuses, before calling the protector, replay facts that already carry a claim-facts hash (the hash is of this
    // payload, so it cannot be inside it) or that do not describe this claim.
    [Theory]
    [InlineData("hash")]
    [InlineData("admission")]
    [InlineData("kind")]
    [InlineData("identities")]
    public void Seal_RefusesAReplayImageThatIsNotThisClaims(string mismatch)
    {
        ClaimFacts facts = Facts(entries: 2);
        QualifiedIdentity[] identities = [.. facts.EntryIdentities];
        LedgerReplayFacts replay = mismatch switch
        {
            "hash" => Image(facts).WithClaimFactsHash(LedgerFixture.ClaimFactsHash),
            "admission" => Image(facts, admissionId: Guid.NewGuid()),
            "kind" => Image(facts, kind: "delete"),
            _ => Image(facts, identities: identities[..1]),
        };
        var protector = new CountingProtector(keyVersion: 2);

        Should.Throw<ArgumentException>(() => facts.Seal(protector, RecordKey, ActivationId, replay));
        protector.Seals.ShouldBe(0);
    }

    // Decoding is strict about the trailing image too: an image of another claim, a damaged image or bytes after it are
    // refused, never read as some other replay.
    [Theory]
    [InlineData("admission")]
    [InlineData("kind")]
    [InlineData("identities")]
    [InlineData("version")]
    [InlineData("trailing")]
    [InlineData("missing")]
    public void Decode_RefusesAnImageThatIsNotThisClaims(string defect)
    {
        ClaimFacts facts = Facts(entries: 2);
        QualifiedIdentity[] identities = [.. facts.EntryIdentities];
        byte[] image = Image(facts).EncodeImage();
        byte[] encoded = facts.Encode(Image(facts));
        byte[] withoutImage = encoded[..^(image.Length + sizeof(uint))];
        byte[] bytes = defect switch
        {
            "admission" => facts.Encode(Image(facts, admissionId: Guid.NewGuid())),
            "kind" => facts.Encode(Image(facts, kind: "delete")),
            "identities" => facts.Encode(Image(facts, identities: identities[..1])),
            "version" => [.. withoutImage, .. PlacementFraming.Frame(WithByte(image, 12, 2))],
            "trailing" => [.. withoutImage, .. PlacementFraming.Frame([.. image, 0])],
            _ => withoutImage,
        };

        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(bytes));
        ClaimFacts.Decode(encoded).Claim.AdmissionId.ShouldBe(facts.AdmissionId);
    }

    // Opening zeroes the plaintext buffer the protector returned, image included.
    [Fact]
    public void Open_ZeroesThePlaintextItWasGiven()
    {
        ClaimFacts facts = Facts(entries: 1);
        var protector = new CountingProtector(keyVersion: 1);
        ProtectedPayload payload = facts.Seal(protector, RecordKey, ActivationId, Image(facts));

        ClaimFacts.Open(protector, payload, RecordKey, ActivationId, facts.AdmissionId);

        protector.LastOpened.ShouldNotBeNull().ShouldAllBe(b => b == 0);
    }

    // The map holds the entry index, element position and resolved identity only; a conditional reference is resolved
    // before the facts are built, so its raw text never reaches the plaintext.
    [Fact]
    public void TheIdentityMap_NeverHoldsTheRawReference()
    {
        const string Raw = "Patient?identifier=http://example.org/mrn|12345";
        var facts = new ClaimFacts(
            Guid.NewGuid(), "update", [Map(0, 0, "p0"), Map(0, 1, "resolved-patient")], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)], []);

        string plaintext = Encoding.UTF8.GetString(facts.Encode(Image(facts)));

        plaintext.ShouldNotContain("identifier=");
        plaintext.ShouldNotContain("12345");
        plaintext.ShouldNotContain(Raw);
        plaintext.ShouldContain("resolved-patient");
    }

    // A target carries the shard alias, routing generation and placement epoch, and nothing about dispatch.
    [Fact]
    public void ATarget_CarriesAliasGenerationAndPlacementEpoch_Only()
    {
        typeof(ClaimTarget).GetProperties().Select(p => p.Name).Order().ShouldBe(["EntryIndex", "Target"]);
        typeof(Target).GetProperties().Select(p => p.Name).ShouldNotContain(name => name.Contains("Dispatch", StringComparison.Ordinal) || name.Contains("Lineage", StringComparison.Ordinal));
    }

    [Fact]
    public void AnIfMatchExpectation_CarriesAVersionId_AndTheOthersDoNot()
    {
        ClaimExpectation.IfMatch(0, "7").VersionId.ShouldBe("7");
        ClaimExpectation.None(0).VersionId.ShouldBeNull();
        Should.Throw<ArgumentException>(() => ClaimExpectation.IfMatch(0, "not a version id"));
    }

    // #164 and Amendment 1: a create's CreatePair placement is the counted list after the expectations, tag 1 and then the
    // entry, the sentinel's canonical ASCII and the placement key's canonical bytes, and it round trips exactly.
    [Fact]
    public void ACreate_EncodesItsCreatePairPlacement_AsTheHandBuiltLayout_AndRoundTrips()
    {
        ClaimFacts facts = CreateFacts();
        LedgerReplayFacts image = Image(facts);

        facts.Encode(image).ShouldBe(HandBuiltCreate(image));
        (ClaimFacts decoded, _) = ClaimFacts.Decode(HandBuiltCreate(image));
        decoded.Placements.ShouldBe([new CreateFact(0, Sentinel, P0Key)]);
        decoded.Expectations.ShouldBe([ClaimExpectation.Absent(0)]);
    }

    // Only CreatePair (1) is a placement tag today. 2 (Register) and 3 (ReserveExplicit) are reserved for #169 and refused
    // until their codecs exist; they, and every other tag, are malformed like any other damaged field.
    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData((byte)255)]
    public void Decode_RefusesAPlacementTagOtherThanCreatePair(byte tag)
    {
        LedgerReplayFacts image = Image(CreateFacts());

        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(HandBuiltCreate(image, tag: tag)));
    }

    // The placements count is the interaction kind's: one for a create, none otherwise, refused when it is read.
    [Theory]
    [InlineData("create", 0u)]
    [InlineData("create", 2u)]
    [InlineData("update", 1u)]
    [InlineData("delete", 1u)]
    public void Decode_RefusesAPlacementsCountTheKindDoesNotHave(string kind, uint count)
    {
        LedgerReplayFacts image = Image(CreateFacts(), kind: kind);

        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(HandBuiltCreate(image, kind, count)));
    }

    // A sentinel or placement key that is not in its canonical form is malformed: it never decodes to another value.
    [Theory]
    [InlineData("uppercase sentinel")]
    [InlineData("not a sentinel")]
    [InlineData("key bytes")]
    public void Decode_RefusesANonCanonicalSentinelOrKey(string defect)
    {
        LedgerReplayFacts image = Image(CreateFacts());
        byte[] bytes = defect switch
        {
            "uppercase sentinel" => HandBuiltCreate(image, sentinel: SentinelText.ToUpperInvariant()),
            "not a sentinel" => HandBuiltCreate(image, sentinel: "p0"),
            _ => HandBuiltCreate(image, key: [.. Convert.FromHexString(P0Key.Value), 0]),
        };

        Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(bytes));
    }

    // Construction holds a placement to its claim: one CreatePair for a create and none otherwise, on an entry that exists
    // and expects absence, under a key that places the entry's own identity (a partition key places any).
    [Fact]
    public void APlacement_MustBelongToItsCreateEntry()
    {
        PlacementKey otherResource = PlacementKey.CreateResource(PlacementScope.Parse("east"), ResourceType.Parse("Patient"), ResourceId.Parse("p1"));

        Should.Throw<ArgumentException>(() => CreateFacts(placements: [])).ParamName.ShouldBe("placements");
        Should.Throw<ArgumentException>(() => CreateFacts(kind: "update")).ParamName.ShouldBe("placements");
        Should.Throw<ArgumentException>(() => CreateFacts(placements: [new CreateFact(1, Sentinel, P0Key)])).ParamName.ShouldBe("placements");
        Should.Throw<ArgumentException>(() => CreateFacts(expectation: ClaimExpectation.None(0))).ParamName.ShouldBe("placements");
        Should.Throw<ArgumentException>(() => CreateFacts(placements: [new CreateFact(0, Sentinel, otherResource)])).ParamName.ShouldBe("placements");
        CreateFacts(placements: [new CreateFact(0, Sentinel, PlacementKey.CreatePartition(PlacementScope.Parse("east")))]).Placements.Count.ShouldBe(1);
    }

    // A standalone create is one entry, as its admission binding is one identity: a second own identity is another entry,
    // which construction refuses even with its own target and expectation.
    [Fact]
    public void ACreate_NamesExactlyOneEntry()
    {
        Should.Throw<ArgumentException>(() => CreateFacts(map: [Map(0, 0, "p0"), Map(1, 0, "p1")])).ParamName.ShouldBe("identityMap");
    }

    // Juniper's vector: a create of two entries that is otherwise complete (each entry's own identity, target and absent
    // expectation, replay identities that match, one valid CreatePair for entry 0) does not decode. The same entries
    // under an update or delete, with no placement, still decode: only a create's entry count is refused.
    [Theory]
    [InlineData("create", 1u, false)]
    [InlineData("update", 0u, true)]
    [InlineData("delete", 0u, true)]
    public void Decode_RefusesACreateOfTwoEntries_ThatIsOtherwiseComplete(string kind, uint placements, bool decodes)
    {
        (int, int, string)[] twoEntries = [(0, 0, "p0"), (1, 0, "p1")];
        LedgerReplayFacts image = Image(CreateFacts(), kind: kind, identities: [Map(0, 0, "p0").Resolved, Map(1, 0, "p1").Resolved]);
        byte[] bytes = HandBuiltCreate(image, kind, placements, map: twoEntries);

        if (decodes)
        {
            ClaimFacts.Decode(bytes).Claim.Targets.Count.ShouldBe(2);
        }
        else
        {
            Should.Throw<InvalidDataException>(() => ClaimFacts.Decode(bytes));
        }
    }

    // A reference is a later position of the create's one entry, not another entry: the create decodes and re-encodes to
    // the same bytes.
    [Fact]
    public void ACreateWithAReferenceInItsEntry_DecodesAndRoundTripsCanonically()
    {
        ClaimFacts facts = CreateFacts(map: [Map(0, 0, "p0"), Map(0, 1, "r1")]);
        LedgerReplayFacts image = Image(facts);
        byte[] bytes = HandBuiltCreate(image, map: [(0, 0, "p0"), (0, 1, "r1")]);

        facts.Encode(image).ShouldBe(bytes);
        (ClaimFacts decoded, LedgerReplayFacts decodedImage) = ClaimFacts.Decode(bytes);
        decoded.IdentityMap.ShouldBe(facts.IdentityMap);
        decoded.Placements.ShouldBe([new CreateFact(0, Sentinel, P0Key)]);
        decoded.Encode(decodedImage).ShouldBe(bytes);
    }

    // The placement key can name a patient's resource and the sentinel is the create's reserved id: neither prints.
    [Fact]
    public void ACreatePair_NeverPrintsItsSentinelOrKey()
    {
        string printed = new CreateFact(0, Sentinel, P0Key).ToString() + CreateFacts().ToString();

        printed.ShouldNotContain(SentinelText);
        printed.ShouldNotContain(P0Key.Value);
        printed.ShouldNotContain("p0");
    }

    [Fact]
    public void ToString_RevealsNoFact()
    {
        Facts(entries: 1).ToString().ShouldNotContain("p0");
    }

    private static Target Target { get; } = new(ShardAlias.Parse(LedgerFixture.Alias), 3, 7);

    private static IdentityMapEntry Map(int entry, int position, string id) =>
        new(entry, position, new QualifiedIdentity(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse(id)));

    private static ClaimFacts Facts(int entries = 1, bool longIds = false, IdentityMapEntry[]? map = null)
    {
        IdentityMapEntry[] identities = map ?? [.. Enumerable.Range(0, entries).Select(i => Map(i, 0, longIds ? $"p{i}-{new string('x', 50)}" : $"p{i}"))];
        int count = map?.Length ?? entries;
        return new ClaimFacts(
            Guid.Parse("8d0b9e54-2f6c-4c6f-9f34-5e0f1b5d6a01"),
            "update",
            identities,
            [.. Enumerable.Range(0, count).Select(i => new ClaimTarget(i, Target))],
            [.. Enumerable.Range(0, count).Select(i => i % 2 == 0 ? ClaimExpectation.IfMatch(i, "4") : ClaimExpectation.None(i))],
            []);
    }

    private const string SentinelText = "ixfed-s-00112233445566778899aabbccddeeff";

    private static SentinelId Sentinel { get; } = SentinelId.TryParse(SentinelText, out SentinelId? sentinel) ? sentinel : throw new InvalidOperationException();

    private static PlacementKey P0Key { get; } = PlacementKey.CreateResource(PlacementScope.Parse("east"), ResourceType.Parse("Patient"), ResourceId.Parse("p0"));

    // A standalone create of p0: one entry expecting absence, and its CreatePair placement. A map with more entries gives
    // each a target and an absent expectation, so only the entry count is wrong.
    private static ClaimFacts CreateFacts(
        string kind = "create", ClaimExpectation? expectation = null, IReadOnlyList<CreateFact>? placements = null, IdentityMapEntry[]? map = null)
    {
        int[] entries = [.. (map ?? [Map(0, 0, "p0")]).Select(e => e.EntryIndex).Distinct()];
        return new(
            Guid.Parse("8d0b9e54-2f6c-4c6f-9f34-5e0f1b5d6a01"),
            kind,
            map ?? [Map(0, 0, "p0")],
            [.. entries.Select(i => new ClaimTarget(i, Target))],
            [.. entries.Select(i => i == 0 ? expectation ?? ClaimExpectation.Absent(0) : ClaimExpectation.Absent(i))],
            placements ?? [new CreateFact(0, Sentinel, P0Key)]);
    }

    // The plaintext of a create of p0, built field by field from the layout rather than by Encode: the placements list
    // follows the expectations, each placement a one-byte tag and then, for a CreatePair, its entry, the sentinel's
    // canonical ASCII and the key's canonical bytes. The tag and text are parameters so a test can damage one field; the
    // map (entry, position, id) is one so a test can add a reference or another entry, each entry with its target and an
    // absent expectation. The placement is always entry 0's.
    private static byte[] HandBuiltCreate(
        LedgerReplayFacts image,
        string kind = "create",
        uint placementCount = 1,
        byte tag = 1,
        string sentinel = SentinelText,
        byte[]? key = null,
        (int Entry, int Position, string Id)[]? map = null)
    {
        static byte[] BigEndian(ulong value, int size)
        {
            byte[] bytes = new byte[size];
            for (int i = 0; i < size; i++)
            {
                bytes[size - 1 - i] = (byte)(value >> (8 * i));
            }

            return bytes;
        }

        map ??= [(0, 0, "p0")];
        int[] entries = [.. map.Select(e => e.Entry).Distinct()];
        var fields = new List<byte[]>
        {
            "ICFP"u8.ToArray(), new byte[] { 1 }, Guid.Parse("8d0b9e54-2f6c-4c6f-9f34-5e0f1b5d6a01").ToByteArray(bigEndian: true), Encoding.UTF8.GetBytes(kind),
            BigEndian((ulong)map.Length, 4),
        };
        foreach ((int entry, int position, string id) in map)
        {
            fields.AddRange([BigEndian((ulong)entry, 4), BigEndian((ulong)position, 4), "k7q2"u8.ToArray(), "Patient"u8.ToArray(), Encoding.ASCII.GetBytes(id)]);
        }

        fields.Add(BigEndian((ulong)entries.Length, 4));
        foreach (int entry in entries)
        {
            fields.AddRange([BigEndian((ulong)entry, 4), "k7q2"u8.ToArray(), BigEndian(3, 8), BigEndian(7, 8)]);
        }

        fields.Add(BigEndian((ulong)entries.Length, 4));
        foreach (int entry in entries)
        {
            fields.AddRange([BigEndian((ulong)entry, 4), new byte[] { 1 }, Array.Empty<byte>()]);
        }

        fields.Add(BigEndian(placementCount, 4));
        for (uint i = 0; i < placementCount; i++)
        {
            fields.AddRange([[tag], BigEndian(0, 4), Encoding.ASCII.GetBytes(sentinel), key ?? Convert.FromHexString(P0Key.Value)]);
        }

        return PlacementFraming.Frame([.. fields, image.EncodeImage()]);
    }

    // The replay facts of the claim's admission, as an admission builds them: no claim-facts hash yet.
    private static LedgerReplayFacts Image(ClaimFacts facts, Guid? admissionId = null, string? kind = null, QualifiedIdentity[]? identities = null) =>
        new(
            Fixture.StableCaller,
            kind ?? facts.InteractionKind,
            Fixture.Token,
            Fixture.Fingerprint,
            LedgerFixture.CallerScopeHash,
            LedgerFixture.GrantDigest,
            admissionId ?? facts.AdmissionId,
            identities ?? [.. facts.EntryIdentities],
            null);

    private static byte[] WithByte(byte[] bytes, int index, byte value)
    {
        byte[] copy = [.. bytes];
        copy[index] = value;
        return copy;
    }

    // Seals by copying, and counts the calls and records their associated data.
    private sealed class CountingProtector(int keyVersion) : IReplayFactProtector
    {
        public int Seals { get; private set; }

        public List<byte[]> AssociatedData { get; } = [];

        public byte[]? LastOpened { get; private set; }

        public int CurrentKeyVersion => keyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            Seals++;
            AssociatedData.Add(associatedData.ToArray());
            return plaintext.ToArray();
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            AssociatedData.Add(associatedData.ToArray());
            return LastOpened = sealedFacts.ToArray();
        }
    }

    // The same ciphertext under another key version: a relabelled payload.
    private static ProtectedPayload Relabel(ProtectedPayload payload, int keyVersion) =>
        ProtectedPayload.Seal(new RelabellingProtector(payload.Ciphertext.ToArray()), keyVersion, new byte[payload.Length], []);

    private sealed class RelabellingProtector(byte[] ciphertext) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => ciphertext;

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new CryptographicException();
    }
}
