using System.Security.Cryptography;
using Ignixa.Federation.Core.Ledger;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// TEST ONLY. AES-256-GCM over fixed, in-memory test keys, one per key version. It proves the
/// <see cref="IReplayFactProtector"/> contract (authenticated, bound to the associated data and the key version); it is
/// not key custody and must never be registered by a host. The sealed form is nonce (12 bytes), ciphertext, tag (16 bytes).
/// </summary>
internal sealed class TestReplayFactProtector : IReplayFactProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly Dictionary<int, byte[]> _keys;

    /// <param name="currentKeyVersion">The version new facts are sealed under.</param>
    /// <param name="versions">The other versions this protector holds keys for; each key is derived from its version.</param>
    public TestReplayFactProtector(int currentKeyVersion = 1, params int[] versions)
    {
        CurrentKeyVersion = currentKeyVersion;
        _keys = versions.Append(currentKeyVersion).Distinct().ToDictionary(version => version, TestKey);
    }

    public int CurrentKeyVersion { get; }

    public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        byte[] key = Key(keyVersion);
        byte[] sealedFacts = new byte[NonceSize + plaintext.Length + TagSize];
        Span<byte> nonce = sealedFacts.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, sealedFacts.AsSpan(NonceSize, plaintext.Length), sealedFacts.AsSpan(NonceSize + plaintext.Length), associatedData);
        return sealedFacts;
    }

    public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
    {
        byte[] key = Key(keyVersion);
        if (sealedFacts.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The sealed replay facts are too short.");
        }

        byte[] plaintext = new byte[sealedFacts.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(
            sealedFacts[..NonceSize],
            sealedFacts.Slice(NonceSize, plaintext.Length),
            sealedFacts[^TagSize..],
            plaintext,
            associatedData);
        return plaintext;
    }

    private static byte[] TestKey(int version) =>
        SHA256.HashData([.. BitConverter.GetBytes(version), .. "replay-facts-test-key"u8.ToArray()]);

    private byte[] Key(int keyVersion) =>
        _keys.TryGetValue(keyVersion, out byte[]? key) ? key : throw new CryptographicException("Unknown replay fact key version.");
}
