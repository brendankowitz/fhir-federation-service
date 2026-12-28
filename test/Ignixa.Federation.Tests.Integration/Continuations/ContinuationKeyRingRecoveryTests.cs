using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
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

        // Wait for the cycle that found the marker missing, not just the first not-ready report.
        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain($"{ContinuationKeyRingSettings.SectionName}:Path");
        health.Description.ShouldNotContain(ring.Path);
        Directory.GetFileSystemEntries(ring.Path).ShouldBeEmpty();

        // Mounting the share (here, provisioning it) is all the replica needs.
        SharedFiles.WriteAllText(ring.MarkerPath, "provisioned");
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

        SharedFiles.Delete(ring.MarkerPath);

        // A cycle that was reading the marker as it was deleted can first report a read error; wait for the report that
        // names the missing marker.
        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Degraded);
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldBe(HttpStatusCode.OK);
        ring.KeyFiles.Length.ShouldBe(1);
    }

    [Fact]
    public async Task KeyRevokedOnTheShare_StopsWorkingOnEveryReplica_WithinACycle()
    {
        CheckGate[] checks = await RevokeWithBothReplicasParkedAsync(throwOnRead: null);

        // Every check after the revocation succeeded here; a failed one is retried by the cycle, and covered below.
        foreach (CheckGate check in checks)
        {
            check.Outcomes.ShouldNotContain(KeyRingOutcome.Failed);
        }
    }

    // The coordinator's suspect for this test's flake: the first read after the revocation throws (a scanner holding the new
    // file). The cycle logs the failure, keeps the revoked set it had and retries; the key is refused from the next check
    // that succeeds, and the failed check is reported.
    [Fact]
    public async Task KeyRevokedOnTheShare_IsRefusedFromTheNextSuccessfulCheck_WhenTheFirstReadAfterItFails()
    {
        CheckGate[] checks = await RevokeWithBothReplicasParkedAsync(throwOnRead: read => read == 1);
        foreach (CheckGate check in checks)
        {
            check.Outcomes[0].ShouldBe(KeyRingOutcome.Failed, "the check whose read threw is reported failed");
            check.Outcomes[^1].ShouldNotBe(KeyRingOutcome.Failed);
        }
    }

    // Revokes a key on the share while both replicas are parked at the start of a ring read, so the read each is then let
    // through is the first to see it, and asserts each refuses the key's link right after its first successful check.
    private static async Task<CheckGate[]> RevokeWithBothReplicasParkedAsync(Func<int, bool>? throwOnRead)
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var firstChecks = new CheckGate { ThrowOnRead = throwOnRead };
        using var secondChecks = new CheckGate { ThrowOnRead = throwOnRead };
        CheckGate[] checks = [firstChecks, secondChecks];
        using SearchHost first = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, onRead: checks[0].OnRead));
        using SearchHost second = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, onRead: checks[1].OnRead));
        SearchHost[] replicas = [first, second];
        for (int replica = 0; replica < replicas.Length; replica++)
        {
            ContinuationKeyGate gate = replicas[replica].Services.GetRequiredService<ContinuationKeyGate>();
            checks[replica].State = () => gate.State;
        }

        string issued = await FirstNextAsync(first);
        Guid revoked = Guid.Parse(Path.GetFileNameWithoutExtension(ring.KeyFiles.Single())["key-".Length..]);

        // With a peer holding the ring lock no check can take it, so each check reads the ring exactly once.
        using FileStream peer = ring.HoldLock();

        // A replacement already on the share and loaded by both replicas (each issues under it), so the revocation is the
        // only change the replicas see afterwards.
        Guid replacement = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(first, replacement);
        await IssuedUnderAsync(second, replacement);
        (await second.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Within one check: both replicas are parked at the start of a ring read before the revocation, so the read each
        // is then let through is the first to see it. A check counts as completed once the next read starts after it
        // succeeded (that read is held), and the very next request there must be refused. The time limit is on the test's
        // own steps; the gates hold until the explicit release below.
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            foreach (CheckGate check in checks)
            {
                check.ParkNextRead();
            }

            await Task.WhenAll(checks.Select(c => c.Parked)).WaitAsync(bound.Token);
            using (ServiceProvider writer = ring.Writer())
            {
                writer.GetRequiredService<IKeyManager>().RevokeKey(revoked, "test");
            }

            foreach (CheckGate check in checks)
            {
                check.LetTheParkedReadThrough();
            }

            for (int replica = 0; replica < checks.Length; replica++)
            {
                await checks[replica].OneCheckCompleted.WaitAsync(bound.Token);
                HttpStatusCode status = (await replicas[replica].FollowAsync(issued).WaitAsync(bound.Token)).StatusCode;
                status.ShouldBe(
                    HttpStatusCode.BadRequest,
                    $"replica {replica}: checks since the revocation {string.Join(", ", checks[replica].Outcomes)}; the link answered {(int)status}; "
                    + $"the gate {(GateRefuses(replicas[replica], revoked) ? "holds" : "does NOT hold")} the revoked key {revoked}.");
            }
        }
        finally
        {
            foreach (CheckGate check in checks)
            {
                check.Release();
            }
        }

        await ShouldRedeemEachOthersLinksAsync([first, second]);
        ring.KeyFiles.Length.ShouldBe(2);
        return checks;
    }

    // Whether the replica's gate holds the key as revoked: a payload naming it is refused as revoked before anything else.
    private static bool GateRefuses(SearchHost replica, Guid key)
    {
        byte[] header = new byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, 0x09F0C9F0);
        key.TryWriteBytes(header.AsSpan(4)).ShouldBeTrue();
        try
        {
            _ = replica.Services.GetRequiredService<ContinuationKeyGate>().CreateProtector("probe").Unprotect(header);
            return false;
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            return ex is not ContinuationKeysUnavailableException && ex.Message == "The continuation key has been revoked.";
        }
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]

    // The replica that can't decrypt the successor has no usable key, so its gate is closed: the link isn't revoked and
    // an upgraded replica redeems it, so it is told to retry (503 transient), not that the link is bad.
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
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
        // deadline, and the replica answers 503 while it is still loading the ring. Retry both until the ring is loaded, so
        // the link is judged on the ring rather than on the deadline or the load.
        SearchResult? redeemed = null;
        using (var loaded = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            loaded.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                try
                {
                    redeemed = await notYet.FollowAsync(next).WaitAsync(loaded.Token);
                    if (redeemed.StatusCode != HttpStatusCode.ServiceUnavailable
                        || redeemed.Body.Contains("continuation keys are unavailable", StringComparison.Ordinal))
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !TestContext.Current.CancellationToken.IsCancellationRequested)
                {
                    redeemed = null;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), loaded.Token);
            }
        }

        redeemed.ShouldNotBeNull().StatusCode.ShouldBe(expected);
        (await KeyRingHealthAsync(notYet)).Status.ShouldBe(everyReplicaCanDecryptFirst ? HealthStatus.Healthy : HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task HungShareCall_KeepsTheReplicaReady_OnlyUntilTheLoadedKeyExpires_AndShutdownDoesNotWaitForIt()
    {
        using var ring = new RingDirectory();
        // Long enough for a cold host on a loaded machine to start and load the key before the share call hangs.
        DateTimeOffset expires = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(40);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), expires);
        using FileStream peer = ring.HoldLock();
        using var open = new ManualResetEventSlim(initialState: true);
        try
        {
            SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast, configureServices: GateKeyReads(open));
            try
            {
                (await WaitForCheckedHealthAsync(replica)).Status.ShouldNotBe(HealthStatus.Unhealthy);
                (DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2)).ShouldBeLessThan(expires, "The host took too long to load the key for this test to mean anything.");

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

    // A failure raised in the loop once the host is stopping must end the loop quietly, not fault the service (StopAsync
    // would then report it). The order is forced on the loop's own thread, with no cancellable wait to race: a cycle fails
    // before the stop; the loop logs it, and that log call requests the stop and then fails, so the failure leaves the
    // loop's failure handling with stopping already requested. A cycle failure arriving while stopping meets the same
    // decision, but its timing against the loop's cancellable wait can't be forced without a seam in the product.
    [Fact]
    public async Task AFailureRaisedOnceTheHostIsStopping_EndsTheLoopQuietly()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        int armed = 1;
        void FailTheFirstCycle()
        {
            if (!Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                throw new InvalidOperationException("The cycle failed before the stop.");
            }
        }

        using var trap = new StopThenFailOnCycleFailure();
        using ServiceProvider services = ComposeShared(ring, s =>
        {
            GateKeyReads(open, onRead: FailTheFirstCycle)(s);
            s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(trap);
        });
        ContinuationKeyRing keyRing = services.GetRequiredService<ContinuationKeyRing>();
        trap.KeyRing = keyRing;
        await keyRing.StartAsync(TestContext.Current.CancellationToken);
        Task loop = keyRing.ExecuteTask.ShouldNotBeNull();

        Task stop = await trap.Stopped.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        trap.LoopRanToTheFailure.ShouldBeTrue("the loop had ended before the failure was raised");
        await stop.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
    }

    // A cycle is abandoned at shutdown so a hung share call can't hold it. A fault it meets afterwards must never surface as an
    // unobserved task exception. The parked cycle, abandoned by the host's disposal, then fails with a fault unique to this
    // run, and that fault must never surface. That a collected, observed fault never surfaces is proven, collection
    // included, by AbandonedWorkObservationTests; here, collections give the cycle's task the chance to.
    [Fact]
    public async Task ACycleAbandonedAtShutdown_NeverLeavesAnUnobservedFault()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var release = new ManualResetEventSlim(initialState: false);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string run = Guid.NewGuid().ToString("N");
        string cycleFault = $"The abandoned cycle failed ({run}).";
        int armed = 0;
        void ParkOnceThenFail()
        {
            if (!Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                parked.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                {
                    return;
                }

                thrown.TrySetResult();
                throw new InvalidOperationException(cycleFault);
            }
        }

        var surfaced = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (Exception fault in e.Exception.InnerExceptions.Where(f => f.Message.Contains(run, StringComparison.Ordinal)))
            {
                surfaced.Enqueue(fault.Message);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        SearchHost? replica = null;
        try
        {
            replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, onRead: ParkOnceThenFail));
            (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
            Volatile.Write(ref armed, 1);
            await parked.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            // Shutdown abandons the parked cycle; only then does it fail.
            replica.Dispose();
            replica = null;
            release.Set();
            await thrown.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            for (int round = 0; round < 10; round++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            release.Set();
            replica?.Dispose();
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        surfaced.ShouldNotContain(cycleFault);
    }

    // Stopping while the loop waits between cycles ends it successfully: a cancelled ExecuteTask can be reported as a host
    // failure too. The wait's clock shows the loop is in that wait before the stop.
    [Fact]
    public async Task StoppingBetweenCycles_EndsTheLoopSuccessfully()
    {
        using var ring = new RingDirectory();
        var between = new BetweenCycles();
        using ServiceProvider services = ComposeShared(ring, s => s.AddSingleton(Hourly(between)));
        ContinuationKeyRing keyRing = services.GetRequiredService<ContinuationKeyRing>();
        await keyRing.StartAsync(TestContext.Current.CancellationToken);
        Task loop = keyRing.ExecuteTask.ShouldNotBeNull();

        await between.Entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        loop.IsCompleted.ShouldBeFalse(loop.Exception?.ToString() ?? loop.Status.ToString());
        await keyRing.StopAsync(TestContext.Current.CancellationToken);

        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
    }

    // A cycle that fails while the container is being disposed, before the service itself is (which is what stops it), is
    // handled like any failed cycle: the loop records the failure and waits for the next cycle, and the disposal then ends
    // it quietly. The failure handling must not need the disposed container. The disposal is held, by a service it disposes
    // before the key ring, while the parked cycle fails.
    [Fact]
    public async Task ACycleFailingWhileTheContainerIsDisposed_IsRecorded_AndTheDisposalThenEndsTheLoopQuietly()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var release = new ManualResetEventSlim(initialState: false);
        using var hold = new DisposalHold();
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 1;
        void ParkFirstCycleThenFail()
        {
            if (!Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                parked.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                {
                    return;
                }

                thrown.TrySetResult();
                throw new InvalidOperationException("The cycle failed as the container was disposed.");
            }
        }

        var between = new BetweenCycles();
        ServiceProvider services = ComposeShared(ring, s =>
        {
            s.AddSingleton(Hourly(between));
            GateKeyReads(open, onRead: ParkFirstCycleThenFail)(s);
            s.AddSingleton(_ => hold);
        });
        Task? disposing = null;
        try
        {
            ContinuationKeyRing keyRing = services.GetRequiredService<ContinuationKeyRing>();
            await keyRing.StartAsync(TestContext.Current.CancellationToken);
            Task loop = keyRing.ExecuteTask.ShouldNotBeNull();
            await parked.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            ContinuationKeyGate gate = services.GetRequiredService<ContinuationKeyGate>();

            // Created after the key ring, so disposed before it: the container is disposed, the key ring not yet stopped.
            services.GetRequiredService<DisposalHold>();
            disposing = Task.Run(services.Dispose, TestContext.Current.CancellationToken);
            await hold.Disposing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Should.Throw<ObjectDisposedException>(() => services.GetService<ContinuationKeyRingTiming>());
            loop.IsCompleted.ShouldBeFalse(loop.Exception?.ToString() ?? loop.Status.ToString());

            release.Set();
            await thrown.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await Task.WhenAny(between.Entered, loop).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            between.Entered.IsCompleted.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());

            // Only the failure handler records Failed, and only while not stopping.
            gate.State.Outcome.ShouldBe(KeyRingOutcome.Failed);

            hold.Release();
            await disposing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await loop.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        }
        finally
        {
            release.Set();
            hold.Release();
            if (disposing is not null)
            {
                await disposing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }

            await services.DisposeAsync();
        }
    }

    [Fact]
    public async Task SuccessorThatCantTakeTheLockForSeveralChecks_IsDegraded()
    {
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(1));
        using FileStream peer = ring.HoldLock();
        using SearchHost replica = Replica(ring, timing: Fast);

        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains("ring lock", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Degraded);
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
    public async Task ExposureFoundLater_KeepsTheReplicaNotReady_UntilTheKeyIsTightened_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        if (!OperatingSystem.IsWindows())
        {
            string issued = await FirstNextAsync(replica);
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.OtherRead);
            (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy)).Description.ShouldNotBeNull().ShouldContain("readable by other users");

            // A key known to be exposed is not honoured: nothing is redeemed or issued with it.
            CloseRefreshWindow(replica);
            (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
            (await replica.GetAsync(PagedQuery)).StatusCode.ShouldNotBe(HttpStatusCode.OK);

            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly);
            (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
            (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void PlaintextKeyReadableByOthers_IsRefused_EvenUnderAPrivateParent_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        Should.Throw<InvalidOperationException>(() => Replica(ring)).Message.ShouldContain("readable by other users");
    }

    [Fact]
    public void OwnerOnlyKeyThroughALinkedRingDirectory_Starts_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic links need no privilege on Linux only.");
        using var ring = new RingDirectory();
        DirectoryInfo parent = Directory.CreateTempSubdirectory("ignixa-linked-ring-");
        try
        {
            ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly);
            }

            string link = Path.Combine(parent.FullName, "ring");
            Directory.CreateSymbolicLink(link, ring.Path);
            using SearchHost replica = SearchHost.Start(setup =>
            {
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = link;
            });

            ring.KeyFiles.Length.ShouldBe(1);
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PlaintextKeyReadableByTheGroupOnly_Starts_WithAWarning_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.GroupRead);
        }

        using var warnings = new LogCapture();
        using SearchHost replica = Replica(ring, configureServices: services => services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(warnings));

        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        warnings.Messages.ShouldContain(m => m.Contains("readable by the group", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RevocationSeenUnderTheLock_WhileTheReplacementWriteHangs_IsRefusedAndNotReady()
    {
        using var ring = new RingDirectory();

        // Close to expiry, so every cycle goes on to the lock to write a successor.
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(1));
        using var open = new ManualResetEventSlim(initialState: true);
        using var writes = new ManualResetEventSlim(initialState: true);
        int armed = 0;
        Guid current = Guid.Parse(Path.GetFileNameWithoutExtension(ring.KeyFiles.Single())["key-".Length..]);
        void RevokeBetweenAssessments()
        {
            // Only the read the cycle makes while it holds the ring lock: the one after its first assessment.
            if (Volatile.Read(ref armed) == 1 && IsLockHeld(ring) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                using ServiceProvider writer = ring.Writer();
                writer.GetRequiredService<IKeyManager>().RevokeKey(current, "test");
            }
        }

        // The peer holds the lock until the replica has issued a link, so no successor exists yet.
        FileStream peer = ring.HoldLock();
        SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, writesOpen: writes, onRead: RevokeBetweenAssessments));
        try
        {
            (await WaitForCheckedHealthAsync(replica)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            string issued = await FirstNextAsync(replica);
            writes.Reset();
            Volatile.Write(ref armed, 1);
            await peer.DisposeAsync();

            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
            Volatile.Read(ref armed).ShouldBe(0);
            CloseRefreshWindow(replica);

            // With its only key revoked and no replacement written, Data Protection can't load a ring at all, so the link
            // fails as a server error rather than 400. What matters is that it's refused: a ring cached before the
            // revocation would still redeem it. Readiness can flip a moment before the cache is expired, so poll briefly.
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            guard.CancelAfter(TimeSpan.FromSeconds(10));
            while ((await replica.FollowAsync(issued)).StatusCode == HttpStatusCode.OK)
            {
                await Task.Delay(100, guard.Token);
            }
        }
        finally
        {
            await peer.DisposeAsync();
            writes.Set();
            replica.Dispose();
        }
    }

    [Fact]
    public void PlaintextKeyReadableAcrossMixedPermissionClasses_IsRefused_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
        if (!OperatingSystem.IsWindows())
        {
            // The group may search the directory, and "other" may read the key: a member of the directory's group who is
            // outside the key's group reads it.
            File.SetUnixFileMode(ring.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            File.SetUnixFileMode(ring.KeyFiles.Single(), OwnerOnly | UnixFileMode.OtherRead);
        }

        Should.Throw<InvalidOperationException>(() => Replica(ring)).Message.ShouldContain("readable by other users");
    }

    [Fact]
    public void RingReachedThroughALinkWhoseTargetClimbsOutOfAnotherLink_IsJudgedWhereItReallyIs_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        DirectoryInfo root = Directory.CreateTempSubdirectory("ignixa-link-climb-");
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode Public = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                string publicRing = Directory.CreateDirectory(Path.Combine(root.FullName, "public", "ring"), Public).FullName;
                Directory.CreateDirectory(Path.Combine(root.FullName, "public", "deep"), Public);
                File.SetUnixFileMode(Path.Combine(root.FullName, "public"), Public);
                string decoy = Directory.CreateDirectory(Path.Combine(root.FullName, "private", "ring"), Private).FullName;
                File.SetUnixFileMode(Path.Combine(root.FullName, "private"), Private);
                File.SetUnixFileMode(root.FullName, Public);
                SharedFiles.WriteAllText(Path.Combine(publicRing, ContinuationKeyRingRepository.MarkerFileName), "ring");
                SharedFiles.WriteAllText(Path.Combine(decoy, ContinuationKeyRingRepository.MarkerFileName), "decoy");

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDataProtection().SetApplicationName(ContinuationKeyRing.ApplicationName)
                    .PersistKeysToFileSystem(new DirectoryInfo(publicRing)).DisableAutomaticKeyGeneration();
                using (ServiceProvider writer = services.BuildServiceProvider())
                {
                    writer.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(80));
                }

                File.SetUnixFileMode(Directory.GetFiles(publicRing, "key-*.xml").Single(), OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

                // configured -> private/bridge/../ring, with bridge -> public/deep: the kernel opens public/ring, while a
                // lexical reading lands on the private decoy.
                File.CreateSymbolicLink(Path.Combine(root.FullName, "private", "bridge"), Path.Combine(root.FullName, "public", "deep"));
                string configured = Path.Combine(root.FullName, "configured");
                File.CreateSymbolicLink(configured, "private/bridge/../ring");

                Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
                {
                    setup.UseConfiguredKeyRing = true;
                    setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = configured;
                    setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:AllowUnencryptedKeys"] = "true";
                })).Message.ShouldContain("readable by other users");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OnlyKeyRevokedWhileReplacementsKeepFailing_RefusesEveryRedemption_EvenAfterAFailedFrameworkRefresh()
    {
        using var ring = new RingDirectory();
        bool shareFull = false;
        using var open = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, () => Volatile.Read(ref shareFull)));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string issued = await FirstNextAsync(replica);
        CloseRefreshWindow(replica);
        Guid revoked = Guid.Parse(Path.GetFileNameWithoutExtension(ring.KeyFiles.Single())["key-".Length..]);

        Volatile.Write(ref shareFull, true);
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(revoked, "test");
        }

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        IKeyRingProvider framework = replica.Services.GetRequiredService<IKeyRingProvider>();
        bool refreshFailed = false;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            // With no usable key the framework's own refresh fails, and puts back the ring it had cached before the
            // revocation for a while, after which it no longer throws; the link must stay refused all the same.
            try
            {
                _ = framework.GetCurrentKeyRing();
            }
            catch (InvalidOperationException)
            {
                refreshFailed = true;
            }

            (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        refreshFailed.ShouldBeTrue();

        Volatile.Write(ref shareFull, false);

        // The provider may still hold the ring it put back after its failed refreshes, with the revoked key; its probe
        // shows that, so the gate stays closed until the framework has loaded the replacement.
        using (var written = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            written.CancelAfter(TimeSpan.FromSeconds(30));
            while (ring.KeyFiles.Length < 2)
            {
                await Task.Delay(50, written.Token);
            }
        }

        (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy, seconds: 180);
        (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // A replica that has seen the successor in the ring, which peers already issue links under, but whose provider hasn't
    // loaded it, can't redeem those links: before the old key ends it must either redeem them or be not ready.
    [Fact]
    public async Task ReplicaWhoseFrameworkRefreshStalls_NeverServesReadyWhileItCantRedeemPeersLinks_AndRedeemsThemOnceItLoadsTheSuccessor()
    {
        using var ring = new RingDirectory();
        DateTimeOffset handover = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(45);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), handover);
        using var open = new ManualResetEventSlim(initialState: true);
        using var refreshes = new ManualResetEventSlim(initialState: true);
        try
        {
            // No replica writes the successor itself: the test does, as a peer would.
            using FileStream peer = ring.HoldLock();
            using SearchHost warm = Replica(ring, timing: Fast);
            using SearchHost stalled = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, frameworkRefreshesOpen: refreshes));
            (await WaitForCheckedHealthAsync(warm)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            (await WaitForCheckedHealthAsync(stalled)).Status.ShouldNotBe(HealthStatus.Unhealthy);

            // Without the startup window, the receiver can't refresh on demand when it meets an unknown key.
            CloseRefreshWindow(stalled);
            refreshes.Reset();
            Guid successor = ring.CreateKey(handover, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
            string issued = await IssuedUnderAsync(warm, successor);

            bool redeemedOrNotReady = false;
            while (DateTimeOffset.UtcNow < handover - TimeSpan.FromSeconds(2))
            {
                if ((await KeyRingHealthAsync(stalled)).Status == HealthStatus.Unhealthy
                    || (await stalled.FollowAsync(issued)).StatusCode == HttpStatusCode.OK)
                {
                    redeemedOrNotReady = true;
                    break;
                }

                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            redeemedOrNotReady.ShouldBeTrue("a replica that can't redeem a peer's link under the current key isn't ready");
            (await KeyRingHealthAsync(warm)).Status.ShouldNotBe(HealthStatus.Unhealthy);

            await Task.Delay(handover - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            (await KeyRingHealthAsync(stalled)).Status.ShouldBe(HealthStatus.Unhealthy);
            (await KeyRingHealthAsync(warm)).Status.ShouldNotBe(HealthStatus.Unhealthy);

            refreshes.Set();
            await WaitForHealthAsync(stalled, h => h.Status != HealthStatus.Unhealthy);
            (await stalled.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            refreshes.Set();
        }
    }

    // A replica known to lag the current key stays not ready through an outage that follows: only a probe that shows it has
    // caught up clears the lag, and a cycle that reads nothing (here, the marker hidden) can't.
    [Fact]
    public async Task ReplicaKnownToLag_StaysNotReadyThroughAMissingMarker_UntilItLoadsTheCurrentKey()
    {
        using var ring = new RingDirectory();
        DateTimeOffset handover = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), handover);
        using var open = new ManualResetEventSlim(initialState: true);
        using var refreshes = new ManualResetEventSlim(initialState: true);
        string hidden = ring.MarkerPath + ".hidden";
        try
        {
            using FileStream peer = ring.HoldLock();
            using SearchHost warm = Replica(ring, timing: Fast);
            using SearchHost stalled = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, frameworkRefreshesOpen: refreshes));
            (await WaitForCheckedHealthAsync(warm)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            (await WaitForCheckedHealthAsync(stalled)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            CloseRefreshWindow(stalled);
            refreshes.Reset();
            Guid successor = ring.CreateKey(handover, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
            string issued = await IssuedUnderAsync(warm, successor);
            await WaitForHealthAsync(stalled, h => h.Status == HealthStatus.Unhealthy);

            SharedFiles.Move(ring.MarkerPath, hidden);
            using (var outage = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                outage.CancelAfter(TimeSpan.FromSeconds(3));
                while (!outage.IsCancellationRequested)
                {
                    (await KeyRingHealthAsync(stalled)).Status.ShouldBe(HealthStatus.Unhealthy, "a known lag survives an outage");
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                }
            }

            DateTimeOffset.UtcNow.ShouldBeLessThan(handover, "the outage was observed before the old key expired");
            SharedFiles.Move(hidden, ring.MarkerPath);
            refreshes.Set();
            await WaitForHealthAsync(stalled, h => h.Status != HealthStatus.Unhealthy);
            (await stalled.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            refreshes.Set();
            if (File.Exists(hidden))
            {
                SharedFiles.Move(hidden, ring.MarkerPath);
            }
        }
    }

    [Fact]
    public async Task NonDefaultKeyRevokedWhileTheDefaultIsHeld_RefusesItsLinks_WhileFrameworkRefreshesFail()
    {
        using var ring = new RingDirectory();
        Guid older = ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(2), DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        int failing = 0;
        int failed = 0;
        int reads = 0;
        using var open = new ManualResetEventSlim(initialState: true);
        using FileStream peer = ring.HoldLock();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(
            open,
            onRead: () => Interlocked.Increment(ref reads),
            failFrameworkRefreshes: () => Volatile.Read(ref failing) == 1 && Interlocked.Increment(ref failed) > 0));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string underOlder = await FirstNextAsync(replica);
        KeyIdOf(underOlder).ShouldBe(older);

        Guid current = ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        (await replica.FollowAsync(underOlder)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Volatile.Write(ref failing, 1);
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(older, "test");
        }

        // Revocation takes effect within one check: let the cycle read the ring a few times first.
        int revokedAt = Volatile.Read(ref reads);
        using (var cycled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            cycled.CancelAfter(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref reads) < revokedAt + 5)
            {
                await Task.Delay(50, cycled.Token);
            }
        }

        for (int attempt = 0; attempt < 15; attempt++)
        {
            (await replica.FollowAsync(underOlder)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        Volatile.Read(ref failed).ShouldBeGreaterThan(0, "the framework's own refresh failed while the links were tried");
    }

    [Fact]
    public async Task ReplicaStillServingARevokedKey_WhileAUsableOneExists_IsNotReady_AndRefusesItsLinks()
    {
        using var ring = new RingDirectory();
        Guid revoked = ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        int failing = 0;
        int failed = 0;
        using var open = new ManualResetEventSlim(initialState: true);
        using FileStream peer = ring.HoldLock();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, failFrameworkRefreshes: () =>
            Volatile.Read(ref failing) == 1 && Interlocked.Increment(ref failed) > 0));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string issued = await FirstNextAsync(replica);

        // A peer writes a usable replacement and revokes the old key; this provider's own refreshes fail, so it keeps
        // serving the ring it had, with only the old key.
        Volatile.Write(ref failing, 1);
        Guid replacement = ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromHours(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeKey(revoked, "test");
        }

        // Seeing the replacement alone already makes the replica lag (not ready, gate open); wait for the revocation.
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy && h.Description?.Contains("no longer usable", StringComparison.Ordinal) == true);
        (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
        Volatile.Read(ref failed).ShouldBeGreaterThan(0);

        // The framework holds the ring it put back for about 2 minutes before it refreshes again.
        Volatile.Write(ref failing, 0);
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy, seconds: 180);
        (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        string fresh = await IssuedUnderAsync(replica, replacement);
        (await replica.FollowAsync(fresh)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NormalRotation_KeepsEveryReplicaReadyAcrossTheOldKeysExpiry_AndLinksRedeemAcrossThem()
    {
        using var ring = new RingDirectory();
        DateTimeOffset handover = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(40);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), handover);
        using SearchHost first = Replica(ring, timing: Fast);
        using SearchHost second = Replica(ring, timing: Fast);
        string before = await FirstNextAsync(first);

        while (DateTimeOffset.UtcNow < handover + TimeSpan.FromSeconds(5))
        {
            (await KeyRingHealthAsync(first)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            (await KeyRingHealthAsync(second)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        ring.KeyFiles.Length.ShouldBe(2);
        (await second.FollowAsync(before)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldRedeemEachOthersLinksAsync([first, second]);
    }

    // Data Protection refreshes in the background, so a slow but working share delays each replica's view of the successor
    // by a moment. Readiness must not drop on every replica at once at each rotation because of it.
    [Fact]
    public async Task NormalRotation_WithASlowButWorkingRefresh_NeverDropsReadiness()
    {
        using var ring = new RingDirectory();
        DateTimeOffset handover = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(40);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), handover);
        using var open = new ManualResetEventSlim(initialState: true);
        Action<IServiceCollection> slow = GateKeyReads(open, frameworkRefreshDelay: TimeSpan.FromSeconds(1));

        // The successor appears while both replicas are watched, written by a peer: each replica sees it in the ring before
        // its provider's background refresh has loaded it.
        using FileStream peer = ring.HoldLock();
        using SearchHost first = Replica(ring, timing: Fast, configureServices: slow);
        using SearchHost second = Replica(ring, timing: Fast, configureServices: slow);
        (await WaitForCheckedHealthAsync(first)).Status.ShouldNotBe(HealthStatus.Unhealthy);
        (await WaitForCheckedHealthAsync(second)).Status.ShouldNotBe(HealthStatus.Unhealthy);
        string before = await FirstNextAsync(first);
        DateTimeOffset successorAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        bool written = false;

        while (DateTimeOffset.UtcNow < handover + TimeSpan.FromSeconds(5))
        {
            if (!written && DateTimeOffset.UtcNow >= successorAt)
            {
                ring.CreateKey(handover, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
                written = true;
            }

            (await KeyRingHealthAsync(first)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            (await KeyRingHealthAsync(second)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        ring.KeyFiles.Length.ShouldBe(2);
        (await second.FollowAsync(before)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldRedeemEachOthersLinksAsync([first, second]);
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

        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy)).Status.ShouldBe(HealthStatus.Unhealthy);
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

        await WaitForHealthAsync(
            replica, h => h.Status == HealthStatus.Unhealthy && h.Description?.Contains("readable by other users", StringComparison.Ordinal) == true);
        SharedFiles.Delete(ring.MarkerPath);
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

    private static bool IsLockHeld(RingDirectory ring)
    {
        try
        {
            using FileStream probe = ring.HoldLock();
            return false;
        }
        catch (IOException)
        {
            return true;
        }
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

    private static ServiceProvider ComposeShared(RingDirectory ring, Action<IServiceCollection> after) =>
        Compose(
            new Dictionary<string, string?>
            {
                [$"{ContinuationKeyRingSettings.SectionName}:Path"] = ring.Path,
                [$"{ContinuationKeyRingSettings.SectionName}:AllowUnencryptedKeys"] = "true",
            },
            before: null,
            after);

    /// <summary>Cycles an hour apart, so a test sees exactly one wait between cycles, on <paramref name="waits"/>.</summary>
    private static ContinuationKeyRingTiming Hourly(TimeProvider waits) =>
        new(TimeSpan.FromHours(1), TimeSpan.FromHours(1)) { Waits = waits };

    /// <summary>The clock of the key ring's wait between cycles: it shows when the loop starts that wait.</summary>
    private sealed class BetweenCycles : TimeProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _entered.TrySetResult();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>A service whose disposal shows the container is being disposed, and holds that disposal until released.</summary>
    private sealed class DisposalHold : IDisposable
    {
        private readonly TaskCompletionSource _disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposing => _disposing.Task;

        public void Release() => _released.TrySetResult();

        public void Dispose()
        {
            if (_disposing.TrySetResult())
            {
                _released.Task.Wait(TimeSpan.FromSeconds(30));
            }
        }
    }

    // The key ring's log: when it reports a failed cycle, it stops the key ring (whose stop requests cancellation at once) and
    // then fails, on the loop's thread.
    private sealed class StopThenFailOnCycleFailure : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        private readonly TaskCompletionSource<Task> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed = 1;

        public ContinuationKeyRing? KeyRing { get; set; }

        /// <summary>Gets the key ring's stop, once the log has requested it and is about to fail.</summary>
        public Task<Task> Stopped => _stopped.Task;

        public bool LoopRanToTheFailure { get; private set; }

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
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("check failed (InvalidOperationException)", StringComparison.Ordinal)
                && KeyRing is { ExecuteTask: { } loop } keyRing
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Task stop = keyRing.StopAsync(CancellationToken.None);
                LoopRanToTheFailure = !loop.IsCompleted;
                _stopped.TrySetResult(stop);
                throw new InvalidOperationException("The failure handling failed as the host stopped.");
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class NullXmlEncryptor : Microsoft.AspNetCore.DataProtection.XmlEncryption.IXmlEncryptor
    {
        public Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlInfo Encrypt(System.Xml.Linq.XElement plaintextElement) =>
            throw new NotSupportedException();
    }

    // Parks a replica's own ring check at the start of its next read, lets exactly that read through, then holds the read
    // that starts the first check after a successful one. Each read records the outcome the previous check published, so
    // "completed" means a check that succeeded: a failed check (its read threw, or a later step did) is followed by another,
    // as the cycle itself retries, up to MaxFailedChecks. Reads by Data Protection's refreshes don't count. Each check must
    // read the ring once (no check can take the lock while a peer holds it). Every hold lasts until Release.
    private sealed class CheckGate : IDisposable
    {
        private const int MaxFailedChecks = 3;
        private readonly ManualResetEventSlim _parkedReadGoes = new(initialState: true);
        private readonly ManualResetEventSlim _nextReadGoes = new(initialState: true);
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentQueue<KeyRingOutcome> _outcomes = new();
        private int _armed;
        private int _reads;

        public Task Parked => _parked.Task;

        /// <summary>Gets a task that completes when a check after the parked read has succeeded, or fails after too many failed checks.</summary>
        public Task OneCheckCompleted => _completed.Task;

        /// <summary>Gets or sets the replica's published key ring state, read at each read to learn the previous check's outcome.</summary>
        public Func<KeyRingState>? State { get; set; }

        /// <summary>Gets or sets which reads, counted from the parked one (1), throw as a share would (a scanner holding a file).</summary>
        public Func<int, bool>? ThrowOnRead { get; set; }

        /// <summary>Gets the outcome of each check since the parked read, in order.</summary>
        public IReadOnlyList<KeyRingOutcome> Outcomes => [.. _outcomes];

        public void OnRead()
        {
            if (Volatile.Read(ref _armed) == 0 || _completed.Task.IsCompleted || Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                return;
            }

            int read = Interlocked.Increment(ref _reads);
            if (read == 1)
            {
                _parked.TrySetResult();
                _parkedReadGoes.Wait();
            }
            else
            {
                KeyRingOutcome previous = State!().Outcome;
                _outcomes.Enqueue(previous);
                if (previous != KeyRingOutcome.Failed)
                {
                    _completed.TrySetResult();
                    _nextReadGoes.Wait();
                    return;
                }

                if (read - 1 >= MaxFailedChecks)
                {
                    _completed.TrySetException(new InvalidOperationException($"{read - 1} checks in a row failed after the revocation: {string.Join(", ", Outcomes)}."));
                    _nextReadGoes.Wait();
                    return;
                }
            }

            if (ThrowOnRead?.Invoke(read) == true)
            {
                throw new IOException("The share is busy: a scanner holds the new file.");
            }
        }

        public void ParkNextRead()
        {
            _parkedReadGoes.Reset();
            _nextReadGoes.Reset();
            Volatile.Write(ref _armed, 1);
        }

        public void LetTheParkedReadThrough() => _parkedReadGoes.Set();

        public void Release()
        {
            _parkedReadGoes.Set();
            _nextReadGoes.Set();
        }

        public void Dispose()
        {
            _parkedReadGoes.Dispose();
            _nextReadGoes.Dispose();
        }
    }
}
