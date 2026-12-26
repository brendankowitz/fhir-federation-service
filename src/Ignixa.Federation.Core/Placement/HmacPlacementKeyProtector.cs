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
/// <c>Ignixa.Federation/lockId/v1</c>. The class byte is present for lock identifiers only. For lock, record key and
/// ledger lookup identifiers the input is the <see cref="PlacementFrame"/> bytes; each method refuses a frame of the
/// wrong kind. The instance is immutable and thread-safe.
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
    public PlacementLockKey ProtectLock(PlacementLockClass lockClass, PlacementFrame frame)
    {
        PlacementFrameKind locked = lockClass switch
        {
            PlacementLockClass.Ledger => PlacementFrameKind.Ledger,
            PlacementLockClass.Placement => PlacementFrameKind.PlacementKey,
            PlacementLockClass.Identity => PlacementFrameKind.ExactIdentity,
            PlacementLockClass.EvidenceHead => PlacementFrameKind.Chain,
            _ => throw new ArgumentOutOfRangeException(nameof(lockClass)),
        };

        string keyed = Protect(PlacementKeyPurpose.LockId, [(byte)lockClass], Require(frame, locked, nameof(frame)), nameof(frame));
        return new PlacementLockKey(lockClass, keyed, KeyId);
    }

    /// <inheritdoc/>
    public string ProtectRecordKey(PlacementFrame chainFrame) =>
        Protect(PlacementKeyPurpose.RecordId, null, Require(chainFrame, PlacementFrameKind.Chain, nameof(chainFrame)), nameof(chainFrame));

    /// <inheritdoc/>
    public string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest) =>
        Protect(PlacementKeyPurpose.Fingerprint, null, canonicalRequest, nameof(canonicalRequest));

    /// <inheritdoc/>
    public string ProtectLedgerLookup(PlacementFrame ledgerFrame) =>
        Protect(PlacementKeyPurpose.LedgerLookup, null, Require(ledgerFrame, PlacementFrameKind.Ledger, nameof(ledgerFrame)), nameof(ledgerFrame));

    /// <inheritdoc/>
    public string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey) =>
        Protect(PlacementKeyPurpose.IdempotencyKey, null, idempotencyKey, nameof(idempotencyKey));

    private static ReadOnlySpan<byte> Require(PlacementFrame frame, PlacementFrameKind kind, string name)
    {
        ArgumentNullException.ThrowIfNull(frame, name);
        return frame.Kind == kind
            ? frame.Bytes
            : throw new ArgumentException($"Needs a {kind} frame, not {frame.Kind}.", name);
    }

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
