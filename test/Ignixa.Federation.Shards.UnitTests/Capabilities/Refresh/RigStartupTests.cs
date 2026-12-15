using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// A rig owns what it starts until its start returns it: a start that fails or is cancelled disposes the rig (its refresh loop
/// stopped, its servers closed) before it throws, promptly rather than at the end of a watchdog bound.
/// </summary>
public sealed class RigStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A bound well short of the rigs' 30 s watchdog: a start that only fails at the watchdog misses it.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task APrototypeRigWhoseRefreshLoopFails_FailsFast_AndIsDisposed()
    {
        PrototypeRig? started = null;

        Exception failed = await Should.ThrowAsync<Exception>(() => PrototypeRig.StartAsync(rig => started = rig, CancellationToken.None, _ => Broken)
            .WaitAsync(Prompt, Ct));

        failed.ShouldNotBeOfType<TimeoutException>();
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelledPrototypeRigStart_IsDisposed()
    {
        PrototypeRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => PrototypeRig.StartAsync(
                rig =>
                {
                    started = rig;
                    cancel.Cancel();
                },
                cancel.Token)
            .WaitAsync(Prompt, Ct));

        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAdmissionRigWhoseRefreshLoopFails_FailsFast_AndIsDisposed()
    {
        AdmissionRig? started = null;

        Exception failed = await Should.ThrowAsync<Exception>(() => AdmissionRig.StartAsync(rig => started = rig, CancellationToken.None, _ => Broken)
            .WaitAsync(Prompt, Ct));

        failed.ShouldNotBeOfType<TimeoutException>();
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelledAdmissionRigStart_IsDisposed()
    {
        AdmissionRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => AdmissionRig.StartAsync(
                rig =>
                {
                    started = rig;
                    cancel.Cancel();
                },
                cancel.Token)
            .WaitAsync(Prompt, Ct));

        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    /// <summary>
    /// The fetch factory runs after the rig has opened its listeners; one that throws must not leave them open.
    /// </summary>
    [Fact]
    public async Task APrototypeRigWhoseFetchFactoryThrows_ClosesTheListenersItOpened()
    {
        var opened = new List<LoopbackFhirServer>();

        await Should.ThrowAsync<InvalidOperationException>(() => PrototypeRig.StartAsync(
                null, CancellationToken.None, _ => throw new InvalidOperationException("a broken fetch factory"), opened.Add)
            .WaitAsync(Prompt, Ct));

        opened.Count.ShouldBe(2);
        opened.ShouldAllBe(server => server.IsDisposed);
    }

    /// <summary>The harness's listener is open before the fetch factory runs; one that throws must not leave it open.</summary>
    [Fact]
    public async Task AnAdmissionRigWhoseFetchFactoryThrows_ClosesTheShardItOpened()
    {
        ShardHarness? opened = null;

        await Should.ThrowAsync<InvalidOperationException>(() => AdmissionRig.StartAsync(
                null,
                CancellationToken.None,
                shard =>
                {
                    opened = shard;
                    throw new InvalidOperationException("a broken fetch factory");
                })
            .WaitAsync(Prompt, Ct));

        opened.ShouldNotBeNull().Server.IsDisposed.ShouldBeTrue();
    }

    /// <summary>
    /// A setup that fails releases everything it acquired even when one release fails, and reports that release's failure with
    /// the setup's rather than instead of it.
    /// </summary>
    [Fact]
    public async Task ASetupWhoseReleaseFails_ReleasesTheRest_AndReportsBothFailures()
    {
        var setup = new InvalidOperationException("the setup failed");
        await using var released = new Released();

        AggregateException failed = Should.Throw<AggregateException>(() => RigStart.ReleaseAfterFailedSetup(setup, null, new FailsToRelease(), released));

        released.IsReleased.ShouldBeTrue();
        failed.InnerExceptions.Select(e => e.Message).ShouldBe(["the setup failed", FailsToRelease.Failure]);
    }

    /// <summary>A setup whose releases all succeed leaves the caller to rethrow its own failure.</summary>
    [Fact]
    public async Task ASetupWhoseReleasesSucceed_ThrowsNothingItself()
    {
        await using var released = new Released();

        RigStart.ReleaseAfterFailedSetup(new InvalidOperationException("the setup failed"), released);

        released.IsReleased.ShouldBeTrue();
    }

    /// <summary>
    /// A constructor releases on its own thread, which blocks until the release completes. A disposal that suspends must not
    /// need that thread to resume, even under a synchronization context that runs posted work only on it: the release
    /// completes rather than deadlocking.
    /// </summary>
    [Fact]
    public async Task ASetupReleasedUnderAContextThatNeedsTheBlockedThread_StillReleases()
    {
        await using var released = new SuspendsToRelease();
        var setup = new InvalidOperationException("the setup failed");

        // A long-running task gets a thread of its own, standing in for the constructor's.
        Task constructor = Task.Factory.StartNew(
            () =>
            {
                SynchronizationContext.SetSynchronizationContext(new OwnThreadOnlyContext());
                RigStart.ReleaseAfterFailedSetup(setup, released);
            },
            Ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        // A deadlocked release never completes: the bound fails the test instead of hanging it.
        await constructor.WaitAsync(Prompt, Ct);
        released.IsReleased.ShouldBeTrue();
    }

    // A fetch with a programming error, which the refresher rethrows: its loop ends, faulted, before anything is published.
    private static ShardCapabilityFetch Broken => (_, _) => throw new InvalidOperationException("a broken fetch");

    private sealed class FailsToRelease : IDisposable
    {
        public const string Failure = "the release failed";

        public void Dispose() => throw new InvalidOperationException(Failure);
    }

    // Suspends before it releases, as a disposal that awaits I/O does; its continuation goes to the current context.
    private sealed class SuspendsToRelease : IAsyncDisposable
    {
        private volatile bool _released;

        public bool IsReleased => _released;

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            _released = true;
        }
    }

    // A single-threaded context, like a UI or legacy request context: posted work runs only when its own thread pumps it,
    // which a thread blocked inside a release never does.
    private sealed class OwnThreadOnlyContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class Released : IAsyncDisposable
    {
        public bool IsReleased { get; private set; }

        public ValueTask DisposeAsync()
        {
            IsReleased = true;
            return ValueTask.CompletedTask;
        }
    }
}
