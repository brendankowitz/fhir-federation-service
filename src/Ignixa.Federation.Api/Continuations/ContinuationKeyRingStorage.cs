using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The shared ring's directory (design §7.4.1). It reads and writes only once the operator's provisioning marker
/// (<see cref="MarkerFileName"/>) is present, so a share that isn't mounted, leaving an empty but writable mountpoint,
/// never becomes a private ring. It never creates the directory, and writes each element owner-only (0600 on Linux)
/// whatever the process umask, publishing it under its final name in one step.
/// </summary>
internal sealed class ContinuationKeyRingRepository(DirectoryInfo directory, ILoggerFactory loggers) : FileSystemXmlRepository(directory, loggers)
{
    /// <summary>The file the operator creates once on the shared storage; its contents are not read.</summary>
    public const string MarkerFileName = "ignixa-keyring.id";

    /// <summary>Why the ring can't be used; it names the setting, not the path.</summary>
    public const string NotProvisioned =
        $"The continuation key ring isn't provisioned: {ContinuationKeyRingSettings.SectionName}:Path has no {MarkerFileName} marker. Mount the shared storage, or create the marker there once.";

    /// <summary>Gets a value indicating whether the operator's marker is present.</summary>
    public bool IsProvisioned => File.Exists(System.IO.Path.Combine(Directory.FullName, MarkerFileName));

    /// <inheritdoc />
    public override IReadOnlyCollection<XElement> GetAllElements()
    {
        RequireProvisioned();

        // Any file that can't be read fails the whole read, as in the framework: it may hold a revocation.
        var elements = new List<XElement>();
        foreach (FileInfo file in Directory.EnumerateFiles("*.xml", SearchOption.TopDirectoryOnly))
        {
            using FileStream stream = file.OpenRead();
            elements.Add(XElement.Load(stream));
        }

        return elements.AsReadOnly();
    }

    /// <inheritdoc />
    public override void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        RequireProvisioned();
        string name = !string.IsNullOrEmpty(friendlyName) && friendlyName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? friendlyName
            : Guid.NewGuid().ToString();
        string temporary = System.IO.Path.Combine(Directory.FullName, $"{Guid.NewGuid():N}.tmp");
        string final = System.IO.Path.Combine(Directory.FullName, name + ".xml");
        try
        {
            using (FileStream stream = CreateOwnerOnly(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                element.Save(stream);
            }

            // A complete file appears under its final name at once, so a peer never reads a partial key.
            File.Move(temporary, final);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Opens or creates a file in the ring, owner-only when it is created.</summary>
    public static FileStream CreateOwnerOnly(string path, FileMode mode, FileAccess access, FileShare share)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    private void RequireProvisioned()
    {
        if (!IsProvisioned)
        {
            throw new IOException(NotProvisioned);
        }
    }
}

/// <summary>Data Protection's key manager, with a cache expiration the key ring cycle can trigger.</summary>
internal sealed class RefreshableKeyManager(IKeyManager inner) : IKeyManager, IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource _expire = new();
    private CancellationToken _followed;
    private CancellationTokenRegistration _following;
    private bool _disposed;

    /// <summary>Makes Data Protection read the ring again on its next use.</summary>
    public void ExpireCachedRing()
    {
        CancellationTokenSource expired;
        lock (_gate)
        {
            // A callback that was already waiting when the host disposed this has nothing left to expire.
            if (_disposed)
            {
                return;
            }

            expired = _expire;
            _expire = new CancellationTokenSource();
        }

        expired.Cancel();
        expired.Dispose();
    }

    /// <inheritdoc />
    public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate) => inner.CreateNewKey(activationDate, expirationDate);

    /// <inheritdoc />
    public IReadOnlyCollection<IKey> GetAllKeys() => inner.GetAllKeys();

    /// <inheritdoc />
    public CancellationToken GetCacheExpirationToken()
    {
        // The framework's own expiration (a key created or revoked through this process) expires the ring too.
        CancellationToken framework = inner.GetCacheExpirationToken();
        lock (_gate)
        {
            if (framework != _followed)
            {
                // Unregister doesn't wait for a running callback, which takes this lock; Dispose would deadlock.
                _following.Unregister();
                _followed = framework;
                _following = framework.Register(static state => ((RefreshableKeyManager)state!).ExpireCachedRing(), this);
            }

            return _expire.Token;
        }
    }

    /// <inheritdoc />
    public void RevokeKey(Guid keyId, string? reason = null) => inner.RevokeKey(keyId, reason);

