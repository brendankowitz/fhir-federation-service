using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>The rig's own waits: a wait for a state must not return on one published before the event it waits for.</summary>
public sealed class KeyRingRigTests
{
    // UnwrittenRevocation_IsReported_WhenTheCheckReturnedEarly failed on Ubuntu CI waiting for the missing marker after
    // CaughtUpAsync. Reproduced here: a check sees the new key while Data Protection still serves the old one to its probes,
    // waits for it to load (Settle) and probes once more on the old key; that probe is held past Settle. Data Protection
    // then serves the new key, so a link is issued under it, while the state is still the one published before the key
    // existed (Healthy). The held check then publishes the lag, and a ring outage started meanwhile never shows: only a
    // probe clears a lag.
    [Fact]
    public async Task CaughtUp_WaitsForACheckThatStartedAfterIt_NotForAStatusThatPredatesTheKey()
    {
        using var ring = new RingDirectory();
        using var parker = new ProbeParker();
        using SearchHost replica = Replica(
            ring,
            timing: Fast with { Settle = TimeSpan.FromMilliseconds(300) },
            configureServices: services =>
            {
                ServiceDescriptor framework = services.Last(d => d.ServiceType == typeof(IKeyRingProvider));
                services.AddSingleton<IKeyRingProvider>(sp => new ParkingKeyRing(
                    (IKeyRingProvider)(framework.ImplementationInstance ?? framework.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, framework.ImplementationType!)),
                    parker));
            });
        await FirstNextAsync(replica);
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);

        // The first check to see the new key gets the old one from Data Protection, held at its first probe; let go, it
        // keeps getting the old one until its wait for the new one (Settle) runs out.
        parker.KeepTheRingDataProtectionServesNow();
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        parker.HoldTheNextCheck(replica.Services.GetRequiredService<CheckCounter>());
        await parker.Parked.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy, "the state is still the one published before the new key");

        // Data Protection serves the new key to requests; the held check is let go a little later, past its Settle.
        Task release = Task.Run(
            async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                parker.Release();
            },
            TestContext.Current.CancellationToken);
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        await release;

        string hidden = ring.MarkerPath + ".hidden";
        SharedFiles.Move(ring.MarkerPath, hidden);
        try
        {
            await WaitForHealthAsync(replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
        }
        finally
        {
            SharedFiles.Move(hidden, ring.MarkerPath);
        }
    }

    // Holds the first check that starts once armed at its first call for Data Protection's ring (its first probe), and
    // serves that check the ring kept before the new key, whatever Data Protection has loaded since: a stand-in for a check
    // descheduled after a probe that saw the old key, whose wait for the new one then runs out. Later checks get the real
    // ring. The cycle's probes are told by their ProbeKeyId frame, which is never inlined; not by CheckRing, which in a probe
    // that runs as a ring call is only a forwarding lambda that optimized code tail-calls away.
    private sealed class ProbeParker : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IKeyRingProvider? _inner;
        private IKeyRing? _old;
        private CheckCounter? _checks;
        private int _fromCheck = int.MaxValue;
        private int _heldCheck;

        public Task Parked => _parked.Task;

        public void Attach(IKeyRingProvider inner) => _inner = inner;

        public void KeepTheRingDataProtectionServesNow() => _old = _inner!.GetCurrentKeyRing();

        public void HoldTheNextCheck(CheckCounter checks)
        {
            _checks = checks;
            Volatile.Write(ref _fromCheck, checks.Started + 1);
        }

        public IKeyRing ForCycle(IKeyRing real)
        {
            if (_checks is not { } checks || checks.Started is var check && check < Volatile.Read(ref _fromCheck))
            {
                return real;
            }

            if (_heldCheck == 0)
            {
                _heldCheck = check;
                _parked.TrySetResult();
                _release.Wait();
            }

            return check == _heldCheck ? _old! : real;
        }

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }

    private sealed class ParkingKeyRing : IKeyRingProvider
    {
        private readonly IKeyRingProvider _inner;
        private readonly ProbeParker _parker;

        public ParkingKeyRing(IKeyRingProvider inner, ProbeParker parker)
        {
            _inner = inner;
            _parker = parker;
            parker.Attach(inner);
        }

        public IKeyRing GetCurrentKeyRing()
        {
            IKeyRing ring = _inner.GetCurrentKeyRing();
            return Environment.StackTrace.Contains("ProbeKeyId", StringComparison.Ordinal) ? _parker.ForCycle(ring) : ring;
        }
    }

    // Juniper on #155: an unreadable file is deleted while still unreadable, never given reading back first where the delete
    // doesn't need it; whichever way it goes, nothing is left behind in the directory, not even its temporary name.
    [Fact]
    public void UnreadableFile_Remove_LeavesNothingBehind()
    {
        using var directory = new RecordDirectory();
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        string path = Path.Combine(directory.Path, entry.FileName);
        UnreadableFile file = WriteUnreadable(path, entry.Content.ToArray());
        Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes(path));

        file.Remove();

        File.Exists(path).ShouldBeFalse();
        Directory.GetFiles(directory.Path, "*.tmp").ShouldBeEmpty();
        Directory.GetFiles(directory.Path, "revoked-*").ShouldBeEmpty();
    }

    // #191, under load: a replica's call abandoned at teardown can still hold a ring file for longer than the 2 s the
    // directory's delete used to wait, failing the test after it passed. The delete rides through a file held for 3 s.
    [Fact]
    public async Task TemporaryDirectory_Dispose_RidesThroughAFileHeldForSeconds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle holds.");
        var ring = new RingDirectory();
        await using var holder = new FileStream(Path.Combine(ring.Path, "key-held.xml"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Task release = Task.Run(
            async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                await holder.DisposeAsync();
            },
            TestContext.Current.CancellationToken);

        ring.Dispose();

        await release;
        Directory.Exists(ring.Path).ShouldBeFalse();
    }}
