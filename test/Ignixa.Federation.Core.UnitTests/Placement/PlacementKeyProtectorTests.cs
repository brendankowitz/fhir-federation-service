using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>Stable keyed identifiers: one identity key, separate purposes, never reversible.</summary>
public sealed class PlacementKeyProtectorTests
{
    private const string KeyId = "federation-identity.1";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly string Token = new('a', 64);
    private static readonly QualifiedIdentity Identity = new(ShardAlias.Parse("a1"), ResourceType.Parse("Patient"), ResourceId.Parse("abc"));
    private static readonly PlacementKey ResourceKey = PlacementKey.CreateResource(PlacementScope.Parse("east"), Identity.Type, Identity.Id);

    // One frame of each kind, with its bytes derived independently of PlacementFrame for the HMAC oracle.
    private static readonly PlacementFrame LedgerFrame = PlacementFrame.Ledger("f", "c", "create", Token);
    private static readonly PlacementFrame PlacementKeyFrame = PlacementFrame.Placement(ResourceKey);
    private static readonly PlacementFrame ExactFrame = PlacementFrame.Exact(Identity);
    private static readonly PlacementFrame ChainFrame = PlacementFrame.Chain(EvidenceChainKind.Identity, ExactFrame);

    private static readonly byte[] LedgerBytes = Framed("f"u8.ToArray(), "c"u8.ToArray(), "create"u8.ToArray(), Encoding.ASCII.GetBytes(Token));
    private static readonly byte[] PlacementBytes = Convert.FromHexString(ResourceKey.Value);
    private static readonly byte[] ExactBytes = Framed("a1"u8.ToArray(), "Patient"u8.ToArray(), "abc"u8.ToArray());
    private static readonly byte[] ChainBytes = Framed("placement"u8.ToArray(), "identity"u8.ToArray(), ExactBytes);

    [Theory]
    [InlineData(PlacementLockClass.Ledger)]
    [InlineData(PlacementLockClass.Placement)]
    [InlineData(PlacementLockClass.Identity)]
    [InlineData(PlacementLockClass.EvidenceHead)]
    public void ProtectLock_MatchesTheFramedHmacVectorForEachClass(PlacementLockClass lockClass)
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        (PlacementFrame frame, byte[] bytes) = FrameFor(lockClass);

        PlacementLockKey key = protector.ProtectLock(lockClass, frame);

