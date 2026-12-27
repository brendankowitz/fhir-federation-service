using System.Security.Cryptography;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// One request's counted budget of replay-fact encryptions under one key version, taken by
/// <see cref="ReplayFactSealing.TakeAsync"/> before the request's unit runs. Its <see cref="Protector"/> seals only within
/// it. Dispose it when the request ends: the whole allotment returns to memory only if no encryption ever started from it;
/// otherwise every remaining count stays used.
/// </summary>
/// <remarks>
/// Thread-safe. An encryption counts as started before the inner protector is called, so a seal that then fails still
/// keeps the allotment from returning: its nonce may have been drawn.
/// </remarks>
public sealed class EncryptionAllotment : IDisposable
{
    private readonly object _gate = new();
    private readonly ReplayFactSealing _owner;
    private readonly long _count;
    private long _remaining;
    private bool _started;
    private bool _disposed;

    internal EncryptionAllotment(ReplayFactSealing owner, IReplayFactProtector inner, int keyVersion, long count)
    {
        _owner = owner;
        _count = count;
        _remaining = count;
        KeyVersion = keyVersion;
        Protector = new CountedProtector(this, inner);
    }

    /// <summary>Determines whether <paramref name="sealing"/> issued this allotment, so its counts are from that sealer's counter and its protector.</summary>
    /// <param name="sealing">The sealer to compare.</param>
    /// <returns><see langword="true"/> when <paramref name="sealing"/> issued it.</returns>
    public bool IsIssuedBy(ReplayFactSealing sealing) => ReferenceEquals(_owner, sealing);

    /// <summary>Gets the key version every encryption from this allotment is under.</summary>
    public int KeyVersion { get; }

    /// <summary>Gets the encryptions left.</summary>
    public long Remaining
    {
        get
        {
            lock (_gate)
            {
                return _remaining;
            }
        }
    }

    /// <summary>
    /// Gets the counted protector: its <see cref="IReplayFactProtector.CurrentKeyVersion"/> is <see cref="KeyVersion"/>, and
    /// it seals only under that version, only while counts remain and only until disposal; anything else throws
    /// <see cref="CryptographicException"/>. It never refills.
    /// </summary>
    public IReplayFactProtector Protector { get; }

    /// <summary>Ends the allotment, returning it to memory if no encryption started from it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_started)
            {
                return;
            }
        }

        _owner.Return(KeyVersion, _count);
    }

    // Takes one count for an encryption about to start under keyVersion.
    private void Spend(int keyVersion)
    {
        lock (_gate)
        {
            if (_disposed || keyVersion != KeyVersion || _remaining == 0)
            {
                throw new CryptographicException("The encryption allotment does not cover this encryption.");
            }

            _started = true;
            _remaining--;
        }
    }

    private sealed class CountedProtector(EncryptionAllotment allotment, IReplayFactProtector inner) : IReplayFactProtector
    {
        public int CurrentKeyVersion => allotment.KeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            allotment.Spend(keyVersion);
            return inner.Seal(keyVersion, plaintext, associatedData);
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) =>
            inner.Open(keyVersion, sealedFacts, associatedData);
    }
}
