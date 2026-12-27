using System.Diagnostics;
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

/// <summary>
/// The shared continuation key ring (design §7.4.1): every key is created under the ring's lock, so replicas that start
/// together, or after a restore that left no usable key, hold one key and redeem each other's links.
/// </summary>
public sealed class ContinuationKeyRingTests
{
    private const string PagedQuery = "/Patient?name=Orchid&_count=1";

    [Fact]
    public async Task ReplicasStartingTogetherOnAnEmptyRing_CreateOneKey_AndRedeemEachOthersLinks_AfterTheRefreshWindow()
    {
        using var ring = new RingDirectory();
        Task<SearchHost>[] starting = [Task.Run(() => Replica(ring)), Task.Run(() => Replica(ring)), Task.Run(() => Replica(ring))];
        SearchHost[] replicas = await Task.WhenAll(starting);
        try
        {
            ring.KeyFiles.Length.ShouldBe(1);
            await ShouldRedeemEachOthersLinksAsync(replicas);
        }
        finally
        {
            Array.ForEach(replicas, r => r.Dispose());
        }
    }

    [Fact]
    public async Task RingWithOnlyExpiredRevokedOrUndecryptableKeys_GetsOneNewKey_SharedByEveryReplica()
    {
        using var ring = new RingDirectory();
        using (ServiceProvider writer = ring.Writer())
        {
            IKeyManager keys = writer.GetRequiredService<IKeyManager>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            keys.CreateNewKey(now - TimeSpan.FromDays(100), now - TimeSpan.FromDays(10));
            keys.RevokeKey(keys.CreateNewKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(80)).KeyId, "test");
        }

        using (X509Certificate2 foreign = TestCertificate.Create())
        using (ServiceProvider writer = ring.Writer(foreign))
        {
            // Encrypted to a certificate the replicas don't hold, like a ring restored without its certificate.
            DateTimeOffset now = DateTimeOffset.UtcNow;
            writer.GetRequiredService<IKeyManager>().CreateNewKey(now, now + TimeSpan.FromDays(80));
        }

