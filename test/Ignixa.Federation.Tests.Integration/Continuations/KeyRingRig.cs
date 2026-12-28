using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>Hosts and fixtures for the shared continuation key ring tests (design §7.4.1).</summary>
internal static class KeyRingRig
{
    public const string PagedQuery = "/Patient?name=Orchid&_count=1";

    /// <summary>A cycle fast enough for a test to watch several passes.</summary>
    public static readonly ContinuationKeyRingTiming Fast = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)) { RecordTimeout = TimeSpan.FromSeconds(2) };

    /// <summary>The shared ring's repository a replica reads through, to hold or slow its reads.</summary>
    public static ContinuationKeyRingRepository RingRepositoryOf(SearchHost replica) =>
        (ContinuationKeyRingRepository)replica.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<KeyManagementOptions>>().Value.XmlRepository!;

    /// <summary>
    /// Waits until a check that started after this call has completed and left the replica serving the current key: the
    /// ring checked, no lag. <see cref="IssuedUnderAsync"/> can return as soon as Data Protection's own refresh loads a new
    /// key, while a check that probed before the load is still under way: the state then is the one published before the
    /// key existed (Healthy, say), and that check may yet publish a lag. Only a probe clears a lag, and a ring outage stops
    /// the probes, so an outage started then would report the lag ahead of the outage for as long as it lasts. A status
    /// alone proves nothing: it may predate the key. Call this before starting an outage after a new key.
    /// </summary>
    public static Task CaughtUpAsync(SearchHost replica) =>
        AfterACheckStartedLaterAsync(
            replica, state => state is { Outcome: KeyRingOutcome.Checked, Behind: null }, "leave the replica caught up (the ring checked, no lag)");

    /// <summary>
    /// The replica's health once a check that started after this call has completed. A status read at once may be one
    /// published before the event a test has just caused; this one is from a check that saw it.
    /// </summary>
    public static async Task<HealthCheckResult> HealthAfterACheckAsync(SearchHost replica)
    {
        await AfterACheckStartedLaterAsync(replica, _ => true, "complete");
        return await KeyRingHealthAsync(replica);
    }

    /// <summary>Waits until a check that started after this call reports the replica Healthy.</summary>
    public static Task HealthyAfterACheckAsync(SearchHost replica) =>
        AfterACheckStartedLaterAsync(
            replica, state => ContinuationKeyRingReadiness.Decide(state, DateTimeOffset.UtcNow).Readiness.Status == HealthStatus.Healthy, "report Healthy");

    private static async Task AfterACheckStartedLaterAsync(SearchHost replica, Func<KeyRingState, bool> until, string what)
    {
        CheckCounter checks = replica.Services.GetRequiredService<CheckCounter>();
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();

        // Check entered + 1 is the first to start after this call; it has completed once check entered + 2 has started, and
        // every state seen from then on was published by it or a later check. Published states aren't counted: one check
        // can publish more than once.
        int entered = checks.Started;
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (!(checks.Started >= entered + 2 && until(gate.State)))
        {
            guard.IsCancellationRequested.ShouldBeFalse(
                $"timed out waiting for a check started after the call to {what}; checks started {checks.Started - entered} since, state {gate.State.Outcome}, behind: {gate.State.Behind ?? "no"}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Creates a file whose content this process can't read, unreadable from the moment it has its name: it is written and
    /// restricted under a temporary name no reader lists, then renamed into place, so a replica checking meanwhile never
    /// reads its content. The only way to end it is <see cref="UnreadableFile.Remove"/>, which takes the name away first.
    /// </summary>
    public static UnreadableFile WriteUnreadable(string path, byte[] content)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        SharedFiles.WriteAllBytes(temporary, content);
        DenyReading(temporary);
        File.Move(temporary, path);
        Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes(path), "reading stays denied once the file has its name");
        return new UnreadableFile(path);
    }

    /// <summary>
    /// A file made by <see cref="WriteUnreadable"/>. It is never readable under any name: <see cref="Remove"/> renames it out
    /// of every listed name and deletes it while it is still unreadable, so a replica checking meanwhile never reads its
    /// content, not even through an open that resolved the old name before the rename. Deleting needs no right to read it
    /// (on Unix only the directory's permission; on Windows the deny covers reading data, not deleting); reading is given
    /// back only where the delete is refused anyway, and then the delete is retried.
    /// </summary>
    public sealed class UnreadableFile(string path)
    {
        private bool _removed;

        /// <summary>Takes the file's name away, then deletes it while it is still unreadable.</summary>
        public void Remove()
        {
            if (_removed)
            {
                return;
            }

            _removed = true;
            string temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
            File.Move(path, temporary);
            try
            {
                SharedFiles.Delete(temporary);
            }
            catch (UnauthorizedAccessException)
            {
                GiveBackReading(temporary);
                SharedFiles.Delete(temporary);
            }
        }
    }

    /// <summary>Takes away this process's right to read a file's content (its name stays listed); returns how to give it back.</summary>
    public static Action DenyReading(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(file);
            FileSecurity security = info.GetAccessControl();
            security.AddAccessRule(ReadingDenied());
            info.SetAccessControl(security);
        }
        else
        {
            Assert.SkipWhen(Environment.UserName == "root", "Root ignores file permissions.");
            File.SetUnixFileMode(file, UnixFileMode.UserWrite);
        }

        return () => GiveBackReading(file);
    }

    private static void GiveBackReading(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(file);
            FileSecurity security = info.GetAccessControl();
            security.RemoveAccessRule(ReadingDenied());
            info.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileSystemAccessRule ReadingDenied() =>
        new(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);

    public static SearchHost Replica(
        RingDirectory ring,
        CertificateFile? certificate = null,
        bool waitForReadiness = true,
        ContinuationKeyRingTiming? timing = null,
        CertificateFile[]? previous = null,
        Action<IServiceCollection>? configureServices = null,
        RecordDirectory? record = null) =>
        SearchHost.Start(setup =>
        {
            setup.WaitForReadiness = waitForReadiness;
            Shared(setup, ring, certificate, previous, record);
            setup.ConfigureServices = services =>
            {
                if (timing is not null)
                {
                    services.AddSingleton(timing);
                }

                configureServices?.Invoke(services);

                // Outermost, so it counts each check as it starts, before anything a test put around the record holds it.
                var checks = new CheckCounter();
                services.AddSingleton(checks);
                if (services.LastOrDefault(d => d.ServiceType == typeof(IContinuationRevocationRecord)) is { ImplementationInstance: IContinuationRevocationRecord record })
                {
                    services.AddSingleton<IContinuationRevocationRecord>(new CountedRecord(record, checks));
                }
            };
        });

    /// <summary>
    /// Counts the key ring cycle's checks as they start: every check begins with exactly one read of the revocation record,
    /// and the cycle runs one check at a time, so a check has completed once the next one has started.
    /// </summary>
    internal sealed class CheckCounter
    {
        private int _started;

        public int Started => Volatile.Read(ref _started);

        public void Start() => Interlocked.Increment(ref _started);
    }

    private sealed class CountedRecord(IContinuationRevocationRecord inner, CheckCounter checks) : IContinuationRevocationRecord
    {
        public RevocationRecordReading Read(RevocationRecordSink found)
        {
            checks.Start();
            return inner.Read(found);
        }

        public void Write(RevocationEntry entry) => inner.Write(entry);
    }

    /// <summary>
    /// Configures the shared ring, with its revocation record: the ring's own unless another is given (a restored ring
    /// keeps the live ring's record, which isn't in the ring's backups).
    /// </summary>
    public static void Shared(
        SearchHostSetup setup, RingDirectory ring, CertificateFile? certificate = null, CertificateFile[]? previous = null, RecordDirectory? record = null)
    {
        string section = ContinuationKeyRingSettings.SectionName;
        setup.UseConfiguredKeyRing = setup.Protection is null;
        setup.Settings[$"{section}:Path"] = ring.Path;
        setup.Settings[$"{section}:RevocationsPath"] = (record ?? ring.Record).Path;
        if (certificate is null)
        {
            setup.Settings[$"{section}:AllowUnencryptedKeys"] = "true";
            return;
        }

        setup.Settings[$"{section}:Certificate:Path"] = certificate.Path;
        setup.Settings[$"{section}:Certificate:PasswordEnvironmentVariable"] = certificate.PasswordVariable;
        for (int i = 0; i < (previous?.Length ?? 0); i++)
        {
            setup.Settings[$"{section}:PreviousCertificates:{i}:Path"] = previous![i].Path;
            setup.Settings[$"{section}:PreviousCertificates:{i}:PasswordEnvironmentVariable"] = previous[i].PasswordVariable;
        }
    }

    /// <summary>
    /// Data Protection refreshes its cached ring on an unknown key only for two minutes after start; close that window,
    /// which has no public setting, so an unshared key fails here as it would after two minutes.
    /// </summary>
    public static void CloseRefreshWindow(SearchHost replica)
    {
        object provider = replica.Services.GetRequiredService<IKeyRingProvider>();
        provider.GetType().GetProperty("AutoRefreshWindowEnd", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull().SetValue(provider, DateTime.MinValue);
    }

    public static async Task ShouldRedeemEachOthersLinksAsync(SearchHost[] replicas)
    {
        Array.ForEach(replicas, CloseRefreshWindow);
        for (int i = 0; i < replicas.Length; i++)
        {
            SearchHost issuer = replicas[i];
            SearchHost redeemer = replicas[(i + 1) % replicas.Length];
            SearchResult next = await redeemer.FollowAsync(await FirstNextAsync(issuer));
            next.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    /// <summary>The key id an inline link's token was protected under, read from its Data Protection payload header.</summary>
    public static Guid KeyIdOf(string link)
    {
        string token = System.Web.HttpUtility.ParseQueryString(new Uri(link, UriKind.Absolute).Query)["ct"].ShouldNotBeNull();
        return ContinuationKeyGate.KeyId(System.Buffers.Text.Base64Url.DecodeFromChars(token)).ShouldNotBeNull();
    }

    /// <summary>Issues first pages until one is protected under the given key, as the replica's provider loads it.</summary>
    public static async Task<string> IssuedUnderAsync(SearchHost host, Guid key)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            string link = await FirstNextAsync(host);
            if (KeyIdOf(link) == key)
            {
                return link;
            }

            await Task.Delay(100, guard.Token);
        }
    }

    /// <summary>Waits, bounded, until a file exists: a revocation record entry a replica writes, for example.</summary>
    public static async Task UntilExistsAsync(string path, int seconds = 30)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(seconds));
        while (!File.Exists(path))
        {
            await Task.Delay(50, guard.Token);
        }
    }

    public static async Task<string> FirstNextAsync(SearchHost host)
    {
        SearchResult first = await host.GetAsync(PagedQuery);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        return first.Link("next").ShouldNotBeNull();
    }

    public static async Task<HealthCheckResult> KeyRingHealthAsync(SearchHost host)
    {
        HealthReport report = await host.Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(r => r.Name == ContinuationKeyRing.HealthCheckName, TestContext.Current.CancellationToken);
        HealthReportEntry entry = report.Entries[ContinuationKeyRing.HealthCheckName];
        return new HealthCheckResult(entry.Status, entry.Description);
    }

    /// <summary>Waits until the first cycle has reported, which readiness alone doesn't show for a Degraded ring.</summary>
    public static Task<HealthCheckResult> WaitForCheckedHealthAsync(SearchHost host) =>
        WaitForHealthAsync(host, h => h.Status != HealthStatus.Unhealthy);

    public static async Task<HealthCheckResult> WaitForHealthAsync(
        SearchHost host,
        Func<HealthCheckResult, bool> until,
        int seconds = 30,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(until))] string? what = null)
    {
        var waited = Stopwatch.StartNew();
        HealthCheckResult health;
        while (!until(health = await KeyRingHealthAsync(host)))
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Assert.Fail($"Timed out after {seconds} s waiting until {what}. {Describe(host, health)}");
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return health;
    }

    /// <summary>
    /// What a replica last reported and published, for a wait's failure message: the health it last answered, and the state
    /// its key ring cycle published to the gate, so a wait that times out explains itself.
    /// </summary>
    public static string Describe(SearchHost host, HealthCheckResult? health = null)
    {
        string reported = health is { } h ? $"Last health: {h.Status}: {h.Description ?? "(no description)"}." : string.Empty;
        string published = host.Services.GetService<ContinuationKeyGate>()?.State is { } state
            ? $" Published: outcome {state.Outcome}, loaded until {state.LoadedUntil?.ToString("O", CultureInfo.InvariantCulture) ?? "none"}, behind {state.Behind ?? "none"}, problem {state.Problem ?? "none"}, record {state.Record.Status}, warnings [{string.Join(" | ", state.Warnings)}]."
            : " No shared key ring state.";
        string checks = host.Services.GetService<CheckCounter>() is { } counter ? $" Checks started: {counter.Started}." : string.Empty;
        return reported + published + checks;
    }

    /// <summary>
    /// Replaces the host's key manager with one whose reads can be held, standing in for a hung share call, and whose key
    /// writes can fail, standing in for a full share.
    /// </summary>
    /// <param name="open">Holds every read while reset.</param>
    /// <param name="failWrites">Makes key writes throw while it returns true.</param>
    /// <param name="writesOpen">Holds every key write while reset.</param>
    /// <param name="onRead">Runs before each read.</param>
    /// <param name="frameworkRefreshesOpen">Holds only Data Protection's own ring refreshes while reset, not the cycle's reads.</param>
    /// <param name="failFrameworkRefreshes">
    /// Makes only Data Protection's own ring refreshes throw while it returns true, not the cycle's reads. The framework then
    /// puts back the ring it had cached, for about 2 minutes at a time.
    /// </param>
    /// <param name="frameworkRefreshDelay">Slows only Data Protection's own ring refreshes by this much, as a slow share would.</param>
    /// <param name="afterCycleRead">Runs after each of the key ring cycle's own reads has returned, not Data Protection's.</param>
    /// <param name="cycleReadStarting">Runs as each of the key ring cycle's own reads starts, before anything holds it.</param>
    /// <param name="revokesOpen">Holds every key revocation made through this replica (the cycle's re-revocations) until set.</param>
    public static Action<IServiceCollection> GateKeyReads(
        ManualResetEventSlim open,
        Func<bool>? failWrites = null,
        ManualResetEventSlim? writesOpen = null,
        Action? onRead = null,
        ManualResetEventSlim? frameworkRefreshesOpen = null,
        Func<bool>? failFrameworkRefreshes = null,
        TimeSpan? frameworkRefreshDelay = null,
        Action? afterCycleRead = null,
        Action<IReadOnlyCollection<IKey>>? afterCycleKeys = null,
        Action? cycleReadStarting = null,
        ManualResetEventSlim? revokesOpen = null) => services =>
    {
        ServiceDescriptor ring = services.Last(d => d.ServiceType == typeof(IKeyManager));
        services.AddSingleton<IKeyManager>(sp => new GatedKeyManager(
            (IKeyManager)ring.ImplementationFactory!(sp), open, failWrites ?? (() => false), writesOpen, onRead, frameworkRefreshesOpen, failFrameworkRefreshes, frameworkRefreshDelay, afterCycleRead, afterCycleKeys, cycleReadStarting, revokesOpen));
    };

    /// <summary>
    /// Replaces the revocation record's storage with one whose every call can be held, standing in for a hung record mount.
    /// </summary>
    public static Action<IServiceCollection> GateRecord(RecordGate gate) => services =>
    {
        ServiceDescriptor record = services.Last(d => d.ServiceType == typeof(IContinuationRevocationRecord));
        services.AddSingleton<IContinuationRevocationRecord>(new GatedRecord((IContinuationRevocationRecord)record.ImplementationInstance!, gate));
    };

    private sealed class GatedRecord(IContinuationRevocationRecord inner, RecordGate gate) : IContinuationRevocationRecord
    {
        public RevocationRecordReading Read(RevocationRecordSink found)
        {
            using (gate.Enter())
            {
                RevocationRecordReading reading = inner.Read(found);
                return gate.AfterRead is { } after ? after(reading) : reading;
            }
        }

        public void Write(RevocationEntry entry)
        {
            using (gate.Enter())
            {
                Interlocked.Increment(ref gate.WritesAttempted);
                if (gate.WriteDelay is { } delay)
                {
                    Thread.Sleep(delay);
                }

                if (gate.WriteFault?.Invoke() is { } fault)
                {
                    throw fault;
                }

                inner.Write(entry);
            }
        }
    }

    private sealed class GatedKeyManager(
        IKeyManager inner,
        ManualResetEventSlim open,
        Func<bool> failWrites,
        ManualResetEventSlim? writesOpen,
        Action? onRead,
        ManualResetEventSlim? frameworkRefreshesOpen,
        Func<bool>? failFrameworkRefreshes,
        TimeSpan? frameworkRefreshDelay,
        Action? afterCycleRead,
        Action<IReadOnlyCollection<IKey>>? afterCycleKeys,
        Action? cycleReadStarting,
        ManualResetEventSlim? revokesOpen) : IKeyManager
    {
        public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate)
        {
            writesOpen?.Wait();
            return failWrites() ? throw new IOException("The share is full.") : inner.CreateNewKey(activationDate, expirationDate);
        }

        public IReadOnlyCollection<IKey> GetAllKeys()
        {
            if (cycleReadStarting is not null && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                cycleReadStarting();
            }

            open.Wait();
            onRead?.Invoke();

            // Data Protection's own ring provider reads keys when it refreshes its cache; the cycle reads them directly.
            if ((frameworkRefreshesOpen is not null || failFrameworkRefreshes is not null || frameworkRefreshDelay is not null)
                && Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                frameworkRefreshesOpen?.Wait();
                if (frameworkRefreshDelay is { } delay)
                {
                    Thread.Sleep(delay);
                }

                if (failFrameworkRefreshes?.Invoke() == true)
                {
                    throw new IOException("The share is unreachable.");
                }
            }

            IReadOnlyCollection<IKey> keys = inner.GetAllKeys();
            if ((afterCycleRead is not null || afterCycleKeys is not null) && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                afterCycleRead?.Invoke();
                afterCycleKeys?.Invoke(keys);
            }

            return keys;
        }

        public CancellationToken GetCacheExpirationToken() => inner.GetCacheExpirationToken();

        public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) => inner.RevokeAllKeys(revocationDate, reason);

        public void RevokeKey(Guid keyId, string? reason = null)
        {
            revokesOpen?.Wait();
            inner.RevokeKey(keyId, reason);
        }
    }
}

