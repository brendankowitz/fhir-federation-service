namespace Ignixa.Federation.Core.Ledger;

/// <summary>Sealed replay facts as stored: the key version they were sealed under and the opaque sealed bytes.</summary>
public sealed class ReplayFactsEnvelope
{
    private readonly byte[] _ciphertext;

    /// <param name="keyVersion">The positive key version.</param>
    /// <param name="ciphertext">The nonempty sealed bytes; copied.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="keyVersion"/> is not positive.</exception>
    /// <exception cref="ArgumentException"><paramref name="ciphertext"/> is empty.</exception>
    public ReplayFactsEnvelope(int keyVersion, ReadOnlySpan<byte> ciphertext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyVersion);
        if (ciphertext.IsEmpty)
        {
            throw new ArgumentException("Must not be empty.", nameof(ciphertext));
        }

        KeyVersion = keyVersion;
        _ciphertext = ciphertext.ToArray();
    }

    /// <summary>Gets the key version the facts were sealed under.</summary>
    public int KeyVersion { get; }

    /// <summary>Gets the sealed bytes.</summary>
    public ReadOnlyMemory<byte> Ciphertext => _ciphertext;
}
