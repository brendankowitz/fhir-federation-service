using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The ring part of a check is bounded (#176): every ring call waits at most a call limit within one ring budget per check.
/// A call that overruns is left running and the check ends like a ring outage; the record is still read and written; no
/// other ring call starts while one is outstanding, and never more than two are; a hung write keeps the ring lock until it
/// returns; whatever a hung read found is refused, and nothing else of it is used.
/// </summary>
public sealed class ContinuationKeyRingBoundTests
{
    // Short limits, so a hang shows within seconds; long enough for an ordinary call on a loaded machine.
    private static readonly ContinuationKeyRingTiming Bound = Fast with
    {
        RingCallTimeout = TimeSpan.FromSeconds(2),
        RingBudget = TimeSpan.FromSeconds(4),
        RingStuckCeiling = TimeSpan.FromMinutes(10),
    };

    // 1. A read of the ring's keys that never returns: the record is still read and written, a peer's recorded entry and a
    // revocation seen before the hang are both refused and the latter recorded, the replica is Degraded until its loaded key
    // expires, then Unhealthy, and no second ring call starts.
    [Fact]
    public async Task KeysReadThatNeverReturns_LeavesTheRecordReadAndWritten_AndStartsNoOtherRingCall()
    {
        using var ring = new RingDirectory();
        DateTimeOffset expires = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(45);
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), expires);
        using FileStream peer = ring.HoldLock();
        using var open = new ManualResetEventSlim(initialState: true);
        using var gate = new RecordGate();
        int reads = 0;
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Bound, configureServices: services =>
        {
            GateKeyReads(open, cycleReadStarting: () => Interlocked.Increment(ref reads))(services);
            GateRecord(gate)(services);
        });
        try
        {
            (await WaitForCheckedHealthAsync(replica)).Status.ShouldNotBe(HealthStatus.Unhealthy);
            CheckCounter checks = replica.Services.GetRequiredService<CheckCounter>();

            // Seen in the ring before the hang, while the record can't be written.
            Guid seen = Guid.NewGuid();
            gate.WriteFault = () => new IOException("The record's storage is full.");
            ring.Revoke(seen);
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, seen)), "the ring's revocation is refused");
            File.Exists(ring.Record.EntryFor(seen)).ShouldBeFalse();

            // A read that started after the reads were held, and its overrun: not just any overrun a loaded machine shows.
            int readsAtTheReset = Volatile.Read(ref reads);
            open.Reset();
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref reads) > readsAtTheReset), "a read starts and is held");
            HealthCheckResult stalled = await WaitForHealthAsync(replica, h => h.Description?.Contains("reading its keys", StringComparison.Ordinal) == true);
            int readsAtTheHang = Volatile.Read(ref reads);
            stalled.Status.ShouldBe(HealthStatus.Degraded);
            stalled.Description.ShouldNotBeNull().ShouldNotContain(ring.Path);

            int checksAtTheHang = checks.Started;
            await UntilAsync(replica, () => Task.FromResult(checks.Started >= checksAtTheHang + 3), "later checks still read the record");

            Guid recordedByAPeer = Guid.NewGuid();
            WriteEntry(ring.Record, RevocationEntry.ForKey(recordedByAPeer, DateTimeOffset.UtcNow));
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, recordedByAPeer)), "a peer's recorded entry is refused within a check");

            gate.WriteFault = null;
            await UntilAsync(replica, () => Task.FromResult(File.Exists(ring.Record.EntryFor(seen))), "the revocation seen before the hang is recorded while the ring hangs");

            Volatile.Read(ref reads).ShouldBe(readsAtTheHang, "no other ring read starts while one is outstanding");
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Degraded);

            await Task.Delay(expires - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
            Volatile.Read(ref reads).ShouldBe(readsAtTheHang);
        }
        finally
        {
            open.Set();
        }
    }

    // 2. Ring calls that never return: one replacement after the stuck ceiling, and never more than two outstanding, through
    // a third ceiling and more.
    [Fact]
    public async Task RingCallsStuckThroughAThirdCeiling_AreNeverMoreThanTwo()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        int reads = 0;
        using SearchHost replica = Replica(
            ring,
            timing: Bound with { RingStuckCeiling = TimeSpan.FromSeconds(2) },
            configureServices: GateKeyReads(open, cycleReadStarting: () => Interlocked.Increment(ref reads)));
        try
        {
            int before = Volatile.Read(ref reads);
            open.Reset();
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref reads) - before >= 2), "the stuck read is replaced after the ceiling", 60);
            await Task.Delay(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
            (Volatile.Read(ref reads) - before).ShouldBe(2);
            HealthCheckResult health = await KeyRingHealthAsync(replica);
            health.Status.ShouldBe(HealthStatus.Degraded);
            health.Description.ShouldNotBeNull().ShouldContain("2 calls to it are stuck");
        }
        finally
        {
            open.Set();
        }
    }

    // 3 and 8. A stuck read of the ring's keys that returns late, while another one is still stuck: its keys and dates change
    // nothing (no state from them, no key created, no creation date learned), but a revocation it found, here only after
    // the overrun, is refused at the next check.
    [Fact]
    public async Task StuckKeysReadThatReturnsLate_ChangesNothing_ButItsRevocationsAreRefused()
    {
        using var ring = new RingDirectory();
        using var first = new ManualResetEventSlim(initialState: false);
        using var second = new ManualResetEventSlim(initialState: false);
        int armed = 0;
        int held = 0;
        using SearchHost replica = Replica(ring, timing: Bound with { RingStuckCeiling = TimeSpan.FromSeconds(2) });
        Guid current = KeyOf(ring.KeyFiles.Single());
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();

        // The cycle's next read is held before it lists the ring; the one after it too.
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is null && Volatile.Read(ref armed) == 1 && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                (Interlocked.Increment(ref held) == 1 ? first : second).Wait();
            }
        };
        try
        {
            Volatile.Write(ref armed, 1);
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref held) >= 1), "the cycle's read is held");
            await WaitForHealthAsync(replica, h => h.Description?.Contains("reading its keys", StringComparison.Ordinal) == true);

            // After the overrun: a peer revokes the current key and adds another. Only the held read can see either.
            ring.Revoke(current);
            Guid added = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref held) >= 2), "the stuck read is replaced, and the replacement is held too", 60);

            first.Set();
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, current)), "the late read's revocation is refused");
            for (int sample = 0; sample < 20; sample++)
            {
                gate.State.Outcome.ShouldNotBe(KeyRingOutcome.Checked, "nothing is decided from the late read's keys");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            ring.KeyFiles.Length.ShouldBe(2, "no key is created from the late read");
            Learned(replica, added).ShouldBeFalse("no creation date is learned from the late read");
        }
        finally
        {
            first.Set();
            second.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // 4. A revocation on the share that hangs under the ring lock: the check ends, but the lock stays held until the write
    // returns, so a peer sees it busy and can't write meanwhile; then it is released.
    [Fact]
    public async Task RevocationHungUnderTheLock_KeepsTheLockHeldUntilItReturns()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var revokes = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Bound, configureServices: GateKeyReads(open, revokesOpen: revokes));
        Guid old = KeyOf(ring.KeyFiles.Single());
        await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        revokes.Reset();
        try
        {
            WriteEntry(ring.Record, RevocationEntry.ForKey(old, DateTimeOffset.UtcNow));
            await WaitForHealthAsync(replica, h => h.Description?.Contains("revoking a key on the share", StringComparison.Ordinal) == true);
            for (int sample = 0; sample < 10; sample++)
            {
                LockIsFree(ring).ShouldBeFalse("the lock stays held while the write under it hasn't returned");
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            revokes.Set();
        }

        await UntilAsync(replica, () => Task.FromResult(LockIsFree(ring)), "the lock is released once the write returns");
        await UntilAsync(replica, () => Task.FromResult(ring.IsRevokedOnTheShare(old)), "the key is revoked on the share");
    }

    // 5 (:728). A ring read revokes the key Data Protection serves while another usable key remains, and a revocation the
    // record asks for then hangs under the lock: the replica is not ready at once, before that write is even given up on.
    [Fact]
    public async Task ServingKeyRevokedByARingRead_IsNotReadyBeforeARevocationUnderTheLockHangs()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var revokes = new ManualResetEventSlim(initialState: true);
        FileStream? peer = null;
        int armed = 0;
        Guid serving = Guid.Empty;

        // As the cycle's read starts: the share revokes the key it serves, and the peer lets the lock go.
        void RevokeTheServingKeyAndFreeTheLock()
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                ring.Revoke(serving);
                peer!.Dispose();
            }
        }

        using SearchHost replica = Replica(
            ring,
            timing: Bound with { RingCallTimeout = TimeSpan.FromSeconds(60), RingBudget = TimeSpan.FromSeconds(120) },
            configureServices: GateKeyReads(open, revokesOpen: revokes, cycleReadStarting: RevokeTheServingKeyAndFreeTheLock));
        Guid first = KeyOf(ring.KeyFiles.Single());
        await FirstNextAsync(replica);
        Guid usable = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, usable);
        serving = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, serving);
        await CaughtUpAsync(replica);

        // The record asks for the first key to be revoked on the share; the lock is busy until the cycle reads the ring.
        peer = ring.HoldLock();
        try
        {
            WriteEntry(ring.Record, RevocationEntry.ForKey(first, DateTimeOffset.UtcNow));
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, first)), "the recorded key is refused");
            revokes.Reset();
            Volatile.Write(ref armed, 1);

            HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy, seconds: 20);
            health.Description.ShouldNotBeNull().ShouldContain($"Data Protection serves key {serving}");
            health.Description.ShouldContain("the continuation key ring revokes");
            ring.IsRevokedOnTheShare(first).ShouldBeFalse("the revocation under the lock is still hanging");
        }
        finally
        {
            Volatile.Write(ref armed, 0);
            revokes.Set();
            if (peer is not null)
            {
                await peer.DisposeAsync();
            }
        }
    }

    // 6. A probe that never returns: the check ends with the lag it already knew kept, and no other ring call starts while
    // the probe is outstanding.
    [Fact]
    public async Task StuckProbe_EndsTheCheckWithTheLagKept_AndStartsNoOtherRingCall()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var probes = new StuckProbes();
        int reads = 0;
        using SearchHost replica = Replica(
            ring,
            timing: Bound with { Settle = TimeSpan.FromMilliseconds(300) },
            configureServices: services =>
            {
                GateKeyReads(open, cycleReadStarting: () => Interlocked.Increment(ref reads))(services);
                ServiceDescriptor framework = services.Last(d => d.ServiceType == typeof(IKeyRingProvider));
                services.AddSingleton<IKeyRingProvider>(sp => new StuckProbeRing(
                    (IKeyRingProvider)(framework.ImplementationInstance ?? framework.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, framework.ImplementationType!)),
                    probes));
            });
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);

        // The probes keep getting the ring Data Protection served before the new key: the lag is published.
        probes.ServeTheRingServedNow();
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        HealthCheckResult lagging = await WaitForHealthAsync(replica, h => h.Description?.Contains("still protects with key", StringComparison.Ordinal) == true);
        lagging.Status.ShouldBe(HealthStatus.Unhealthy);

        // Then a probe never returns.
        probes.Stick();
        HealthCheckResult stalled = await WaitForHealthAsync(replica, h => h.Description?.Contains("probing Data Protection", StringComparison.Ordinal) == true);
        stalled.Status.ShouldBe(HealthStatus.Unhealthy);
        stalled.Description.ShouldNotBeNull().ShouldContain("still protects with key", customMessage: "the lag it knew is kept");
        int readsWhileStuck = Volatile.Read(ref reads);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Volatile.Read(ref reads).ShouldBe(readsWhileStuck, "no other ring call starts while the probe is outstanding");
        (await KeyRingHealthAsync(replica)).Description.ShouldNotBeNull().ShouldContain("still protects with key");
        _ = current;
    }

    // #191, point 4 (Copilot, :713). A probe whose Unprotect hangs after its Protect showed the old key: the key id it showed
    // still reaches the cycle, so the lag is published (not ready), as before #176, not lost to a Degraded stall.
    [Fact]
    public async Task ProbeWhoseUnprotectHangs_StillPublishesTheLagItsProtectShowed()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var probes = new StuckProbes();
        using SearchHost replica = Replica(
            ring,
            timing: Bound with { Settle = TimeSpan.FromMilliseconds(300) },
            configureServices: services =>
            {
                // Armed by the first of the cycle's reads that shows the new key: that check's first probe hangs in Unprotect.
                GateKeyReads(open, afterCycleKeys: keys =>
                {
                    if (keys.Count > 1)
                    {
                        probes.StickUnprotect();
                    }
                })(services);
                ServiceDescriptor framework = services.Last(d => d.ServiceType == typeof(IKeyRingProvider));
                services.AddSingleton<IKeyRingProvider>(sp => new StuckProbeRing(
                    (IKeyRingProvider)(framework.ImplementationInstance ?? framework.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, framework.ImplementationType!)),
                    probes));
            });
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);

        probes.ServeTheRingServedNow();
        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        HealthCheckResult stalled = await WaitForHealthAsync(replica, h => h.Description?.Contains("probing Data Protection", StringComparison.Ordinal) == true);
        stalled.Description.ShouldNotBeNull().ShouldContain("still protects with key", customMessage: Describe(replica, stalled));
        stalled.Status.ShouldBe(HealthStatus.Unhealthy, Describe(replica, stalled));
    }

    // #191, point 5 (Copilot, :1185). The record capture is not ring work: a check whose record writes take longer than the
    // whole ring budget still probes and reports, rather than ending in "ran out" every check.
    [Fact]
    public async Task SlowRecordCapture_DoesNotSpendTheRingBudget()
    {
        using var ring = new RingDirectory();
        using var gate = new RecordGate();
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Bound with { RecordTimeout = TimeSpan.FromSeconds(6) }, configureServices: GateRecord(gate));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        ContinuationKeyGate keyGate = replica.Services.GetRequiredService<ContinuationKeyGate>();

        // Every check now has a revocation to record, and each write takes longer than the ring budget, then fails.
        gate.WriteDelay = TimeSpan.FromSeconds(4.5);
        gate.WriteFault = () => new IOException("The record's storage is full.");
        ring.Revoke(Guid.NewGuid());
        int attempted = Volatile.Read(ref gate.WritesAttempted);
        await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref gate.WritesAttempted) >= attempted + 2), "two checks have each spent 4.5 s on the record", seconds: 60);
        await UntilAsync(
            replica,
            () => Task.FromResult(keyGate.State.Outcome == KeyRingOutcome.Checked && Volatile.Read(ref gate.WritesAttempted) >= attempted + 3),
            "a check that spent 4.5 s on the record still reports the ring checked",
            seconds: 60);
        string.Join(" ", keyGate.State.Warnings).ShouldNotContain("ran out", customMessage: Describe(replica));
    }

    // #191, point 5. The settle wait is not ring work either: a check that waits out the whole settle for Data Protection to
    // load the current key (longer than the ring budget) reports the lag, rather than "ran out".
    [Fact]
    public async Task SettleWaitLongerThanTheRingBudget_DoesNotSpendIt()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        using var probes = new StuckProbes();
        using SearchHost replica = Replica(
            ring,
            timing: Bound with { Settle = TimeSpan.FromSeconds(6) },
            configureServices: services =>
            {
                GateKeyReads(open)(services);
                ServiceDescriptor framework = services.Last(d => d.ServiceType == typeof(IKeyRingProvider));
                services.AddSingleton<IKeyRingProvider>(sp => new StuckProbeRing(
                    (IKeyRingProvider)(framework.ImplementationInstance ?? framework.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, framework.ImplementationType!)),
                    probes));
            });
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);
        ContinuationKeyGate keyGate = replica.Services.GetRequiredService<ContinuationKeyGate>();

        // The probes never see the new key, so every check waits out the whole 6 s settle.
        probes.ServeTheRingServedNow();
        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        await UntilAsync(
            replica,
            () => Task.FromResult(keyGate.State is { Outcome: KeyRingOutcome.Checked, Behind: not null }),
            "a check that waited out the settle reports the lag, the ring checked",
            seconds: 60);
    }

    // #191, point 2 (Copilot, :1038). A problem a stuck record read finds only after a clean replacement read counts when it
    // is first seen, although that check's own read was clean; it isn't dropped.
    [Fact]
    public async Task ProblemAStuckRecordReadFindsAfterACleanReplacementRead_StillCounts()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WriteEntry(ring.Record, RevocationEntry.ForKey(Guid.NewGuid(), now));
        WriteEntry(ring.Record, RevocationEntry.ForKey(Guid.NewGuid(), now));
        using var log = new LogCapture();
        using var hang = new HangOnFirstInspection(thenFailItsOwn: true);
        using SearchHost replica = Replica(
            ring,
            waitForReadiness: false,
            timing: Fast with { RecordStuckCeiling = TimeSpan.FromSeconds(3) },
            configureServices: services =>
            {
                hang.Install(ring)(services);
                services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log);
            });
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        await UntilAsync(replica, () => Task.FromResult(hang.Hung), "a record read hangs at a file");
        await UntilAsync(replica, () => Task.FromResult(gate.State.Record.Status == RevocationRecordStatus.Read), "a replacement reads the record clean");

        // The stuck read goes on, and its next file can't be inspected: a problem only it sees, found after a clean read.
        hang.Release();
        await UntilAsync(
            replica,
            () => Task.FromResult(log.Messages.Any(m => m.Contains("can't be inspected", StringComparison.Ordinal))),
            "the problem the stuck read found is reported once, when first seen");
    }

    // #191, point 2. An Invalid a stuck record read found, cleared since by a clean read that started after it was seen, is
    // never replayed on a later outage: the gate isn't closed again for it.
    [Fact]
    public async Task InvalidAStuckRecordReadFound_IsNotReplayedOnALaterOutage_OnceACleanReadClearedIt()
    {
        using var ring = new RingDirectory();
        string unreadable = Path.Combine(ring.Record.Path, "revoked-not-an-entry.jsn");
        SharedFiles.WriteAllText(unreadable, "x");
        using var hang = new HangOnFirstInspection();
        using SearchHost replica = Replica(
            ring, waitForReadiness: false, timing: Fast with { RecordStuckCeiling = TimeSpan.FromSeconds(3) }, configureServices: hang.Install(ring));
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        await UntilAsync(replica, () => Task.FromResult(hang.Hung), "a record read hangs at the file");
        await UntilAsync(replica, () => Task.FromResult(gate.State.Record.Status == RevocationRecordStatus.Invalid), "the unreadable name the stuck read judged closes the gate");

        SharedFiles.Delete(unreadable);
        await UntilAsync(replica, () => Task.FromResult(gate.State.Record.Status == RevocationRecordStatus.Read), "a replacement read clears it");

        // An outage of the record: its marker is gone.
        string hidden = ring.Record.MarkerPath + ".hidden";
        SharedFiles.Move(ring.Record.MarkerPath, hidden);
        try
        {
            await UntilAsync(replica, () => Task.FromResult(gate.State.Record.Status != RevocationRecordStatus.Read), "the record is unavailable");
            for (int check = 0; check < 3; check++)
            {
                await HealthAfterACheckAsync(replica);
                gate.State.Record.Status.ShouldBe(RevocationRecordStatus.Unavailable, Describe(replica));
            }
        }
        finally
        {
            SharedFiles.Move(hidden, ring.Record.MarkerPath);
        }
    }

    // #191, point 3 (Copilot, :1369). Releasing the lock after a write that has already returned (it returned just as the
    // wait gave up) never runs on the calling thread, the cycle: a synchronous continuation on a completed task would run
    // inline there and close the file on the cycle.
    [Fact]
    public async Task LockReleaseAfterAWriteThatAlreadyReturned_NeverRunsOnTheCallingThread()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Bound);
        await FirstNextAsync(replica);
        ContinuationKeyRing keyRing = replica.Services.GetRequiredService<ContinuationKeyRing>();
        int callingThread = Environment.CurrentManagedThreadId;
        int calling = 1;
        int ranInline = -1;
        using var released = new ManualResetEventSlim(initialState: false);
        RingRepositoryOf(replica).Releasing = () =>
        {
            Volatile.Write(ref ranInline, Volatile.Read(ref calling) == 1 && Environment.CurrentManagedThreadId == callingThread ? 1 : 0);
            released.Set();
        };
        try
        {
            // Handed over: the release owns the stream and closes it; the test must not, or the two disposals race.
#pragma warning disable CA2000 // Dispose objects before losing scope
            var held = new FileStream(Path.Combine(ring.Path, "lock-under-test.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
#pragma warning restore CA2000
            typeof(ContinuationKeyRing).GetMethod("ReleaseWhenReturned", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(keyRing, [Task.CompletedTask, held]);
            Volatile.Write(ref calling, 0);
            released.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ShouldBeTrue("the lock is released");
            Volatile.Read(ref ranInline).ShouldBe(0, "the release ran inline on the calling thread");
        }
        finally
        {
            RingRepositoryOf(replica).Releasing = null;
        }
    }

    // 7. A read of the ring that hangs after reading a peer's revocation: that revocation is refused within the check, and
    // recorded, while the read is still stuck.
    [Fact]
    public async Task RingReadHungAfterAPeersRevocation_RefusesItWithinTheCheck_AndRecordsIt()
    {
        using var ring = new RingDirectory();
        using var hung = new ManualResetEventSlim(initialState: false);
        int stuck = 0;
        using SearchHost replica = Replica(ring, timing: Bound);
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);
        string[] before = Directory.GetFiles(ring.Path, "*.xml").Select(Path.GetFileName).ToArray()!;

        // The cycle's read stops for good right after it has read the peer's new revocation (Data Protection's own reads,
        // which a request may make, aren't held).
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is not null && !before.Contains(file.Name) && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref stuck, 1);
                hung.Wait();
            }
        };
        try
        {
            Guid revoked = Guid.NewGuid();
            ring.Revoke(revoked);
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, revoked)), "the revocation the stuck read found is refused");
            await UntilAsync(replica, () => Task.FromResult(File.Exists(ring.Record.EntryFor(revoked))), "and recorded");
            Volatile.Read(ref stuck).ShouldBe(1);
            hung.IsSet.ShouldBeFalse("the read is still stuck");
            (await KeyRingHealthAsync(replica)).Description.ShouldNotBeNull().ShouldContain("reading its keys");
        }
        finally
        {
            hung.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // #191, point 1 (Copilot, :949). Without a revocation record, a read of the ring that hangs after reading a peer's
    // revocation still has it refused, until the next whole read replaces the set; nothing is recorded or kept.
    [Fact]
    public async Task WithoutARecord_RingReadHungAfterAPeersRevocation_StillRefusesIt()
    {
        using var ring = new RingDirectory();
        using var hung = new ManualResetEventSlim(initialState: false);
        using SearchHost replica = SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings.Remove($"{ContinuationKeyRingSettings.SectionName}:RevocationsPath");
            setup.ConfigureServices = services => services.AddSingleton(Bound);
        });
        await FirstNextAsync(replica);
        ContinuationKeyGate keyGate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        await UntilAsync(replica, () => Task.FromResult(keyGate.State.Outcome == KeyRingOutcome.Checked), "the ring is checked");
        string[] before = Directory.GetFiles(ring.Path, "*.xml").Select(Path.GetFileName).ToArray()!;

        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is not null && !before.Contains(file.Name) && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                hung.Wait();
            }
        };
        try
        {
            Guid revoked = Guid.NewGuid();
            ring.Revoke(revoked);
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, revoked)), "the revocation the stuck read found is refused");
            hung.IsSet.ShouldBeFalse("the read is still stuck");
            (await KeyRingHealthAsync(replica)).Description.ShouldNotBeNull().ShouldContain("reading its keys");
        }
        finally
        {
            hung.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // #191, point 6 (Copilot, :1287). A revoke-all a stuck read found dated beyond the clock skew window is refused for the
    // check only, as when a read returns it. Replaying the stuck read's sink once the date has come within the window never
    // makes it lasting, nor records it: the classification is the one from when it was first seen; only a fresh read may
    // promote it.
    [Fact]
    public async Task FutureRevokeAllFoundByAStuckRead_IsNotMadeLastingByReplayingIt()
    {
        using var ring = new RingDirectory();
        using var hung = new ManualResetEventSlim(initialState: false);
        int hangs = 0;
        using SearchHost replica = Replica(ring, timing: Bound);
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);
        string[] before = Directory.GetFiles(ring.Path, "*.xml").Select(Path.GetFileName).ToArray()!;
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is not null && !before.Contains(file.Name) && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref hangs);
                hung.Wait();
            }
        };
        try
        {
            // Beyond the window by more than the read's whole budget (4 s), so the read is given up on before the date comes within it.
            DateTimeOffset cutoff = DateTimeOffset.UtcNow + ContinuationKeyRing.MaxClockSkew + TimeSpan.FromSeconds(9);
            ring.WriteOwnerOnly("revocation-future.xml", System.Text.Encoding.UTF8.GetBytes(
                $"<revocation version=\"1\"><revocationDate>{System.Xml.XmlConvert.ToString(cutoff)}</revocationDate><key id=\"*\" /><reason>test</reason></revocation>"));
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref hangs) > 0), "the read hangs after reading the revoke-all");

            // Several checks replay the stuck read's sink after the date has come within the window.
            await Task.Delay(cutoff - ContinuationKeyRing.MaxClockSkew - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await HealthAfterACheckAsync(replica);
            RingCutoffs(replica).ShouldNotContain(cutoff, Describe(replica));
            File.Exists(Path.Combine(ring.Record.Path, RevocationEntry.ForBefore(cutoff, DateTimeOffset.UtcNow).FileName))
                .ShouldBeFalse("a revoke-all first seen beyond the clock is never recorded on the strength of a replayed read");
        }
        finally
        {
            hung.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // #191, point 7 (Copilot, :1520). While a ring call this replica gave up on is still outstanding (past the ceiling, so
    // checks run again), no key is created: health names that call, not the lock or another replica, and it is no lock miss.
    [Fact]
    public async Task SuccessorHeldBackByOurOwnStuckCall_NamesTheCall_NotTheLock()
    {
        using var ring = new RingDirectory();
        using var hung = new ManualResetEventSlim(initialState: false);
        int armed = 0;
        int hangs = 0;
        using SearchHost replica = Replica(ring, timing: Bound with { RingStuckCeiling = TimeSpan.FromSeconds(2) });
        await FirstNextAsync(replica);
        await CaughtUpAsync(replica);
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is null && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Volatile.Write(ref hangs, 1);
                hung.Wait();
            }
        };
        try
        {
            // Waited for by the hook's flag, not a health text: under load another read can overrun and name the same call.
            Volatile.Write(ref armed, 1);
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref hangs) == 1), "our read hangs");

            // A key that expires within the lead: a successor is due, but our own read is still outstanding.
            ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(1));
            string[] before = ring.KeyFiles;
            HealthCheckResult health = default;
            for (int check = 0; check < ContinuationKeyRing.SuccessorLockMissesReported + 2; check++)
            {
                health = await HealthAfterACheckAsync(replica);
            }

            ring.KeyFiles.Length.ShouldBe(before.Length, "no key is written while our own call may still land");
            health.Description.ShouldNotBeNull().ShouldNotContain("ring lock", customMessage: Describe(replica, health));
            health.Description.ShouldContain("reading its keys", customMessage: Describe(replica, health));
            LockMisses(replica, "_successorLockMisses").ShouldBe(0);
        }
        finally
        {
            hung.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // #191, point 7 (Copilot, :1321). The same for a recorded revocation the ring has lost: it isn't revoked on the share
    // while our own call is outstanding, and health names that call, not the lock.
    [Fact]
    public async Task ReRevocationHeldBackByOurOwnStuckCall_NamesTheCall_NotTheLock()
    {
        using var ring = new RingDirectory();
        using var hung = new ManualResetEventSlim(initialState: false);
        int armed = 0;
        int hangs = 0;
        using SearchHost replica = Replica(ring, timing: Bound with { RingStuckCeiling = TimeSpan.FromSeconds(2) });
        Guid old = KeyOf(ring.KeyFiles.Single());
        await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is null && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Volatile.Write(ref hangs, 1);
                hung.Wait();
            }
        };
        try
        {
            // Waited for by the hook's flag, not a health text: under load another read can overrun and name the same call.
            Volatile.Write(ref armed, 1);
            await UntilAsync(replica, () => Task.FromResult(Volatile.Read(ref hangs) == 1), "our read hangs");

            // The record revokes a key the ring holds unrevoked (as after a ring restore), while our own read is outstanding.
            WriteEntry(ring.Record, RevocationEntry.ForKey(old, DateTimeOffset.UtcNow));
            HealthCheckResult health = default;
            for (int check = 0; check < ContinuationKeyRing.SuccessorLockMissesReported + 2; check++)
            {
                health = await HealthAfterACheckAsync(replica);
            }

            Refuses(replica, old).ShouldBeTrue();
            ring.IsRevokedOnTheShare(old).ShouldBeFalse("nothing is revoked on the share while our own call may still land");
            health.Description.ShouldNotBeNull().ShouldNotContain("ring lock", customMessage: Describe(replica, health));
            health.Description.ShouldContain("reading its keys", customMessage: Describe(replica, health));
            LockMisses(replica, "_reRevokeLockMisses").ShouldBe(0);
        }
        finally
        {
            hung.Set();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    private static int LockMisses(SearchHost replica, string field) =>
        (int)typeof(ContinuationKeyRing).GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(replica.Services.GetRequiredService<ContinuationKeyRing>())!;

    // #191, item 2 (option A). Each key read gets the whole ring budget: on a slow but working share whose key read takes
    // most of it (~20 s of 30 s; here scaled 1:10 with the ratios kept), a needed successor is still created, though the
    // check reads the keys three times (the first read, under the lock, and after the create).
    [Fact]
    public async Task SlowKeyReads_EachGetTheWholeBudget_SoANeededSuccessorIsCreated()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ring.CreateKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(1));
        string[] before = ring.KeyFiles;

        // A peer holds the lock until the reads are slow, so no successor is created before.
        FileStream peer = ring.HoldLock();
        ContinuationKeyRingTiming slow = Bound with { RingCallTimeout = TimeSpan.FromSeconds(1), RingBudget = TimeSpan.FromSeconds(3) };
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: slow);
        try
        {
            RingRepositoryOf(replica).Reading = file =>
            {
                if (file is null && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
                {
                    Thread.Sleep(TimeSpan.FromSeconds(2));
                }
            };
            // A whole check after the reads became slow, so every check that can take the lock had a slow first read.
            await HealthAfterACheckAsync(replica);
            await peer.DisposeAsync();

            await UntilAsync(replica, () => Task.FromResult(ring.KeyFiles.Length == before.Length + 1), "the successor is created", seconds: 60);
        }
        finally
        {
            await peer.DisposeAsync();
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // 9. A read of the ring's keys slower than one call's limit but within the check's ring budget succeeds: a slow but
    // working share is still read.
    [Fact]
    public async Task KeysReadSlowerThanACallButWithinTheBudget_Succeeds()
    {
        using var ring = new RingDirectory();
        int slow = 0;
        using SearchHost replica = Replica(ring, timing: Bound with { RingCallTimeout = TimeSpan.FromMilliseconds(500), RingBudget = TimeSpan.FromSeconds(10) });
        await FirstNextAsync(replica);
        RingRepositoryOf(replica).Reading = file =>
        {
            if (file is null && Volatile.Read(ref slow) == 1 && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal))
            {
                Thread.Sleep(TimeSpan.FromSeconds(1.5));
            }
        };
        try
        {
            Volatile.Write(ref slow, 1);
            for (int check = 0; check < 3; check++)
            {
                HealthCheckResult health = await HealthAfterACheckAsync(replica);
                health.Status.ShouldBe(HealthStatus.Healthy, health.Description);
            }

            replica.Services.GetRequiredService<ContinuationKeyGate>().State.Outcome.ShouldBe(KeyRingOutcome.Checked);
        }
        finally
        {
            RingRepositoryOf(replica).Reading = null;
        }
    }

    // 10. A record read that hangs at the first file it touches, whichever that is: every name in the listing was judged
    // before any file was, so every entry's key is refused within that check, while the call is still stuck.
    [Fact]
    public async Task RecordReadHungAtTheFirstFile_RefusesEveryEntrysKey_WhileStuck()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid[] keys = [.. Enumerable.Range(0, 4).Select(_ => Guid.NewGuid())];
        foreach (Guid key in keys)
        {
            WriteEntry(ring.Record, RevocationEntry.ForKey(key, now));
        }

        using var hang = new HangOnFirstInspection();
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast, configureServices: hang.Install(ring));
        await UntilAsync(replica, () => Task.FromResult(hang.Hung), "a record read hangs at a file");
        await UntilAsync(replica, () => Task.FromResult(keys.All(k => Refuses(replica, k))), "every entry's key is refused", seconds: 15);
        hang.Released.ShouldBeFalse("the read is still stuck");
        replica.Services.GetRequiredService<ContinuationKeyGate>().State.Record.Status.ShouldNotBe(RevocationRecordStatus.Read, "a stuck read is never a clean one");
    }

    // 11. While a record read is stuck, new entries are seen only by a read that can start: the replacement once the stuck
    // one has been stuck for the ceiling. A peer's entry written meanwhile is refused then.
    [Fact]
    public async Task PeersEntryWrittenWhileTheRecordReadIsStuck_IsRefusedOnceTheReplacementReads()
    {
        using var ring = new RingDirectory();
        WriteEntry(ring.Record, RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow));
        TimeSpan ceiling = TimeSpan.FromSeconds(4);
        using var hang = new HangOnFirstInspection();
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast with { RecordStuckCeiling = ceiling }, configureServices: hang.Install(ring));
        await UntilAsync(replica, () => Task.FromResult(hang.Hung), "a record read hangs at a file");
        var stuck = System.Diagnostics.Stopwatch.StartNew();

        Guid peers = Guid.NewGuid();
        WriteEntry(ring.Record, RevocationEntry.ForKey(peers, DateTimeOffset.UtcNow));
        await UntilAsync(replica, () => Task.FromResult(Refuses(replica, peers)), "the peer's entry is refused", seconds: 30);
        stuck.Elapsed.ShouldBeGreaterThan(ceiling - TimeSpan.FromSeconds(1), "no read could start before the ceiling");
        hang.Released.ShouldBeFalse("the first read is still stuck; the replacement read it");
    }

    // 12. A stuck record read that returns late: whatever it found is taken in, including what a damaged entry's content
    // names besides its name (refused, never recorded), though no other read could have read that content.
    [Fact]
    public async Task RecordReadThatReturnsLate_TakesInTheDoubtfulEntriesItsContentNamed()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid named = Guid.NewGuid();
        Guid inContent = Guid.NewGuid();
        SharedFiles.WriteAllBytes(Path.Combine(ring.Record.Path, RevocationEntry.ForKey(named, now).FileName), RevocationEntry.ForKey(inContent, now).Content.ToArray());

        // The first read hangs at the file; every later one can't inspect it, so only the late read ever reads its content.
        using var hang = new HangOnFirstInspection(thenFail: true);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast, configureServices: hang.Install(ring));
        await UntilAsync(replica, () => Task.FromResult(hang.Hung), "a record read hangs at the file");
        await UntilAsync(replica, () => Task.FromResult(Refuses(replica, named)), "the key the entry's name gives is refused while stuck", seconds: 15);
        Refuses(replica, inContent).ShouldBeFalse("its content isn't read yet");

        hang.Release();
        await UntilAsync(replica, () => Task.FromResult(Refuses(replica, inContent)), "the key its content names is refused once the read returns", seconds: 15);
        File.Exists(ring.Record.EntryFor(inContent)).ShouldBeFalse("a key read from a damaged entry's content is never recorded");
        for (int check = 0; check < 3; check++)
        {
            await HealthAfterACheckAsync(replica);
            Refuses(replica, inContent).ShouldBeTrue("it stays refused");
        }
    }

    // 13 (#191, blocker). A read under the ring lock overruns, and releasing the lock then hangs too (the share's close is a
    // round trip): the release is left to run off the cycle, so the check completes, the record is still read and written,
    // and a peer's recorded entry is refused at the next check.
    [Fact]
    public async Task ReadUnderTheLockOverruns_AndTheReleaseHangs_TheCheckStillCompletes()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ring.CreateKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(60));
        using var gate = new RecordGate();
        using var hold = new ManualResetEventSlim(initialState: false);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Bound, configureServices: GateRecord(gate));
        try
        {
            (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
            Guid seen = Guid.NewGuid();
            gate.WriteFault = () => new IOException("The record's storage is full.");
            ring.Revoke(seen);
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, seen)), "the ring's revocation is refused");

            // Reads under this replica's lock hang (the lock is free whenever no check holds it, and no peer takes it), as
            // does every release of the lock; then a key that expires within the lead makes the next check take the lock.
            // Waited for by these flags, not by the health text: under load the first read of a check, outside the lock, can
            // overrun too and name the same call (#191, load runs).
            int hungUnderTheLock = 0;
            int releaseHung = 0;
            ContinuationKeyRingRepository repository = RingRepositoryOf(replica);
            repository.Reading = file =>
            {
                if (file is null && !Environment.StackTrace.Contains("KeyRingProvider", StringComparison.Ordinal) && !LockIsFree(ring))
                {
                    Volatile.Write(ref hungUnderTheLock, 1);
                    hold.Wait();
                }
            };
            repository.Releasing = () =>
            {
                Volatile.Write(ref releaseHung, 1);
                hold.Wait();
            };
            ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(1));

            await UntilAsync(
                replica,
                () => Task.FromResult(Volatile.Read(ref hungUnderTheLock) == 1 && Volatile.Read(ref releaseHung) == 1),
                "a read under the lock hangs, and then the lock's release");
            gate.WriteFault = null;
            await UntilAsync(replica, () => Task.FromResult(File.Exists(ring.Record.EntryFor(seen))), "the record is still written");
            Guid peers = Guid.NewGuid();
            WriteEntry(ring.Record, RevocationEntry.ForKey(peers, DateTimeOffset.UtcNow));
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, peers)), "a peer's recorded entry is refused");
            LockIsFree(ring).ShouldBeFalse("the lock stays held while its release hangs: no peer can take it meanwhile");
        }
        finally
        {
            hold.Set();
            RingRepositoryOf(replica).Reading = null;
            RingRepositoryOf(replica).Releasing = null;
        }
    }

    // 14 (#191, blocker). The release hangs after a successful create: bounded like any ring call, it ends the ring's part
    // of the check, the record is still read and written, and once it returns the key it created is adopted.
    [Fact]
    public async Task ReleaseHangsAfterACreate_TheCheckStillCompletes_AndTheKeyIsAdoptedLater()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ring.CreateKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(60));
        using var gate = new RecordGate();
        using var hold = new ManualResetEventSlim(initialState: false);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Bound, configureServices: GateRecord(gate));
        try
        {
            (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
            Guid seen = Guid.NewGuid();
            gate.WriteFault = () => new IOException("The record's storage is full.");
            ring.Revoke(seen);
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, seen)), "the ring's revocation is refused");

            RingRepositoryOf(replica).Releasing = () => hold.Wait();
            Guid expiring = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(1)).KeyId;
            string[] before = ring.KeyFiles;
            await UntilAsync(replica, () => Task.FromResult(ring.KeyFiles.Length == before.Length + 1), "a successor is created");
            Guid created = KeyOf(ring.KeyFiles.Except(before).Single());

            await WaitForHealthAsync(replica, h => h.Description?.Contains("releasing its lock", StringComparison.Ordinal) == true);
            gate.WriteFault = null;
            await UntilAsync(replica, () => Task.FromResult(File.Exists(ring.Record.EntryFor(seen))), "the record is still written");
            Guid peers = Guid.NewGuid();
            WriteEntry(ring.Record, RevocationEntry.ForKey(peers, DateTimeOffset.UtcNow));
            await UntilAsync(replica, () => Task.FromResult(Refuses(replica, peers)), "a peer's recorded entry is refused");
            LockIsFree(ring).ShouldBeFalse("the lock stays held while its release hangs");

            RingRepositoryOf(replica).Releasing = null;
            hold.Set();
            await UntilAsync(replica, () => Task.FromResult(Learned(replica, created)), "the key it created is adopted once the release returns");
            ring.KeyFiles.Length.ShouldBe(before.Length + 1, "no second key was created");
            Refuses(replica, expiring).ShouldBeFalse();
        }
        finally
        {
            hold.Set();
            RingRepositoryOf(replica).Releasing = null;
        }
    }

    // 15 (#191, item 1; Linux, where the startup scan runs). The exposure scan StartAsync gives up on counts as an outstanding
    // ring call, as the record's startup check does: with it stuck and one of the cycle's calls stuck, no third starts.
    [Fact]
    public async Task StartupScanThatHangs_CountsAsOutstanding_SoNoThirdRingCallStarts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The exposure scan runs on Linux only.");
        using var ring = new RingDirectory();
        using var hold = new ManualResetEventSlim(initialState: false);
        int scans = 0;
        void Scanning()
        {
            Interlocked.Increment(ref scans);
            hold.Wait();
        }

        TimeSpan ceiling = TimeSpan.FromSeconds(3);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Bound with { RingStuckCeiling = ceiling }, configureServices: services =>
            services.Insert(0, ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService>(sp => new BeforeStart(() =>
                ((ContinuationKeyRingRepository)sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KeyManagementOptions>>().Value.XmlRepository!).Scanning = Scanning))));
        try
        {
            await WaitForHealthAsync(replica, h => h.Description?.Contains("2 calls to it are stuck", StringComparison.Ordinal) == true, seconds: 60);
            await Task.Delay(ceiling * 2, TestContext.Current.CancellationToken);
            Volatile.Read(ref scans).ShouldBe(2, "the startup scan and one replacement; never a third");
        }
        finally
        {
            hold.Set();
        }
    }

    private sealed class BeforeStart(Action start) : Microsoft.Extensions.Hosting.IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            start();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static Guid KeyOf(string keyFile) => Guid.Parse(Path.GetFileNameWithoutExtension(keyFile)["key-".Length..]);

    private static void WriteEntry(RecordDirectory record, RevocationEntry entry) =>
        SharedFiles.WriteAllBytes(Path.Combine(record.Path, entry.FileName), entry.Content.ToArray());

    // Whether the replica's gate holds the key as revoked, read from the gate itself: a request would reach Data Protection,
    // whose own refresh may read the share these tests hold.
    private static bool Refuses(SearchHost replica, Guid key)
    {
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        var revoked = (System.Collections.Frozen.FrozenSet<Guid>)typeof(ContinuationKeyGate)
            .GetField("_revoked", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(gate)!;
        return revoked.Contains(key);
    }

    private static bool LockIsFree(RingDirectory ring)
    {
        try
        {
            using var probe = new FileStream(ring.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // The revoke-alls the cycle keeps as lasting, read from the test's thread while the cycle may write them, so a read that
    // meets a write is retried.
    private static DateTimeOffset[] RingCutoffs(SearchHost replica)
    {
        ContinuationKeyRing keyRing = replica.Services.GetRequiredService<ContinuationKeyRing>();
        var cutoffs = (IEnumerable<DateTimeOffset>)typeof(ContinuationKeyRing)
            .GetField("_ringCutoffs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(keyRing)!;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return [.. cutoffs];
            }
            catch (InvalidOperationException) when (attempt < 20)
            {
                Thread.Sleep(10);
            }
        }
    }

    // Whether the cycle has learned a key's creation date (from a whole read of the ring). Read from the test's thread while
    // the cycle may write it, so a read that meets a write is retried.
    private static bool Learned(SearchHost replica, Guid key)
    {
        ContinuationKeyRing keyRing = replica.Services.GetRequiredService<ContinuationKeyRing>();
        var created = (Dictionary<Guid, DateTimeOffset>)typeof(ContinuationKeyRing)
            .GetField("_created", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(keyRing)!;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return created.Keys.ToArray().Contains(key);
            }
            catch (InvalidOperationException) when (attempt < 20)
            {
                Thread.Sleep(10);
            }
        }
    }

    // A failure names what was awaited and what the replica last reported and published, so it explains itself.
    private static async Task UntilAsync(SearchHost replica, Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Assert.Fail($"Timed out after {seconds} s waiting until {what}. {Describe(replica, await KeyRingHealthAsync(replica))}");
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    // The replica's record, whose first read hangs at the first file it inspects (whichever that is) until released; with
    // thenFail, every later inspection of any file fails, so no other read ever reads a file's content.
    private sealed class HangOnFirstInspection(bool thenFail = false, bool thenFailItsOwn = false) : IDisposable
    {
        private readonly ManualResetEventSlim _released = new(initialState: false);
        private int _hung;
        private int _hungThread;
        private int _failNextOfItsOwn = thenFailItsOwn ? 1 : 0;

        public bool Hung => Volatile.Read(ref _hung) == 1;

        public bool Released => _released.IsSet;

        public Action<IServiceCollection> Install(RingDirectory ring) => services =>
            services.AddSingleton<IContinuationRevocationRecord>(new ContinuationRevocationRecord(new DirectoryInfo(ring.Record.Path), Inspecting));

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
        }

        private void Inspecting(FileSystemInfo file)
        {
            if (Interlocked.CompareExchange(ref _hung, 1, 0) == 0)
            {
                Volatile.Write(ref _hungThread, Environment.CurrentManagedThreadId);
                _released.Wait();
            }
            else if (thenFail
                || (Environment.CurrentManagedThreadId == Volatile.Read(ref _hungThread) && Interlocked.Exchange(ref _failNextOfItsOwn, 0) == 1))
            {
                // With thenFailItsOwn, the read that hung fails its very next inspection once released (it goes straight on, on
                // its own thread): a problem no other read sees, whichever thread later reads run on.
                throw new IOException("A stale file handle.");
            }
        }
    }

    // Serves the cycle's probes the ring Data Protection had at one moment, so a lag shows; then holds them for good. The
    // cycle's probes are told by their ProbeKeyId frame, which is never inlined. Not by CheckRing: the probe runs as a ring
    // call, where CheckRing is only a one-line forwarding lambda that optimized code tail-calls away (#191, CI).
    private sealed class StuckProbes : IDisposable
    {
        private readonly ManualResetEventSlim _released = new(initialState: false);
        private IKeyRingProvider? _inner;
        private IKeyRing? _old;
        private int _stuck;
        private int _stuckUnprotect;
        private int _callsSinceArmed;

        public void Attach(IKeyRingProvider inner) => _inner = inner;

        // Arms a hang in the next probe's Unprotect only (its Protect still completes), once. Told by order, not by a frame
        // name (optimized code may drop one): a probe asks for the ring twice, Protect then Unprotect, and it is armed from
        // the cycle's read, before that check's probes.
        public void StickUnprotect()
        {
            if (Interlocked.CompareExchange(ref _stuckUnprotect, 1, 0) == 0)
            {
                Volatile.Write(ref _callsSinceArmed, 0);
            }
        }

        public void ServeTheRingServedNow() => _old = _inner!.GetCurrentKeyRing();

        public void Stick() => Volatile.Write(ref _stuck, 1);

        public IKeyRing ForCycle(IKeyRing real)
        {
            if (Volatile.Read(ref _stuck) == 1)
            {
                _released.Wait();
            }

            if (Volatile.Read(ref _stuckUnprotect) == 1 && Interlocked.Increment(ref _callsSinceArmed) == 2
                && Interlocked.CompareExchange(ref _stuckUnprotect, 2, 1) == 1)
            {
                _released.Wait();
            }

            return _old ?? real;
        }

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
        }
    }

    private sealed class StuckProbeRing : IKeyRingProvider
    {
        private readonly IKeyRingProvider _inner;
        private readonly StuckProbes _probes;

        public StuckProbeRing(IKeyRingProvider inner, StuckProbes probes)
        {
            _inner = inner;
            _probes = probes;
            probes.Attach(inner);
        }

        public IKeyRing GetCurrentKeyRing()
        {
            IKeyRing ring = _inner.GetCurrentKeyRing();
            string stack = Environment.StackTrace;
            return stack.Contains("ProbeKeyId", StringComparison.Ordinal) ? _probes.ForCycle(ring) : ring;
        }
    }
}
