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

    /// <summary>
    /// Gets or sets what is called as a read of the ring lists its files (with <see langword="null"/>) and after each file
    /// it has read. Production sets none; tests make it wait, to stand in for a share that hangs part-way through a read.
    /// </summary>
    internal Action<FileInfo?>? Reading { get; set; }

    /// <summary>
    /// Gets or sets what is called just before the ring lock is released (its file closed). Production sets none; tests make
    /// it wait, to stand in for a share whose close hangs.
    /// </summary>
    internal Action? Releasing { get; set; }

    /// <summary>
    /// Gets or sets what is called as a scan of the ring's keys for exposure starts (Linux). Production sets none; tests make
    /// it wait, to stand in for a share that hangs.
    /// </summary>
    internal Action? Scanning { get; set; }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Whatever goes wrong, what was already read must be kept for refusing its revocations; none may be lost to an unexpected exception type.")]
    public override IReadOnlyCollection<XElement> GetAllElements()
    {
        RequireProvisioned();

        // Any file that can't be read fails the whole read, as in the framework: it may hold a revocation. Every other file
        // is still read first. A read made for the key ring cycle also puts each element into its sink as soon as it is
        // read, so the cycle refuses every revocation the read found even if it fails, or hangs, part-way.
        RingReadSink? sink = t_sink;
        sink?.Begin();
        var elements = new List<XElement>();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        try
        {
            Reading?.Invoke(null);
            foreach (FileInfo file in Directory.EnumerateFiles("*.xml", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    XElement element;
                    using (FileStream stream = file.OpenRead())
                    {
                        element = XElement.Load(stream);
                    }

                    elements.Add(element);
                    sink?.Add(element);
                    Reading?.Invoke(file);
                }
                catch (Exception ex)
                {
                    failed ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }
        }
        catch (Exception ex)
        {
            // The listing itself: nothing more can be read.
            failed ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }

        if (failed is null)
        {
            sink?.Whole();
        }

        failed?.Throw();
        return elements.AsReadOnly();
    }

    // The sink of the read the calling thread is making for the key ring cycle: set by ReadKeys around Data Protection's
    // GetAllKeys, which reads the ring synchronously on the caller's thread. Touched by that thread only.
    [ThreadStatic]
    private static RingReadSink? t_sink;

    /// <summary>
    /// Reads every key through Data Protection, as the key ring cycle's ring read, putting each element read into
    /// <paramref name="sink"/> as soon as it is read. Runs on the ring call's own thread and touches nothing else.
    /// </summary>
    /// <param name="keys">The key manager over this ring.</param>
    /// <param name="sink">The read's sink, owned by the call.</param>
    /// <returns>The keys.</returns>
    public static IReadOnlyCollection<IKey> ReadKeys(IKeyManager keys, RingReadSink sink)
    {
        t_sink = sink;
        try
        {
            return keys.GetAllKeys();
        }
        finally
        {
            t_sink = null;
        }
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

    /// <summary>
    /// Judges one file by the ring's rules, on the file alone wherever it sits: a symbolic link could live anywhere with any
    /// permissions and the gateway never writes one; otherwise, on Linux, who besides the owner may read it.
    /// </summary>
    /// <param name="file">A fresh <see cref="FileInfo"/>, so a mode changed since an earlier look is seen.</param>
    /// <returns>The widest exposure found.</returns>
    public static FileExposure ExposureOf(FileInfo file)
    {
        if (file.LinkTarget is not null)
        {
            return FileExposure.Link;
        }

        if (OperatingSystem.IsWindows())
        {
            return FileExposure.None;
        }

        UnixFileMode mode = file.UnixFileMode;
        return (mode & UnixFileMode.OtherRead) != 0 ? FileExposure.Others
            : (mode & UnixFileMode.GroupRead) != 0 ? FileExposure.Group
            : FileExposure.None;
    }

    private void RequireProvisioned()
    {
        if (!IsProvisioned)
        {
            throw new IOException(NotProvisioned);
        }
    }

    /// <summary>Parses one revocation element into the revoke-all dates or the keys revoked one by one.</summary>
    /// <exception cref="FormatException">The revocation is malformed.</exception>
    internal static void Parse(XElement revocation, List<DateTimeOffset> all, HashSet<Guid> keys)
    {
        string id = (string?)revocation.Elements().FirstOrDefault(k => k.Name.LocalName == "key")?.Attribute("id")
            ?? throw new FormatException("A revocation names no key.");
        if (id == "*")
        {
            all.Add(System.Xml.XmlConvert.ToDateTimeOffset(
                (string?)revocation.Elements().FirstOrDefault(d => d.Name.LocalName == "revocationDate") ?? throw new FormatException("A revoke-all has no date.")));
        }
        else
        {
            keys.Add(Guid.Parse(id));
        }
    }
}

/// <summary>
/// What one read of the ring for the key ring cycle has read so far. Owned by that read's call: the read puts a copy of
/// each element here as soon as it has read it, so a read that fails or hangs part-way still shows the cycle every
/// revocation it found. Only revocations are ever taken from a read that didn't return in time; its keys and their dates
/// are not used. Thread-safe: the read adds on its thread while the cycle takes snapshots on its own.
/// </summary>
internal sealed class RingReadSink
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<XElement> _found = new();
    private List<XElement> _pass = [];
    private XElement[]? _whole;

    /// <summary>
    /// Gets the revoke-alls this read showed dated beyond the clock skew window when the cycle first took them in: kept
    /// transient each time the read is taken in again. The cycle's thread only.
    /// </summary>
    public HashSet<DateTimeOffset> BeyondTheClockWhenFirstSeen { get; } = [];

    /// <summary>Starts one pass over the ring's files (the read's thread).</summary>
    public void Begin() => _pass = [];

    /// <summary>Keeps a copy of an element just read (the read's thread); a copy, so the cycle never shares Data Protection's.</summary>
    public void Add(XElement element)
    {
        var copy = new XElement(element);
        _pass.Add(copy);
        _found.Enqueue(copy);
    }

    /// <summary>Marks the pass just ended as a read of every file (the read's thread).</summary>
    public void Whole() => Volatile.Write(ref _whole, [.. _pass]);

    /// <summary>
    /// Every revocation this read has found so far, whether or not it read the whole ring, skipping any that can't be
    /// parsed. For refusing what a read found when it failed, hung, or returned too late to be used.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Whatever goes wrong, what was already read must be kept for refusing its revocations; none may be lost to an unexpected exception type.")]
    public RingRevocations Found()
    {
        var all = new List<DateTimeOffset>();
        var keys = new HashSet<Guid>();
        foreach (XElement revocation in _found.ToArray().Where(e => e.Name.LocalName == "revocation"))
        {
            try
            {
                ContinuationKeyRingRepository.Parse(revocation, all, keys);
            }
            catch (Exception)
            {
                // That one can't be parsed (malformed, or a date out of range); the others still count.
            }
        }

        return new RingRevocations(all, keys);
    }

    /// <summary>
    /// The ring's revocation elements, which <see cref="IKey"/> doesn't tell apart (the dates of its revoke-alls, Data
    /// Protection's <c>RevokeAllKeys</c>: a <c>revocation</c> naming key <c>*</c>, which revokes every key created before
    /// it; and the keys revoked one by one), as the read that returned the keys saw them. Read by the cycle once the call
    /// has returned.
    /// </summary>
    /// <returns><see langword="null"/> when the read didn't read every file.</returns>
    /// <exception cref="FormatException">A revocation is malformed.</exception>
    public RingRevocations? OfTheWholeRead()
    {
        if (Volatile.Read(ref _whole) is not { } whole)
        {
            return null;
        }

        var all = new List<DateTimeOffset>();
        var keys = new HashSet<Guid>();
        foreach (XElement revocation in whole.Where(e => e.Name.LocalName == "revocation"))
        {
            ContinuationKeyRingRepository.Parse(revocation, all, keys);
        }

        return new RingRevocations(all, keys);
    }
}

