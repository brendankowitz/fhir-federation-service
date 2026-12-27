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
        LedgerReplayFacts facts = fixture.Facts();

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

        byte[] ciphertext = fixture.Facts().Seal(Protector, fixture.LedgerKey, fixture.Target).Ciphertext.ToArray();

        foreach (string plain in new[] { fixture.StableCaller, fixture.ResourceIdText, fixture.Token })
        {
            ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(plain)).ShouldBe(-1, plain);
        }
    }

    [Fact]
    public void ATamperedCiphertext_IsRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts().Seal(Protector, fixture.LedgerKey, fixture.Target);
        byte[] tampered = envelope.Ciphertext.ToArray();
        tampered[tampered.Length / 2] ^= 0x01;

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, new ReplayFactsEnvelope(envelope.KeyVersion, tampered)));
    }

    [Fact]
    public void FactsSealedForOneLedgerKey_AreRefusedUnderAnother()
    {
        var first = new LedgerFixture("1");
        var second = new LedgerFixture("2");
        ReplayFactsEnvelope envelope = first.Facts().Seal(Protector, first.LedgerKey, first.Target);

        Should.Throw<CryptographicException>(() => LedgerReplayFacts.Open(Protector, second.LedgerKey, second.Target, envelope));
    }

    [Fact]
    public void FactsRelabelledWithAnotherKeyVersion_AreRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts().Seal(Protector, fixture.LedgerKey, fixture.Target);

        Should.Throw<CryptographicException>(
            () => LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, new ReplayFactsEnvelope(1, envelope.Ciphertext.ToArray())));
    }

    [Fact]
    public void FactsUnderAnUnknownKeyVersion_AreRefused()
    {
        var fixture = new LedgerFixture();
        ReplayFactsEnvelope envelope = fixture.Facts().Seal(Protector, fixture.LedgerKey, fixture.Target);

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
        ReplayFactsEnvelope envelope = fixture.Facts().Seal(Protector, fixture.LedgerKey, fixture.Target);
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
        ReplayFactsEnvelope old = fixture.Facts().Seal(new TestReplayFactProtector(currentKeyVersion: 1), fixture.LedgerKey, fixture.Target);

        LedgerReplayFacts.Open(Protector, fixture.LedgerKey, fixture.Target, old).AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    [Fact]
    public void TheEncoding_IsStrict_AndRoundTrips()
    {
        var fixture = new LedgerFixture();
        byte[] encoded = fixture.Facts().Encode();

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

        fixture.Facts(identities: [fixture.Identities[0], second]).Encode()
            .ShouldBe(fixture.Facts(identities: [second, fixture.Identities[0]]).Encode());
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
}