/// <summary>Holds revocation record calls while closed, and counts how many started and how many ran at once.</summary>
internal sealed class RecordGate : IDisposable
{
    private readonly ManualResetEventSlim _open = new(initialState: true);
    private int _toHold;
    private int _started;
    private int _running;
    private int _mostAtOnce;

    public int Started => Volatile.Read(ref _started);

    /// <summary>Gets or sets how long every record write takes, standing in for slow record storage.</summary>
    public TimeSpan? WriteDelay { get; set; }

    /// <summary>Gets or sets what every record write throws instead of writing (null: it writes).</summary>
    public Func<Exception?>? WriteFault { get; set; }

    /// <summary>Gets or sets how each completed read is turned into another, standing in for a read that fails part-way.</summary>
    public Func<RevocationRecordReading, RevocationRecordReading>? AfterRead { get; set; }

    /// <summary>The number of record writes started.</summary>
    public int WritesAttempted;

    public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

    /// <summary>Makes every record call from now on hang until <see cref="Open"/>.</summary>
    public void Close() => CloseFor(int.MaxValue);

    /// <summary>Makes only the next <paramref name="calls"/> record calls hang until <see cref="Open"/>; later ones pass.</summary>
    public void CloseFor(int calls)
    {
        Volatile.Write(ref _toHold, calls);
        _open.Reset();
    }

