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

using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;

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
        const string Malformed = "revocation-malformed.xml";
        string malformed = Path.Combine(ring.Path, Malformed);

        // Owner-only, so on Linux it is refused for being malformed, not for being exposed.
        ring.WriteOwnerOnly(Malformed, "<revocation version=\"1\"><revocationDate>not a date</revocationDate></revocation>"u8);

        using SearchHost replica = Replica(ring, waitForReadiness: false);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

        SharedFiles.Delete(malformed);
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
        health.Description.ShouldNotBeNull().ShouldContain("keys already loaded");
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
    [InlineData("Path={ring}/../ring;AllowUnencryptedKeys=true")]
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
        // #140: the refusal has rarely been reported as a disposed IServiceProvider instead; fail with the whole exception,
        // stack included, so the next occurrence names where it came from.
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            setup.Protection = other.CreateProvider();
            Shared(setup, ring);
        }));
        refused.Message.Contains("the host also configures Data Protection", StringComparison.Ordinal).ShouldBeTrue(refused.ToString());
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
    public void PlaintextKeyOthersCanReach_RefusesStartup_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using (SearchHost seed = Replica(ring))
        {
            ring.KeyFiles.Length.ShouldBe(1);
        }

        if (!OperatingSystem.IsWindows())
        {
            // Readable by others, and reachable: the directory lets others search it (its temporary parent already does).
            File.SetUnixFileMode(ring.KeyFiles.Single(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        }

        Should.Throw<InvalidOperationException>(() => Replica(ring)).Message.ShouldContain("readable by other users");
    }
}
