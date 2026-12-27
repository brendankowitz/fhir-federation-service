using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The sealed <c>permitCommitment</c> of a Dispatched ledger record: a versioned SHA-256 over the whole
/// <see cref="PermitBinding"/> and the holder's private nonce, never the nonce itself.
/// </summary>
/// <remarks>
/// <para>
/// Only the unit issues one, at authorization, with a fresh 32-byte nonce that stays in the live holder's memory.
/// <see cref="Parse"/> rebuilds a persisted commitment from its <c>permitCommitmentVersion</c> and digest; it grants
/// nothing, because only the holder's nonce verifies against it.
/// </para>
/// <para>
/// Version 2 hashes one length-prefixed frame (<see cref="PlacementFraming"/>), in this order: the UTF-8 domain
/// <c>Ignixa.Federation/permitCommitment/v2</c>; the activation, admission, permit and dispatch IDs of
/// <see cref="PermitBinding.Scope"/>, each as 16 network-order bytes; the UTF-8 shard alias; the epoch value as a
/// big-endian <c>int64</c>; the incarnation as 16 network-order bytes; the lineage token as 16 network-order bytes
/// and its generation as a big-endian <c>int64</c>; the 32 raw bytes of the frozen dispatch digest; and the nonce.
/// Every field changes the digest, and the framing keeps any two field sequences distinct.
/// </para>
/// <para>Instances are immutable and compare by version and digest.</para>
/// </remarks>
public sealed class PermitCommitment : IEquatable<PermitCommitment>
{
    /// <summary>The holder nonce length in bytes.</summary>
    internal const int NonceSize = 32;

    private PermitCommitment(PermitCommitmentVersion version, string digest)
    {
        Version = version;
        Digest = digest;
    }

    /// <summary>Gets the commitment version, persisted as <c>permitCommitmentVersion</c>; always <see cref="PermitCommitmentVersion.V2"/>.</summary>
    public PermitCommitmentVersion Version { get; }

    /// <summary>Gets the 64-character lowercase hex digest.</summary>
    public string Digest { get; }

    /// <summary>Rebuilds a persisted commitment from its version and digest.</summary>
    /// <param name="version">The persisted <c>permitCommitmentVersion</c>; only 2 is valid.</param>
    /// <param name="digest">The persisted digest.</param>
    /// <returns>The commitment.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is not 2.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="digest"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="digest"/> is not 64 lowercase hex characters.</exception>
    public static PermitCommitment Parse(byte version, string digest) =>
        version == (byte)PermitCommitmentVersion.V2
            ? new PermitCommitment(PermitCommitmentVersion.V2, EvidenceGuard.Sha256Hex(digest, nameof(digest)))
            : throw new ArgumentOutOfRangeException(nameof(version), version, "The only permit commitment version is 2.");

    /// <inheritdoc/>
    public bool Equals(PermitCommitment? other) =>
        other is not null && Version == other.Version && string.Equals(Digest, other.Digest, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PermitCommitment);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Version, StringComparer.Ordinal.GetHashCode(Digest));

    /// <summary>Issues the commitment for a fresh holder nonce under <paramref name="binding"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="nonce"/> is not 32 bytes.</exception>
    internal static PermitCommitment Create(byte[] nonce, PermitBinding binding)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(binding);
        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException("Expected the holder's 32-byte nonce.", nameof(nonce));
        }

        return new PermitCommitment(PermitCommitmentVersion.V2, Convert.ToHexStringLower(Hash(nonce, binding)));
    }

    /// <summary>
    /// Whether <paramref name="nonce"/> under exactly <paramref name="binding"/> yields this digest, compared in fixed
    /// time. A nonce of the wrong length never verifies.
    /// </summary>
    internal bool Verify(ReadOnlySpan<byte> nonce, PermitBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (nonce.Length != NonceSize)
        {
            return false;
        }

        byte[] copy = nonce.ToArray();
        try
        {
            return CryptographicOperations.FixedTimeEquals(Hash(copy, binding), Convert.FromHexString(Digest));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private static byte[] Hash(byte[] nonce, PermitBinding binding)
    {
        DispatchScope scope = binding.Scope;
        byte[] frame = PlacementFraming.Frame(
            "Ignixa.Federation/permitCommitment/v2"u8.ToArray(),
            scope.ActivationId.ToByteArray(bigEndian: true),
            scope.AdmissionId.ToByteArray(bigEndian: true),
            scope.PermitId.ToByteArray(bigEndian: true),
            scope.DispatchId.ToByteArray(bigEndian: true),
            Encoding.UTF8.GetBytes(binding.Shard.Value),
            BigEndian(binding.Epoch.Value),
            binding.Incarnation.Value.ToByteArray(bigEndian: true),
            binding.Lineage.LineageToken.ToByteArray(bigEndian: true),
            BigEndian(binding.Lineage.Generation),
            Convert.FromHexString(binding.FrozenDispatchDigest),
            nonce);
        try
        {
            return SHA256.HashData(frame);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    private static byte[] BigEndian(long value)
    {
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }
}