    public void Open() => _open.Set();

    public IDisposable Enter()
    {
        Interlocked.Increment(ref _started);
        int running = Interlocked.Increment(ref _running);
        int most;
        while (running > (most = Volatile.Read(ref _mostAtOnce)) && Interlocked.CompareExchange(ref _mostAtOnce, running, most) != most)
        {
        }

        if (Interlocked.Decrement(ref _toHold) >= 0)
        {
            _open.Wait();
        }

        return new Exit(this);
    }

    public void Dispose()
    {
        _open.Set();
        _open.Dispose();
    }

    private sealed class Exit(RecordGate gate) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref gate._running);
    }
}

/// <summary>Records the key ring's log messages, for tests that check a warning.</summary>
internal sealed class LogCapture : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => [.. _messages];

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
        categoryName == typeof(ContinuationKeyRing).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) => _messages.Enqueue(formatter(state, exception));

    public void Dispose()
    {
    }
}

/// <summary>A temporary directory whose permissions a test can take away and give back.</summary>
internal abstract class TemporaryDirectory : IDisposable
{
    // FileSystemRights values (Windows only): ListDirectory, CreateFiles (also WriteData), CreateDirectories (also AppendData).
    private const int ListDirectory = 1;
    private const int CreateFiles = 2;
    private const int CreateDirectories = 4;