        key.Class.ShouldBe(lockClass);
        key.KeyId.ShouldBe(KeyId);
        key.Keyed.ShouldBe(Vector("Ignixa.Federation/lockId/v1", [(byte)lockClass], bytes));
        key.LockName.ShouldBe(lockClass + ":" + key.Keyed);
    }

    [Fact]
    public void ProtectRecordKeyLedgerLookupFingerprintAndToken_MatchTheirFramedHmacVectors()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        protector.ProtectRecordKey(ChainFrame).ShouldBe(Vector("Ignixa.Federation/recordId/v1", null, ChainBytes));
        protector.ProtectLedgerLookup(LedgerFrame).ShouldBe(Vector("Ignixa.Federation/ledgerLookup/v1", null, LedgerBytes));
        protector.ProtectFingerprint(ExactBytes).ShouldBe(Vector("Ignixa.Federation/fingerprint/v1", null, ExactBytes));
        protector.ProtectIdempotencyKey(ExactBytes).ShouldBe(Vector("Ignixa.Federation/idempotencyKey/v1", null, ExactBytes));
    }

    [Fact]
    public void IdempotencyToken_IsSeparateFromTheFingerprintAndTheLedgerLookupItFeeds()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        byte[] header = "order-2026-12-26/patient-42"u8.ToArray();

        string token = protector.ProtectIdempotencyKey(header);
        PlacementFrame ledger = PlacementFrame.Ledger("f", "c", "create", token);

        token.ShouldNotBe(protector.ProtectFingerprint(header));
        token.ShouldNotBe(protector.ProtectLedgerLookup(ledger));
        token.ShouldNotBe(protector.ProtectLock(PlacementLockClass.Ledger, ledger).Keyed);
        token.ShouldNotContain(Convert.ToHexStringLower(header));
    }

    [Fact]
    public void LedgerLookup_IsSeparateFromTheLedgerLockOverTheSameCanonicalLedgerFrame()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        string lookup = protector.ProtectLedgerLookup(LedgerFrame);
        PlacementLockKey applock = protector.ProtectLock(PlacementLockClass.Ledger, LedgerFrame);

        lookup.ShouldNotBe(applock.Keyed);
        applock.LockName.ShouldBe("Ledger:" + applock.Keyed);
        new HmacPlacementKeyProtector(Key.ToArray(), KeyId).ProtectLedgerLookup(LedgerFrame).ShouldBe(lookup);
    }

    [Fact]
    public void ExactIdentity_IdentityLockRecordKeyAndEvidenceHeadLock_AreKnownAnswers()
    {
        // Known answers, computed independently (Python hmac) with key bytes 1..32 over the a1/Patient/abc identity.
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        protector.ProtectLock(PlacementLockClass.Identity, ExactFrame).Keyed
            .ShouldBe("72258520c7b5092d407158c58f424334943fc788fa2a20ad51787e1b35c09868");
        protector.ProtectRecordKey(ChainFrame)
            .ShouldBe("22a87030d0b470de414b5df81432802a824b4b2c5bbfeb3a8a46d6055d6a25dd");
        protector.ProtectLock(PlacementLockClass.EvidenceHead, ChainFrame).Keyed
            .ShouldBe("34b41a8071e74a25463b861b70647dc2c4c7b635845f294c594e3c30b59f415e");
    }

    [Fact]
    public void ExactIdentityBytes_UnderTheIdentityLockRecordKeyAndEvidenceHeadLockDomains_GiveDistinctKeys()
    {
        // The public builders cannot put one byte string under both a lock and the record key, so the internal
        // constructor does: only the purpose domain and class byte can separate these identifiers.
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        var exact = RawPlacementFrame.Create(PlacementFrameKind.ExactIdentity, ExactBytes.ToArray());
        var chain = RawPlacementFrame.Create(PlacementFrameKind.Chain, ExactBytes.ToArray());
        string[] keys =
        [
            protector.ProtectLock(PlacementLockClass.Identity, exact).Keyed,
            protector.ProtectRecordKey(chain),
            protector.ProtectLock(PlacementLockClass.EvidenceHead, chain).Keyed,
        ];

        keys.Distinct(StringComparer.Ordinal).Count().ShouldBe(keys.Length);
    }

    [Fact]
    public void ProtectLock_TheSameBytesUnderEveryLockClass_GiveDistinctKeys()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        string[] keys = Enum.GetValues<PlacementLockClass>()
            .Select(lockClass => protector.ProtectLock(lockClass, RawPlacementFrame.Create(FrameFor(lockClass).Frame.Kind, ExactBytes.ToArray())).Keyed)
            .ToArray();

        keys.Length.ShouldBe(4);
        keys.Distinct(StringComparer.Ordinal).Count().ShouldBe(keys.Length);
    }

    [Fact]
    public void Identifiers_AreStableAcrossActivationsBecauseOnlyTheKeyAndInputParticipate()
    {
        // Two independently constructed protectors stand in for two activations or hosts in one recovery lineage.
        var first = new HmacPlacementKeyProtector(Key, KeyId);
        var second = new HmacPlacementKeyProtector(Key.ToArray(), KeyId);

        second.ProtectLock(PlacementLockClass.Identity, ExactFrame).ShouldBe(first.ProtectLock(PlacementLockClass.Identity, ExactFrame));
        second.ProtectRecordKey(ChainFrame).ShouldBe(first.ProtectRecordKey(ChainFrame));
        second.ProtectFingerprint(ExactBytes).ShouldBe(first.ProtectFingerprint(ExactBytes));
    }

    [Fact]
    public void Identifiers_SeparatePurposesOverTheSameInputBytes()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        string[] overLedger =
        [
            protector.ProtectLock(PlacementLockClass.Ledger, LedgerFrame).Keyed,
            protector.ProtectLedgerLookup(LedgerFrame),
            protector.ProtectFingerprint(LedgerBytes),
            protector.ProtectIdempotencyKey(LedgerBytes),
        ];
        string[] overChain =
        [
            protector.ProtectLock(PlacementLockClass.EvidenceHead, ChainFrame).Keyed,
            protector.ProtectRecordKey(ChainFrame),
            protector.ProtectFingerprint(ChainBytes),
            protector.ProtectIdempotencyKey(ChainBytes),
        ];

        overLedger.Distinct(StringComparer.Ordinal).Count().ShouldBe(overLedger.Length);
        overChain.Distinct(StringComparer.Ordinal).Count().ShouldBe(overChain.Length);
    }

    [Fact]
    public void Identifiers_DifferForDifferentKeyBytesOrInput()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        byte[] otherKey = Key.ToArray();
        otherKey[^1] ^= 1;
        var other = new HmacPlacementKeyProtector(otherKey, KeyId);
        PlacementFrame otherIdentity = PlacementFrame.Chain(
            EvidenceChainKind.Identity,
            PlacementFrame.Exact(new QualifiedIdentity(Identity.ShardAlias, Identity.Type, ResourceId.Parse("abd"))));

        other.ProtectLock(PlacementLockClass.Placement, PlacementKeyFrame).Keyed.ShouldNotBe(protector.ProtectLock(PlacementLockClass.Placement, PlacementKeyFrame).Keyed);
        other.ProtectRecordKey(ChainFrame).ShouldNotBe(protector.ProtectRecordKey(ChainFrame));
        other.ProtectFingerprint(ExactBytes).ShouldNotBe(protector.ProtectFingerprint(ExactBytes));
        protector.ProtectRecordKey(otherIdentity).ShouldNotBe(protector.ProtectRecordKey(ChainFrame));
    }

    [Fact]
    public void Identifiers_NeverContainTheInput()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        string hex = Convert.ToHexStringLower(ExactBytes);

        protector.ProtectLock(PlacementLockClass.Identity, ExactFrame).Keyed.ShouldNotContain(hex);
        protector.ProtectLock(PlacementLockClass.Identity, ExactFrame).ToString().ShouldNotContain("Patient");
        protector.ProtectRecordKey(ChainFrame).ShouldNotContain(hex);
    }

    [Fact]
    public void Constructor_RefusesShortKeysAndMalformedKeyIds()
    {
        Should.Throw<ArgumentException>(() => new HmacPlacementKeyProtector(new byte[31], KeyId));
        Should.Throw<ArgumentNullException>(() => new HmacPlacementKeyProtector(Key, null!));
        foreach (string keyId in new[] { "", "has space", "slash/no", new string('k', 65), "ünicode" })
        {
            Should.Throw<ArgumentException>(() => new HmacPlacementKeyProtector(Key, keyId));
        }
    }

    [Fact]
    public void Constructor_CopiesTheKeySoLaterCallerChangesDoNotAlterIdentifiers()
    {
        byte[] key = Key.ToArray();
        var protector = new HmacPlacementKeyProtector(key, KeyId);
        string before = protector.ProtectRecordKey(ChainFrame);

        key[0] ^= 0xff;

        protector.ProtectRecordKey(ChainFrame).ShouldBe(before);
    }

    [Fact]
    public void Protect_RefusesEmptyRawInputNullFramesAndUndefinedClasses()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        Should.Throw<ArgumentException>(() => protector.ProtectFingerprint([]));
        Should.Throw<ArgumentException>(() => protector.ProtectIdempotencyKey([]));
        Should.Throw<ArgumentNullException>(() => protector.ProtectLock(PlacementLockClass.Placement, null!));
        Should.Throw<ArgumentNullException>(() => protector.ProtectRecordKey(null!));
        Should.Throw<ArgumentNullException>(() => protector.ProtectLedgerLookup(null!));
        Should.Throw<ArgumentOutOfRangeException>(() => protector.ProtectLock((PlacementLockClass)0, ExactFrame));
        Should.Throw<ArgumentOutOfRangeException>(() => protector.ProtectLock((PlacementLockClass)5, ExactFrame));
    }

    // Classes 5 (membership control) and 6 (dispatch-epoch control) are reserved for control keys, which are never lock
    // keys: a placement lock key can be neither made nor read back in either class (#180, Addendum 14).
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void TheReservedControlClasses_CanNeitherBeProtectedNorParsedAsLockKeys(int reserved)
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        Should.Throw<ArgumentOutOfRangeException>(() => protector.ProtectLock((PlacementLockClass)reserved, ExactFrame));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            PlacementLockKey.Parse(PlacementLockKey.FormatVersion, (PlacementLockClass)reserved, new string('a', 64), KeyId));
    }

    [Fact]
    public void Protect_RefusesAFrameOfTheWrongKind()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        PlacementFrame[] frames = [LedgerFrame, PlacementKeyFrame, ExactFrame, ChainFrame];

        foreach (PlacementLockClass lockClass in Enum.GetValues<PlacementLockClass>())
        {
            PlacementFrame locked = FrameFor(lockClass).Frame;
            foreach (PlacementFrame wrong in frames.Where(frame => !frame.Equals(locked)))
            {
                Should.Throw<ArgumentException>(() => protector.ProtectLock(lockClass, wrong)).ParamName.ShouldBe("frame");
            }
        }

        foreach (PlacementFrame wrong in new[] { LedgerFrame, PlacementKeyFrame, ExactFrame })
        {
            Should.Throw<ArgumentException>(() => protector.ProtectRecordKey(wrong)).ParamName.ShouldBe("chainFrame");
        }

        foreach (PlacementFrame wrong in new[] { PlacementKeyFrame, ExactFrame, ChainFrame })
        {
            Should.Throw<ArgumentException>(() => protector.ProtectLedgerLookup(wrong)).ParamName.ShouldBe("ledgerFrame");
        }
    }

    [Fact]
    public void Parse_AcceptsOnlyTheCanonicalReadBackShape()
    {
        PlacementLockKey key = new HmacPlacementKeyProtector(Key, KeyId).ProtectLock(PlacementLockClass.Ledger, LedgerFrame);

        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, key.Class, key.Keyed, key.KeyId).ShouldBe(key);
        Should.Throw<ArgumentException>(() => PlacementLockKey.Parse(PlacementLockKey.FormatVersion + 1, key.Class, key.Keyed, key.KeyId));
        Should.Throw<ArgumentOutOfRangeException>(() => PlacementLockKey.Parse(PlacementLockKey.FormatVersion, (PlacementLockClass)9, key.Keyed, key.KeyId));
        Should.Throw<ArgumentNullException>(() => PlacementLockKey.Parse(PlacementLockKey.FormatVersion, key.Class, null!, key.KeyId));
        foreach (string keyed in new[] { "", key.Keyed[..62], key.Keyed + "00", key.Keyed.ToUpperInvariant(), "z" + key.Keyed[1..] })
        {
            Should.Throw<ArgumentException>(() => PlacementLockKey.Parse(PlacementLockKey.FormatVersion, key.Class, keyed, key.KeyId));
        }

        Should.Throw<ArgumentException>(() => PlacementLockKey.Parse(PlacementLockKey.FormatVersion, key.Class, key.Keyed, "bad id"));
    }

    [Fact]
    public void LockKey_HasNoPublicConstructor()
    {
        typeof(PlacementLockKey).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void LockKey_OrdersByClassThenOrdinalKeyed()
    {
        PlacementLockKey ledgerHigh = Parse(PlacementLockClass.Ledger, 'f');
        PlacementLockKey placementLow = Parse(PlacementLockClass.Placement, '0');
        PlacementLockKey placementHigh = Parse(PlacementLockClass.Placement, 'a');
        PlacementLockKey identity = Parse(PlacementLockClass.Identity, '1');
        PlacementLockKey head = Parse(PlacementLockClass.EvidenceHead, '0');

        PlacementLockKey[] sorted = [head, placementHigh, identity, ledgerHigh, placementLow];
        Array.Sort(sorted);

        sorted.ShouldBe([ledgerHigh, placementLow, placementHigh, identity, head]);
        placementLow.CompareTo(null).ShouldBeGreaterThan(0);
        placementLow.CompareTo(Parse(PlacementLockClass.Placement, '0')).ShouldBe(0);
        (placementLow < placementHigh).ShouldBeTrue();
        (head > ledgerHigh).ShouldBeTrue();
    }

    internal static PlacementLockKey Parse(PlacementLockClass lockClass, char fill, string keyId = KeyId) =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, lockClass, new string(fill, 64), keyId);

    private static (PlacementFrame Frame, byte[] Bytes) FrameFor(PlacementLockClass lockClass) => lockClass switch
    {
        PlacementLockClass.Ledger => (LedgerFrame, LedgerBytes),
        PlacementLockClass.Placement => (PlacementKeyFrame, PlacementBytes),
        PlacementLockClass.Identity => (ExactFrame, ExactBytes),
        PlacementLockClass.EvidenceHead => (ChainFrame, ChainBytes),
        _ => throw new ArgumentOutOfRangeException(nameof(lockClass)),
    };

    // Independent oracle for the persisted format: HMAC-SHA-256 over big-endian uint32 length-prefixed fields
    // (purpose domain, key ID, optional class byte, input).
    private static string Vector(string domain, byte[]? lockClass, byte[] input)
    {
        byte[] framed = lockClass is null
            ? Framed(Encoding.UTF8.GetBytes(domain), Encoding.UTF8.GetBytes(KeyId), input)
            : Framed(Encoding.UTF8.GetBytes(domain), Encoding.UTF8.GetBytes(KeyId), lockClass, input);
        return Convert.ToHexStringLower(HMACSHA256.HashData(Key, framed));
    }

    private static byte[] Framed(params byte[][] fields)
    {
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)field.Length);
            stream.Write(length);
            stream.Write(field);
        }

        return stream.ToArray();
    }
}