    /// <inheritdoc />
    public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) => inner.RevokeAllKeys(revocationDate, reason);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _following.Unregister();
            _expire.Dispose();
        }
    }
}

/// <summary>
/// Data Protection for continuations, refused while the key ring cycle's latest assessment found no usable key, and for
/// any payload under a key the cycle last read as revoked. A failed framework refresh can bring back a ring cached before
/// a revocation for minutes at a time, so both are decided here rather than by the framework's cache.
/// </summary>
internal sealed class ContinuationKeyGate(IDataProtectionProvider inner) : IDataProtectionProvider
{
    // Data Protection's payload header: a 4-byte magic value, big-endian, then the 16-byte key id.
    private const uint PayloadMagic = 0x09F0C9F0;
    private const int HeaderLength = 20;

    // The shared ring's latest state and the gate's deadline decided from it, replaced together as one reference, so
    // readiness and the gate always read the same decision.
    private Published _published = new(KeyRingState.Initial, null);

    // The ids the cycle's latest successful read of the ring found revoked; replaced whole, never edited.
    private FrozenSet<Guid> _revoked = FrozenSet<Guid>.Empty;

    /// <summary>Gets the framework's provider, which the cycle's own probe uses.</summary>
    public IDataProtectionProvider Inner { get; } = inner;

    /// <summary>Gets the shared ring's latest state, which readiness decides from.</summary>
    public KeyRingState State => Volatile.Read(ref _published).State;

    /// <summary>
    /// Gets when the gate stops protecting and redeeming links, or <see langword="null"/> when it is closed: decided from
    /// <see cref="State"/> by <see cref="ContinuationKeyRingReadiness.Decide"/>.
    /// </summary>
    public DateTimeOffset? UsableUntil => Volatile.Read(ref _published).GateUntil;

    /// <summary>Gets a value indicating whether links may be protected and redeemed now.</summary>
    public bool Usable => UsableUntil > DateTimeOffset.UtcNow;

    /// <summary>Publishes the shared ring's new state; the gate's deadline follows from it in the same write.</summary>
    /// <param name="state">What the key ring cycle now knows.</param>
    public void Publish(KeyRingState state) =>
        Volatile.Write(ref _published, new Published(state, ContinuationKeyRingReadiness.Decide(state, DateTimeOffset.UtcNow).GateUntil));

    /// <summary>
    /// The key id a Data Protection payload names in its header, or <see langword="null"/> when it has no readable header.
    /// </summary>
    /// <param name="payload">A protected payload.</param>
    /// <returns>The key id, or <see langword="null"/>.</returns>
    public static Guid? KeyId(ReadOnlySpan<byte> payload) =>
        payload.Length >= HeaderLength && BinaryPrimitives.ReadUInt32BigEndian(payload) == PayloadMagic
            ? new Guid(payload.Slice(4, 16))
            : null;

    /// <summary>
    /// Replaces the revoked key ids with those of a ring the cycle has just read in full. Only a successful read calls this,
    /// so an outage never shrinks the set.
    /// </summary>
    /// <param name="all">Every key the read found.</param>
    public void ObserveRevocations(IEnumerable<IKey> all) =>
        Volatile.Write(ref _revoked, all.Where(k => k.IsRevoked).Select(k => k.KeyId).ToFrozenSet());

    private bool IsRevoked(ReadOnlySpan<byte> payload) =>
        KeyId(payload) is { } id && Volatile.Read(ref _revoked).Contains(id);

    /// <inheritdoc />
    public IDataProtector CreateProtector(string purpose) => new GatedProtector(Inner.CreateProtector(purpose), this);

    private sealed class GatedProtector(IDataProtector inner, ContinuationKeyGate gate) : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => new GatedProtector(inner.CreateProtector(purpose), gate);

        public byte[] Protect(byte[] plaintext)
        {
            byte[] protectedData = gate.Usable ? inner.Protect(plaintext) : throw new InvalidOperationException("The continuation key ring has no usable key.");
            return gate.IsRevoked(protectedData)
                ? throw new InvalidOperationException("Data Protection protected with a revoked continuation key.")
                : protectedData;
        }

        // A payload without a readable header goes to the framework, which refuses it.
        public byte[] Unprotect(byte[] protectedData) =>
            !gate.Usable ? throw new CryptographicException("The continuation key ring has no usable key.")
            : gate.IsRevoked(protectedData) ? throw new CryptographicException("The continuation key has been revoked.")
            : inner.Unprotect(protectedData);
    }

    private sealed record Published(KeyRingState State, DateTimeOffset? GateUntil);
}