        int before = ring.KeyFiles.Length;
        SearchHost[] replicas = await Task.WhenAll(Task.Run(() => Replica(ring)), Task.Run(() => Replica(ring)));
        try
        {
            ring.KeyFiles.Length.ShouldBe(before + 1);
            await ShouldRedeemEachOthersLinksAsync(replicas);
        }
        finally
        {
            Array.ForEach(replicas, r => r.Dispose());
        }
    }

    [Fact]
    public async Task ReplicaWithoutAKey_WaitsForTheLockHolder_AndTakesOverWhenTheHolderIsKilled()
    {
        using var ring = new RingDirectory();
        using Process holder = LockHolder.Start(Path.Combine(ring.Path, ContinuationKeyRing.LockFileName));
        try
        {
            using SearchHost replica = Replica(ring, waitForReadiness: false);

            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
            ring.KeyFiles.ShouldBeEmpty();

            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync(TestContext.Current.CancellationToken);
            await replica.WaitForReadinessAsync();

            ring.KeyFiles.Length.ShouldBe(1);
            (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task KeyFromAReplicaWhoseClockIsFarAhead_IsNeitherUsedNorReplaced()
    {
        using var ring = new RingDirectory();
        ring.CreateKeyFromAClockAhead(TimeSpan.FromMinutes(10));

        using SearchHost replica = Replica(ring, waitForReadiness: false);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        HealthCheckResult health = await KeyRingHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain("clock");
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public async Task KeyFromAReplicaWhoseClockIsSlightlyAhead_IsUsedWithoutCreatingAnother()
    {
        using var ring = new RingDirectory();
        ring.CreateKeyFromAClockAhead(TimeSpan.FromMinutes(3));

        using SearchHost first = Replica(ring);
        using SearchHost second = Replica(ring);

        ring.KeyFiles.Length.ShouldBe(1);
        await ShouldRedeemEachOthersLinksAsync([first, second]);
    }

    [Fact]
    public async Task RevokedCurrentKeyWithAPendingSuccessor_GetsANewKeyNow_NotAClockComplaint()
    {
        using var ring = new RingDirectory();
        using (ServiceProvider writer = ring.Writer())
        {
            IKeyManager keys = writer.GetRequiredService<IKeyManager>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IKey current = keys.CreateNewKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(1));
            keys.CreateNewKey(current.ExpirationDate, now + TimeSpan.FromDays(90));
            keys.RevokeKey(current.KeyId, "test");
        }

        using SearchHost first = Replica(ring);
        using SearchHost second = Replica(ring);

        ring.KeyFiles.Length.ShouldBe(3);
        await ShouldRedeemEachOthersLinksAsync([first, second]);
    }

    [Fact]
    public async Task MalformedElementInTheRing_LeavesTheHostRunningAndNotReady_UntilItIsRemoved()
    {
        using var ring = new RingDirectory();
        string malformed = Path.Combine(ring.Path, "revocation-malformed.xml");
        await File.WriteAllTextAsync(
            malformed, "<revocation version=\"1\"><revocationDate>not a date</revocationDate></revocation>", TestContext.Current.CancellationToken);

        using SearchHost replica = Replica(ring, waitForReadiness: false);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

        File.Delete(malformed);
        await replica.WaitForReadinessAsync();
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RingThatCanNoLongerBeRead_IsDegraded_WhileTheLoadedKeyStillServes()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: new ContinuationKeyRingTiming(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        ring.MakeUnreadable();

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        HealthCheckResult health;
        while ((health = await KeyRingHealthAsync(replica)).Status == HealthStatus.Healthy)
        {
            await Task.Delay(50, guard.Token);
        }

        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("can't be read");
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RingThatCanBeReadButNotWritten_IsDegraded_WhileItHasAUsableKey()
    {
        using var ring = new RingDirectory();
        using (SearchHost seed = Replica(ring))
        {
            ring.KeyFiles.Length.ShouldBe(1);
        }

        ring.MakeReadOnly();
        using SearchHost replica = Replica(ring);

        HealthCheckResult health = await WaitForCheckedHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("read-only");
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RingThatCanBeReadButNotWritten_IsNotReady_WithoutAUsableKey()
    {
        using var ring = new RingDirectory();
        ring.MakeReadOnly();
        using SearchHost replica = Replica(ring, waitForReadiness: false);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
        using HttpResponseMessage ready = await replica.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        ready.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task CertificateProtectedRing_EncryptsKeysAtRest_AndEveryReplicaHoldingTheCertificateReadsThem()
    {
        using var ring = new RingDirectory();
        using var certificate = new CertificateFile(TestCertificate.Create());
        SearchHost first = Replica(ring, certificate);
        SearchHost second = Replica(ring, certificate);
        try
        {
            string stored = await File.ReadAllTextAsync(ring.KeyFiles.Single(), TestContext.Current.CancellationToken);
            stored.ShouldContain("EncryptedData");
            stored.ShouldNotContain("<masterKey");
            await ShouldRedeemEachOthersLinksAsync([first, second]);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    }

    [Fact]
    public async Task CertificateCloseToExpiry_StartsDegraded()
    {
        using var ring = new RingDirectory();
        using var certificate = new CertificateFile(TestCertificate.Create(DateTimeOffset.UtcNow + TimeSpan.FromDays(5)));
        using SearchHost replica = Replica(ring, certificate);

        HealthCheckResult health = await WaitForCheckedHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("certificate");
    }

    [Theory]
    [InlineData("public-only")]
    [InlineData("ecdsa")]
    public void CertificateWithoutAUsableRsaPrivateKey_RefusesStartup(string shape)
    {
        using var ring = new RingDirectory();
        using X509Certificate2 unusable = shape == "ecdsa" ? TestCertificate.CreateEcdsa() : TestCertificate.PublicOnly(TestCertificate.Create());
        using var certificate = new CertificateFile(unusable);

        Should.Throw<InvalidOperationException>(() => Replica(ring, certificate)).Message.ShouldStartWith("Federation:KeyRing:");
        ring.KeyFiles.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Path=relative/keys")]
    [InlineData("Path={ring}")]
    [InlineData("Path={ring};AllowUnencryptedKeys=yes")]
    [InlineData("Mode=Shared;Path={ring};AllowUnencryptedKeys=true")]
    [InlineData("Mode=Ephemeral;Path={ring}")]
    [InlineData("Mode=ephemeral")]
    [InlineData("Path={ring};AllowUnencryptedKeys=true;Retention=1")]
    public void InvalidOrContradictorySettings_RefuseStartup(string settings)
    {
        using var ring = new RingDirectory();
        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            setup.UseConfiguredKeyRing = true;
            foreach (string pair in settings.Split(';'))
            {
                string[] parts = pair.Split('=', 2);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:{parts[0]}"] = parts[1].Replace("{ring}", ring.Path, StringComparison.Ordinal);
            }
        })).Message.ShouldStartWith("Federation:KeyRing");
    }

    [Fact]
    public void SharedRingWithAHostSuppliedProvider_RefusesStartup()
    {
        using var ring = new RingDirectory();
        using var other = new IsolatedKeyRing();
        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            setup.Protection = other.CreateProvider();
            Shared(setup, ring);
        })).Message.ShouldContain("the host also configures Data Protection");
    }

    [Fact]
    public async Task EachRingSource_ReportsItsReadiness()
    {
        using (SearchHost unconfigured = SearchHost.Start(setup => setup.UseConfiguredKeyRing = true))
        {
            (await KeyRingHealthAsync(unconfigured)).Status.ShouldBe(HealthStatus.Degraded);
        }

        using (SearchHost ephemeral = SearchHost.Start(setup =>
        {
            setup.UseConfiguredKeyRing = true;
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Mode"] = "Ephemeral";
        }))
        {
            (await KeyRingHealthAsync(ephemeral)).Status.ShouldBe(HealthStatus.Healthy);
        }

        // The default test host registers its own provider over an isolated ring: the host owns the ring.
        using SearchHost hostSupplied = SearchHost.Start();
        (await KeyRingHealthAsync(hostSupplied)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public void UnencryptedRingReadableByOthers_RefusesStartup_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using (SearchHost seed = Replica(ring))
        {
            ring.KeyFiles.Length.ShouldBe(1);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }

        Should.Throw<InvalidOperationException>(() => Replica(ring)).Message.ShouldContain("readable by other users");
    }

    private static SearchHost Replica(
        RingDirectory ring, CertificateFile? certificate = null, bool waitForReadiness = true, ContinuationKeyRingTiming? timing = null) =>
        SearchHost.Start(setup =>
        {
            setup.WaitForReadiness = waitForReadiness;
            Shared(setup, ring, certificate);
            if (timing is not null)
            {
                setup.ConfigureServices = services => services.AddSingleton(timing);
            }
        });

    private static void Shared(SearchHostSetup setup, RingDirectory ring, CertificateFile? certificate = null)
    {
        setup.UseConfiguredKeyRing = setup.Protection is null;
        setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = ring.Path;
        if (certificate is null)
        {
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:AllowUnencryptedKeys"] = "true";
        }
        else
        {
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Certificate:Path"] = certificate.Path;
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Certificate:PasswordEnvironmentVariable"] = certificate.PasswordVariable;
        }
    }

    private static async Task ShouldRedeemEachOthersLinksAsync(SearchHost[] replicas)
    {
        // Data Protection refreshes its cached ring on an unknown key only for two minutes after start; close that
        // window, which has no public setting, so an unshared key would fail here as it would after two minutes.
        foreach (SearchHost replica in replicas)
        {
            object provider = replica.Services.GetRequiredService<IKeyRingProvider>();
            provider.GetType().GetProperty("AutoRefreshWindowEnd", BindingFlags.Instance | BindingFlags.NonPublic)
                .ShouldNotBeNull().SetValue(provider, DateTime.MinValue);
        }

        for (int i = 0; i < replicas.Length; i++)
        {
            SearchHost issuer = replicas[i];
            SearchHost redeemer = replicas[(i + 1) % replicas.Length];
            SearchResult first = await issuer.GetAsync(PagedQuery);
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
            SearchResult next = await redeemer.FollowAsync(first.Link("next").ShouldNotBeNull());
            next.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    private static async Task<HealthCheckResult> KeyRingHealthAsync(SearchHost host)
    {
        HealthReport report = await host.Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(r => r.Name == ContinuationKeyRing.HealthCheckName, TestContext.Current.CancellationToken);
        HealthReportEntry entry = report.Entries[ContinuationKeyRing.HealthCheckName];
        return new HealthCheckResult(entry.Status, entry.Description);
    }

    /// <summary>Waits until the first cycle has reported, which readiness alone doesn't show for a Degraded ring.</summary>
    private static async Task<HealthCheckResult> WaitForCheckedHealthAsync(SearchHost host)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        HealthCheckResult health;
        while ((health = await KeyRingHealthAsync(host)).Status == HealthStatus.Unhealthy)
        {
            await Task.Delay(50, guard.Token);
        }

        return health;
    }

    private sealed class RingDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ignixa-shared-ring-");
        private FileSystemAccessRule? _deny;

        public string Path => _directory.FullName;

        public string[] KeyFiles => Directory.GetFiles(Path, "key-*.xml");

        /// <summary>A separate Data Protection instance over the ring, standing in for another replica or an old backup.</summary>
        public ServiceProvider Writer(X509Certificate2? certificate = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            IDataProtectionBuilder builder = services.AddDataProtection()
                .SetApplicationName(ContinuationKeyRing.ApplicationName)
                .PersistKeysToFileSystem(_directory)
                .DisableAutomaticKeyGeneration();
            if (certificate is not null)
            {
                builder.ProtectKeysWithCertificate(certificate);
            }

            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Writes the key a replica whose clock runs <paramref name="ahead"/> would create on an empty ring: created and
        /// activated at that replica's time.
        /// </summary>
        public void CreateKeyFromAClockAhead(TimeSpan ahead)
        {
            DateTimeOffset then = DateTimeOffset.UtcNow + ahead;
            Guid id;
            using (ServiceProvider writer = Writer())
            {
                id = writer.GetRequiredService<IKeyManager>().CreateNewKey(then, then + TimeSpan.FromDays(90)).KeyId;
            }

            string file = System.IO.Path.Combine(Path, $"key-{id:D}.xml");
            var key = System.Xml.Linq.XDocument.Load(file);
            key.Root!.Element("creationDate")!.Value = System.Xml.XmlConvert.ToString(then);
            key.Save(file);
        }

        public void MakeUnreadable()
        {
            if (OperatingSystem.IsWindows())
            {
                _deny = new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().User!,
                    FileSystemRights.ListDirectory | FileSystemRights.CreateFiles,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Deny);
                DirectorySecurity security = _directory.GetAccessControl();
                security.AddAccessRule(_deny);
                _directory.SetAccessControl(security);
            }
            else
            {
                Assert.SkipWhen(Environment.UserName == "root", "Root ignores directory permissions.");
                File.SetUnixFileMode(Path, UnixFileMode.None);
            }
        }

        public void MakeReadOnly()
        {
            if (OperatingSystem.IsWindows())
            {
                _deny = new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().User!,
                    FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.WriteData | FileSystemRights.AppendData,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Deny);
                DirectorySecurity security = _directory.GetAccessControl();
                security.AddAccessRule(_deny);
                _directory.SetAccessControl(security);
            }
            else
            {
                Assert.SkipWhen(Environment.UserName == "root", "Root ignores directory permissions.");
                File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        public void Dispose()
        {
            if (OperatingSystem.IsWindows())
            {
                if (_deny is not null)
                {
                    DirectorySecurity security = _directory.GetAccessControl();
                    security.RemoveAccessRule(_deny);
                    _directory.SetAccessControl(security);
                }
            }
            else
            {
                File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            _directory.Delete(recursive: true);
        }
    }

    private sealed class CertificateFile : IDisposable
    {
        public CertificateFile(X509Certificate2 certificate)
        {
            using (certificate)
            {
                string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                PasswordVariable = $"IGNIXA_TEST_KEYRING_{Guid.NewGuid():N}";
                Environment.SetEnvironmentVariable(PasswordVariable, password);
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ignixa-ring-{Guid.NewGuid():N}.pfx");
                File.WriteAllBytes(Path, certificate.Export(X509ContentType.Pfx, password));
            }
        }

        public string Path { get; }

        public string PasswordVariable { get; }

        public void Dispose()
        {
            File.Delete(Path);
            Environment.SetEnvironmentVariable(PasswordVariable, null);
        }
    }

    private static class TestCertificate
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
    private static class LockHolder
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
}
