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
