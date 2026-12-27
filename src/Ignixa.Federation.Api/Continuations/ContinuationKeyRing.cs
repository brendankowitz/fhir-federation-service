using System.Security.Cryptography.X509Certificates;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The continuation key ring (design §7.4.1). In <see cref="ContinuationKeyRingMode.Shared"/> mode Data Protection's own
/// key generation is off and this service creates every key, first or successor, only while it holds the OS lock on
/// <see cref="LockFileName"/> in a provisioned ring directory, so replicas starting together can't each create a key and
/// then refuse each other's links for up to a day. Readiness reads the last cycle's result, and the time the loaded key
/// stays usable, without touching the ring.
/// </summary>
internal sealed partial class ContinuationKeyRing : BackgroundService, IHealthCheck
{
    public const string HealthCheckName = "continuation-keys";

    /// <summary>The lock file in the ring directory; Data Protection reads only <c>*.xml</c>, so it never mistakes it for a key.</summary>
    public const string LockFileName = "ignixa-keyring.lock";

    /// <summary>The application discriminator; instances that share a key ring and this name redeem each other's tokens.</summary>
    public const string ApplicationName = "Ignixa.Federation";

    /// <summary>Consecutive cycles a successor may wait for the lock before readiness reports it; one is ordinary contention.</summary>
    public const int SuccessorLockMissesReported = 3;

    // Data Protection's internal constants: a replica refreshes its cached ring at least daily, and a successor must reach
    // every replica 2 days before it activates. Its resolver accepts a key activating up to 5 minutes in the future.
    private static readonly TimeSpan SuccessorLead = TimeSpan.FromDays(1) + TimeSpan.FromDays(2);
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>How long startup waits for the permission check before leaving it to the cycle.</summary>
    private static readonly TimeSpan StartupCheckLimit = TimeSpan.FromSeconds(10);

    // How often a cycle re-probes while it waits for Data Protection's background refresh to load the current key.
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(100);

    private const string ProbePurpose = "Ignixa.Federation.KeyRing.Probe";
    private const string ExposedKeyMessage =
        "A continuation key file is a symbolic link, or a plaintext key is readable by other users; keep real key files in the ring directory and restrict them to the gateway's user.";

    private readonly ContinuationKeyRingSettings _settings;
    private readonly IServiceProvider _services;
    private readonly ContinuationKeyRingTiming _timing;
    private readonly ILogger<ContinuationKeyRing> _logger;
    private Snapshot _snapshot = new(HealthCheckResult.Unhealthy("The continuation key ring hasn't been checked yet."), null);

    // Owned by the cycle, which runs one pass at a time.
    private string? _seenKeys;
    private int _successorLockMisses;
    private bool _lagging;
    private CancellationToken _stopping;

    private ContinuationKeyRing(
        ContinuationKeyRingSettings settings, IServiceProvider services, ContinuationKeyRingTiming timing, ILogger<ContinuationKeyRing> logger)
    {
        _settings = settings;
        _services = services;
        _timing = timing;
        _logger = logger;
    }

    private ProviderRegistration? Registration { get; init; }

    /// <summary>Registers Data Protection and the ring chosen by <c>Federation:KeyRing</c>.</summary>
    /// <exception cref="InvalidOperationException">The settings are invalid or a certificate is unusable.</exception>
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        ContinuationKeyRingSettings settings = ContinuationKeyRingSettings.Read(configuration);

