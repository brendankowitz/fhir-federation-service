using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>Stable keyed identifiers: one identity key, separate purposes, never reversible.</summary>
public sealed class PlacementKeyProtectorTests
{
    private const string KeyId = "federation-identity.1";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Identity = Encoding.UTF8.GetBytes("Patient/123");

    [Fact]
    public void ProtectLock_MatchesTheFramedHmacVector()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        PlacementLockKey key = protector.ProtectLock(PlacementLockClass.Placement, Identity);

        key.Class.ShouldBe(PlacementLockClass.Placement);
        key.KeyId.ShouldBe(KeyId);
        key.Keyed.ShouldBe(Vector("Ignixa.Federation/lockId/v1", [2], Identity));
        key.LockName.ShouldBe("Placement:" + key.Keyed);
    }

    [Fact]
    public void ProtectRecordKeyAndFingerprint_MatchTheirFramedHmacVectors()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        protector.ProtectRecordKey(Identity).ShouldBe(Vector("Ignixa.Federation/recordId/v1", null, Identity));
        protector.ProtectFingerprint(Identity).ShouldBe(Vector("Ignixa.Federation/fingerprint/v1", null, Identity));
        protector.ProtectLedgerLookup(Identity).ShouldBe(Vector("Ignixa.Federation/ledgerLookup/v1", null, Identity));
        protector.ProtectIdempotencyKey(Identity).ShouldBe(Vector("Ignixa.Federation/idempotencyKey/v1", null, Identity));
    }

    [Fact]
    public void IdempotencyToken_IsSeparateFromEveryOtherPurposeOverTheSameHeaderBytes()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        byte[] header = "order-2026-12-26/patient-42"u8.ToArray();

        string token = protector.ProtectIdempotencyKey(header);

        token.ShouldNotBe(protector.ProtectLedgerLookup(header));
        token.ShouldNotBe(protector.ProtectFingerprint(header));
        token.ShouldNotBe(protector.ProtectRecordKey(header));
        Enum.GetValues<PlacementLockClass>().ShouldAllBe(c => protector.ProtectLock(c, header).Keyed != token);
        token.ShouldNotContain(Convert.ToHexStringLower(header));
    }

    [Fact]
    public void LedgerLookup_IsSeparateFromTheLedgerLockOverTheSameCanonicalLedgerFrame()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        string lookup = protector.ProtectLedgerLookup(Identity);
        PlacementLockKey applock = protector.ProtectLock(PlacementLockClass.Ledger, Identity);

        lookup.ShouldNotBe(applock.Keyed);
        applock.LockName.ShouldBe("Ledger:" + applock.Keyed);
        new HmacPlacementKeyProtector(Key.ToArray(), KeyId).ProtectLedgerLookup(Identity).ShouldBe(lookup);
    }

    [Fact]
    public void Identifiers_AreStableAcrossActivationsBecauseOnlyTheKeyAndInputParticipate()
    {
        // Two independently constructed protectors stand in for two activations or hosts in one recovery lineage.
        var first = new HmacPlacementKeyProtector(Key, KeyId);
        var second = new HmacPlacementKeyProtector(Key.ToArray(), KeyId);

        second.ProtectLock(PlacementLockClass.Identity, Identity).ShouldBe(first.ProtectLock(PlacementLockClass.Identity, Identity));
        second.ProtectRecordKey(Identity).ShouldBe(first.ProtectRecordKey(Identity));
        second.ProtectFingerprint(Identity).ShouldBe(first.ProtectFingerprint(Identity));
    }

    [Fact]
    public void Identifiers_SeparatePurposesAndClassesOverTheSameInput()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        string[] values =
        [
            .. Enum.GetValues<PlacementLockClass>().Select(c => protector.ProtectLock(c, Identity).Keyed),
            protector.ProtectRecordKey(Identity),
            protector.ProtectFingerprint(Identity),
            protector.ProtectLedgerLookup(Identity),
            protector.ProtectIdempotencyKey(Identity),
        ];

        values.Distinct(StringComparer.Ordinal).Count().ShouldBe(values.Length);
    }

    [Fact]
    public void Identifiers_DifferForDifferentKeyBytesOrInput()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        byte[] otherKey = Key.ToArray();
        otherKey[^1] ^= 1;
        var other = new HmacPlacementKeyProtector(otherKey, KeyId);

        other.ProtectLock(PlacementLockClass.Placement, Identity).Keyed.ShouldNotBe(protector.ProtectLock(PlacementLockClass.Placement, Identity).Keyed);
        other.ProtectRecordKey(Identity).ShouldNotBe(protector.ProtectRecordKey(Identity));
        other.ProtectFingerprint(Identity).ShouldNotBe(protector.ProtectFingerprint(Identity));
        protector.ProtectRecordKey("Patient/124"u8).ShouldNotBe(protector.ProtectRecordKey(Identity));
    }

    [Fact]
    public void Identifiers_NeverContainTheInput()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        string hex = Convert.ToHexStringLower(Identity);

        protector.ProtectLock(PlacementLockClass.Placement, Identity).Keyed.ShouldNotContain(hex);
        protector.ProtectLock(PlacementLockClass.Placement, Identity).ToString().ShouldNotContain("Patient");
        protector.ProtectRecordKey(Identity).ShouldNotContain(hex);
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
        string before = protector.ProtectRecordKey(Identity);

        key[0] ^= 0xff;

        protector.ProtectRecordKey(Identity).ShouldBe(before);
    }

    [Fact]
    public void Protect_RefusesEmptyInputAndUndefinedClasses()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);

        Should.Throw<ArgumentException>(() => protector.ProtectLock(PlacementLockClass.Placement, []));
        Should.Throw<ArgumentException>(() => protector.ProtectRecordKey([]));
        Should.Throw<ArgumentException>(() => protector.ProtectFingerprint([]));
        Should.Throw<ArgumentException>(() => protector.ProtectLedgerLookup([]));
        Should.Throw<ArgumentException>(() => protector.ProtectIdempotencyKey([]));
        Should.Throw<ArgumentOutOfRangeException>(() => protector.ProtectLock((PlacementLockClass)0, Identity));
        Should.Throw<ArgumentOutOfRangeException>(() => protector.ProtectLock((PlacementLockClass)5, Identity));
    }

    [Fact]
    public void Parse_AcceptsOnlyTheCanonicalReadBackShape()
    {
        PlacementLockKey key = new HmacPlacementKeyProtector(Key, KeyId).ProtectLock(PlacementLockClass.Ledger, Identity);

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

    // Independent oracle for the persisted format: HMAC-SHA-256 over big-endian uint32 length-prefixed fields
    // (purpose domain, key ID, optional class byte, input).
    private static string Vector(string domain, byte[]? lockClass, byte[] input)
    {
        byte[][] fields = lockClass is null
            ? [Encoding.UTF8.GetBytes(domain), Encoding.UTF8.GetBytes(KeyId), input]
            : [Encoding.UTF8.GetBytes(domain), Encoding.UTF8.GetBytes(KeyId), lockClass, input];
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)field.Length);
            stream.Write(length);
            stream.Write(field);
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(Key, stream.ToArray()));
    }
}