    private FileSystemAccessRule? _deny;

    protected TemporaryDirectory(string prefix) => Info = Directory.CreateTempSubdirectory(prefix);

    public string Path => Info.FullName;

    protected DirectoryInfo Info { get; }

    public void MakeUnreadable() => Deny(ListDirectory | CreateFiles, UnixFileMode.None);

    public void MakeReadOnly() =>
        Deny(CreateFiles | CreateDirectories,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);

    /// <summary>Makes the directory searchable but not listable, as a share whose listing is denied.</summary>
    public void DenyListing() => Deny(ListDirectory, UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    public void Restore()
    {
        if (OperatingSystem.IsWindows())
        {
            if (_deny is not null)
            {
                DirectorySecurity security = Info.GetAccessControl();
                security.RemoveAccessRule(_deny);
                Info.SetAccessControl(security);
                _deny = null;
            }
        }
        else
        {
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public virtual void Dispose()
    {
        Restore();
        foreach (string file in Directory.GetFiles(Path))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (FileNotFoundException)
            {
                // A replica released by the test removed its temporary file meanwhile.
            }
        }

        // A replica released by the test may still be finishing a cycle on these files, and a call it abandoned (a hung read
        // the test lets go at the end) may still hold one: under load, for seconds. A file in use is waited out for up to
        // 10 s; any other failure is retried briefly, as before.
        long started = Stopwatch.GetTimestamp();
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Info.Delete(recursive: true);
                return;
            }
            catch (IOException ex) when (attempt < 20 || (SharedFiles.InUse(ex) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10)))
            {
                Thread.Sleep(100);
            }
        }
    }

    private void Deny(int windows, UnixFileMode unix)
    {
        if (OperatingSystem.IsWindows())
        {
            _deny = new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!, (FileSystemRights)windows, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
            DirectorySecurity security = Info.GetAccessControl();
            security.AddAccessRule(_deny);
            Info.SetAccessControl(security);
        }
        else
        {
            Assert.SkipWhen(Environment.UserName == "root", "Root ignores directory permissions.");
            File.SetUnixFileMode(Path, unix);
        }
    }
}