        // AddDataProtection keeps a provider registered before it, so one registered earlier is only visible now. The
        // framework's own registration (authentication adds it too) is a factory from Data Protection itself.
        bool providerBefore = services.Any(d => d.ServiceType == typeof(IDataProtectionProvider)
            && d.ImplementationFactory?.Method.DeclaringType?.Assembly != typeof(KeyManagementOptions).Assembly);
        IDataProtectionBuilder dataProtection = services.AddDataProtection().SetApplicationName(ApplicationName);
        if (settings.Mode == ContinuationKeyRingMode.Ephemeral)
        {
            dataProtection.UseEphemeralDataProtectionProvider();
        }
        else if (settings.Mode == ContinuationKeyRingMode.Shared)
        {
            services.AddSingleton(sp =>
            {
                ILoggerFactory loggers = sp.GetRequiredService<ILoggerFactory>();
                return new SharedRing(
                    new ContinuationKeyRingRepository(settings.Directory!, loggers),
                    settings.Certificate is { } certificate ? new CertificateXmlEncryptor(certificate, loggers) : null);
            });
            services.AddOptions<KeyManagementOptions>().Configure<SharedRing>((options, ring) =>
            {
                ring.Replaced |= options.XmlRepository is not null || options.XmlEncryptor is not null;
                options.XmlRepository = ring.Repository;
                options.XmlEncryptor = ring.Encryptor;
                options.AutoGenerateKeys = false;
            });
            if (settings.Certificate is not null)
            {
                dataProtection.UnprotectKeysWithAnyCertificate([.. settings.DecryptionCertificates]);
            }

            // Data Protection loads and caches its ring at startup, before the first locked key may exist, and keeps a
            // ring without a peer's key for up to a day. The cycle expires that cache whenever it sees the keys change.
            ServiceDescriptor manager = services.Last(d => d.ServiceType == typeof(IKeyManager));
            services.Remove(manager);
            services.AddSingleton(sp => new RefreshableKeyManager(manager.ImplementationInstance as IKeyManager
                ?? manager.ImplementationFactory?.Invoke(sp) as IKeyManager
                ?? (IKeyManager)ActivatorUtilities.CreateInstance(sp, manager.ImplementationType!)));
            services.AddSingleton<IKeyManager>(sp => sp.GetRequiredService<RefreshableKeyManager>());

            // Data Protection's own hosted loader reads the ring synchronously while the host starts, so a hung share would
            // block startup and the health endpoints with it. The cycle loads the ring off the start path instead.
            foreach (ServiceDescriptor loader in services.Where(IsFrameworkLoader).ToList())
            {
                services.Remove(loader);
            }

            // Continuations see the framework's provider through the gate, closed until the cycle has loaded a usable key.
            ServiceDescriptor provider = services.Last(d => d.ServiceType == typeof(IDataProtectionProvider));
            services.Remove(provider);
            services.AddSingleton(sp => new ContinuationKeyGate(provider.ImplementationInstance as IDataProtectionProvider
                ?? provider.ImplementationFactory?.Invoke(sp) as IDataProtectionProvider
                ?? (IDataProtectionProvider)ActivatorUtilities.CreateInstance(sp, provider.ImplementationType!)));
            services.AddSingleton<IDataProtectionProvider>(sp => sp.GetRequiredService<ContinuationKeyGate>());
        }

