using Ignixa.Federation.Api.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The transmission deadline's race with response completion (design spec §10.4): once disposal returns, the deadline
/// never aborts the context, which a pooled server may already have reused for another request.
/// </summary>
public sealed class TransmissionDeadlineTests
{
    [Fact]
    public async Task DisposeWaitsForAnAbortInProgress_SoNoAbortHappensAfterItReturns()
    {
        var time = new CapturingTime();
        var lifetime = new BlockingLifetime();
        TransmissionDeadline deadline = TransmissionDeadline.Start(Context(lifetime), time, TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromSeconds(30));

        Task firing = Task.Run(time.Fire, TestContext.Current.CancellationToken);
        await lifetime.Aborting.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Task disposing = Task.Run(deadline.Dispose, TestContext.Current.CancellationToken);

        // The abort is still running, so disposal must not have returned.
        (await Task.WhenAny(disposing, Task.Delay(250, TestContext.Current.CancellationToken))).ShouldNotBe(disposing);

        lifetime.Release.SetResult();
        await Task.WhenAll(firing, disposing).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        lifetime.Aborts.ShouldBe(1);
    }

    [Fact]
    public void ATimerThatFiresAfterDispose_DoesNotAbort()
    {
        var time = new CapturingTime();
        var lifetime = new BlockingLifetime();
        lifetime.Release.SetResult();
        TransmissionDeadline deadline = TransmissionDeadline.Start(Context(lifetime), time, TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromSeconds(30));

        deadline.Dispose();
        time.Fire();

        lifetime.Aborts.ShouldBe(0);
    }

    private static DefaultHttpContext Context(IHttpRequestLifetimeFeature lifetime)
    {
        var context = new DefaultHttpContext();
        context.Features.Set(lifetime);
        return context;
    }

    // Its abort reports that it started, then blocks until released.
    private sealed class BlockingLifetime : IHttpRequestLifetimeFeature
    {
        private int _aborts;

        public TaskCompletionSource Aborting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Aborts => Volatile.Read(ref _aborts);

        public CancellationToken RequestAborted { get; set; }

        public void Abort()
        {
            Interlocked.Increment(ref _aborts);
            Aborting.TrySetResult();
            Release.Task.Wait(TimeSpan.FromSeconds(30));
        }
    }

    // A monotonic clock the test advances, with one timer whose callback the test fires.
    private sealed class CapturingTime : TimeProvider
    {
        private long _ticks;
        private TimerCallback? _callback;
        private object? _state;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public void Fire() => _callback!(_state);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