/// <summary>
/// A temporary ring directory, provisioned with the operator's marker unless asked not to be, with its own provisioned
/// revocation record in a separate directory.
/// </summary>
internal sealed class RingDirectory : TemporaryDirectory
{
    public RingDirectory(bool provisioned = true)
        : base("ignixa-shared-ring-")
    {
        if (provisioned)
        {
            File.WriteAllText(MarkerPath, "test ring");
        }
    }

    /// <summary>Gets the revocation record replicas on this ring use unless a test gives them another.</summary>
    public RecordDirectory Record { get; } = new();

    public string MarkerPath => System.IO.Path.Combine(Path, ContinuationKeyRingRepository.MarkerFileName);

    public string LockPath => System.IO.Path.Combine(Path, ContinuationKeyRing.LockFileName);

    public string[] KeyFiles => Directory.GetFiles(Path, "key-*.xml");

    /// <summary>
    /// Writes a file into the ring as the ring's own writes create one: owner-only, so on Linux a replica doesn't refuse
    /// it as exposed (a plain write takes the umask, typically 0644). Written whole to a temporary name, then moved over
    /// the file, so a replica reading the ring never sees it half-written; see <see cref="SharedFiles"/> for the retry.
    /// </summary>
    public void WriteOwnerOnly(string name, ReadOnlySpan<byte> content)
    {
        string temporary = System.IO.Path.Combine(Path, $"{Guid.NewGuid():N}.writing");
        using (FileStream stream = ContinuationKeyRingRepository.CreateOwnerOnly(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(content);
        }

        SharedFiles.Move(temporary, System.IO.Path.Combine(Path, name), overwrite: true);
    }

    /// <summary>A separate Data Protection instance over the ring, standing in for another replica or an old backup.</summary>
    public ServiceProvider Writer(X509Certificate2? certificate = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        IDataProtectionBuilder builder = services.AddDataProtection()
            .SetApplicationName(ContinuationKeyRing.ApplicationName)
            .PersistKeysToFileSystem(Info)
            .DisableAutomaticKeyGeneration();
        if (certificate is not null)
        {
            builder.ProtectKeysWithCertificate(certificate);
        }

        return services.BuildServiceProvider();
    }

    public IKey CreateKey(DateTimeOffset activation, DateTimeOffset expiration, X509Certificate2? certificate = null)
    {
        using ServiceProvider writer = Writer(certificate);
        return writer.GetRequiredService<IKeyManager>().CreateNewKey(activation, expiration);
    }

    /// <summary>Revokes a key on the share, as an operator or a peer would.</summary>
    public void Revoke(Guid key)
    {
        using ServiceProvider writer = Writer();
        writer.GetRequiredService<IKeyManager>().RevokeKey(key, "test");
    }

    /// <summary>Whether the ring's own files revoke the key, read afresh as a new replica would.</summary>
    public bool IsRevokedOnTheShare(Guid key)
    {
        using ServiceProvider reader = Writer();
        return reader.GetRequiredService<IKeyManager>().GetAllKeys().Single(k => k.KeyId == key).IsRevoked;
    }

    /// <summary>
    /// Writes the key a replica whose clock runs <paramref name="ahead"/> would create on an empty ring: created and
    /// activated at that replica's time.
    /// </summary>
    public void CreateKeyFromAClockAhead(TimeSpan ahead)
    {
        DateTimeOffset then = DateTimeOffset.UtcNow + ahead;
        Guid id = CreateKey(then, then + TimeSpan.FromDays(90)).KeyId;
        string file = System.IO.Path.Combine(Path, $"key-{id:D}.xml");
        var key = System.Xml.Linq.XDocument.Load(file);
        key.Root!.Element("creationDate")!.Value = System.Xml.XmlConvert.ToString(then);
        SharedFiles.Save(key, file);
    }

    /// <summary>
    /// Takes the ring lock in this process, as a peer creating a key would. Each check briefly opens the lock file to see
    /// that it can write (on Windows an exclusive open fails meanwhile), so this waits for it, as a peer would, within a bound.
    /// </summary>
    public FileStream HoldLock()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        Record.Dispose();
    }
}

