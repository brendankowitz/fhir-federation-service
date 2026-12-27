using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// How the shared continuation key ring behaves when storage, keys, certificates or composition go wrong (design §7.4.1):
/// an unmounted share, a revoked key, a certificate rollout, a hung share call, a lock that never frees, and a host whose
/// own Data Protection setup conflicts with the ring.
/// </summary>
public sealed class ContinuationKeyRingRecoveryTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    [Fact]
    public async Task EmptyWritableMountpointWithoutTheMarker_IsNotReady_AndNothingIsWrittenThere()
    {
        using var ring = new RingDirectory(provisioned: false);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        HealthCheckResult health = await KeyRingHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(ContinuationKeyRingRepository.MarkerFileName);
        health.Description.ShouldContain($"{ContinuationKeyRingSettings.SectionName}:Path");
        health.Description.ShouldNotContain(ring.Path);
        Directory.GetFileSystemEntries(ring.Path).ShouldBeEmpty();

        // Mounting the share (here, provisioning it) is all the replica needs.
        await File.WriteAllTextAsync(ring.MarkerPath, "provisioned", TestContext.Current.CancellationToken);
        await replica.WaitForReadinessAsync();
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public async Task MissingRingDirectory_IsNeverCreated()
    {
        using var ring = new RingDirectory(provisioned: false);
        string absent = Path.Combine(ring.Path, "absent");
        using SearchHost replica = SearchHost.Start(setup =>
        {
            setup.WaitForReadiness = false;
            Shared(setup, ring);
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = absent;
        });
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
        Directory.Exists(absent).ShouldBeFalse();
    }

    [Fact]
    public async Task MarkerThatDisappearsLater_IsAnOutage_DegradedWhileTheLoadedKeyServes()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        File.Delete(ring.MarkerPath);

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status != HealthStatus.Healthy);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain(ContinuationKeyRingRepository.MarkerFileName);
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public async Task KeyRevokedOnTheShare_StopsWorkingOnEveryReplica_WithinACycle()
    {
        using var ring = new RingDirectory();
        using SearchHost first = Replica(ring, timing: Fast);
        using SearchHost second = Replica(ring, timing: Fast);
        string issued = await FirstNextAsync(first);
        Guid revoked = Guid.Parse(Path.GetFileNameWithoutExtension(ring.KeyFiles.Single())["key-".Length..]);

        // A replacement already on the share, so the revocation is the only change the replicas see afterwards.
        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (await second.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(revoked, "test");
        }

        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (await first.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await second.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await ShouldRedeemEachOthersLinksAsync([first, second]);
        ring.KeyFiles.Length.ShouldBe(2);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.BadRequest)]
    public async Task CertificateRollout_SuccessorWrittenWithTheNewCertificate_NeedsItOnEveryReplicaFirst(
        bool everyReplicaCanDecryptFirst, HttpStatusCode expected)
    {
        using var ring = new RingDirectory();
        using var old = new CertificateFile(TestCertificate.Create());
        using var current = new CertificateFile(TestCertificate.Create());

        // The successor an upgraded replica wrote, activating mid-rollout. Within Data Protection's 5-minute skew it is the
        // default key at once, as it is for every replica once the activation time passes.
        DateTimeOffset handover = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
        using (X509Certificate2 oldKey = old.Load())
        using (X509Certificate2 newKey = current.Load())
        {
            ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), handover, oldKey);
            ring.CreateKey(handover, DateTimeOffset.UtcNow + TimeSpan.FromDays(90), newKey);
        }

        // Peers are writing no other key meanwhile.
        using FileStream peer = ring.HoldLock();
        using SearchHost upgraded = Replica(ring, current, timing: Fast, previous: [old]);
        using SearchHost notYet = Replica(
            ring, old, waitForReadiness: everyReplicaCanDecryptFirst, timing: Fast, previous: everyReplicaCanDecryptFirst ? [current] : null);
        CloseRefreshWindow(notYet);
        string next = await FirstNextAsync(upgraded);

        // Reloading a ring with a key it can't decrypt costs Data Protection's retry delays, which can outlast a request
        // deadline; retry until the ring is loaded, so the link is judged on the ring rather than on the deadline.
        SearchResult? redeemed = null;
        for (int attempt = 0; redeemed is null && attempt < 5; attempt++)
        {
            try
            {
                redeemed = await notYet.FollowAsync(next);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }
        }

        redeemed.ShouldNotBeNull().StatusCode.ShouldBe(expected);
        (await KeyRingHealthAsync(notYet)).Status.ShouldBe(everyReplicaCanDecryptFirst ? HealthStatus.Healthy : HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task HungShareCall_KeepsTheReplicaReady_OnlyUntilTheLoadedKeyExpires_AndShutdownDoesNotWaitForIt()
    {
        using var ring = new RingDirectory();
        // Long enough for a cold host to start and load the key before the share call hangs.
        DateTimeOffset expires = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), expires);
        using FileStream peer = ring.HoldLock();
        using var open = new ManualResetEventSlim(initialState: true);
        try
        {
            SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open));
            try
            {
                (await WaitForCheckedHealthAsync(replica)).Status.ShouldNotBe(HealthStatus.Unhealthy);

                open.Reset();
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                (await KeyRingHealthAsync(replica)).Status.ShouldNotBe(HealthStatus.Unhealthy);

                await Task.Delay(expires - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
                HealthCheckResult stale = await KeyRingHealthAsync(replica);
                stale.Status.ShouldBe(HealthStatus.Unhealthy);
                stale.Description.ShouldNotBeNull().ShouldContain("expired");
            }
            finally
            {
                var stopping = Stopwatch.StartNew();
                replica.Dispose();
                stopping.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            open.Set();
        }
    }

    [Fact]
    public async Task SuccessorThatCantTakeTheLockForSeveralChecks_IsDegraded()
    {
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(1));
        using FileStream peer = ring.HoldLock();
        using SearchHost replica = Replica(ring, timing: Fast);

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("ring lock");
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public async Task LockFileThatCantBeOpenedForWriting_IsDegraded()
    {
        using var ring = new RingDirectory();
        using (SearchHost seed = Replica(ring))
        {
            File.Exists(ring.LockPath).ShouldBeTrue();
        }

        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(ring.LockPath, FileAttributes.ReadOnly);
        }
        else
        {
            Assert.SkipWhen(Environment.UserName == "root", "Root ignores file permissions.");
            File.SetUnixFileMode(ring.LockPath, UnixFileMode.UserRead);
        }

        using SearchHost replica = Replica(ring);
        HealthCheckResult health = await WaitForCheckedHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("read-only");
    }

    [Fact]
    public async Task ListingDeniedAtStartup_LeavesTheHostRunningAndNotReady_UntilAccessReturns()
    {
        using var ring = new RingDirectory();
        using (SearchHost seed = Replica(ring))
        {
            ring.KeyFiles.Length.ShouldBe(1);
        }

        ring.DenyListing();
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

        ring.Restore();
        await replica.WaitForReadinessAsync();
    }

    [Theory]
    [InlineData("provider registered before")]
    [InlineData("provider registered after")]
    [InlineData("key generation re-enabled")]
    [InlineData("encryptor replaced")]
    [InlineData("repository replaced")]
    public async Task SharedRingWithConflictingDataProtection_RefusesStartup(string conflict)
    {
        using var ring = new RingDirectory();
        using ServiceProvider services = Compose(
            new Dictionary<string, string?>
            {
                [$"{ContinuationKeyRingSettings.SectionName}:Path"] = ring.Path,
                [$"{ContinuationKeyRingSettings.SectionName}:AllowUnencryptedKeys"] = "true",
            },
            before: conflict == "provider registered before" ? s => s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()) : null,
            after: conflict switch
            {
                "provider registered after" => s => s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()),
                "key generation re-enabled" => s => s.Configure<KeyManagementOptions>(o => o.AutoGenerateKeys = true),
                "encryptor replaced" => s => s.Configure<KeyManagementOptions>(o => o.XmlEncryptor = new NullXmlEncryptor()),
                "repository replaced" => s => s.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(ring.Path)),
                _ => null,
            });

        (await Should.ThrowAsync<InvalidOperationException>(() =>
            services.GetRequiredService<ContinuationKeyRing>().StartAsync(TestContext.Current.CancellationToken)))
            .Message.ShouldContain("the host also configures Data Protection");
    }

    [Fact]
    public async Task UnsetRingWithAProviderRegisteredBefore_IsTheHostsOwn()
    {
        await ShouldBeTheHostsOwnAsync(before: s => s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()), after: null);
    }

    [Fact]
    public async Task UnsetRingWhoseHostOnlyEncryptsKeys_IsTheHostsOwn()
    {
        using X509Certificate2 certificate = TestCertificate.Create();
        await ShouldBeTheHostsOwnAsync(before: null, after: s => s.AddDataProtection().ProtectKeysWithCertificate(certificate));
    }

    [Fact]
    public async Task EphemeralRingWhoseHostEncryptsKeys_RefusesStartup()
    {
        using X509Certificate2 certificate = TestCertificate.Create();
        using ServiceProvider services = Compose(
            new Dictionary<string, string?> { [$"{ContinuationKeyRingSettings.SectionName}:Mode"] = "Ephemeral" },
            before: null,
            after: s => s.AddDataProtection().ProtectKeysWithCertificate(certificate));

        (await Should.ThrowAsync<InvalidOperationException>(() =>
            services.GetRequiredService<ContinuationKeyRing>().StartAsync(TestContext.Current.CancellationToken)))
            .Message.ShouldContain("the host also configures Data Protection");
    }

    private static async Task ShouldBeTheHostsOwnAsync(Action<IServiceCollection>? before, Action<IServiceCollection>? after)
    {
        using ServiceProvider services = Compose(new Dictionary<string, string?>(), before, after);
        ContinuationKeyRing ring = services.GetRequiredService<ContinuationKeyRing>();
        await ring.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            (await ring.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status.ShouldBe(HealthStatus.Healthy);
        }
        finally
        {
            await ring.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ExposureFoundLater_KeepsTheReplicaNotReady_UntilTheDirectoryIsTightened_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.OtherRead);
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
            (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy)).Description.ShouldNotBeNull().ShouldContain("readable by other users");

            // Closing the directory is enough: others can no longer reach the file.
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
        }
    }

    [Fact]
    public async Task ShareThatHangsBeforeStartup_DoesNotBlockTheHostStarting()
    {
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        using var open = new ManualResetEventSlim(initialState: false);
        SearchHost? replica = null;
        try
        {
            // Data Protection's own startup loader would read the ring here and hang the host with it.
            replica = await Task.Run(() => Replica(ring, waitForReadiness: false, timing: Fast, configureServices: GateKeyReads(open)))
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            using HttpResponseMessage live = await replica.Client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);
            live.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

            open.Set();
            await replica.WaitForReadinessAsync();
        }
        finally
        {
            open.Set();
            replica?.Dispose();
        }
    }

    [Fact]
    public async Task RevokedKeyWhoseReplacementCantBeWritten_IsNotReady_NotServedFromMemory()
    {
        using var ring = new RingDirectory();
        bool shareFull = false;
        using var open = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, () => Volatile.Read(ref shareFull)));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        Guid current = Guid.Parse(Path.GetFileNameWithoutExtension(ring.KeyFiles.Single())["key-".Length..]);

        Volatile.Write(ref shareFull, true);
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(current, "test");
        }

        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task ExposureThenAMissingMarker_StaysNotReady_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.OtherRead);
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        }

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        File.Delete(ring.MarkerPath);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public void RingReachedThroughALinkIntoAPublicDirectory_IsJudgedWhereItReallyIs_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        DirectoryInfo privateParent = Directory.CreateTempSubdirectory("ignixa-private-parent-");
        try
        {
            ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
            string link = Path.Combine(privateParent.FullName, "ring");
            Directory.CreateSymbolicLink(link, ring.Path);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(privateParent.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
            {
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = link;
            })).Message.ShouldContain("readable by other users");
        }
        finally
        {
            privateParent.Delete(recursive: true);
        }
    }

    [Fact]
    public void KeyFileThatIsASymbolicLink_IsRefused_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic links need no privilege on Linux only.");
        using var ring = new RingDirectory();
        using var elsewhere = new RingDirectory(provisioned: false);
        IKey key = elsewhere.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        File.CreateSymbolicLink(Path.Combine(ring.Path, $"key-{key.KeyId:D}.xml"), elsewhere.KeyFiles.Single());

        Should.Throw<InvalidOperationException>(() => Replica(ring)).Message.ShouldContain("symbolic link");
    }

    [Fact]
    public void OwnKeyFiles_AreOwnerOnlyWhateverTheUmask_AndTheRingSurvivesARestart_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        if (!OperatingSystem.IsWindows())
        {
            // The ring directory is searchable by others, as a mounted share often is.
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
            using (SearchHost first = Replica(ring))
            {
                File.GetUnixFileMode(ring.KeyFiles.Single()).ShouldBe(OwnerOnly);
                File.GetUnixFileMode(ring.LockPath).ShouldBe(OwnerOnly);
            }
        }

        using SearchHost restarted = Replica(ring);
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public void ExposedPlaintextKey_IsRefused_EvenWhenNewKeysAreEncrypted_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using var certificate = new CertificateFile(TestCertificate.Create());
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.OtherRead);
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        }

        Should.Throw<InvalidOperationException>(() => Replica(ring, certificate)).Message.ShouldContain("readable by other users");
    }

    [Fact]
    public void RevocationReadableByOthers_IsNotAKey_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        IKey key = ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(key.KeyId, "test");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly);
            foreach (string revocation in Directory.GetFiles(ring.Path, "revocation-*.xml"))
            {
                File.SetUnixFileMode(revocation, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        }

        using SearchHost replica = Replica(ring);
        ring.KeyFiles.Length.ShouldBe(2);
    }

    private static ServiceProvider Compose(
        Dictionary<string, string?> settings, Action<IServiceCollection>? before, Action<IServiceCollection>? after)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        before?.Invoke(services);
        ContinuationKeyRing.Add(services, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        after?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class NullXmlEncryptor : Microsoft.AspNetCore.DataProtection.XmlEncryption.IXmlEncryptor
    {
        public Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlInfo Encrypt(System.Xml.Linq.XElement plaintextElement) =>
            throw new NotSupportedException();
    }
}
