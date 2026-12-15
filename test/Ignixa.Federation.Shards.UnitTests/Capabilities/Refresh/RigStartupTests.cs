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

        await OnOwnThreadOnlyContextAsync(() => RigStart.ReleaseAfterFailedSetup(setup, released));

        released.IsReleased.ShouldBeTrue();
    }

    /// <summary>
    /// A rig built on a single-threaded context whose setup fails after its listeners opened: closing them must not need that
    /// blocked thread, so it neither deadlocks nor leaves them open.
    /// </summary>
    [Fact]
    public async Task APrototypeRigWhoseSetupFailsUnderAContextThatNeedsTheBlockedThread_ClosesItsListeners()
    {
        var opened = new List<LoopbackFhirServer>();
        Exception? failed = null;

        await OnOwnThreadOnlyContextAsync(() => failed = PrototypeRig.StartAsync(
                null, Ct, _ => throw new InvalidOperationException("a broken fetch factory"), opened.Add)
            .Exception?.GetBaseException());

        failed.ShouldBeOfType<InvalidOperationException>();
        opened.Count.ShouldBe(2);
        opened.ShouldAllBe(server => server.IsDisposed);
    }

    // Runs action on a thread of its own under OwnThreadOnlyContext, as a constructor on a single-threaded context would.
    // A deadlock fails the bound; the posted work is then run here, so the blocked thread is released, not left stuck.
    private static async Task OnOwnThreadOnlyContextAsync(Action action)
    {
        var context = new OwnThreadOnlyContext();
        Task thread = Task.Factory.StartNew(
            () =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                action();
            },
            Ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        try
        {
            await thread.WaitAsync(Prompt, Ct);
        }
        finally
        {
            DateTimeOffset giveUp = DateTimeOffset.UtcNow + Prompt;
            while (!thread.IsCompleted && DateTimeOffset.UtcNow < giveUp)
            {
                context.RunPosted();
                await Task.Delay(TimeSpan.FromMilliseconds(10), CancellationToken.None);
            }
        }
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

        // Recovery only: runs the posted work on the caller's thread, which the context's own thread cannot while blocked.
        public void RunPosted()
        {
            while (_posted.TryDequeue(out (SendOrPostCallback Callback, object? State) work))
            {
                work.Callback(work.State);
            }
        }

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
