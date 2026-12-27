using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The continuation key ring (design §7.4.1). In <see cref="ContinuationKeyRingMode.Shared"/> mode Data Protection's own
/// key generation is off and this service creates every key, first or successor, only while it holds the OS lock on
/// <see cref="LockFileName"/> in the ring directory, so replicas starting together can't each create a key and then refuse
/// each other's links for up to a day. Readiness reads the result of the last cycle and never touches the ring.
/// </summary>
internal sealed partial class ContinuationKeyRing : BackgroundService, IHealthCheck
{
    public const string HealthCheckName = "continuation-keys";

    /// <summary>The lock file in the ring directory; Data Protection reads only <c>*.xml</c>, so it never mistakes it for a key.</summary>
    public const string LockFileName = "ignixa-keyring.lock";

    /// <summary>The application discriminator; instances that share a key ring and this name redeem each other's tokens.</summary>
    public const string ApplicationName = "Ignixa.Federation";

    // Data Protection's internal constants: a replica refreshes its cached ring at least daily, and a successor must reach
    // every replica 2 days before it activates. Its resolver accepts a key activating up to 5 minutes in the future.
    private static readonly TimeSpan SuccessorLead = TimeSpan.FromDays(1) + TimeSpan.FromDays(2);
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);
    private const string ProbePurpose = "Ignixa.Federation.KeyRing.Probe";

    private readonly ContinuationKeyRingSettings _settings;
    private readonly IServiceProvider _services;
    private readonly ILogger<ContinuationKeyRing> _logger;
    private readonly ContinuationKeyRingTiming _timing;
    private StrongBox<HealthCheckResult> _result;
    private string? _seenKeys;
    private DateTimeOffset? _knownDefaultExpires;

    private ContinuationKeyRing(
        ContinuationKeyRingSettings settings, IServiceProvider services, ContinuationKeyRingTiming timing, ILogger<ContinuationKeyRing> logger)
    {
        _settings = settings;
        _services = services;
        _timing = timing;
        _logger = logger;
        _result = new(HealthCheckResult.Unhealthy("The continuation key ring hasn't been checked yet."));
    }

    /// <summary>Registers Data Protection and the ring chosen by <c>Federation:KeyRing</c>.</summary>
    /// <exception cref="InvalidOperationException">The settings are invalid or a certificate is unusable.</exception>
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        ContinuationKeyRingSettings settings = ContinuationKeyRingSettings.Read(configuration);
        IDataProtectionBuilder dataProtection = services.AddDataProtection().SetApplicationName(ApplicationName);
        if (settings.Mode == ContinuationKeyRingMode.Ephemeral)
        {
            dataProtection.UseEphemeralDataProtectionProvider();
        }
        else if (settings.Mode == ContinuationKeyRingMode.Shared)
        {
            services.AddSingleton(sp => new SharedRing(new FileSystemXmlRepository(settings.Directory!, sp.GetRequiredService<ILoggerFactory>())));
            services.AddOptions<KeyManagementOptions>().Configure<SharedRing, ILoggerFactory>((options, ring, loggers) =>
            {
                ring.Replaced |= options.XmlRepository is not null || options.XmlEncryptor is not null;
                options.XmlRepository = ring.Repository;
                options.XmlEncryptor = settings.Certificate is { } certificate ? new CertificateXmlEncryptor(certificate, loggers) : null;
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
        }

        // The provider registration this host expects; a later one means the host supplied its own.
        ServiceDescriptor expected = services.Last(d => d.ServiceType == typeof(IDataProtectionProvider));
        services.AddSingleton(ContinuationKeyRingTiming.Default);
        services.AddSingleton(sp => new ContinuationKeyRing(
            settings, sp, sp.GetRequiredService<ContinuationKeyRingTiming>(), sp.GetRequiredService<ILogger<ContinuationKeyRing>>())
        {
            Registration = new ProviderRegistration(services, expected),
        });
        services.AddHostedService(sp => sp.GetRequiredService<ContinuationKeyRing>());
        services.AddHealthChecks().AddCheck<ContinuationKeyRing>(HealthCheckName, tags: ["ready"]);
    }

    private ProviderRegistration? Registration { get; init; }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Volatile.Read(ref _result).Value);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        IXmlRepository? repository = _services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository;
        bool hostSupplied = Registration!.HostSuppliedProvider || (_settings.Mode == ContinuationKeyRingMode.Shared
            ? _services.GetRequiredService<SharedRing>() is var ring && (ring.Replaced || !ReferenceEquals(repository, ring.Repository))
            : repository is not null);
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
                CheckStoredKeyPermissions();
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

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                result = Cycle();
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Any failure, including a malformed element another writer left in the ring, must leave the host running
                // and retrying. The exception can name the share or describe key material; its type is enough.
                LogCycleFailed(_logger, ex.GetType().Name);
                // Data Protection still holds the ring it last loaded; while that ring's default key is valid this replica
                // keeps serving, so a share outage must not take every replica out of readiness at once.
                result = _knownDefaultExpires > DateTimeOffset.UtcNow
                    ? HealthCheckResult.Degraded("The continuation key ring can't be read; serving with the keys already loaded.")
                    : HealthCheckResult.Unhealthy("The continuation key ring can't be read or used.");
            }

            Publish(result);
            await Task.Delay(result.Status == HealthStatus.Unhealthy ? _timing.Retry : _timing.Check, stoppingToken).ConfigureAwait(false);
        }
    }

    private static DateTime CertificateWarningAt => DateTime.UtcNow + ContinuationKeyRingSettings.CertificateWarningLead;

    private void Publish(HealthCheckResult result) => Volatile.Write(ref _result, new StrongBox<HealthCheckResult>(result));

    /// <summary>One pass: create a needed key under the lock, load the ring, and report.</summary>
    private HealthCheckResult Cycle()
    {
        IKeyManager keys = _services.GetRequiredService<IKeyManager>();
        IDefaultKeyResolver resolver = _services.GetRequiredService<IDefaultKeyResolver>();
        bool writable = CanWrite();

        Need need = Assess(keys, resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all);
        if (need != Need.Nothing && clock is null && writable)
        {
            switch (TryCreateUnderLock(keys, resolver))
            {
                case Created.Busy when need == Need.First:
                    return HealthCheckResult.Unhealthy("Waiting for another replica to create the first continuation key.");
                case Created.Unwritable:
                    writable = false;
                    break;
            }

            need = Assess(keys, resolver, out current, out clock, out all);
        }

        if (need == Need.First)
        {
            return HealthCheckResult.Unhealthy(clock
                ?? (writable ? "The continuation key ring has no usable key." : "The continuation key ring has no usable key and can't be written."));
        }

        // Data Protection may have cached a ring before this key existed (at startup, or for an early request). Expire it
        // whenever the keys change, so this replica reads every key its peers protect with.
        string seen = string.Join(',', all.Select(k => k.KeyId).Order());
        if (!string.Equals(seen, _seenKeys, StringComparison.Ordinal))
        {
            _services.GetRequiredService<RefreshableKeyManager>().ExpireCachedRing();
            _seenKeys = seen;
        }

        IDataProtector probe = _services.GetRequiredService<IDataProtectionProvider>().CreateProtector(ProbePurpose);
        _ = probe.Unprotect(probe.Protect([1]));
        _knownDefaultExpires = current!.ExpirationDate;

        if (!writable)
        {
            return HealthCheckResult.Degraded("The continuation key ring is read-only: the next key can't be written.");
        }

        if (_settings.DecryptionCertificates.Any(c => c.NotAfter.ToUniversalTime() < CertificateWarningAt))
        {
            return HealthCheckResult.Degraded("A key ring certificate has expired or expires within 30 days.");
        }

        return HealthCheckResult.Healthy();
    }

    /// <summary>Decides whether the ring needs its first usable key or a successor, as Data Protection would.</summary>
    private static Need Assess(IKeyManager keys, IDefaultKeyResolver resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all)
    {
        clock = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        all = keys.GetAllKeys();
        current = resolver.ResolveDefaultKeyPolicy(now, all).DefaultKey;
        if (current is null)
        {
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
        using FileStream? gate = TryLock(out Created refused);
        if (gate is null)
        {
            return refused;
        }

        // Another replica may have created the key between the first look and the lock.
        Need need = Assess(keys, resolver, out IKey? current, out string? clock, out _);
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
            return new FileStream(
                System.IO.Path.Combine(_settings.Directory!.FullName, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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

    private bool CanWrite()
    {
        try
        {
            Directory.CreateDirectory(_settings.Directory!.FullName);
            using var probe = new FileStream(
                System.IO.Path.Combine(_settings.Directory.FullName, $"probe-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Refuses an unencrypted ring others can read, and warns when it is merely exposed (Linux).</summary>
    private void CheckStoredKeyPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        DirectoryInfo directory = _settings.Directory!;
        if (_settings.Certificate is not null || !directory.Exists)
        {
            return;
        }

        bool exposed = (directory.UnixFileMode & UnixFileMode.OtherRead) != 0;
        foreach (FileInfo key in directory.EnumerateFiles("*.xml"))
        {
            if ((key.UnixFileMode & UnixFileMode.OtherRead) != 0)
            {
                throw new InvalidOperationException(
                    $"{ContinuationKeyRingSettings.SectionName}: an unencrypted key file is readable by other users; restrict the ring to the gateway's user.");
            }

            exposed |= (key.UnixFileMode & UnixFileMode.GroupRead) != 0;
        }

        if (exposed)
        {
            LogExposed(_logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No shared continuation key ring is configured: each replica keeps its own keys, so a next link issued on one replica fails with 400 on another or after a restart. Set Federation:KeyRing:Path, or Federation:KeyRing:Mode = Ephemeral for a single replica.")]
    private static partial void LogUnconfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Continuation keys are ephemeral, as configured: next links die with this process and no other replica can redeem them.")]
    private static partial void LogEphemeral(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Continuation keys are stored unencrypted (Federation:KeyRing:AllowUnencryptedKeys = true). Anyone who can read the ring can forge next links.")]
    private static partial void LogUnencrypted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unencrypted continuation key ring directory or its key files are readable by the group or other users.")]
    private static partial void LogExposed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Key ring certificate {Thumbprint} has expired or expires soon ({NotAfter:O}); it still decrypts, so the host starts.")]
    private static partial void LogCertificateExpiring(ILogger logger, string thumbprint, DateTime notAfter);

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

    /// <summary>Data Protection's key manager, with a cache expiration the cycle can trigger.</summary>
    private sealed class RefreshableKeyManager(IKeyManager inner) : IKeyManager, IDisposable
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

        public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate) => inner.CreateNewKey(activationDate, expirationDate);

        public IReadOnlyCollection<IKey> GetAllKeys() => inner.GetAllKeys();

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

        public void RevokeKey(Guid keyId, string? reason = null) => inner.RevokeKey(keyId, reason);

        public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) => inner.RevokeAllKeys(revocationDate, reason);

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

    /// <summary>The shared ring's repository, and whether something else had already configured key storage.</summary>
    private sealed class SharedRing(IXmlRepository repository)
    {
        public IXmlRepository Repository { get; } = repository;

        public bool Replaced { get; set; }
    }

    /// <summary>What the host registered: a provider registered after ours means the host supplies its own.</summary>
    private sealed class ProviderRegistration(IServiceCollection services, ServiceDescriptor expected)
    {
        public bool HostSuppliedProvider => !ReferenceEquals(services.Last(d => d.ServiceType == typeof(IDataProtectionProvider)), expected);
    }
}
