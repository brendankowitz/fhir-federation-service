using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
/// stays usable, without touching the ring. With <c>RevocationsPath</c>, each cycle first reads the revocation record
/// (#134), so a ring restored from a backup taken before a revocation can't bring the revoked key back.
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
    internal static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>How long startup waits for the permission check before leaving it to the cycle.</summary>
    private static readonly TimeSpan StartupCheckLimit = TimeSpan.FromSeconds(10);

    // How often a cycle re-probes while it waits for Data Protection's background refresh to load the current key.
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(100);

    private const string ProbePurpose = "Ignixa.Federation.KeyRing.Probe";

    private readonly ContinuationKeyRingSettings _settings;
    private readonly IServiceProvider _services;
    private readonly ContinuationKeyRingTiming _timing;
    private readonly ILogger<ContinuationKeyRing> _logger;
    private readonly IContinuationRevocationRecord? _record;
    private System.Runtime.CompilerServices.StrongBox<HealthCheckResult>? _fixed;

    // Owned by the cycle, which runs one pass at a time.
    private string? _seenKeys;
    private int _successorLockMisses;
    private KeyRingState _state = KeyRingState.Initial;

    // The revocation record as this process knows it (#134). Every entry it has read or written, never forgotten, so an
    // entry deleted from the record is written back; the revoked set it last published, which with a record only grows;
    // whether a check since start has read the record and published it with the ring; and the record's state this check.
    private readonly Dictionary<string, RevocationEntry> _known = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _revoked = [];

    // Keys the ring revokes only through a revoke-all dated beyond the clock: refused, but rebuilt every check.
    private readonly HashSet<Guid> _onlyThisCheck = [];

    // What damaged entries' content names besides their names: refused for good on this replica, but never recorded or
    // revoked on the share on the strength of a damaged file. Revoke-alls among them cover keys as the ring shows them.
    private readonly HashSet<Guid> _doubtful = [];
    private readonly List<DateTimeOffset> _doubtfulBefore = [];
    private readonly HashSet<string> _loggedDamaged = new(StringComparer.Ordinal);

    // The creation date of every key a ring read has shown, so a revoke-all the record reports can be applied at once, even
    // while the ring can't be read; the ring's revoke-alls dated up to the skew window; and this check's read of the ring's
    // revocation elements (null when it failed).
    private readonly Dictionary<Guid, DateTimeOffset> _created = [];
    private readonly List<DateTimeOffset> _ringCutoffs = [];
    private RingRevocations? _ringRevocations;

    // Whether this check's ring revocations failed to parse, so every revoked key counted as lasting; reported as a warning.
    private bool _ringRevocationsUnparsed;

    // Record problems that stand until a complete, clean read of the record: an entry whose name can't be read (gate
    // closed), and damaged entries honoured from their names (Degraded). An outage clears neither.
    private string? _invalidProblem;
    private string? _damagedProblem;

    // The key the serving provider was last shown to protect with.
    private Guid? _serving;
    private bool _reconciled;
    private volatile bool _recordPlaced;
    private bool _warnedWritable;
    private int _reRevokeLockMisses;
    private Task? _recordCall;
    private long _recordCallStarted;

    // Record calls not yet returned, the abandoned included; never more than two (the stuck call and one replacement).
    private const int MaxOutstandingRecordCalls = 2;
    private int _outstandingRecordCalls;
    private bool _loggedRecordCallCap;

    // Record reads given up on, each with what it has found so far (#176): each check takes in what they found, until the
    // check after one returned. At most two, as for every record call.
    private readonly List<StuckRecordRead> _stuckRecordReads = [];
    private RevocationRecordState _recordState;

    // Lag a probe showed in the cycle under way, before it published: a failure later in that cycle must keep it.
    private string? _observedLag;
    private CancellationToken _stopping;

    // The shared ring's gate, taken while the host starts it: the loop runs on the thread pool, and its failure handling must
    // still work once the container is disposed. Set before the loop starts and never changed.
    private ContinuationKeyGate? _gate;

    // What the capture at the end of a check that then threw couldn't write; the failure handler reports it. Written by the
    // cycle before its task completes, read after it is awaited.
    private List<string> _failedCheckWarnings = [];

    // The shared ring's repository, taken with the gate for the same reason; the revocation paths use it inside the loop.
    private ContinuationKeyRingRepository? _repository;

    // The ring part of a check (#176). Each ring call runs off the cycle and is waited for at most a call limit within a
    // ring budget, which only the waits for ring calls spend: one starts with the check, and a fresh one with each key read.
    // A call that overruns is given up on: counted until it returns, in a box of its own that its continuation decrements
    // (the only state another thread writes), and while any is counted no ring write is made. Never more than two are
    // outstanding: one more is allowed only once the latest given up on has been stuck for the ceiling. Reads given up on
    // are kept with their sinks, so each later check refuses what they found.
    private const int MaxOutstandingRingCalls = 2;
    private readonly System.Runtime.CompilerServices.StrongBox<int> _ringCallsOutstanding = new();
    private TimeSpan _ringBudgetLeft;
    private long _stuckRingCallStarted;
    private string? _stuckRingCall;
    private long _loggedStuckRingCall;
    private bool _loggedRingCallCap;
    private string? _lastStall;
    private readonly List<(Task Call, RingReadSink Sink)> _pendingReads = [];

    private ContinuationKeyRing(
        ContinuationKeyRingSettings settings, IServiceProvider services, ContinuationKeyRingTiming timing, ILogger<ContinuationKeyRing> logger)
    {
        _settings = settings;
        _services = services;
        _timing = timing;
        _logger = logger;
        _record = settings.Revocations is null ? null : services.GetRequiredService<IContinuationRevocationRecord>();
        _recordState = _record is null
            ? RevocationRecordState.NotConfigured
            : new RevocationRecordState(RevocationRecordStatus.Unavailable, false, "The revocation record hasn't been read yet.");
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
            if (settings.Revocations is { } revocations)
            {
                services.AddSingleton<IContinuationRevocationRecord>(new ContinuationRevocationRecord(revocations));
            }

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
    /// No I/O: the latest cycle's state, decided at the current time, so a cycle stuck on the share leaves the replica
    /// ready only while the key it last loaded stays usable.
    /// </remarks>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Volatile.Read(ref _fixed)?.Value
            ?? ContinuationKeyRingReadiness.Decide(_services.GetService<ContinuationKeyGate>()?.State ?? KeyRingState.Initial, DateTimeOffset.UtcNow).Readiness);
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
                _gate = _services.GetRequiredService<ContinuationKeyGate>();
                _repository = _services.GetRequiredService<SharedRing>().Repository;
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

                if (_record is null)
                {
                    LogRecordUnconfigured(_logger);
                }
                else
                {
                    await PlaceRecordAtStartupAsync(cancellationToken).ConfigureAwait(false);
                }

                break;
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any cycle failure leaves the host running and retrying; while the host stops, it ends the loop quietly.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        if (_settings.Mode != ContinuationKeyRingMode.Shared)
        {
            return;
        }

        // Key decisions use the wall clock, as Data Protection does; a test clock registered for the host must not move them.
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Off the host's start path, and abandoned at shutdown: a share call can hang, and neither may wait on it.
                    await ObserveIfAbandoned(Task.Run(Cycle, CancellationToken.None)).WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Any failure, including a malformed element another writer left in the ring, must leave the host running
                    // and retrying. The exception can name the share or describe key material; its type is enough.
                    LogCycleFailed(_logger, ex.GetType().Name);

                    // An outage: the key Data Protection last loaded, and any lag already known, stand. While that key is valid
                    // this replica keeps serving, so a share outage doesn't take every replica out of readiness at once. Without
                    // a loaded key, the reason it has none still stands too. The gate was taken at start, so this works even
                    // once the container is disposed.
                    Apply(_state with
                    {
                        Behind = _state.Behind ?? _observedLag,
                        Outcome = KeyRingOutcome.Failed,
                        Problem = _state.LoadedUntil is null ? _state.Problem : null,
                        Warnings = _failedCheckWarnings,
                        Record = _recordState,
                    });
                    _failedCheckWarnings = [];
                }

                // Retry quickly while there's no usable key, or while the provider hasn't loaded the current one yet.
                bool soon = ContinuationKeyRingReadiness.Decide(_state, DateTimeOffset.UtcNow).Readiness.Status == HealthStatus.Unhealthy;
                await Task.Delay(soon ? _timing.Retry : _timing.Check, _timing.Waits, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: whether a wait was cancelled, between cycles or on one, or a cycle or its failure handling failed as the
            // host stopped, the loop ends quietly. A failure here no longer matters, and must not fault or cancel the service
            // (the host's StopAsync would report either).
        }
    }

    /// <summary>
    /// Observes the fault of work a caller may stop waiting for (at shutdown or a time limit). What it meets after that,
    /// such as the host's disposed container, is moot, and must never surface as an unobserved task exception.
    /// </summary>
    internal static T ObserveIfAbandoned<T>(T work)
        where T : Task
    {
        _ = work.ContinueWith(
            static ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return work;
    }

    private static DateTime CertificateWarningAt => DateTime.UtcNow + ContinuationKeyRingSettings.CertificateWarningLead;

    private string LockPath => System.IO.Path.Combine(_settings.Directory!.FullName, LockFileName);

    /// <summary>A result that doesn't depend on a shared ring's state: the host's own ring, none, or an ephemeral one.</summary>
    private void Publish(HealthCheckResult result) => Volatile.Write(ref _fixed, new System.Runtime.CompilerServices.StrongBox<HealthCheckResult>(result));

    /// <summary>
    /// The one place a shared ring's state changes. It is published to the gate in one write, and readiness and the gate's
    /// deadline both follow from it through <see cref="ContinuationKeyRingReadiness.Decide"/>, so they can't disagree.
    /// </summary>
    private void Apply(KeyRingState state)
    {
        _state = state;
        _observedLag = null;
        _gate!.Publish(state);
    }

    /// <summary>This replica holds no usable key: links are refused and it isn't ready until a probe shows a loaded key.</summary>
    private void NoUsableKey(string problem) =>
        Apply(new KeyRingState(null, null, KeyRingOutcome.NoUsableKey, problem, [], _recordState));

    /// <summary>One pass: read the revocation record, create a needed key under the lock, load the ring, and report.</summary>
    private void Cycle()
    {
        IReadOnlyList<RevocationEntry> missing = [];
        if (_record is not null && !ReadRecord(_record, out missing))
        {
            return;
        }

        // Every check whose record read was usable ends with the bounded capture of everything known but not yet recorded,
        // whatever happened to the ring (unmounted, an exposed key, a failure, success): a revocation seen while the record
        // was down is written the moment the record answers, even while the ring is unmounted, so a ring restore and a
        // restart can't lose it after that. A check that gets that far captures before reporting, so its warnings reach
        // readiness; the ring's outcome is never changed by the capture.
        bool captured = false;
        List<string> pending = [];
        List<string> Capture()
        {
            captured = true;
            pending = RecordRevocations(missing);
            return pending;
        }

        bool ringChecked = false;
        try
        {
            CheckRing(Capture);
            ringChecked = true;
            _lastStall = null;
        }
        catch (RingStalled stalled)
        {
            // A ring call overran, or one given up on earlier is still outstanding: the check ends here as in a ring outage.
            // The loaded key and any lag known stand (so readiness turns Unhealthy once the key expires); the record was read
            // and is still written below; and the warning names the call, never a path.
            if (!string.Equals(stalled.Message, _lastStall, StringComparison.Ordinal))
            {
                LogRingStalled(_logger, stalled.Message);
            }

            _lastStall = stalled.Message;
            Apply(_state with
            {
                Behind = _state.Behind ?? _observedLag,
                Outcome = KeyRingOutcome.Failed,
                Problem = _state.LoadedUntil is null ? _state.Problem : null,
                Warnings = [stalled.Message],
                Record = _recordState,
            });
            ringChecked = true;
        }
        finally
        {
            if (!captured)
            {
                pending = RecordRevocations(missing);
            }

            // What the capture couldn't write is reported with whatever the check published: merged into its warnings when
            // the check returned (early or not), or handed to the failure handler when it threw. The outcome and status are
            // the ring's.
            if (ringChecked)
            {
                string[] unreported = [.. pending.Where(w => !_state.Warnings.Contains(w))];
                if (unreported.Length > 0)
                {
                    Apply(_state with { Warnings = [.. _state.Warnings, .. unreported] });
                }
            }
            else
            {
                _failedCheckWarnings = pending;
            }
        }
    }

    /// <summary>The ring's part of a check: everything after the record read.</summary>
    /// <param name="capture">Records what is known but unrecorded, once; returns warnings for readiness.</param>
    private void CheckRing(Func<List<string>> capture)
    {
        // The ring's part of the check is bounded (#176): every ring call below waits at most a call limit, within this
        // budget. First, whatever reads given up on earlier have found since is refused; then, while one of them (or any
        // ring call given up on) is outstanding, the ring isn't called at all.
        _ringBudgetLeft = _timing.RingBudget;
        TakeInPendingReads();
        if (RingBusy() is { } busy)
        {
            throw new RingStalled(busy);
        }

        ContinuationKeyRingRepository repository = _repository!;
        if (!Provisioned(repository))
        {
            // An unmounted share leaves its mountpoint behind; nothing is written there. An outage like any other: the
            // loaded key and any known lag stand.
            Apply(_state with { Outcome = KeyRingOutcome.NotProvisioned, Problem = null, Warnings = [], Record = _recordState });
            return;
        }

        // A filesystem error here is a failed cycle like any other. A key positively found exposed is not honoured: no key
        // is loaded until a clean scan and a probe, so an outage path can't restore readiness, nor the gate let links
        // through, meanwhile.
        if (!OperatingSystem.IsWindows())
        {
            (string? exposed, bool groupMayRead) = CallRing(
                "scanning its keys for exposure", (Directory: _settings.Directory!.FullName, Ring: _repository!), static scan => ScanForExposure(scan.Directory, scan.Ring), _timing.RingCallTimeout);
            if (groupMayRead)
            {
                LogExposedToGroup(_logger);
            }

            if (exposed is not null)
            {
                LogExposedKey(_logger, exposed);
                Apply(new KeyRingState(null, null, KeyRingOutcome.Exposed, null, [], _recordState));
                return;
            }
        }

        IKeyManager keys = _services.GetRequiredService<IKeyManager>();
        IDefaultKeyResolver resolver = _services.GetRequiredService<IDefaultKeyResolver>();
        bool writable = CallRing(
            "checking it can be written", (Directory: _settings.Directory!.FullName, Lock: LockPath), static paths => CanWrite(paths.Directory, paths.Lock), _timing.RingCallTimeout);

        Need need = Assess(keys, resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all);
        Observe(all);

        // The revoked set this check published holds the ring's revocations and the record's; this check read both, so the
        // record is reconciled. The ring's own work comes first (revoking recorded keys on the share, then any key that is
        // needed), so the record's storage, however slow, never delays it.
        if (_record is not null)
        {
            _reconciled = true;
            _recordState = _recordState with { ReconciledSinceStart = true };
        }

        var reconciliation = new List<string>();
        if (ReRevoke(keys, all, writable, reconciliation))
        {
            need = Assess(keys, resolver, out current, out clock, out all);
            Observe(all);
        }

        // Every key created while a revoke-all is dated after the clock would be revoked at once, and the next check would
        // create another: no key, first or successor, is created meanwhile.
        string? noUsableKey = null;
        string? futureRevokeAll = need != Need.Nothing && clock is null && FutureRevokeAll(DateTimeOffset.UtcNow) is { } future
            ? $"A revoke-all in the continuation key ring or its revocation record ({RevocationsSetting}) is dated {future:O}, after this replica's clock ({DateTimeOffset.UtcNow:O}): it revokes every key created before then, so no key is created until it passes. Remove it, or check clock synchronisation."
            : null;
        if (futureRevokeAll is not null)
        {
            if (need == Need.First)
            {
                noUsableKey = futureRevokeAll;
            }
            else
            {
                reconciliation.Add(futureRevokeAll);
            }
        }

        bool successorWaiting = false;
        bool heldBackByOwnCall = false;
        if (futureRevokeAll is null && need != Need.Nothing && clock is null && writable)
        {
            switch (TryCreateUnderLock(keys, resolver))
            {
                case Created.Busy when need == Need.First:
                    noUsableKey = "Waiting for another replica to create the first continuation key.";
                    break;
                case Created.OwnCallStuck when need == Need.First:
                    noUsableKey = $"No continuation key is created while {OwnCallOutstanding}.";
                    break;
                case Created.OwnCallStuck:
                    heldBackByOwnCall = true;
                    break;
                case Created.Busy:
                    successorWaiting = true;
                    break;
                case Created.Unwritable:
                    writable = false;
                    break;
            }

            if (noUsableKey is null)
            {
                need = Assess(keys, resolver, out current, out clock, out all);
                Observe(all);
            }
        }

        // Last of the ring's work, before reporting: the record's writes, under one time budget; what doesn't fit waits for
        // the next check.
        reconciliation.AddRange(capture());
        if (noUsableKey is not null)
        {
            NoUsableKey(noUsableKey);
            return;
        }

        // Held back by our own call, the lock wasn't tried: neither a miss nor a success.
        if (!heldBackByOwnCall)
        {
            _successorLockMisses = successorWaiting && need == Need.Successor ? _successorLockMisses + 1 : 0;
        }
        if (need == Need.First)
        {
            NoUsableKey(clock
                ?? (writable ? "The continuation key ring has no usable key." : "The continuation key ring has no usable key and can't be written."));
            return;
        }

        // The deadline comes only from a key the serving provider shows it holds: the key id its own probe payload carries.
        // A ring cached before the current default existed (a refresh stalled, failed or not yet run) still answers with
        // its old key, so expire it and look again; the resolver already prefers a successor within 5 minutes of its
        // activation, so a 60-second cycle meets it there before the old key ends. The framework refreshes an expired ring
        // in the background and serves the old one meanwhile, so wait briefly for it, here and off the request path.
        IDataProtector probe = _gate!.Inner.CreateProtector(ProbePurpose);
        IKey head = current!;
        bool Behind(Guid key) => key != head.KeyId && (all.FirstOrDefault(k => k.KeyId == key)?.ActivationDate ?? DateTimeOffset.MinValue) <= head.ActivationDate;

        // Each probe is one bounded ring call (Data Protection may read the share for it): the call only protects and
        // unprotects and returns the key id. Lag it shows is kept, unpublished, by the cycle, so a healthy rotation doesn't
        // drop readiness during the wait below; if the cycle fails or a probe hangs from here on, the lag it saw stands. The
        // key id reaches the cycle as soon as Protect returns, through the call's own sink, so an Unprotect that hangs or
        // fails still shows the lag its Protect did.
        Guid Probe()
        {
            var seen = new ProbeSink();
            try
            {
                Guid key = CallRing("probing Data Protection", (Probe: probe, Seen: seen), static call => ProbeKeyId(call.Probe, call.Seen), _timing.RingCallTimeout);
                NoteLag(key);
                return key;
            }
            catch
            {
                if (seen.ProtectedWith is { } shown)
                {
                    NoteLag(shown);
                }

                throw;
            }
        }

        void NoteLag(Guid key)
        {
            if (Behind(key))
            {
                _observedLag = $"Data Protection still protects with key {key}; it hasn't loaded the current key {head.KeyId} yet.";
            }
        }

        Guid loaded = Probe();
        if (Behind(loaded))
        {
            ExpireCachedRing();
            DateTimeOffset settleBy = DateTimeOffset.UtcNow + _timing.Settle;
            while (Behind(loaded = Probe()) && DateTimeOffset.UtcNow < settleBy && !_stopping.WaitHandle.WaitOne(SettlePoll))
            {
            }

            if (!Behind(loaded))
            {
                _observedLag = null;
            }
        }

        if (all.FirstOrDefault(k => k.KeyId == loaded) is not { IsRevoked: false } held
            || IsRevokedHere(held.KeyId) || held.ExpirationDate <= DateTimeOffset.UtcNow)
        {
            // The provider serves a key that is gone, revoked (in the ring or the record) or expired, whatever else the ring
            // now holds: its links must not be honoured, so close the gate until it loads a usable one.
            NoUsableKey($"Data Protection still protects with key {loaded}, which is no longer usable; it hasn't loaded the current key {head.KeyId} yet.");
            return;
        }

        // Lagging: this replica has seen the current key, which peers already issue links under, but can't redeem those
        // links, so it isn't ready; the gate stays open until the older key its provider still serves ends, for the links
        // it can redeem. Only a later probe that shows the current key clears this.
        string? behind = Behind(loaded) ? $"Data Protection still protects with key {loaded}; it hasn't loaded the current key {head.KeyId} yet." : null;
        var warnings = new List<string>();
        if (!writable)
        {
            warnings.Add("The continuation key ring is read-only: the next key can't be written.");
        }

        if (heldBackByOwnCall && need == Need.Successor)
        {
            warnings.Add($"The next continuation key is due but isn't created while {OwnCallOutstanding}; the current key expires at {head.ExpirationDate:O}.");
        }
        else if (_successorLockMisses >= SuccessorLockMissesReported)
        {
            warnings.Add($"The next continuation key is due but the ring lock has been unavailable for {_successorLockMisses} checks; the current key expires at {head.ExpirationDate:O}.");
        }

        if (_settings.DecryptionCertificates.Any(c => c.NotAfter.ToUniversalTime() < CertificateWarningAt))
        {
            warnings.Add("A key ring certificate has expired or expires within 30 days.");
        }

        if (_ringRevocationsUnparsed)
        {
            warnings.Add("The ring's revocations can't be told apart; every revoked key counts as lasting.");
        }

        warnings.AddRange(reconciliation);
        _serving = held.KeyId;
        Apply(new KeyRingState(held.ExpirationDate, behind, KeyRingOutcome.Checked, null, warnings, _recordState));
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
            ExpireCachedRing();
            _seenKeys = seen;
        }
    }

    /// <summary>Expires Data Protection's cached ring, as one bounded ring call (its expiration may run the framework's own work).</summary>
    private void ExpireCachedRing() =>
        _ = CallRing(
            "expiring Data Protection's cached ring",
            _services.GetRequiredService<RefreshableKeyManager>(),
            static manager =>
            {
                manager.ExpireCachedRing();
                return true;
            },
            _timing.RingCallTimeout);

    /// <summary>
    /// Protects and unprotects a probe through the serving provider, and returns the key id its payload carries: Data
    /// Protection writes a 4-byte magic header, big-endian <c>0x09F0C9F0</c>, then the key id, ahead of the ciphertext.
    /// </summary>
    /// <param name="probe">The serving provider's probe protector.</param>
    /// <param name="seen">Told the key id as soon as the payload is protected, before the round trip completes.</param>
    /// <exception cref="InvalidOperationException">The payload doesn't start with that header.</exception>
    /// <remarks>
    /// Never inlined: its frame is how a test's key ring provider, which sees only a stack, tells the cycle's probes from
    /// requests. The lambda that runs it as a ring call is tail-called away in optimized code.
    /// </remarks>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Guid ProbeKeyId(IDataProtector probe, ProbeSink seen)
    {
        byte[] protectedProbe = probe.Protect([1]);
        Guid key = ContinuationKeyGate.KeyId(protectedProbe) ?? throw new InvalidOperationException("The Data Protection payload has no key id header.");
        seen.Protected(key);
        _ = probe.Unprotect(protectedProbe);
        return key;
    }

    /// <summary>
    /// What one probe call has shown so far: the key id its payload carries, once Protect has returned. Written by the call's
    /// thread, read by the cycle when the call overruns or fails, so the lag a Protect showed isn't lost to its Unprotect.
    /// </summary>
    private sealed class ProbeSink
    {
        private object? _protectedWith;

        public Guid? ProtectedWith => Volatile.Read(ref _protectedWith) is Guid key ? key : null;

        public void Protected(Guid key) => Volatile.Write(ref _protectedWith, key);
    }

    /// <summary>Decides whether the ring needs its first usable key or a successor, as Data Protection would.</summary>
    private Need Assess(IKeyManager keys, IDefaultKeyResolver resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all)
    {
        clock = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Every key read (the first, the one after a revocation on the share, the one under the lock, the one after a key is
        // created) starts a fresh ring budget, and may use all of it, so a slow but working share is still read and can still
        // have a key created; the small calls after it share what it leaves, until the next key read. One that overruns is
        // kept with its sink: this check and each later one refuse what it found, whenever it found it.
        _ringBudgetLeft = _timing.RingBudget;
        var sink = new RingReadSink();
        try
        {
            all = CallRing(
                "reading its keys",
                (Keys: keys, Sink: sink),
                static read => ContinuationKeyRingRepository.ReadKeys(read.Keys, read.Sink),
                limit: null,
                overrun: given =>
                {
                    _pendingReads.Add((given, sink));
                    return given;
                });
        }
        catch
        {
            // The check fails or ends, as before; what the read did find is refused first.
            TakeInRevocationsFound(sink);
            throw;
        }

        // At once after each successful read, so a revocation is refused before anything else this cycle does, whatever
        // ring the framework still holds. A key the ring holds unrevoked but the record revokes is no candidate either.
        // If that revokes the key Data Protection serves, the replica isn't ready from now: a revocation on the share or a
        // key written under the lock may hang next.
        PublishRevoked(all, sink);
        RefuseServingKeyIfRevoked("the continuation key ring");
        IKey[] candidates = [.. all.Where(k => !IsRevokedHere(k.KeyId))];
        current = resolver.ResolveDefaultKeyPolicy(now, candidates).DefaultKey;
        if (current is null)
        {
            // No usable key now, whatever was loaded before. Readiness says so at once, so a later step of this cycle that fails,
            // or hangs on the share, can't leave the replica reporting a key it no longer has; and links are refused at once,
            // whatever ring the framework still has cached.
            NoUsableKey("The continuation key ring has no usable key.");

            // A key created beyond the allowed skew was made by a replica whose clock is ahead of this one; a key created
            // here would split the ring again. A pending successor was created in the past and doesn't count.
            if (candidates.Where(k => !k.IsRevoked && k.CreationDate > now + MaxClockSkew).Min(k => (DateTimeOffset?)k.ActivationDate) is { } activation)
            {
                clock = $"The continuation key ring's next key activates at {activation:O}, beyond this replica's clock ({now:O}); check clock synchronisation.";
            }

            return Need.First;
        }

        DateTimeOffset due = now + SuccessorLead;
        return current.ExpirationDate < due
            && (resolver.ResolveDefaultKeyPolicy(current.ExpirationDate, candidates).DefaultKey is not { } next || next.ExpirationDate < due)
            ? Need.Successor
            : Need.Nothing;
    }

    /// <summary>
    /// Publishes to the gate the keys this check found revoked. Without a revocation record, those the ring revokes, replaced
    /// whole. With one, a set that only grows (once this replica has seen a revocation, no later read, outage or restore
    /// makes the key acceptable here): every key the ring shows revoked, every key its revocation elements revoke one by
    /// one, present or not, every key a revoke-all dated up to the clock's skew window covers, every entry this process has
    /// read or written, and every key a recorded revoke-all covers. The one exception: a key the ring revokes only through a
    /// revoke-all dated beyond that window is refused for this check alone, because that date is a mistake and once it is
    /// removed the key is good again, as it is to Data Protection. Only the ring's own elements can show that; when they
    /// can't be read, every revoked key counts as lasting.
    /// </summary>
    private void PublishRevoked(IReadOnlyCollection<IKey> all, RingReadSink sink)
    {
        _onlyThisCheck.Clear();
        _ringRevocationsUnparsed = false;
        _ringRevocations = RevocationsOfTheKeyRead(sink);
        foreach (IKey key in all)
        {
            _created[key.KeyId] = key.CreationDate;
        }

        if (_record is null)
        {
            _revoked.Clear();
            _revoked.UnionWith(all.Where(k => k.IsRevoked).Select(k => k.KeyId));
            PublishToGate();
            return;
        }

        DateTimeOffset latest = DateTimeOffset.UtcNow + MaxClockSkew;
        if (_ringRevocations is { } ring)
        {
            _revoked.UnionWith(ring.Keys);
            foreach (DateTimeOffset cutoff in ring.RevokeAll.Where(d => d <= latest && !_ringCutoffs.Contains(d)))
            {
                _ringCutoffs.Add(cutoff);
            }
        }

        // Cutoffs seen in the ring or the record apply to every key whose creation date this process knows.
        IEnumerable<DateTimeOffset> cutoffs = _ringCutoffs.Concat(_known.Values.Select(e => e.Before).OfType<DateTimeOffset>());
        _revoked.UnionWith(_known.Values.Select(e => e.Key).OfType<Guid>());
        foreach (DateTimeOffset cutoff in cutoffs)
        {
            _revoked.UnionWith(_created.Where(k => k.Value < cutoff).Select(k => k.Key));
        }

        _doubtful.UnionWith(_created.Where(k => _doubtfulBefore.Any(d => k.Value < d)).Select(k => k.Key));
        foreach (IKey key in all.Where(k => k.IsRevoked && !_revoked.Contains(k.KeyId)))
        {
            bool onlyByAFutureRevokeAll = _ringRevocations is { } elements && !elements.Keys.Contains(key.KeyId)
                && elements.RevokeAll.Any(d => d > latest && key.CreationDate < d);
            (onlyByAFutureRevokeAll ? _onlyThisCheck : _revoked).Add(key.KeyId);
        }

        PublishToGate();
    }

    /// <summary>
    /// The ring's revocation elements as the read that just returned the keys saw them: no second read of the share, so
    /// nothing this check found revoked waits behind one (a hung share), and the keys and their causes come from one
    /// snapshot (a restore between two reads can't make a revoked key look temporary).
    /// </summary>
    /// <returns><see langword="null"/> when they can't be told apart; every revoked key then counts as lasting.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any revocation that can't be parsed (malformed, or a date out of range) makes them impossible to tell apart, which counts every revoked key as lasting; none may skip publishing.")]
    private RingRevocations? RevocationsOfTheKeyRead(RingReadSink sink)
    {
        try
        {
            return sink.OfTheWholeRead() ?? throw new InvalidOperationException("The read that returned the keys didn't read every file.");
        }
        catch (Exception)
        {
            _ringRevocationsUnparsed = true;
            return null;
        }
    }

    private void PublishToGate() =>
        _gate!.ObserveRevocations(_revoked.Union(_onlyThisCheck).Union(_doubtful));

    private bool IsRevokedHere(Guid key) => _revoked.Contains(key) || _onlyThisCheck.Contains(key) || _doubtful.Contains(key);

    /// <summary>
    /// Step one of each check (#134): reads the revocation record, and remembers every entry it holds. Every call to the
    /// record is bounded, so a hung record mount never holds up the ring.
    /// </summary>
    /// <param name="record">The configured record.</param>
    /// <param name="missing">Entries this process has seen that the record no longer holds, to write back.</param>
    /// <returns>Whether the check goes on to the ring; when it doesn't, the state is already published.</returns>
    private bool ReadRecord(IContinuationRevocationRecord record, out IReadOnlyList<RevocationEntry> missing)
    {
        missing = [];
        RevocationRecordReading reading = TakeInStuckRecordReads(ReadBounded(record));
        if (reading.Status != RevocationRecordStatus.Read && !string.Equals(reading.Problem, _recordState.Problem, StringComparison.Ordinal))
        {
            LogRecordRefused(_logger, reading.Problem!);
        }

        if (reading.WritableByOthers && !_warnedWritable)
        {
            _warnedWritable = true;
            LogRecordWritableByOthers(_logger);
        }

        // Every entry read, even by a read that then failed, is taken in and reaches the gate first: a revocation read once
        // is never forgotten.
        TakeIn(reading);

        switch (reading.Status)
        {
            case RevocationRecordStatus.Invalid:
                // An entry whose name can't be read: whatever it revokes is unknown, so no key is honoured. That stands
                // until a complete, clean read of the record; an outage meanwhile proves nothing.
                _invalidProblem = reading.Problem;
                _recordState = new RevocationRecordState(RevocationRecordStatus.Invalid, _reconciled, reading.Problem);
                Apply(_state with { Record = _recordState });
                return false;
            case RevocationRecordStatus.Unavailable when _invalidProblem is not null:
                _recordState = new RevocationRecordState(RevocationRecordStatus.Invalid, _reconciled, _invalidProblem);
                Apply(_state with { Record = _recordState });
                return false;
            case RevocationRecordStatus.Unavailable when !_reconciled:
                // A record never reconciled since start: a restored ring may have reinstated a revoked key, so the gate
                // stays closed whatever else is known. Retried every 2 seconds.
                _recordState = new RevocationRecordState(RevocationRecordStatus.Unavailable, false, reading.Problem);
                Apply(_state with { Record = _recordState });
                return false;
            case RevocationRecordStatus.Unavailable:
                // Reconciled before: the revoked set stands and only grows from the ring, which this check still reads;
                // revocations wait to be recorded until the record answers. A damaged entry seen before is still damaged.
                _recordState = new RevocationRecordState(RevocationRecordStatus.Unavailable, true, reading.Problem) { Damaged = _damagedProblem };

                // What the read took in before it failed may revoke the key Data Protection serves, as after a clean read.
                RefuseServingKeyIfRevoked();
                return true;
        }

        // Only a clean read shows what is missing from the record, to write back.
        _invalidProblem = null;
        _damagedProblem = DamagedProblem(reading.Damaged);
        var present = reading.Entries.Select(e => e.FileName).ToHashSet(StringComparer.Ordinal);
        missing = [.. _known.Values.Where(e => !present.Contains(e.FileName))];
        _recordState = new RevocationRecordState(RevocationRecordStatus.Read, _reconciled, null) { Damaged = _damagedProblem };
        RefuseServingKeyIfRevoked();
        return true;
    }

    /// <summary>
    /// Data Protection may be serving a key the record now revokes: no link can be issued under it, so this replica isn't
    /// ready until a ring read gives it another (the check goes on to the ring, which may create a successor), even if that
    /// read fails.
    /// </summary>
    private void RefuseServingKeyIfRevoked(string source = $"the revocation record ({RevocationsSetting})")
    {
        if (_serving is { } serving && IsRevokedHere(serving) && _state.Outcome != KeyRingOutcome.NoUsableKey)
        {
            NoUsableKey($"Data Protection serves key {serving}, which {source} revokes; this replica isn't ready until the ring gives it another.");
        }
    }

    /// <summary>
    /// A ring read that failed (a file that can't be read, a revocation Data Protection can't parse), overran, or returned
    /// after it was given up on: its keys and their dates are not used, but every revocation it found is refused now, and
    /// is recorded by the capture that ends the check, rather than wait behind another file or a hung call. Only refusals
    /// are added. A key revoked one by one is refused by id. A revoke-all within the clock skew window is kept with the
    /// ring's (<c>_ringCutoffs</c>): it is applied now to every key whose creation date an earlier whole read showed, to
    /// every key a later whole read shows, and recorded; a key no whole read has shown yet can't be judged until one does
    /// (the gate refuses by key id, not by creation date). One dated beyond the window is refused for this check only, as
    /// when the read succeeds. Without a record, nothing outlives the next whole read: every key the read found revoked
    /// (one by one, or by a revoke-all, among keys whose creation date a whole read showed) is refused until a whole read
    /// replaces the set; no cutoff is kept and nothing is recorded.
    /// </summary>
    private void TakeInRevocationsFound(RingReadSink sink)
    {
        RingRevocations found = sink.Found();
        if (_record is null)
        {
            _onlyThisCheck.UnionWith(found.Keys);
            foreach (DateTimeOffset cutoff in found.RevokeAll)
            {
                _onlyThisCheck.UnionWith(_created.Where(k => k.Value < cutoff).Select(k => k.Key));
            }

            PublishToGate();
            RefuseServingKeyIfRevoked("the continuation key ring");
            return;
        }

        DateTimeOffset latest = DateTimeOffset.UtcNow + MaxClockSkew;
        _revoked.UnionWith(found.Keys);
        foreach (DateTimeOffset cutoff in found.RevokeAll)
        {
            Guid[] covered = [.. _created.Where(k => k.Value < cutoff).Select(k => k.Key)];

            // Classified when this read first showed it: one dated beyond the clock then stays transient however often the
            // read is taken in again, after the date has come within the window too. Only a fresh read may make it lasting
            // (an operator may have removed it meanwhile).
            if (sink.BeyondTheClockWhenFirstSeen.Contains(cutoff) || (cutoff > latest && sink.BeyondTheClockWhenFirstSeen.Add(cutoff)))
            {
                _onlyThisCheck.UnionWith(covered);
                continue;
            }

            if (!_ringCutoffs.Contains(cutoff))
            {
                _ringCutoffs.Add(cutoff);
            }

            _revoked.UnionWith(covered);
        }

        PublishToGate();
        RefuseServingKeyIfRevoked("the continuation key ring");
    }

    /// <summary>
    /// Takes in what a record read found: its entries (remembered, so one that later disappears is written back), what
    /// damaged entries' content names besides, and, at once, the keys they revoke, published to the gate.
    /// </summary>
    private void TakeIn(RevocationRecordReading reading)
    {
        foreach (RevocationEntry entry in reading.Entries)
        {
            _known.TryAdd(entry.FileName, entry);
        }

        foreach (RevocationEntry other in reading.Doubtful)
        {
            if (other.Key is { } key)
            {
                _doubtful.Add(key);
            }
            else if (other.Before is { } before && !_doubtfulBefore.Contains(before))
            {
                _doubtfulBefore.Add(before);
            }
        }

        foreach (string name in reading.Damaged.Where(_loggedDamaged.Add))
        {
            LogEntryDamaged(_logger, name);
        }

        // The record's revocations reach the gate now, even if this check goes no further (the ring unreadable or
        // unprovisioned): a recorded key at once, and a recorded revoke-all for every key whose creation date the last
        // ring read showed.
        _revoked.UnionWith(reading.Entries.Select(e => e.Key).OfType<Guid>());
        foreach (DateTimeOffset cutoff in reading.Entries.Select(e => e.Before).OfType<DateTimeOffset>())
        {
            _revoked.UnionWith(_created.Where(k => k.Value < cutoff).Select(k => k.Key));
        }

        _doubtful.UnionWith(reading.Doubtful.Select(e => e.Key).OfType<Guid>());
        _doubtful.UnionWith(_created.Where(k => _doubtfulBefore.Any(d => k.Value < d)).Select(k => k.Key));
        PublishToGate();
    }

    /// <summary>
    /// Takes in what each record read given up on has found so far, this check's included (#176): every name in its listing
    /// was judged before any file was touched, so a read hung at a file still has every entry its names give. Only refusals
    /// are added, as for a read that failed: such a read never counts as a clean one, so nothing is written back on its
    /// strength and it never reconciles the record. Its worst problem counts once, in the check that first sees it, even if
    /// that check's own read was clean (that read started before the problem was seen); it is never counted again, so only
    /// a clean read that started later clears it (an Invalid stands until then), and one cleared is never replayed. A read
    /// that has returned is taken in once more, with everything it found, and then let go.
    /// </summary>
    private RevocationRecordReading TakeInStuckRecordReads(RevocationRecordReading reading)
    {
        for (int i = _stuckRecordReads.Count - 1; i >= 0; i--)
        {
            StuckRecordRead stuck = _stuckRecordReads[i];

            // Before the snapshot: a call seen to have returned has put everything it found in the sink.
            bool returned = stuck.Call.IsCompleted;
            RevocationRecordReading partial = stuck.Found.Snapshot();
            TakeIn(partial);

            // A sink keeps the first message of its worst problem, so a new message is a problem not yet counted (or a worse one).
            if (partial.Problem is { } problem && !string.Equals(problem, stuck.Counted, StringComparison.Ordinal))
            {
                stuck.Counted = problem;
                if (ContinuationRevocationRecord.Rank(partial.Status) > ContinuationRevocationRecord.Rank(reading.Status))
                {
                    reading = reading with { Status = partial.Status, Problem = problem };
                }
            }

            if (returned)
            {
                _stuckRecordReads.RemoveAt(i);
            }
        }

        return reading;
    }

    /// <summary>A record read given up on, what it has found so far, and the problem of it already counted. The cycle's only.</summary>
    private sealed class StuckRecordRead(Task call, RevocationRecordSink found)
    {
        public Task Call { get; } = call;

        public RevocationRecordSink Found { get; } = found;

        public string? Counted { get; set; }
    }

    private static string? DamagedProblem(IReadOnlyList<string> damaged) => damaged switch
    {
        [] => null,
        [var one] => $"Revocation record entry {one} (in {RevocationsSetting}) is damaged or can't be read: it is honoured from its name, and this replica doesn't repair it. Rebuild its content from its name, or let this replica read it; see the recovery runbook.",
        _ => $"Revocation record entries {string.Join(", ", damaged.Take(5))}{(damaged.Count > 5 ? ", ..." : string.Empty)} (in {RevocationsSetting}) are damaged or can't be read: each is honoured from its name, and this replica doesn't repair them. Rebuild their content from their names, or let this replica read them; see the recovery runbook.",
    };

    /// <summary>
    /// Places the record if that hasn't been done, then reads it; each call bounded by the record timeout. A record that
    /// can't be placed yet isn't read. Any failure is an unavailable record, never a failed check: the ring is still read.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The record is separate storage; whatever it throws must leave the ring check running, so revocations made there are still seen.")]
    private RevocationRecordReading ReadBounded(IContinuationRevocationRecord record)
    {
        try
        {
            if (!_recordPlaced)
            {
                if (CallRecord(() => ContinuationKeyRingPlacement.Place(_settings.Directory!.FullName, _settings.Revocations!.FullName), out RevocationRecordPlacement placement) is { } stuck)
                {
                    return RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, stuck);
                }

                switch (placement)
                {
                    case RevocationRecordPlacement.InsideRing:
                        Placed(placement);
                        return RevocationRecordReading.Failed(RevocationRecordStatus.Invalid, RecordInsideRingMessage);
                    case RevocationRecordPlacement.Unknown:
                        return RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, ContinuationRevocationRecord.NotProvisioned);
                    case RevocationRecordPlacement.RingNotProvisioned:
                        return RevocationRecordReading.Failed(
                            RevocationRecordStatus.Unavailable,
                            $"The revocation record ({RevocationsSetting}) can't be placed until the ring is provisioned. {ContinuationKeyRingRepository.NotProvisioned}");
                    default:
                        Placed(placement);
                        break;
                }
            }

            // What the read finds goes into a sink of its own as it goes: one that hangs at a file is given up on but kept,
            // so this check and each later one take in what it found (every name, judged before any file is touched).
            var found = new RevocationRecordSink();
            return CallRecord(() => record.Read(found), out RevocationRecordReading reading, overrun: call => _stuckRecordReads.Add(new StuckRecordRead(call, found))) is { } problem
                ? RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, problem)
                : reading;
        }
        catch (Exception ex)
        {
            return RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, $"The revocation record ({RevocationsSetting}) can't be read ({ex.GetType().Name}).");
        }
    }
    /// <summary>
    /// Runs one call to the revocation record off the cycle, for at most the record timeout (or what is left of this
    /// check's budget). A call that overruns is abandoned, and no other starts until it returns, so a hung mount never piles
    /// up calls or threads. A call stuck past the ceiling may be replaced, so a record that recovers is used again without
    /// a restart; but never more than two calls are outstanding, the startup check included: past that the record stays
    /// unavailable until one returns or the host restarts.
    /// </summary>
    /// <param name="call">The call, which touches no state of the cycle's.</param>
    /// <param name="result">What it returned.</param>
    /// <param name="timeout">How long to wait, if not the record timeout.</param>
    /// <param name="overrun">Told, on the cycle's thread, of a call that was started and then given up on.</param>
    /// <returns><see langword="null"/> when the call returned (its exception, if any, propagates); otherwise why not.</returns>
    private string? CallRecord<T>(Func<T> call, out T result, TimeSpan? timeout = null, Action<Task>? overrun = null)
    {
        result = default!;
        if (_recordCall is { IsCompleted: false })
        {
            if (Stopwatch.GetElapsedTime(_recordCallStarted) < _timing.RecordStuckCeiling)
            {
                return $"The revocation record ({RevocationsSetting}) didn't answer: an earlier call to it hasn't returned yet.";
            }

            if (Volatile.Read(ref _outstandingRecordCalls) >= MaxOutstandingRecordCalls)
            {
                if (!_loggedRecordCallCap)
                {
                    _loggedRecordCallCap = true;
                    LogRecordCallsExhausted(_logger, MaxOutstandingRecordCalls);
                }

                return $"The revocation record ({RevocationsSetting}) didn't answer: {MaxOutstandingRecordCalls} calls to it are stuck; restart the replica once its storage answers.";
            }

            LogRecordCallStuck(_logger, _timing.RecordStuckCeiling.TotalMinutes);
        }

        // Observed from the start: the call may be abandoned by the timeout below, or with the whole cycle at shutdown.
        Task<T> task = TrackRecordCall(Task.Run(call, CancellationToken.None));
        TimeSpan limit = timeout ?? _timing.RecordTimeout;
        bool returned;
        try
        {
            returned = task.Wait(limit, CancellationToken.None);
        }
        catch (AggregateException)
        {
            returned = true;
        }

        if (!returned)
        {
            overrun?.Invoke(task);
            return $"The revocation record ({RevocationsSetting}) didn't answer within {limit.TotalSeconds:0.#} s.";
        }

        result = task.GetAwaiter().GetResult();
        return null;
    }

    /// <summary>Makes a record call the one tracked, counted until it returns, and observed if it is abandoned.</summary>
    private Task<T> TrackRecordCall<T>(Task<T> call)
    {
        Interlocked.Increment(ref _outstandingRecordCalls);
        _ = call.ContinueWith(
            _ => Interlocked.Decrement(ref _outstandingRecordCalls), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _recordCallStarted = Stopwatch.GetTimestamp();
        _recordCall = ObserveIfAbandoned(call);
        return call;
    }

    /// <summary>
    /// Runs one ring call off the cycle and waits for it at most <paramref name="limit"/> (or, with none, all that is left
    /// of this check's ring budget). The call is <paramref name="call"/> applied to <paramref name="state"/>: a static
    /// function, so it can't touch this object; it only does I/O and returns what it got. A call that overruns is given up
    /// on and the check ends there (<see cref="RingStalled"/>); <paramref name="overrun"/>, run on the cycle first, may hand
    /// it what must outlive the check (a lock a write under it still needs) or keep what it reads, and returns what the call
    /// is counted outstanding until: the call itself, or the release of what it was handed.
    /// </summary>
    /// <returns>What the call returned; its exception, if any, propagates.</returns>
    /// <exception cref="RingStalled">The call overran, or the budget was spent before it could start.</exception>
    private T CallRing<TState, T>(string what, TState state, Func<TState, T> call, TimeSpan? limit, Func<Task<T>, Task>? overrun = null)
    {
        // Only the time spent waiting for ring calls is spent from the budget: the record's capture, the settle wait for
        // Data Protection's refresh and the cycle's own work between calls are not ring work.
        TimeSpan left = _ringBudgetLeft;
        TimeSpan wait = limit is { } most && most < left ? most : left;
        if (wait <= TimeSpan.Zero)
        {
            throw new RingStalled($"The continuation key ring didn't answer: the {_timing.RingBudget.TotalSeconds:0.#} s for this part of the check ran out before {what}.");
        }

        long started = Stopwatch.GetTimestamp();
        Task<T> task = ObserveIfAbandoned(Task.Run(() => call(state), CancellationToken.None));
        bool returned;
        try
        {
            returned = task.Wait(wait, CancellationToken.None);
        }
        catch (AggregateException)
        {
            returned = true;
        }
        finally
        {
            _ringBudgetLeft -= Stopwatch.GetElapsedTime(started);
        }

        if (!returned)
        {
            CountOutstanding(overrun?.Invoke(task) ?? task, what, started);
            throw new RingStalled($"The continuation key ring didn't answer: {what} took longer than {wait.TotalSeconds:0.#} s.");
        }

        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Counts a ring call given up on as outstanding until <paramref name="until"/> completes; the continuation that uncounts
    /// it is the only write to the count from another thread. With <paramref name="what"/>, it is the call the ceiling is
    /// measured from and readiness names; without, it only counts (a release that follows a call already named).
    /// </summary>
    private void CountOutstanding(Task until, string? what, long started)
    {
        // Counted before the continuation is registered: one that has completed meanwhile runs at once and uncounts it.
        Interlocked.Increment(ref _ringCallsOutstanding.Value);
        _ = until.ContinueWith(
            static (_, count) => Interlocked.Decrement(ref ((System.Runtime.CompilerServices.StrongBox<int>)count!).Value),
            _ringCallsOutstanding,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        if (what is not null)
        {
            _stuckRingCallStarted = started;
            _stuckRingCall = what;
        }
    }

    /// <summary>
    /// Whether this check may call the ring. While a call given up on is outstanding, no other is made until it has been
    /// stuck for the ceiling; then one replacement may be, but never more than two are outstanding: past that the ring
    /// isn't called until one returns or the host restarts.
    /// </summary>
    /// <returns><see langword="null"/> when it may; otherwise why not, naming the call, for readiness.</returns>
    private string? RingBusy()
    {
        int outstanding = Volatile.Read(ref _ringCallsOutstanding.Value);
        if (outstanding == 0)
        {
            return null;
        }

        if (Stopwatch.GetElapsedTime(_stuckRingCallStarted) < _timing.RingStuckCeiling)
        {
            return $"The continuation key ring didn't answer: an earlier call to it ({_stuckRingCall}) hasn't returned yet.";
        }

        if (outstanding >= MaxOutstandingRingCalls)
        {
            if (!_loggedRingCallCap)
            {
                _loggedRingCallCap = true;
                LogRingCallsExhausted(_logger, MaxOutstandingRingCalls);
            }

            return $"The continuation key ring didn't answer: {MaxOutstandingRingCalls} calls to it are stuck; restart the replica once its storage answers.";
        }

        if (_loggedStuckRingCall != _stuckRingCallStarted)
        {
            _loggedStuckRingCall = _stuckRingCallStarted;
            LogRingCallStuck(_logger, _stuckRingCall!, _timing.RingStuckCeiling.TotalMinutes);
        }

        return null;
    }

    /// <summary>
    /// Whether a ring call given up on hasn't returned yet. No ring write (a key revoked or created) is made meanwhile: one
    /// already issued may still finish, and that can't be recalled.
    /// </summary>
    private bool RingCallOutstanding => Volatile.Read(ref _ringCallsOutstanding.Value) > 0;

    /// <summary>
    /// A write under the ring lock overran: the lock is not released when the check moves on, but once that write returns,
    /// so no peer can take the lock and write while ours may still land. The release runs on the thread pool, never on the
    /// cycle (not even when the write returned meanwhile), and a failure of it is observed.
    /// </summary>
    /// <returns>The release, which the write is counted outstanding until.</returns>
    private Task ReleaseWhenReturned(Task write, FileStream held) =>
        ObserveIfAbandoned(write.ContinueWith(
            static (_, state) =>
            {
                (FileStream lockFile, ContinuationKeyRingRepository ring) = ((FileStream, ContinuationKeyRingRepository))state!;
                Release(lockFile, ring);
            },
            (held, _repository!),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default));

    /// <summary>
    /// Releases the ring lock once the work under it is done, as one bounded ring call: closing a file on a network share is
    /// a round trip (on Linux, an unlock and a close), and may hang like any other. If it overruns it is counted outstanding
    /// and the ring's part of the check ends there; the lock is released whenever the close returns.
    /// </summary>
    /// <exception cref="RingStalled">The release overran.</exception>
    private void ReleaseLock(FileStream held) =>
        _ = CallRing(
            "releasing its lock",
            (Lock: held, Ring: _repository!),
            static release =>
            {
                Release(release.Lock, release.Ring);
                return true;
            },
            _timing.RingCallTimeout);

    /// <summary>
    /// The work under the ring lock stalled or failed, and no write of ours is still in flight: the lock is released at once,
    /// off the cycle, and not waited for (a read given up on never holds it). The release is counted outstanding until it
    /// returns, like any ring call, and a failure of it is observed.
    /// </summary>
    private void ReleaseOffTheCycle(FileStream held)
    {
        bool first = Volatile.Read(ref _ringCallsOutstanding.Value) == 0;
        Task release = ObserveIfAbandoned(Task.Factory.StartNew(
            static state =>
            {
                (FileStream lockFile, ContinuationKeyRingRepository ring) = ((FileStream, ContinuationKeyRingRepository))state!;
                Release(lockFile, ring);
            },
            (held, _repository!),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default));
        CountOutstanding(release, first ? "releasing its lock" : null, Stopwatch.GetTimestamp());
    }

    /// <summary>Releases the ring lock: closes its file.</summary>
    private static void Release(FileStream held, ContinuationKeyRingRepository ring)
    {
        ring.Releasing?.Invoke();
        held.Dispose();
    }

    /// <summary>
    /// Refuses whatever the ring reads given up on have found since: each later check takes a snapshot of each one's sink,
    /// and once more after it returns. Only revocations are taken; nothing else a late read saw is used.
    /// </summary>
    private void TakeInPendingReads()
    {
        for (int i = _pendingReads.Count - 1; i >= 0; i--)
        {
            (Task call, RingReadSink sink) = _pendingReads[i];

            // Whether it had returned before the snapshot: if so, the snapshot holds everything it read.
            bool returned = call.IsCompleted;
            TakeInRevocationsFound(sink);
            if (returned)
            {
                _pendingReads.RemoveAt(i);
            }
        }
    }

    /// <summary>A ring call that overran, or a check whose ring budget ran out: the check ends there, as in a ring outage.</summary>
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private control flow out of one check; only ever thrown with its message.")]
    [SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Private control flow out of one check; never escapes the cycle.")]
    private sealed class RingStalled(string message) : Exception(message);

    /// <summary>
    /// Revokes on the share, under the ring lock, each key the record revokes but the ring holds unrevoked: ring work,
    /// done before any key is created and before the record is written. Keys known only from damaged content or from
    /// a mistaken future revoke-all are never revoked on the share. None of this decides what the gate refuses, which was
    /// published before.
    /// </summary>
    /// <returns>Whether a key was revoked on the share, so the ring must be read again.</returns>
    private bool ReRevoke(IKeyManager keys, IReadOnlyCollection<IKey> all, bool writable, List<string> warnings)
    {
        IKey[] reinstated = _record is null ? [] : [.. all.Where(k => !k.IsRevoked && _revoked.Contains(k.KeyId))];

        // Checked again just before the lock file may be created: the share may have been unmounted since the first look,
        // and nothing is created in an empty mountpoint.
        if (reinstated.Length == 0 || !writable || !Provisioned(_repository!))
        {
            // A read-only ring refuses the key here and is already reported; a writable peer revokes it on the share.
            _reRevokeLockMisses = 0;
            return false;
        }

        // No ring write while a ring call given up on may still land (a write, perhaps, under a lock it still holds).
        (FileStream? held, Created refused) = RingCallOutstanding ? (null, Created.OwnCallStuck) : TakeLock();
        if (held is null)
        {
            // Our own call, not the lock: named, and no lock miss.
            if (refused == Created.OwnCallStuck)
            {
                warnings.Add($"{Waiting}: revoking it on the share waits until {OwnCallOutstanding}.");
                return false;
            }

            if (refused == Created.Busy && ++_reRevokeLockMisses >= SuccessorLockMissesReported)
            {
                warnings.Add($"{Waiting}: the ring lock has been unavailable for {_reRevokeLockMisses} checks.");
            }

            return false;
        }

        _reRevokeLockMisses = 0;
        bool handedOver = false;
        bool reRevoked;
        try
        {
            reRevoked = RevokeHolding();
        }
        catch
        {
            // Stalled or failed under the lock: released off the cycle at once, and not waited for; only a revocation of
            // ours still in flight keeps it held (handed over).
            if (!handedOver)
            {
                ReleaseOffTheCycle(held);
            }

            throw;
        }

        // No exception is in flight here, so a release that overruns ends the ring's part of the check and masks nothing.
        ReleaseLock(held);
        return reRevoked;

        bool RevokeHolding()
        {
            bool revokedAny = false;
            foreach (IKey key in reinstated)
            {
                try
                {
                    _ = CallRing(
                        "revoking a key on the share",
                        (Keys: keys, Key: key.KeyId),
                        static revoke =>
                        {
                            revoke.Keys.RevokeKey(revoke.Key, "Recorded in the continuation key ring's revocation record.");
                            return true;
                        },
                        _timing.RingCallTimeout,
                        overrun: write =>
                        {
                            handedOver = true;
                            return ReleaseWhenReturned(write, held);
                        });
                    revokedAny = true;
                    LogKeyReRevoked(_logger, key.KeyId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogReRevokeFailed(_logger, key.KeyId, ex.GetType().Name);
                    warnings.Add($"{Waiting}: revoking it on the share failed; retried every check.");
                }
            }

            return revokedAny;
        }
    }

    /// <summary>
    /// Records each revocation the record lacks and writes back each entry that disappeared from it, without the ring
    /// lock: entries are created only when absent, in one step, so replicas writing the same one agree, and a file already
    /// there (even a damaged one) is never overwritten. All the writes of one check share one record timeout.
    /// </summary>
    /// <returns>Warnings for readiness: writes that couldn't be done this check and are retried on the next.</returns>
    private List<string> RecordRevocations(IReadOnlyList<RevocationEntry> missing)
    {
        if (_record is null || _recordState.Status != RevocationRecordStatus.Read)
        {
            return [];
        }

        // What the record lacks: every revoke-all cutoff the ring has shown (up to the skew window), whether or not it covers
        // a key the ring holds now, and every key this replica refuses for good, whether or not the ring holds it now.
        bool Recorded(Guid id) => _known.Values.Any(e => e.Key == id || (_created.TryGetValue(id, out DateTimeOffset created) && e.Revokes(id, created)));
        DateTimeOffset[] cutoffs = [.. _ringCutoffs.Where(d => !_known.Values.Any(e => e.Before == d))];
        Guid[] keys = [.. _revoked.Where(id => !Recorded(id) && !cutoffs.Any(d => _created.TryGetValue(id, out DateTimeOffset created) && created < d))];
        return (cutoffs.Length > 0 || keys.Length > 0 || missing.Count > 0) && WriteRecord(_record, cutoffs, keys, missing) is { } unwritten
            ? [$"{Waiting}: {unwritten}"]
            : [];
    }

    private const string RevocationsSetting = ContinuationRevocationRecord.Setting;

    private const string Waiting = "A revocation waits to be recorded or applied to the ring; this replica refuses it meanwhile";

    /// <summary>Records the ring's new revocations and writes back missing entries, each write bounded.</summary>
    /// <returns><see langword="null"/> when everything was written; otherwise why not, for readiness.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The record is separate storage, as for ReadBounded: whatever its writes throw is an unwritten revocation retried next check, never a failed check, and never hides the ring's own failure when the capture runs after it.")]
    private string? WriteRecord(IContinuationRevocationRecord record, DateTimeOffset[] cutoffs, Guid[] keys, IReadOnlyList<RevocationEntry> missing)
    {
        try
        {
            // A revoke-all is recorded as one, so a key a restore brings back that it covers is refused too. One dated beyond
            // the skew window is a mistake, not a revocation to keep: it never joins the cutoffs, nor the keys only it
            // revokes the lasting set, so neither is recorded, and no key is created while it stands.
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var writes = new List<(RevocationEntry Entry, bool WrittenBack)>();
            writes.AddRange(cutoffs.Select(d => (RevocationEntry.ForBefore(d, now), false)));
            writes.AddRange(keys.Select(id => (RevocationEntry.ForKey(id, now), false)));
            writes.AddRange(missing.Select(e => (e, true)));
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < writes.Count; i++)
            {
                (RevocationEntry entry, bool writtenBack) = writes[i];
                TimeSpan left = _timing.RecordTimeout - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero)
                {
                    return $"the revocation record ({RevocationsSetting}) is slow: {writes.Count - i} write(s) wait for the next check.";
                }

                if (CallRecord(() => { record.Write(entry); return true; }, out _, left) is { } stuck)
                {
                    return stuck;
                }

                _known.TryAdd(entry.FileName, entry);
                if (writtenBack)
                {
                    LogEntryWrittenBack(_logger, entry.FileName);
                }
                else
                {
                    LogRevocationRecorded(_logger, entry.FileName);
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            LogRecordWriteFailed(_logger, ex.GetType().Name);
            return $"the revocation record ({RevocationsSetting}) can't be written; retried every check.";
        }
    }

    /// <summary>
    /// A revoke-all, in the ring or the record, or one this replica has seen in the ring before (within the skew window it
    /// counts as now and is remembered, even once gone from the ring), dated after this replica's clock: it revokes every key
    /// created before then, so a key created now would be revoked at once, and the next check would create another.
    /// </summary>
    /// <exception cref="IOException">The ring's revocation elements couldn't be told apart in the latest read of its keys.</exception>
    private DateTimeOffset? FutureRevokeAll(DateTimeOffset now) =>
        (_ringRevocations ?? throw new IOException("The continuation key ring's revocation elements can't be read."))
            .RevokeAll.Concat(_ringCutoffs).Concat(_known.Values.Select(e => e.Before).OfType<DateTimeOffset>()).Concat(_doubtfulBefore)
            .Where(d => d > now).Max(d => (DateTimeOffset?)d);

    /// <summary>Judges where the record sits at startup; one that can't be judged in time is left to the cycle.</summary>
    /// <exception cref="InvalidOperationException">The record is the ring directory, or inside it.</exception>
    private async Task PlaceRecordAtStartupAsync(CancellationToken cancellationToken)
    {
        RevocationRecordPlacement placement;
        try
        {
            placement = await TrackRecordCall(Task.Run(() => ContinuationKeyRingPlacement.Place(_settings.Directory!.FullName, _settings.Revocations!.FullName), CancellationToken.None))
                .WaitAsync(_timing.RecordTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // The cycle judges it before the record is first read, and the replica isn't ready until it has.
            LogCycleFailed(_logger, ex.GetType().Name);
            return;
        }

        if (!Placed(placement))
        {
            throw new InvalidOperationException($"{ContinuationKeyRingSettings.SectionName}: {RecordInsideRingMessage}");
        }
    }

    /// <summary>
    /// Takes in where the record sits. Inside the ring is refused: the ring's backups would hold it, and restoring one
    /// would roll it back too. On the ring's storage it is allowed, with a warning. A marker without an id can't be placed
    /// yet; the record isn't provisioned until it has one, and it is placed then.
    /// </summary>
    /// <returns>Whether the record may be used.</returns>
    private bool Placed(RevocationRecordPlacement placement)
    {
        switch (placement)
        {
            case RevocationRecordPlacement.InsideRing:
                return false;
            case RevocationRecordPlacement.SameShare:
                LogRecordOnRingShare(_logger);
                break;
        }

        _recordPlaced = placement is RevocationRecordPlacement.Separate or RevocationRecordPlacement.SameShare;
        return true;
    }

    private const string RecordInsideRingMessage =
        "RevocationsPath must not be the ring directory or inside it (its ignixa-revocations.id marker was found in the ring): the ring's backups would hold the record.";
    private Created TryCreateUnderLock(IKeyManager keys, IDefaultKeyResolver resolver)
    {
        // Checked again just before the lock file may be created: the share may have been unmounted since the first look.
        // No ring write while a ring call given up on may still land.
        if (!Provisioned(_repository!))
        {
            return Created.Done;
        }

        (FileStream? gate, Created refused) = RingCallOutstanding ? (null, Created.OwnCallStuck) : TakeLock();
        if (gate is null)
        {
            return refused;
        }

        bool handedOver = false;
        Created created;
        try
        {
            created = CreateHolding();
        }
        catch
        {
            // Stalled or failed under the lock (a read or the marker check overran, say): released off the cycle at once,
            // and not waited for; only a key creation of ours still in flight keeps it held (handed over).
            if (!handedOver)
            {
                ReleaseOffTheCycle(gate);
            }

            throw;
        }

        // No exception is in flight here, so a release that overruns ends the ring's part of the check and masks nothing.
        ReleaseLock(gate);
        return created;

        Created CreateHolding()
        {
            // The share may have been unmounted, and another replica may have created the key, since the first look.
            if (!Provisioned(_repository!))
            {
                return Created.Done;
            }

            Need need = Assess(keys, resolver, out IKey? current, out string? clock, out IReadOnlyCollection<IKey> all);

            // A peer's revocation seen here must reach Data Protection before a write that may fail or hang.
            Observe(all);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // A revoke-all a peer dated after the clock since the first look would revoke the new key at once.
            if (need != Need.Nothing && FutureRevokeAll(now) is not null)
            {
                return Created.Done;
            }

            TimeSpan lifetime = _services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime;
            (DateTimeOffset Activation, string Kind)? creating = need == Need.First && clock is null ? (now, "first")
                : need == Need.Successor ? (current!.ExpirationDate, "successor")
                : null;
            if (creating is { } create)
            {
                // A write that overruns keeps the lock until it returns: it may still add the key, as a peer's would be.
                _ = CallRing(
                    "creating a key",
                    (Keys: keys, Activation: create.Activation, Expiration: now + lifetime),
                    static write => write.Keys.CreateNewKey(write.Activation, write.Expiration),
                    _timing.RingCallTimeout,
                    overrun: write =>
                    {
                        handedOver = true;
                        return ReleaseWhenReturned(write, gate);
                    });
                LogKeyCreated(_logger, create.Kind);
            }

            return Created.Done;
        }
    }

    /// <summary>Whether the operator's marker is present, as one bounded ring call.</summary>
    private bool Provisioned(ContinuationKeyRingRepository repository) =>
        CallRing("checking its marker", repository, static ring => ring.IsProvisioned, _timing.RingCallTimeout);

    /// <summary>
    /// Takes the ring lock, as one bounded ring call. One taken after the call was given up on is released at once, off the
    /// cycle; the call is counted outstanding until then.
    /// </summary>
    private (FileStream? Held, Created Refused) TakeLock() =>
        CallRing(
            "taking its lock",
            LockPath,
            static path => TryLock(path),
            _timing.RingCallTimeout,
            overrun: late => ObserveIfAbandoned(late.ContinueWith(
                static (taken, ring) =>
                {
                    if (taken.IsCompletedSuccessfully && taken.Result.Held is { } held)
                    {
                        Release(held, (ContinuationKeyRingRepository)ring!);
                    }
                },
                _repository!,
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default)));

    private static (FileStream? Held, Created Refused) TryLock(string lockPath)
    {
        try
        {
            // FileShare.None is a share mode on Windows and flock on Linux; either ends with the holder's process.
            return (ContinuationKeyRingRepository.CreateOwnerOnly(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), Created.Done);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, Created.Unwritable);
        }
        catch (IOException)
        {
            return (null, Created.Busy);
        }
    }

    /// <summary>Whether this replica can write a key: a probe file can be created and the lock file opened for writing.</summary>
    private static bool CanWrite(string directory, string lockPath)
    {
        try
        {
            using (new FileStream(
                System.IO.Path.Combine(directory, $"probe-{Guid.NewGuid():N}.tmp"),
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
            using var lockFile = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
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
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        (string? exposed, bool groupMayRead) = (null, false);
        ContinuationKeyRingRepository repository = _repository!;
        string directory = _settings.Directory!.FullName;
        long started = Stopwatch.GetTimestamp();
        Task<(string? Exposed, bool GroupMayRead)> scan = ObserveIfAbandoned(Task.Run(() => repository.IsProvisioned ? ScanForExposure(directory, repository) : (null, false), CancellationToken.None));
        try
        {
            (exposed, groupMayRead) = await scan.WaitAsync(StartupCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            // Given up on, but still a call to the ring: counted outstanding until it returns, as any of the cycle's, so
            // never more than two are (before the loop starts, so the cycle doesn't race this). The cycle checks again.
            CountOutstanding(scan, "scanning its keys for exposure", started);
            LogCycleFailed(_logger, ex.GetType().Name);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The ring may be briefly unreachable; the cycle checks again before the replica is ready.
            LogCycleFailed(_logger, ex.GetType().Name);
            return;
        }

        if (groupMayRead)
        {
            LogExposedToGroup(_logger);
        }

        if (exposed is not null)
        {
            throw new InvalidOperationException($"{ContinuationKeyRingSettings.SectionName}: {ContinuationKeyRingReadiness.ExposedMessage}");
        }
    }

    /// <summary>
    /// Finds a key file that is a symbolic link, or a plaintext key file (a <c>key</c> element holding its master key
    /// unencrypted, whatever the certificate setting) that other users may read, judged on the file alone (Linux). A key
    /// the group may read is only logged. Encrypted keys, revocations and unparseable files are not its concern; the
    /// cycle handles malformed elements.
    /// </summary>
    /// <param name="ring">The ring directory, as configured (the path the repository reads too).</param>
    /// <param name="repository">The ring's repository, for its test hook.</param>
    /// <returns>The offending file's name, or <see langword="null"/>; and whether a plaintext key the group may read was found.</returns>
    private static (string? Exposed, bool GroupMayRead) ScanForExposure(string ring, ContinuationKeyRingRepository repository)
    {
        repository.Scanning?.Invoke();
        // A fresh object, because FileSystemInfo caches its first stat and an operator's chmod must be seen on the next cycle.
        var directory = new DirectoryInfo(ring);
        bool groupMayRead = false;
        foreach (FileInfo file in directory.EnumerateFiles("*.xml"))
        {
            FileExposure exposure = ContinuationKeyRingRepository.ExposureOf(file);
            if (exposure == FileExposure.Link)
            {
                return (file.Name, groupMayRead);
            }

            if (exposure == FileExposure.None || !IsPlaintextKey(file))
            {
                continue;
            }

            if (exposure == FileExposure.Others)
            {
                return (file.Name, groupMayRead);
            }

            groupMayRead = true;
        }

        return (null, groupMayRead);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "No revocation record is configured (Federation:KeyRing:RevocationsPath): restoring the key ring from a backup reinstates every key revoked since the backup.")]
    private static partial void LogRecordUnconfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The revocation record is on the same share as the key ring: restoring that whole share rolls the record back with the ring and defeats it. Keep it on separate storage.")]
    private static partial void LogRecordOnRingShare(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The revocation record's directory or an entry can be written by users other than the gateway's: whoever can write there can remove a revocation before a restart. Restrict it to the gateway's user where the storage allows.")]
    private static partial void LogRecordWritableByOthers(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A call to the revocation record has been stuck for over {Minutes} minutes; starting one replacement. The stuck call stays abandoned; a host restart frees it.")]
    private static partial void LogRecordCallStuck(ILogger logger, double minutes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Calls} calls to the revocation record (Federation:KeyRing:RevocationsPath) are stuck; no more are made, and the record stays unavailable until one returns or the replica restarts.")]
    private static partial void LogRecordCallsExhausted(ILogger logger, int calls);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Problem} The check's ring work ends there, as in a ring outage; the revocation record is still read and written.")]
    private static partial void LogRingStalled(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A call to the continuation key ring ({Call}) has been stuck for over {Minutes} minutes; one replacement may be made. The stuck call stays abandoned; a host restart frees it.")]
    private static partial void LogRingCallStuck(ILogger logger, string call, double minutes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Calls} calls to the continuation key ring (Federation:KeyRing:Path) are stuck; no more are made until one returns or the replica restarts.")]
    private static partial void LogRingCallsExhausted(ILogger logger, int calls);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revocation record entry {Entry} (Federation:KeyRing:RevocationsPath) is damaged; it is honoured from its name and left as it is. Rebuild its content from its name.")]
    private static partial void LogEntryDamaged(ILogger logger, string entry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The revocation record can't be used: {Problem}")]
    private static partial void LogRecordRefused(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recorded revocation {Entry} in the revocation record.")]
    private static partial void LogRevocationRecorded(ILogger logger, string entry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revocation record entry {Entry} disappeared; wrote it back.")]
    private static partial void LogEntryWrittenBack(ILogger logger, string entry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The revocation record can't be written ({Failure}); retried every check.")]
    private static partial void LogRecordWriteFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Continuation key {Key} is revoked in the revocation record but not in the ring (a restored ring?); revoked it on the share again.")]
    private static partial void LogKeyReRevoked(ILogger logger, Guid key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revoking recorded continuation key {Key} on the share failed ({Failure}); it stays refused here and is retried every check.")]
    private static partial void LogReRevokeFailed(ILogger logger, Guid key, string failure);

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

        /// <summary>Not tried: a ring call this replica gave up on is still outstanding, and may still land.</summary>
        OwnCallStuck,
    }

    /// <summary>Why a ring write waits on this replica's own call: names the call, never the lock or a peer.</summary>
    private string OwnCallOutstanding => $"an earlier call to the continuation key ring ({_stuckRingCall}) hasn't returned yet";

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