/// <summary>A temporary revocation record directory, provisioned with the operator's marker unless asked not to be.</summary>
internal sealed class RecordDirectory : TemporaryDirectory
{
    public RecordDirectory(bool provisioned = true)
        : base("ignixa-revocations-")
    {
        if (provisioned)
        {
            File.WriteAllText(MarkerPath, Guid.NewGuid().ToString());
        }
    }

    public string MarkerPath => System.IO.Path.Combine(Path, ContinuationRevocationRecord.MarkerFileName);

    public string[] Entries => Directory.GetFiles(Path, "revoked-*.json");

    public string EntryFor(Guid key) => System.IO.Path.Combine(Path, $"revoked-{key:N}.json");
}
/// <summary>A PKCS #12 file and its password variable, as an operator would supply them.</summary>
internal sealed class CertificateFile : IDisposable
{
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public CertificateFile(X509Certificate2 certificate)
    {
        using (certificate)
        {
            PasswordVariable = $"IGNIXA_TEST_KEYRING_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(PasswordVariable, _password);
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ignixa-ring-{Guid.NewGuid():N}.pfx");
            File.WriteAllBytes(Path, certificate.Export(X509ContentType.Pfx, _password));
        }
    }

    public string Path { get; }

    public string PasswordVariable { get; }

