using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// The ledger's replay facts are stored only sealed: authenticated encryption bound to the ledger key L and the key
/// version, so a tampered, swapped or re-versioned ciphertext is refused, never read as other facts.
/// </summary>
public sealed class LedgerReplayFactsTests
{
    private static readonly TestReplayFactProtector Protector = new(currentKeyVersion: 2, 1);

    [Fact]
    public void SealedFacts_OpenToTheSameFacts_UnderTheCurrentKeyVersion()
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts facts = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);

        ReplayFactsEnvelope envelope = facts.Seal(Protector, fixture.LedgerKey, fixture.Target);
        LedgerReplayFacts opened = LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, envelope);

        envelope.KeyVersion.ShouldBe(2);
        opened.StableCaller.ShouldBe(fixture.StableCaller);
        opened.InteractionKind.ShouldBe(LedgerFixture.InteractionKind);
        opened.IdempotencyToken.ShouldBe(fixture.Token);
        opened.Fingerprint.ShouldBe(fixture.Fingerprint);
        opened.CallerScopeHash.ShouldBe(LedgerFixture.CallerScopeHash);
        opened.GrantDigest.ShouldBe(LedgerFixture.GrantDigest);
        opened.AdmissionId.ShouldBe(fixture.AdmissionId);
        opened.Identities.ShouldBe(fixture.Identities, ignoreOrder: true);
    }

    [Fact]
    public void TheSealedForm_HoldsNoPlaintextFact()
    {
        var fixture = new LedgerFixture();

        byte[] ciphertext = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, fixture.LedgerKey, fixture.Target).Ciphertext.ToArray();

        foreach (string plain in new[] { fixture.StableCaller, fixture.ResourceIdText, fixture.Token })
        {
            ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(plain)).ShouldBe(-1, plain);
        }
    }

    [Fact]
    public void ATamperedCiphertext_IsRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, fixture.LedgerKey, fixture.Target);
        byte[] tampered = envelope.Ciphertext.ToArray();
        tampered[tampered.Length / 2] ^= 0x01;

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, new ReplayFactsEnvelope(envelope.KeyVersion, tampered)));
    }

    [Fact]
    public void FactsSealedForOneLedgerKey_AreRefusedUnderAnother()
    {
        var first = new LedgerFixture("1");
        var second = new LedgerFixture("2");
        ReplayFactsEnvelope envelope = first.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, first.LedgerKey, first.Target);

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(Protector, second.LedgerKey, second.Target, envelope));
    }

    [Fact]
    public void FactsRelabelledWithAnotherKeyVersion_AreRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, fixture.LedgerKey, fixture.Target);

        Should.Throw<CryptographicException>(
            () => LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, new ReplayFactsEnvelope(1, envelope.Ciphertext.ToArray())));
    }

    [Fact]
    public void FactsUnderAnUnknownKeyVersion_AreRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, fixture.LedgerKey, fixture.Target);

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(new TestReplayFactProtector(currentKeyVersion: 9), fixture.LedgerKey, fixture.Target, envelope));
    }

    // The pinned target is stored in plain columns, so it is bound into the associated data: changing any part of it
    // makes the sealed facts fail to authenticate.
    [Theory]
    [InlineData("alias")]
    [InlineData("generation")]
    [InlineData("epoch")]
    public void FactsSealedForOneTarget_DoNotOpenForAnother(string part)
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(Protector, fixture.LedgerKey, fixture.Target);
        Target other = part switch
        {
            "alias" => new Target(ShardAlias.Parse("p9xm"), fixture.Target.Generation, fixture.Target.PlacementEpoch),
            "generation" => new Target(fixture.Target.ShardAlias, fixture.Target.Generation + 1, fixture.Target.PlacementEpoch),
            _ => new Target(fixture.Target.ShardAlias, fixture.Target.Generation, fixture.Target.PlacementEpoch + 1),
        };

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(Protector, fixture.LedgerKey, other, envelope));
        LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, envelope).AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    [Fact]
    public void FactsSealedUnderAnOlderKeyVersion_StillOpen()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope old = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(new TestReplayFactProtector(currentKeyVersion: 1), fixture.LedgerKey, fixture.Target);

        LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, old).AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    [Fact]
    public void TheEncoding_IsStrict_AndRoundTrips()
    {
        var fixture = new LedgerFixture();
        byte[] encoded = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Encode();

        LedgerReplayFacts.Decode(encoded).Encode().ShouldBe(encoded);
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.Decode(encoded.AsSpan(0, encoded.Length - 1)));
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.Decode([.. encoded, 0]));
        byte[] otherVersion = encoded.ToArray();
        otherVersion[12] = 2; // after the 4-byte magic field, the 1-byte version field's value
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.Decode(otherVersion));
    }

    [Fact]
    public void TheEncoding_DoesNotDependOnIdentityOrder()
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity second = new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Observation"), ResourceId.Parse("obs-1"));

        fixture.Facts(identities: [fixture.Identities[0], second], claimFactsHash: LedgerFixture.ClaimFactsHash).Encode()
            .ShouldBe(fixture.Facts(identities: [second, fixture.Identities[0]], claimFactsHash: LedgerFixture.ClaimFactsHash).Encode());
    }

    // #118: the hash of the sealed claim facts is a replay fact, so replay can check the ClaimFacts record against it.
    [Fact]
    public void TheClaimFactsHash_RoundTrips_AndIsRequiredToSeal()
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts withoutHash = fixture.Facts();
        withoutHash.ClaimFactsHash.ShouldBeNull();

        Should.Throw<InvalidOperationException>(() => withoutHash.Seal(Protector, fixture.LedgerKey, fixture.Target));

        LedgerReplayFacts withHash = withoutHash.WithClaimFactsHash(LedgerFixture.ClaimFactsHash);
        LedgerReplayFacts opened = LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, withHash.Seal(Protector, fixture.LedgerKey, fixture.Target));
        opened.ClaimFactsHash.ShouldBe(LedgerFixture.ClaimFactsHash);
        Should.Throw<ArgumentException>(() => withoutHash.WithClaimFactsHash("not a hash"));
        Should.Throw<InvalidOperationException>(() => withHash.WithClaimFactsHash(LedgerFixture.ClaimFactsHash));
    }

    // KAT (changes only by an explicit v1 ruling; computed independently with Python's struct over the placement
    // framing): the image of two identities, which the encoding orders by alias, type and id.
    private const string ImageKat =
        "00000004494c524900000001010000000863616c6c65722d310000000675706461746500000040" + "61616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161" +
        "00000040" + "62626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262" +
        "00000040" + "63636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363636363" +
        "00000040" + "64646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464" +
        "000000108d0b9e542f6c4c6f9f345e0f1b5d6a010000000400000002" +
        "000000046b3771320000000b4f62736572766174696f6e000000026f31" +
        "000000046b3771320000000750617469656e74000000027032";

    // #152: the image a ClaimFacts payload embeds is the replay facts without the claim-facts hash, under its own magic.
    [Fact]
    public void TheImage_IsTheKnownAnswer_AndCarriesNoClaimFactsHash()
    {
        LedgerReplayFacts facts = new(
            "caller-1", "update", new string('a', 64), new string('b', 64), new string('c', 64), new string('d', 64),
            Guid.Parse("8d0b9e54-2f6c-4c6f-9f34-5e0f1b5d6a01"),
            [Identity("Patient", "p2"), Identity("Observation", "o1")]);

        Convert.ToHexStringLower(facts.EncodeImage()).ShouldBe(ImageKat);
        Convert.ToHexStringLower(facts.WithClaimFactsHash(LedgerFixture.ClaimFactsHash).EncodeImage()).ShouldBe(ImageKat);
    }

    [Fact]
    public void TheImage_IsStrict_AndRoundTripsWithoutAClaimFactsHash()
    {
        var fixture = new LedgerFixture();
        byte[] image = fixture.Facts(identities: [fixture.Identities[0], Identity("Observation", "o1")]).EncodeImage();

        LedgerReplayFacts decoded = LedgerReplayFacts.DecodeImage(image);

        decoded.ClaimFactsHash.ShouldBeNull();
        decoded.EncodeImage().ShouldBe(image);
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.DecodeImage(image.AsSpan(0, image.Length - 1)));
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.DecodeImage([.. image, 0]));
        byte[] otherVersion = [.. image];
        otherVersion[12].ShouldBe((byte)1, "the version byte follows the magic (4-byte length + 4 bytes) and its own 4-byte length");
        otherVersion[12] = 2;
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.DecodeImage(otherVersion));
    }

    // The canonical form is unique: identities out of order decode to the same facts but are not this encoding.
    [Fact]
    public void AnImageWithItsIdentitiesOutOfOrder_IsRefused()
    {
        byte[] image = Convert.FromHexString(ImageKat);
        byte[] observation = Convert.FromHexString("000000046b3771320000000b4f62736572766174696f6e000000026f31");
        byte[] patient = Convert.FromHexString("000000046b3771320000000750617469656e74000000027032");
        byte[] swapped = [.. image.AsSpan(0, image.Length - observation.Length - patient.Length), .. patient, .. observation];

        LedgerReplayFacts.DecodeImage(image).Identities.Count.ShouldBe(2);
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.DecodeImage(swapped));
    }

    // The two plaintexts are separated by their magics: neither decodes as the other.
    [Fact]
    public void TheImageAndTheSealedFacts_DoNotDecodeAsEachOther()
    {
        LedgerReplayFacts facts = new LedgerFixture().Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);

        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.Decode(facts.EncodeImage()));
        Should.Throw<InvalidDataException>(() => LedgerReplayFacts.DecodeImage(facts.Encode()));
    }

    // #152: what a rebuild restores from the image and the Claimed record's hash encodes byte for byte as the SQL plaintext,
    // so the rebuilt row seals the same facts the claim did.
    [Fact]
    public void TheImageWithTheClaimFactsHash_EncodesByteEqualToTheSealedFacts()
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts admitted = fixture.Facts(identities: [fixture.Identities[0], Identity("Observation", "o1")]);

        LedgerReplayFacts rebuilt = LedgerReplayFacts.DecodeImage(admitted.EncodeImage()).WithClaimFactsHash(LedgerFixture.ClaimFactsHash);

        rebuilt.Encode().ShouldBe(admitted.WithClaimFactsHash(LedgerFixture.ClaimFactsHash).Encode());
    }

    // #152, design §4: the image a claim's facts carry is the SQL copy in every field but the claim-facts hash, the one
    // excluded field. Any other difference, or a hash on the image or none on the copy, is not a match.
    public static TheoryData<string> ImageMismatches => ["none", "fingerprint", "admission", "identities", "caller", "image hash", "copy without hash"];

    [Theory]
    [MemberData(nameof(ImageMismatches))]
    public void AnImage_MatchesOnlyTheSealedCopyItWasTakenFrom(string change)
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts copy = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);
        LedgerReplayFacts image = change switch
        {
            "fingerprint" => fixture.Facts(fingerprint: new string('f', 64)),
            "admission" => fixture.Facts(admissionId: Guid.NewGuid()),
            "identities" => fixture.Facts(identities: [fixture.Identities[0], Identity("Observation", "o1")]),
            "caller" => fixture.Facts(stableCaller: "another-caller"),
            "image hash" => fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash),
            _ => fixture.Facts(),
        };
        if (change == "copy without hash")
        {
            copy = fixture.Facts();
        }

        image.IsImageOf(copy).ShouldBe(change == "none");
    }

    private static QualifiedIdentity Identity(string type, string id) =>
        new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse(type), ResourceId.Parse(id));

    public static TheoryData<string> ProtectorFailures => ["seal", "open"];

    // A protector's exception can quote what it was given; it never leaves the facts. Anything but the caller's
    // cancellation becomes a CryptographicException with one fixed message and no inner exception.
    [Theory]
    [MemberData(nameof(ProtectorFailures))]
    public void AProtectorFailure_IsWrapped_WithAFixedMessageAndNoInnerException(string operation)
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts facts = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);
        ReplayFactsEnvelope envelope = facts.Seal(Protector, fixture.LedgerKey, fixture.Target);
        var leaky = new ThrowingProtector(new InvalidOperationException("payload text: " + fixture.StableCaller));

        CryptographicException failure = operation == "seal"
            ? Should.Throw<CryptographicException>(() => facts.Seal(leaky, fixture.LedgerKey, fixture.Target))
            : Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(leaky, fixture.LedgerKey, fixture.Target, envelope));

        failure.InnerException.ShouldBeNull();
        failure.Message.ShouldNotContain(fixture.StableCaller);
        failure.Message.ShouldNotContain("payload text");
        Should.Throw<OperationCanceledException>(() => facts.Seal(new ThrowingProtector(new OperationCanceledException()), fixture.LedgerKey, fixture.Target));
    }

    /// <summary>A protector that throws the given exception from both operations.</summary>
    private sealed class ThrowingProtector(Exception failure) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 2;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => throw failure;

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw failure;
    }

    [Fact]
    public void Construction_RefusesMalformedFacts()
    {
        var fixture = new LedgerFixture();

        Should.Throw<ArgumentException>(() => new LedgerReplayFacts(string.Empty, LedgerFixture.InteractionKind, fixture.Token, fixture.Fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, fixture.AdmissionId, fixture.Identities));
        Should.Throw<ArgumentException>(() => new LedgerReplayFacts(fixture.StableCaller, string.Empty, fixture.Token, fixture.Fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, fixture.AdmissionId, fixture.Identities));
        Should.Throw<ArgumentException>(() => new LedgerReplayFacts(fixture.StableCaller, LedgerFixture.InteractionKind, fixture.RawIdempotencyKey, fixture.Fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, fixture.AdmissionId, fixture.Identities));
        Should.Throw<ArgumentException>(() => new LedgerReplayFacts(fixture.StableCaller, LedgerFixture.InteractionKind, fixture.Token, fixture.Fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, Guid.Empty, fixture.Identities));
        Should.Throw<ArgumentException>(() => new LedgerReplayFacts(fixture.StableCaller, LedgerFixture.InteractionKind, fixture.Token, fixture.Fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, fixture.AdmissionId, []));

        // The same exact identity twice is refused, not silently merged into one.
        Should.Throw<ArgumentException>(() => fixture.Facts(identities: [fixture.Identities[0], fixture.Identities[0]]));
    }

    [Fact]
    public void ToString_RevealsNoFact()
    {
        var fixture = new LedgerFixture();

        string text = fixture.Facts().ToString();

        text.ShouldNotContain(fixture.StableCaller);
        text.ShouldNotContain(fixture.ResourceIdText);
        text.ShouldNotContain(fixture.Token);
    }

    [Fact]
    public void AnEnvelope_RequiresAPositiveVersionAndCiphertext()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ReplayFactsEnvelope(0, [1]));
        Should.Throw<ArgumentException>(() => new ReplayFactsEnvelope(1, []));
    }

    // Addendum 11, T1: the SQL copy's associated data is its record binding (domain, L, alias, generation, epoch)
    // followed by the same service-segment frame a claim-facts payload carries, so the key version sits in the segment
    // part. Pinned as hex; the same bytes reach the protector on seal and open.
    [Fact]
    public void TheSqlCopysAssociatedData_IsTheRecordBindingThenTheServiceSegment()
    {
        var fixture = new LedgerFixture();
        var protector = new CapturingProtector(keyVersion: 2);
        ReplayFactsEnvelope envelope = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash).Seal(protector, fixture.LedgerKey, fixture.Target);
        LedgerReplayFacts.Open(protector, fixture.LedgerKey, fixture.Target, envelope);

        byte[] expected =
        [
            .. Convert.FromHexString("0000002049676e6978612e46656465726174696f6e2f7265706c617946616374732f7631"),
            .. Convert.FromHexString("00000040"), .. Encoding.ASCII.GetBytes(fixture.LedgerKey),
            .. Convert.FromHexString(
                "000000046b377132" + "00000008" + "0000000000000003" + "00000008" + "0000000000000007"
                + "00000007" + "73657276696365" + "00000007" + "73657276696365"
                + "00000004" + "00000002" + "00000004" + "00000000" + "00000004" + "00000001"),
        ];
        protector.AssociatedData.Count.ShouldBe(2);
        protector.AssociatedData[0].ShouldBe(expected);
        protector.AssociatedData[1].ShouldBe(expected);
    }

    // Seals by copying, and records the associated data of every call.
    private sealed class CapturingProtector(int keyVersion) : IReplayFactProtector
    {
        public List<byte[]> AssociatedData { get; } = [];

        public int CurrentKeyVersion => keyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            AssociatedData.Add(associatedData.ToArray());
            return plaintext.ToArray();
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            AssociatedData.Add(associatedData.ToArray());
            return sealedFacts.ToArray();
        }
    }

    // #118 (parent): opening zeroes the plaintext buffer once the facts are decoded, as ClaimFacts does. (Sealing zeroes
    // its encoding too; a protector sees that buffer only as a span, so a test cannot hold it.)
    [Fact]
    public void Open_ZeroesThePlaintextItWasGiven()
    {
        var fixture = new LedgerFixture();
        LedgerReplayFacts facts = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);
        var protector = new RetainingProtector();
        ReplayFactsEnvelope envelope = facts.Seal(protector, fixture.LedgerKey, fixture.Target);

        LedgerReplayFacts.Open(protector, fixture.LedgerKey, fixture.Target, envelope);

        protector.LastPlaintext.ShouldNotBeNull().ShouldAllBe(b => b == 0);
    }

    // Seals by copying, and keeps the plaintext array it returns from Open.
    private sealed class RetainingProtector : IReplayFactProtector
    {
        public byte[]? LastPlaintext { get; private set; }

        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => plaintext.ToArray();

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => LastPlaintext = sealedFacts.ToArray();
    }
}