/// <summary>The ring's revocation elements.</summary>
/// <param name="RevokeAll">The date of each revoke-all; each revokes every key created strictly before it.</param>
/// <param name="Keys">The keys revoked one by one.</param>
internal sealed record RingRevocations(IReadOnlyList<DateTimeOffset> RevokeAll, IReadOnlySet<Guid> Keys);

/// <summary>Who besides its owner can reach a file in the ring or the revocation record (Linux modes; links everywhere).</summary>
internal enum FileExposure
{
    /// <summary>Owner-only, or on Windows, a real file.</summary>
    None,

    /// <summary>The group may read it.</summary>
    Group,

    /// <summary>Other users may read it.</summary>
    Others,

    /// <summary>It is a symbolic link.</summary>
    Link,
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
    /// Replaces the revoked key ids with those a check has just established from a full read of the ring (and of the
    /// revocation record, when there is one). Only such a check calls this, so an outage never shrinks the set.
    /// </summary>
    /// <param name="revoked">Every key id the check found revoked.</param>
    public void ObserveRevocations(IEnumerable<Guid> revoked) =>
        Volatile.Write(ref _revoked, revoked.ToFrozenSet());

    private bool IsRevoked(ReadOnlySpan<byte> payload) =>
        KeyId(payload) is { } id && Volatile.Read(ref _revoked).Contains(id);

    /// <inheritdoc />
    public IDataProtector CreateProtector(string purpose) => new GatedProtector(Inner.CreateProtector(purpose), this);

    private sealed class GatedProtector(IDataProtector inner, ContinuationKeyGate gate) : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => new GatedProtector(inner.CreateProtector(purpose), gate);

        // The serving provider issuing under a revoked key, or a closed gate, is retryable: a successor or a usable ring
        // comes back. Neither ever issues a link.
        public byte[] Protect(byte[] plaintext)
        {
            byte[] protectedData = gate.Usable ? inner.Protect(plaintext) : throw new ContinuationKeysUnavailableException();
            return gate.IsRevoked(protectedData) ? throw new ContinuationKeysUnavailableException() : protectedData;
        }

        // A link under a revoked key is refused for good (400), whatever the gate's state; any other link while the gate is
        // closed may still be good, so it is retryable (503). A payload without a readable header goes to the framework,
        // which refuses it.
        public byte[] Unprotect(byte[] protectedData) =>
            gate.IsRevoked(protectedData) ? throw new CryptographicException("The continuation key has been revoked.")
            : !gate.Usable ? throw new ContinuationKeysUnavailableException()
            : inner.Unprotect(protectedData);
    }

    private sealed record Published(KeyRingState State, DateTimeOffset? GateUntil);
}