    /// <summary>Loads the certificate with its private key, for a writer standing in for another replica.</summary>
    public X509Certificate2 Load() => X509CertificateLoader.LoadPkcs12FromFile(Path, _password, X509KeyStorageFlags.EphemeralKeySet);

    public void Dispose()
    {
        File.Delete(Path);
        Environment.SetEnvironmentVariable(PasswordVariable, null);
    }
}

internal static class TestCertificate
{
    public static X509Certificate2 Create(DateTimeOffset? notAfter = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Ignixa key ring test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), notAfter ?? DateTimeOffset.UtcNow + TimeSpan.FromDays(365));
    }

    public static X509Certificate2 CreateEcdsa()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Ignixa key ring test", ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(365));
    }

    public static X509Certificate2 PublicOnly(X509Certificate2 full)
    {
        using (full)
        {
            return X509CertificateLoader.LoadCertificate(full.RawData);
        }
    }
}

/// <summary>Another process holding the ring lock the way the gateway does, so the test can kill it.</summary>
internal static class LockHolder
{
    public static Process Start(string lockPath)
    {
        ProcessStartInfo start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe")
            {
                ArgumentList =
                {
                    "-NoProfile", "-NonInteractive", "-Command",
                    $"$s = [IO.File]::Open('{lockPath.Replace("'", "''", StringComparison.Ordinal)}', 'OpenOrCreate', 'ReadWrite', 'None'); [Console]::Out.WriteLine('locked'); [Console]::Out.Flush(); Start-Sleep -Seconds 600",
                },
            }
            : new ProcessStartInfo("flock") { ArgumentList = { "-x", lockPath, "-c", "echo locked; sleep 600" } };
        start.RedirectStandardOutput = true;
        start.UseShellExecute = false;
        Process process = Process.Start(start) ?? throw new InvalidOperationException("The lock holder didn't start.");
        try
        {
            Task<string?> line = process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken).AsTask();
            if (!line.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken) || line.Result != "locked")
            {
                throw new InvalidOperationException("The lock holder didn't take the lock.");
            }

            return process;
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }
}

