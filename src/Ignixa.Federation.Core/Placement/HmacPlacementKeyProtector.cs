using System.Security.Cryptography;
using System.Text;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// HMAC-SHA-256 identifiers from identity-key bytes the caller already holds. It has no custody logic: it never
/// generates, loads, stores or rotates a key.
/// </summary>
/// <remarks>
/// Each identifier is <c>HMAC-SHA-256(key, frame(domain, keyId, [class,] input))</c> over the length-prefixed placement
/// framing, where the domain names the purpose and format version, for example
/// <c>Ignixa.Federation/lockId/v1</c>. The class byte is present for lock identifiers only. The instance is immutable
/// and thread-safe.
/// </remarks>
public sealed class HmacPlacementKeyProtector : IPlacementKeyProtector
{
    /// <summary>The minimum identity-key length in bytes.</summary>
    public const int MinimumKeyLength = 32;

    private readonly byte[] _key;
    private readonly byte[] _keyId;

    /// <summary>Copies the identity key and validates the lineage ID.</summary>
    /// <param name="key">At least <see cref="MinimumKeyLength"/> bytes of identity key; copied.</param>
    /// <param name="keyId">1 to 64 ASCII letters, digits, '.', '_' or '-'.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="key"/> is shorter than <see cref="MinimumKeyLength"/> bytes, or <paramref name="keyId"/> is
    /// malformed.
    /// </exception>
    public HmacPlacementKeyProtector(ReadOnlySpan<byte> key, string keyId)
    {
        KeyId = PlacementLockKey.ValidKeyId(keyId, nameof(keyId));
        _key = key.Length >= MinimumKeyLength
            ? key.ToArray()
            : throw new ArgumentException($"The identity key must be at least {MinimumKeyLength} bytes.", nameof(key));
        _keyId = Encoding.UTF8.GetBytes(KeyId);
    }

    /// <inheritdoc/>
    public string KeyId { get; }

    /// <inheritdoc/>
    public PlacementLockKey ProtectLock(PlacementLockClass lockClass, ReadOnlySpan<byte> framedIdentity)
    {
        if (!Enum.IsDefined(lockClass))
        {
            throw new ArgumentOutOfRangeException(nameof(lockClass));
        }

        string keyed = Protect(PlacementKeyPurpose.LockId, [(byte)lockClass], framedIdentity, nameof(framedIdentity));
        return new PlacementLockKey(lockClass, keyed, KeyId);
    }

    /// <inheritdoc/>
    public string ProtectRecordKey(ReadOnlySpan<byte> framedChainIdentity) =>
        Protect(PlacementKeyPurpose.RecordId, null, framedChainIdentity, nameof(framedChainIdentity));

    /// <inheritdoc/>
    public string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest) =>
        Protect(PlacementKeyPurpose.Fingerprint, null, canonicalRequest, nameof(canonicalRequest));

    /// <inheritdoc/>
    public string ProtectLedgerLookup(ReadOnlySpan<byte> framedLedgerIdentity) =>
        Protect(PlacementKeyPurpose.LedgerLookup, null, framedLedgerIdentity, nameof(framedLedgerIdentity));

    /// <inheritdoc/>
    public string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey) =>
        Protect(PlacementKeyPurpose.IdempotencyKey, null, idempotencyKey, nameof(idempotencyKey));

    private string Protect(PlacementKeyPurpose purpose, byte[]? lockClass, ReadOnlySpan<byte> input, string name)
    {
        if (input.IsEmpty)
        {
            throw new ArgumentException("Must not be empty.", name);
        }

        byte[] domain = purpose switch
        {
            PlacementKeyPurpose.LockId => "Ignixa.Federation/lockId/v1"u8.ToArray(),
            PlacementKeyPurpose.RecordId => "Ignixa.Federation/recordId/v1"u8.ToArray(),
            PlacementKeyPurpose.Fingerprint => "Ignixa.Federation/fingerprint/v1"u8.ToArray(),
            PlacementKeyPurpose.LedgerLookup => "Ignixa.Federation/ledgerLookup/v1"u8.ToArray(),
            PlacementKeyPurpose.IdempotencyKey => "Ignixa.Federation/idempotencyKey/v1"u8.ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
        };
        byte[] frame = lockClass is null
            ? PlacementFraming.Frame(domain, _keyId, input.ToArray())
            : PlacementFraming.Frame(domain, _keyId, lockClass, input.ToArray());
        return Convert.ToHexStringLower(HMACSHA256.HashData(_key, frame));
    }
}