        // The provider registration this host expects; an earlier or later one means the host supplied its own.
        ServiceDescriptor expected = services.Last(d => d.ServiceType == typeof(IDataProtectionProvider));
        services.AddSingleton(ContinuationKeyRingTiming.Default);
        services.AddSingleton(sp => new ContinuationKeyRing(
            settings, sp, sp.GetRequiredService<ContinuationKeyRingTiming>(), sp.GetRequiredService<ILogger<ContinuationKeyRing>>())
        {
            Registration = new ProviderRegistration(services, expected, providerBefore),
        });
        services.AddHostedService(sp => sp.GetRequiredService<ContinuationKeyRing>());
        services.AddHealthChecks().AddCheck<ContinuationKeyRing>(HealthCheckName, tags: ["ready"]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// No I/O: a cycle stuck on the share leaves the replica ready only while the key it last loaded stays usable.
    /// </remarks>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        Snapshot snapshot = Volatile.Read(ref _snapshot);
        return Task.FromResult(
            snapshot.Result.Status != HealthStatus.Unhealthy && snapshot.UsableUntil <= DateTimeOffset.UtcNow
                ? HealthCheckResult.Unhealthy("The loaded continuation key has expired and the ring hasn't been read since.")
                : snapshot.Result);
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        KeyManagementOptions options = _services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        bool hostSupplied = Registration!.HostSuppliedProvider || (_settings.Mode == ContinuationKeyRingMode.Shared
            ? _services.GetRequiredService<SharedRing>() is var ring
                && (ring.Replaced || !ReferenceEquals(options.XmlRepository, ring.Repository)
                    || !ReferenceEquals(options.XmlEncryptor, ring.Encryptor) || options.AutoGenerateKeys)
            : options.XmlRepository is not null || options.XmlEncryptor is not null);
        switch (_settings.Mode)
        {
            case ContinuationKeyRingMode.Unset when hostSupplied:
                Publish(HealthCheckResult.Healthy("The host supplies the continuation key ring."));
                break;
            case ContinuationKeyRingMode.Unset:
                LogUnconfigured(_logger);
                Publish(HealthCheckResult.Degraded(
                    $"No shared continuation key ring: set {ContinuationKeyRingSettings.SectionName}:Path, or Mode = Ephemeral for one replica."));
                break;
            case ContinuationKeyRingMode.Ephemeral when hostSupplied:
            case ContinuationKeyRingMode.Shared when hostSupplied:
                throw new InvalidOperationException(
                    $"{ContinuationKeyRingSettings.SectionName}: the host also configures Data Protection; use one or the other.");
            case ContinuationKeyRingMode.Ephemeral:
                LogEphemeral(_logger);
                Publish(HealthCheckResult.Healthy("Ephemeral continuation keys, acknowledged: links die with this process."));
                break;
            default:
                if (Registration.FrameworkLoaderRestored)
                {
                    LogLoaderRestored(_logger);
                }

                await RefuseExposedKeysAtStartupAsync(cancellationToken).ConfigureAwait(false);
                if (_settings.AllowUnencryptedKeys)
                {
                    LogUnencrypted(_logger);
                }

                foreach (X509Certificate2 certificate in _settings.DecryptionCertificates.Where(c => c.NotAfter.ToUniversalTime() < CertificateWarningAt))
                {
                    LogCertificateExpiring(_logger, certificate.Thumbprint, certificate.NotAfter.ToUniversalTime());
                }

                break;
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        if (_settings.Mode != ContinuationKeyRingMode.Shared)
        {
            return;
        }

        // Key decisions use the wall clock, as Data Protection does; a test clock registered for the host must not move them.
        while (!stoppingToken.IsCancellationRequested)
        {
            HealthCheckResult result;
            try
            {
                // Off the host's start path, and abandoned at shutdown: a share call can hang, and neither may wait on it.
                result = await Task.Run(Cycle, CancellationToken.None).WaitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Any failure, including a malformed element another writer left in the ring, must leave the host running
                // and retrying. The exception can name the share or describe key material; its type is enough.
                LogCycleFailed(_logger, ex.GetType().Name);
                // Data Protection still holds the ring it last loaded; while that ring's key is valid this replica keeps
                // serving, so a share outage must not take every replica out of readiness at once.
                result = UsableUntil() > DateTimeOffset.UtcNow
                    ? HealthCheckResult.Degraded("The continuation key ring can't be read; serving with the keys already loaded.")
                    : HealthCheckResult.Unhealthy("The continuation key ring can't be read or used.");
            }

            Publish(result);
            // Retry quickly while there's no usable key, or while the provider hasn't loaded the current one yet.
            bool soon = result.Status == HealthStatus.Unhealthy || Volatile.Read(ref _lagging);
            await Task.Delay(soon ? _timing.Retry : _timing.Check, stoppingToken).ConfigureAwait(false);
        }
    }

    private static DateTime CertificateWarningAt => DateTime.UtcNow + ContinuationKeyRingSettings.CertificateWarningLead;

    private string LockPath => System.IO.Path.Combine(_settings.Directory!.FullName, LockFileName);

    private void Publish(HealthCheckResult result) => Volatile.Write(ref _snapshot, new Snapshot(result, UsableUntil()));

    /// <summary>When the loaded key stops being usable, as the gate holds it, or <see langword="null"/> when there is none.</summary>
    private DateTimeOffset? UsableUntil() => _services.GetService<ContinuationKeyGate>()?.UsableUntil;

    /// <summary>
    /// The one place readiness and the gate learn that this replica holds no usable key: links are refused and the replica
    /// isn't ready until a clean scan and a key load call <see cref="KeyLoaded"/>.
    /// </summary>
    private void NoUsableKey() => _services.GetRequiredService<ContinuationKeyGate>().UsableUntil = null;

    /// <summary>The one place readiness and the gate learn that a clean scan loaded a key, usable until the given time.</summary>
    private void KeyLoaded(DateTimeOffset usableUntil) => _services.GetRequiredService<ContinuationKeyGate>().UsableUntil = usableUntil;

    /// <summary>One pass: create a needed key under the lock, load the ring, and report.</summary>
    private HealthCheckResult Cycle()
    {
        _lagging = false;
        ContinuationKeyRingRepository repository = _services.GetRequiredService<SharedRing>().Repository;
        if (!repository.IsProvisioned)
        {
            // An unmounted share leaves its mountpoint behind; nothing is written there. While the loaded key is valid the
            // replica serves on, as in any outage.
            return UsableUntil() > DateTimeOffset.UtcNow
                ? HealthCheckResult.Degraded($"{ContinuationKeyRingRepository.NotProvisioned} Serving with the keys already loaded.")
                : HealthCheckResult.Unhealthy(ContinuationKeyRingRepository.NotProvisioned);
        }

        // A filesystem error here is a failed cycle like any other. A key positively found exposed keeps the replica out
        // of readiness until the files are fixed.
        if (FindExposedKey() is { } exposed)
        {
            // A known-exposed key is not honoured: not usable again until a clean scan and a key load, so an outage path
            // can't restore readiness, nor the gate let links through, meanwhile.
            NoUsableKey();
            LogExposedKey(_logger, exposed);
            return HealthCheckResult.Unhealthy(ExposedKeyMessage);
        }

        IKeyManager keys = _services.GetRequiredService<IKeyManager>();
        IDefaultKeyResolver resolver = _services.GetRequiredService<IDefaultKeyResolver>();
        bool writable = CanWrite();

        Need need = Assess(keys, resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all);
        Observe(all);
        bool successorWaiting = false;
        if (need != Need.Nothing && clock is null && writable)
        {
            switch (TryCreateUnderLock(keys, resolver))
            {
                case Created.Busy when need == Need.First:
                    NoUsableKey();
                    return HealthCheckResult.Unhealthy("Waiting for another replica to create the first continuation key.");
                case Created.Busy:
                    successorWaiting = true;
                    break;
                case Created.Unwritable:
                    writable = false;
                    break;
            }

            need = Assess(keys, resolver, out current, out clock, out all);
            Observe(all);
        }

        _successorLockMisses = successorWaiting && need == Need.Successor ? _successorLockMisses + 1 : 0;
        if (need == Need.First)
        {
            NoUsableKey();
            return HealthCheckResult.Unhealthy(clock
                ?? (writable ? "The continuation key ring has no usable key." : "The continuation key ring has no usable key and can't be written."));
        }

        // The deadline comes only from a key the serving provider shows it holds: the key id its own probe payload carries.
        // A ring cached before the current default existed (a refresh stalled, failed or not yet run) still answers with
        // its old key, so expire it and look again; the resolver already prefers a successor within 5 minutes of its
        // activation, so a 60-second cycle meets it there before the old key ends. The framework refreshes an expired ring
        // in the background and serves the old one meanwhile, so wait briefly for it, here and off the request path.
        IDataProtector probe = _services.GetRequiredService<ContinuationKeyGate>().Inner.CreateProtector(ProbePurpose);
        IKey head = current!;
        bool Behind(Guid key) => key != head.KeyId && (all.FirstOrDefault(k => k.KeyId == key)?.ActivationDate ?? DateTimeOffset.MinValue) <= head.ActivationDate;
        Guid loaded = ProbeKeyId(probe);
        if (Behind(loaded))
        {
            _services.GetRequiredService<RefreshableKeyManager>().ExpireCachedRing();
            DateTimeOffset settleBy = DateTimeOffset.UtcNow + _timing.Settle;
            while (Behind(loaded = ProbeKeyId(probe)) && DateTimeOffset.UtcNow < settleBy && !_stopping.WaitHandle.WaitOne(SettlePoll))
            {
            }
        }

        _lagging = Behind(loaded);
        if (all.FirstOrDefault(k => k.KeyId == loaded) is not { IsRevoked: false } held || held.ExpirationDate <= DateTimeOffset.UtcNow)
        {
            // The provider serves a key that is gone, revoked or expired, whatever else the ring now holds: its links
            // must not be honoured, so close the gate until it loads a usable one.
            NoUsableKey();
            return HealthCheckResult.Unhealthy($"Data Protection still protects with key {loaded}, which is no longer usable; it hasn't loaded the current key {head.KeyId} yet.");
        }

        KeyLoaded(held.ExpirationDate);

        if (_lagging)
        {
            // This replica has seen the current key, which peers already issue links under, but can't redeem those links:
            // not ready. The gate stays open until the older key this provider still serves ends, for the links it can
            // redeem. An outage, where the ring can't be read at all, saw no handover and stays Degraded.
            return HealthCheckResult.Unhealthy($"Data Protection still protects with key {loaded}; it hasn't loaded the current key {head.KeyId} yet.");
        }

        if (!writable)
        {
            return HealthCheckResult.Degraded("The continuation key ring is read-only: the next key can't be written.");
        }

        if (_successorLockMisses >= SuccessorLockMissesReported)
        {
            return HealthCheckResult.Degraded(
                $"The next continuation key is due but the ring lock has been unavailable for {_successorLockMisses} checks; the current key expires at {current!.ExpirationDate:O}.");
        }

        if (_settings.DecryptionCertificates.Any(c => c.NotAfter.ToUniversalTime() < CertificateWarningAt))
        {
            return HealthCheckResult.Degraded("A key ring certificate has expired or expires within 30 days.");
        }

        return HealthCheckResult.Healthy();
    }

    /// <summary>
    /// Data Protection may have cached a ring before a key existed (at startup, or for an early request) or before a peer
    /// revoked one. Expire that cache whenever the keys or their revocation change, so within one cycle this replica reads
    /// every key its peers protect with and refuses every key they revoked.
    /// </summary>
    private void Observe(IReadOnlyCollection<IKey> all)
    {
        string seen = string.Join(',', all.Select(k => $"{k.KeyId:N}:{(k.IsRevoked ? 'r' : 'a')}").Order(StringComparer.Ordinal));
        if (!string.Equals(seen, _seenKeys, StringComparison.Ordinal))
        {
            _services.GetRequiredService<RefreshableKeyManager>().ExpireCachedRing();
            _seenKeys = seen;
        }
    }

    /// <summary>
    /// Protects and unprotects a probe through the serving provider, and returns the key id its payload carries: Data
    /// Protection writes a 4-byte magic header, big-endian <c>0x09F0C9F0</c>, then the key id, ahead of the ciphertext.
    /// </summary>
    /// <exception cref="InvalidOperationException">The payload doesn't start with that header.</exception>
    private static Guid ProbeKeyId(IDataProtector probe)
    {
        byte[] protectedProbe = probe.Protect([1]);
        _ = probe.Unprotect(protectedProbe);
        return ContinuationKeyGate.KeyId(protectedProbe) ?? throw new InvalidOperationException("The Data Protection payload has no key id header.");
    }

    /// <summary>Decides whether the ring needs its first usable key or a successor, as Data Protection would.</summary>
    private Need Assess(IKeyManager keys, IDefaultKeyResolver resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all)
    {
        clock = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        all = keys.GetAllKeys();

        // At once after each successful read, so a revocation is refused before anything else this cycle does, whatever
        // ring the framework still holds.
        _services.GetRequiredService<ContinuationKeyGate>().ObserveRevocations(all);
        current = resolver.ResolveDefaultKeyPolicy(now, all).DefaultKey;
        if (current is null)
        {
            // No usable key now, whatever was loaded before. Readiness says so at once, so a later step of this cycle that fails,
            // or hangs on the share, can't leave the replica reporting a key it no longer has; and links are refused at once,
            // whatever ring the framework still has cached.
            NoUsableKey();
            Publish(HealthCheckResult.Unhealthy("The continuation key ring has no usable key."));

            // A key created beyond the allowed skew was made by a replica whose clock is ahead of this one; a key created
            // here would split the ring again. A pending successor was created in the past and doesn't count.
            if (all.Where(k => !k.IsRevoked && k.CreationDate > now + MaxClockSkew).Min(k => (DateTimeOffset?)k.ActivationDate) is { } activation)
            {
                clock = $"The continuation key ring's next key activates at {activation:O}, beyond this replica's clock ({now:O}); check clock synchronisation.";
            }

            return Need.First;
        }

        DateTimeOffset due = now + SuccessorLead;
        return current.ExpirationDate < due
            && (resolver.ResolveDefaultKeyPolicy(current.ExpirationDate, all).DefaultKey is not { } next || next.ExpirationDate < due)
            ? Need.Successor
            : Need.Nothing;
    }

    private Created TryCreateUnderLock(IKeyManager keys, IDefaultKeyResolver resolver)
    {
        // Checked again just before the lock file may be created: the share may have been unmounted since the first look.
        if (!_services.GetRequiredService<SharedRing>().Repository.IsProvisioned)
        {
            return Created.Done;
        }

        using FileStream? gate = TryLock(out Created refused);
        if (gate is null)
        {
            return refused;
        }

        // The share may have been unmounted, and another replica may have created the key, since the first look.
        if (!_services.GetRequiredService<SharedRing>().Repository.IsProvisioned)
        {
            return Created.Done;
        }

        Need need = Assess(keys, resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all);

        // A peer's revocation seen here must reach Data Protection before a write that may fail or hang.
        Observe(all);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan lifetime = _services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime;
        if (need == Need.First && clock is null)
        {
            keys.CreateNewKey(now, now + lifetime);
            LogKeyCreated(_logger, "first");
        }
        else if (need == Need.Successor)
        {
            keys.CreateNewKey(current!.ExpirationDate, now + lifetime);
            LogKeyCreated(_logger, "successor");
        }

        return Created.Done;
    }

    private FileStream? TryLock(out Created refused)
    {
        refused = Created.Done;
        try
        {
            // FileShare.None is a share mode on Windows and flock on Linux; either ends with the holder's process.
            return ContinuationKeyRingRepository.CreateOwnerOnly(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (UnauthorizedAccessException)
        {
            refused = Created.Unwritable;
        }
        catch (IOException)
        {
            refused = Created.Busy;
        }

        return null;
    }

    /// <summary>Whether this replica can write a key: a probe file can be created and the lock file opened for writing.</summary>
    private bool CanWrite()
    {
        try
        {
            using (new FileStream(
                System.IO.Path.Combine(_settings.Directory!.FullName, $"probe-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            // Open only: the share may have been unmounted since the marker was seen, and nothing is created there.
            using var lockFile = new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            // No lock file yet: the probe already showed the directory takes new files.
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            // Held by a peer creating a key: writable, and only briefly busy.
        }

        return true;
    }

    /// <summary>Refuses startup when a plaintext key is positively exposed; a filesystem error or a hang leaves it to the cycle.</summary>
    private async Task RefuseExposedKeysAtStartupAsync(CancellationToken cancellationToken)
    {
        string? exposed;
        try
        {
            exposed = await Task.Run(FindExposedKey, CancellationToken.None).WaitAsync(StartupCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // The ring may be briefly unreachable; the cycle checks again before the replica is ready.
            LogCycleFailed(_logger, ex.GetType().Name);
            return;
        }

        if (exposed is not null)
        {
            throw new InvalidOperationException($"{ContinuationKeyRingSettings.SectionName}: {ExposedKeyMessage}");
        }
    }

    /// <summary>
    /// Finds a key file that is a symbolic link, or a plaintext key file (a <c>key</c> element holding its master key
    /// unencrypted, whatever the certificate setting) that other users may read, judged on the file alone (Linux). A key
    /// the group may read is only logged. Encrypted keys, revocations and unparseable files are not its concern; the
    /// cycle handles malformed elements.
    /// </summary>
    /// <returns>The offending file's name, or <see langword="null"/>.</returns>
    private string? FindExposedKey()
    {
        if (OperatingSystem.IsWindows() || !_services.GetRequiredService<SharedRing>().Repository.IsProvisioned)
        {
            return null;
        }

        // The configured path as given, which the repository reads too, so the system resolves both to one directory. A
        // fresh object, because FileSystemInfo caches its first stat and an operator's chmod must be seen on the next cycle.
        var directory = new DirectoryInfo(_settings.Directory!.FullName);
        bool groupMayRead = false;
        foreach (FileInfo file in directory.EnumerateFiles("*.xml"))
        {
            // A linked key file could live anywhere, with any permissions; the gateway never writes one.
            if (file.LinkTarget is not null)
            {
                return file.Name;
            }

            UnixFileMode mode = file.UnixFileMode;
            if ((mode & (UnixFileMode.OtherRead | UnixFileMode.GroupRead)) == 0 || !IsPlaintextKey(file))
            {
                continue;
            }

            if ((mode & UnixFileMode.OtherRead) != 0)
            {
                return file.Name;
            }

            groupMayRead = true;
        }

        if (groupMayRead)
        {
            LogExposedToGroup(_logger);
        }

        return null;
    }

    private static bool IsPlaintextKey(FileInfo file)
    {
        try
        {
            using FileStream stream = file.OpenRead();
            XElement root = XElement.Load(stream);
            return root.Name.LocalName == "key" && root.Descendants().Any(e => e.Name.LocalName == "masterKey");
        }
        catch (XmlException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No shared continuation key ring is configured: each replica keeps its own keys, so a next link issued on one replica fails with 400 on another or after a restart. Set Federation:KeyRing:Path, or Federation:KeyRing:Mode = Ephemeral for a single replica.")]
    private static partial void LogUnconfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Continuation keys are ephemeral, as configured: next links die with this process and no other replica can redeem them.")]
    private static partial void LogEphemeral(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Continuation keys are stored unencrypted (Federation:KeyRing:AllowUnencryptedKeys = true). Anyone who can read the ring can forge next links.")]
    private static partial void LogUnencrypted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A plaintext continuation key file is readable by the group.")]
    private static partial void LogExposedToGroup(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Continuation key file {File} is a symbolic link or a plaintext key readable by other users; this replica stays out of readiness.")]
    private static partial void LogExposedKey(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Key ring certificate {Thumbprint} has expired or expires soon ({NotAfter:O}); it still decrypts, so the host starts.")]
    private static partial void LogCertificateExpiring(ILogger logger, string thumbprint, DateTime notAfter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Data Protection's startup loader was registered again after the continuation key ring; a hung share can block this host's startup.")]
    private static partial void LogLoaderRestored(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the {Kind} continuation key under the key ring lock.")]
    private static partial void LogKeyCreated(ILogger logger, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The continuation key ring check failed ({Failure}).")]
    private static partial void LogCycleFailed(ILogger logger, string failure);

    private enum Need
    {
        Nothing,
        First,
        Successor,
    }

    private enum Created
    {
        Done,
        Busy,
        Unwritable,
    }

    /// <summary>The last cycle's result, and when the key it loaded stops being usable.</summary>
    private sealed record Snapshot(HealthCheckResult Result, DateTimeOffset? UsableUntil);

    /// <summary>The shared ring's repository and encryptor, and whether something else had already configured key storage.</summary>
    private sealed class SharedRing(ContinuationKeyRingRepository repository, IXmlEncryptor? encryptor)
    {
        public ContinuationKeyRingRepository Repository { get; } = repository;

        public IXmlEncryptor? Encryptor { get; } = encryptor;

        public bool Replaced { get; set; }
    }

    /// <summary>What the host registered: a provider registered before or after ours means the host supplies its own.</summary>
    private sealed class ProviderRegistration(IServiceCollection services, ServiceDescriptor expected, bool registeredBefore)
    {
        public bool HostSuppliedProvider =>
            registeredBefore || !ReferenceEquals(services.Last(d => d.ServiceType == typeof(IDataProtectionProvider)), expected);

        /// <summary>Gets a value indicating whether a later AddDataProtection call registered the framework's loader again.</summary>
        public bool FrameworkLoaderRestored => services.Any(IsFrameworkLoader);
    }

    /// <summary>Data Protection's own hosted service, which loads the ring synchronously at startup.</summary>
    private static bool IsFrameworkLoader(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService)
        && descriptor.ImplementationType?.Assembly == typeof(KeyManagementOptions).Assembly;
}