/// <summary>
/// File operations a test makes in a ring or record directory while a replica may be reading it. A replica opens every
/// ring file, the record's marker and each entry for reading on every check (other readers only), so on Windows a write,
/// move over, or delete of that file fails with a sharing violation meanwhile; on Linux .NET's advisory lock does the same
/// to an exclusive open. Each operation is retried on exactly those errors, with a short backoff, for at most 5 seconds,
/// then the error is thrown. Anything else is thrown at once.
/// </summary>
internal static class SharedFiles
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int WouldBlock = 11;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    public static void WriteAllText(string path, string contents) => Retry(() => File.WriteAllText(path, contents));

    public static void WriteAllBytes(string path, byte[] contents) => Retry(() => File.WriteAllBytes(path, contents));

    public static void Delete(string path) => Retry(() => File.Delete(path));

    public static void Move(string from, string to, bool overwrite = false) =>
        Retry(() => File.Move(from, to, overwrite), movingOver: overwrite ? to : null);

    public static void Copy(string from, string to, bool overwrite = false) => Retry(() => File.Copy(from, to, overwrite));

    /// <summary>Saves a document over a file in place, as <see cref="System.Xml.Linq.XDocument.Save(string)"/> does.</summary>
    public static void Save(System.Xml.Linq.XDocument document, string path) => Retry(() => document.Save(path));

    /// <summary>Runs one file operation, retrying it while another process holds the file.</summary>
    /// <param name="operation">The operation.</param>
    /// <param name="movingOver">
    /// The file a move replaces, if any: on Windows, replacing a file another process holds open (without delete sharing)
    /// fails as access denied rather than a sharing violation, so that counts as held too, for this file only.
    /// </param>
    /// <returns>How many attempts it took.</returns>
    public static int Retry(Action operation, string? movingOver = null)
    {
        long started = Stopwatch.GetTimestamp();
        int pause = 10;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                operation();
                return attempt;
            }
            catch (Exception ex) when (InUse(ex, movingOver) && Stopwatch.GetElapsedTime(started) < Limit)
            {
                Thread.Sleep(pause);
                pause = Math.Min(pause * 2, 200);
            }
        }
    }

    /// <summary>Whether an I/O failure means another handle holds the file (a sharing or lock violation).</summary>
    public static bool InUse(IOException ex) => InUse(ex, movingOver: null);

    private static bool InUse(Exception ex, string? movingOver) => ex switch
    {
        IOException io => io.HResult is SharingViolation or LockViolation || (!OperatingSystem.IsWindows() && io.HResult == WouldBlock),
        UnauthorizedAccessException => OperatingSystem.IsWindows() && movingOver is not null && File.Exists(movingOver),
        _ => false,
    };
}