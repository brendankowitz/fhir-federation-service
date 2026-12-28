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
            Guid.NewGuid(), "update", [first], [new ClaimTarget(0, Target), new ClaimTarget(0, Target)], [ClaimExpectation.None(0)]));
        Should.Throw<ArgumentException>(() => new ClaimFacts(
            Guid.NewGuid(), "update", [first], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0), ClaimExpectation.None(0)]));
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

        Should.Throw<ArgumentException>(() => new ClaimFacts(Guid.NewGuid(), "update", map, [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)]));
        _ = new ClaimFacts(Guid.NewGuid(), "update", map[..ClaimFacts.MaxEntries], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)]);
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
        LedgerReplayFacts sqlCopy = replay.WithClaimFactsHash(payload.ComputeCiphertextHash());
        sqlCopy.Seal(protector, Fixture.LedgerKey, Target);

        protector.Seals.ShouldBe(2);
        (_, LedgerReplayFacts image) = ClaimFacts.Open(protector, payload, RecordKey, ActivationId, facts.AdmissionId);
        image.WithClaimFactsHash(payload.ComputeCiphertextHash()).Encode().ShouldBe(sqlCopy.Encode());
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
            Guid.NewGuid(), "update", [Map(0, 0, "p0"), Map(0, 1, "resolved-patient")], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)]);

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
            [.. Enumerable.Range(0, count).Select(i => i % 2 == 0 ? ClaimExpectation.IfMatch(i, "4") : ClaimExpectation.None(i))]);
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
