using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Http;

/// <summary>
/// A credential provider whose synchronous portion stalls (a blocking file open, say) or whose cancellation callback blocks
/// holds neither the caller past its deadline or cancellation, nor more than a bounded number of threads, nor the shard's
/// breaker (design spec §7.8, §8).
/// Deadlines move on a manual clock and the stall ends only when a test releases it, so every oracle is an ordering the
/// test controls; the wall-clock bounds only keep a regression from hanging the run.
/// </summary>
public sealed class HttpShardClientCredentialStallTests
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    // A regression leaves a call pending until a test releases a held callback, so a short bound fails it promptly.
    private static readonly TimeSpan RegressionWait = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AProviderStalledBeforeItsFirstAwait_DoesNotHoldTheCallPastItsDeadline()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var stall = new SynchronousStall(shard.Credentials);

        Task<ShardPage> call = OffTheTestThread(() => shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct));
        await stall.EnteredAsync();
        deadline.Advance(CallTimeout);

        ShardCallException failure = await Should.ThrowAsync<ShardCallException>(() => Guard(call));

        failure.Failure.ShouldBe(ShardCallFailure.Timeout);
        stall.Returned.ShouldBe(0, "the call must end while the provider is still stalled");
        shard.Meter.Sends.ShouldBeEmpty();
        shard.Server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AProviderStalledBeforeItsFirstAwait_DoesNotHoldTheCallPastCallerCancellation()
    {
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: new ManualTimeProvider());
        using var stall = new SynchronousStall(shard.Credentials);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task<ShardPage> call = OffTheTestThread(() => shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), caller.Token));
        await stall.EnteredAsync();
        await caller.CancelAsync();

        OperationCanceledException canceled = await Should.ThrowAsync<OperationCanceledException>(() => Guard(call));

        canceled.CancellationToken.ShouldBe(caller.Token);
        stall.Returned.ShouldBe(0, "the call must end while the provider is still stalled");
        shard.Server.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledAcquisitions_AreBounded_AndFinishingOrFaultingFreesASlot(bool lateFault)
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var stall = new SynchronousStall(shard.Credentials)
        {
            Fault = lateFault ? new InvalidOperationException("synthetic late provider fault") : null,
        };
        const int bound = HttpShardClient.MaxPendingAcquisitions;

        // Fill every slot with a stalled provider call, then abandon each one at its deadline.
        var held = new List<Task<ShardPage>>();
        for (int i = 0; i < bound; i++)
        {
            held.Add(OffTheTestThread(() => shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct)));
            await stall.EnteredAsync();
        }

        deadline.Advance(CallTimeout);
        foreach (Task<ShardPage> abandoned in held)
        {
            (await Should.ThrowAsync<ShardCallException>(() => Guard(abandoned))).Failure.ShouldBe(ShardCallFailure.Timeout);
        }

        stall.Returned.ShouldBe(0, "every slot is still held by an abandoned provider call");

        // While they stay stalled, later calls wait for a slot within their own deadline and never reach the provider. More
        // of them than the breaker's throughput would open the circuit if a credential timeout counted against the backend.
        for (int i = 0; i < ShardResilience.MinimumThroughput; i++)
        {
            Task<ShardPage> waiting = shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct);
            deadline.Advance(CallTimeout);
            (await Should.ThrowAsync<ShardCallException>(() => Guard(waiting))).Failure.ShouldBe(ShardCallFailure.Timeout);
        }

        shard.Credentials.Calls.ShouldBe(bound, "an abandoned waiter must leave no queued provider call behind");

        // One stalled call finishing frees exactly its slot; the next call waits for it, reuses it and reaches the backend.
        shard.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));
        stall.ReleaseOne();
        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));

        shard.Credentials.Calls.ShouldBe(bound + 1);
        shard.Server.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ATokenArrivingAsTheDeadlineFires_IsATimeoutThatTheBreakerDoesNotCount()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);

        // The provider completes synchronously, but only once the call's deadline has passed.
        shard.Credentials.Acquire = _ =>
        {
            deadline.Advance(CallTimeout);
            return ValueTask.FromResult(SyntheticCredentials.Token);
        };
        for (int i = 0; i < ShardResilience.MinimumThroughput; i++)
        {
            ShardCallException failure = await Should.ThrowAsync<ShardCallException>(
                () => Guard(shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct)));
            failure.Failure.ShouldBe(ShardCallFailure.Timeout);
        }

        shard.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));
        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));

        shard.Server.Requests.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderCancellationCallbackThatBlocks_DoesNotHoldTheCaller_ButStillReceivesCancellation(bool callerCancels)
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var callback = new HeldCancellationCallback(shard.Credentials);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // SearchAsync has returned its task before the provider registers, so the registration is the newest on the token.
        Task<ShardPage> call = shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), caller.Token);
        await callback.EnteredAsync();
        callback.AllowRegistration();
        await callback.RegisteredAsync();

        // Triggered off the test thread: a regression runs the held callback on the triggering thread.
        Task trigger = callerCancels ? Task.Run(caller.Cancel, Ct) : Task.Run(() => deadline.Advance(CallTimeout), Ct);
        try
        {
            if (callerCancels)
            {
                OperationCanceledException canceled = await Should.ThrowAsync<OperationCanceledException>(() => RegressionBound(call));
                canceled.CancellationToken.ShouldBe(caller.Token);
            }
            else
            {
                (await Should.ThrowAsync<ShardCallException>(() => RegressionBound(call))).Failure.ShouldBe(ShardCallFailure.Timeout);
            }

            await trigger.WaitAsync(RegressionWait, Ct);
            await callback.CallbackEnteredAsync();
            callback.Finished.ShouldBe(0, "the provider's callback is still held while the caller is already released");
            shard.Meter.Sends.ShouldBeEmpty();
            shard.Server.Requests.ShouldBeEmpty();
        }
        finally
        {
            callback.ReleaseCallbacks();
        }

        // A token the provider finally produces for the abandoned call is dropped, never sent.
        callback.Complete(SyntheticCredentials.Token);
        await callback.FinishedAsync();
        shard.Meter.Sends.ShouldBeEmpty();
        shard.Server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFaultingProviderCancellationCallback_DoesNotEscapeThroughTheDeadlineOrTheCall()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var callback = new HeldCancellationCallback(shard.Credentials)
        {
            Fault = new InvalidOperationException("synthetic callback fault"),
        };
        callback.ReleaseCallbacks();

        Task<ShardPage> call = shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct);
        await callback.EnteredAsync();
        callback.AllowRegistration();
        await callback.RegisteredAsync();
        await Task.Run(() => deadline.Advance(CallTimeout), Ct);

        (await Should.ThrowAsync<ShardCallException>(() => RegressionBound(call))).Failure.ShouldBe(ShardCallFailure.Timeout);
        callback.Complete(SyntheticCredentials.Token);
        await callback.FinishedAsync();
        shard.Meter.Sends.ShouldBeEmpty();
        shard.Server.Requests.ShouldBeEmpty();

        // A later search is not affected by the earlier provider fault.
        shard.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));
        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));
        shard.Server.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASlotStaysHeld_WhileAProviderCancellationCallbackIsStillRunning_EvenAfterTheProviderReturns()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var callback = new HeldCancellationCallback(shard.Credentials);
        const int bound = HttpShardClient.MaxPendingAcquisitions;

        var held = new List<Task<ShardPage>>();
        for (int i = 0; i < bound; i++)
        {
            held.Add(shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct));
            await callback.EnteredAsync();
        }

        callback.AllowRegistration();
        for (int i = 0; i < bound; i++)
        {
            await callback.RegisteredAsync();
        }

        await Task.Run(() => deadline.Advance(CallTimeout), Ct);
        foreach (Task<ShardPage> abandoned in held)
        {
            (await Should.ThrowAsync<ShardCallException>(() => RegressionBound(abandoned))).Failure.ShouldBe(ShardCallFailure.Timeout);
        }

        for (int i = 0; i < bound; i++)
        {
            await callback.CallbackEnteredAsync();
        }

        // Every provider call returns (canceled) while its callback still runs: no slot may be free yet.
        callback.Complete(null);
        Task<ShardPage> waiting = shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct);
        await Task.Run(() => deadline.Advance(CallTimeout), Ct);
        (await Should.ThrowAsync<ShardCallException>(() => RegressionBound(waiting))).Failure.ShouldBe(ShardCallFailure.Timeout);
        shard.Credentials.Calls.ShouldBe(bound, "unfinished cancellation callbacks keep their slots");

        // Once the callbacks finish, the slots are free again.
        callback.ReleaseCallbacks();
        await callback.FinishedAsync(bound);
        shard.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));
        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));

        shard.Credentials.Calls.ShouldBe(bound + 1);
        shard.Server.Requests.ShouldHaveSingleItem();
    }

    // A regression leaves the call pending until a test releases a held callback, so a short bound makes it fail promptly.
    private static Task<T> RegressionBound<T>(Task<T> call) => call.WaitAsync(RegressionWait, Ct);

    // Starts a call on a dedicated thread, so a client that runs the stalled provider on its caller's thread blocks that
    // thread rather than the test, and the test's callers take no pool threads. (The client itself runs each acquisition on
    // the pool, so the stalls there are the client's.)
    private static Task<T> OffTheTestThread<T>(Func<Task<T>> call) =>
        Task.Factory.StartNew(call, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    // Longer than a stall's own safety bound, so a client that waits for the provider fails an ordering assertion first.
    private static Task<T> Guard<T>(Task<T> call) => call.WaitAsync(SynchronousStall.SafetyBound * 2, Ct);

    /// <summary>
    /// A provider that, once the test allows it, registers a cancellation callback on its token that blocks until the test
    /// releases it, then waits for the test to complete it. This is a provider whose token holds a synchronous
    /// continuation, which is how a real SDK's cancellation callback can run long. Registration waits for the test, so
    /// the callback is the newest registration on the token, the order that exposes a client sharing its own token. A safety
    /// bound frees a held callback eventually, and disposing releases everything.
    /// </summary>
    [SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed",
        Justification = "A released callback may still be using the semaphores after the test ends; they hold no wait handle.")]
    private sealed class HeldCancellationCallback : IDisposable
    {
        private readonly SemaphoreSlim _entered = new(0);
        private readonly SemaphoreSlim _registered = new(0);
        private readonly SemaphoreSlim _callbackEntered = new(0);
        private readonly SemaphoreSlim _finished = new(0);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _register = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _finishedCount;

        public HeldCancellationCallback(SyntheticCredentials credentials) => credentials.Acquire = AcquireAsync;

        /// <summary>Gets the exception a callback throws once it is released.</summary>
        public Exception? Fault { get; init; }

        /// <summary>Gets how many callbacks have finished.</summary>
        public int Finished => Volatile.Read(ref _finishedCount);

        public async Task EnteredAsync() => (await _entered.WaitAsync(SynchronousStall.SafetyBound, Ct)).ShouldBeTrue("the provider was never called");

        public void AllowRegistration() => _register.TrySetResult();

        public async Task RegisteredAsync() => (await _registered.WaitAsync(SynchronousStall.SafetyBound, Ct)).ShouldBeTrue("the provider never registered");

        /// <summary>Waits until the provider's token delivered cancellation to one more callback.</summary>
        public async Task CallbackEnteredAsync() =>
            (await _callbackEntered.WaitAsync(RegressionWait, Ct)).ShouldBeTrue("the provider's token was never canceled");

        public async Task FinishedAsync(int count = 1)
        {
            for (int i = 0; i < count; i++)
            {
                (await _finished.WaitAsync(SynchronousStall.SafetyBound, Ct)).ShouldBeTrue("a callback never finished");
            }
        }

        public void ReleaseCallbacks() => _release.TrySetResult();

        /// <summary>Ends the provider's wait: with a token, or, for <see langword="null"/>, as canceled.</summary>
        public void Complete(string? token)
        {
            if (token is null)
            {
                _outcome.TrySetCanceled();
            }
            else
            {
                _outcome.TrySetResult(token);
            }
        }

        public void Dispose()
        {
            ReleaseCallbacks();
            _register.TrySetResult();
            _outcome.TrySetCanceled();
        }

        private async ValueTask<string> AcquireAsync(CancellationToken cancellationToken)
        {
            _entered.Release();
            await _register.Task;

            // Not disposed: disposing a registration waits for a running callback, which the provider must not do here.
            _ = cancellationToken.Register(OnCanceled);
            _registered.Release();
            return await _outcome.Task;
        }

        private void OnCanceled()
        {
            _callbackEntered.Release();
            _release.Task.Wait(SynchronousStall.SafetyBound, CancellationToken.None);
            Interlocked.Increment(ref _finishedCount);
            _finished.Release();
            if (Fault is { } fault)
            {
                throw fault;
            }
        }
    }

    /// <summary>
    /// A provider that blocks its calling thread before returning, as a synchronous file open or a blocking lookup would,
    /// until the test releases it. It ignores cancellation. A safety bound returns it eventually, so a failing test does
    /// not pin a pool thread for good. Disposing releases every call still stalled.
    /// </summary>
    [SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed",
        Justification = "A released provider thread may still be using the semaphores after the test ends; they hold no wait handle.")]
    private sealed class SynchronousStall : IDisposable
    {
        // Only frees a stall a failing test never released. Long, so a starved runner still fills every slot well within it:
        // a stall that gives up early surfaces its fault where the test expects a timeout.
        public static readonly TimeSpan SafetyBound = TimeSpan.FromMinutes(2);

        private readonly SemaphoreSlim _entered = new(0);
        private readonly SemaphoreSlim _release = new(0);
        private int _returned;

        public SynchronousStall(SyntheticCredentials credentials) => credentials.Acquire = Acquire;

        /// <summary>Gets the exception a released call throws instead of returning a token.</summary>
        public Exception? Fault { get; init; }

        /// <summary>Gets how many stalled calls have returned or thrown.</summary>
        public int Returned => Volatile.Read(ref _returned);

        /// <summary>Waits until one more call has entered the provider and stalled.</summary>
        public async Task EnteredAsync() => (await _entered.WaitAsync(SafetyBound, Ct)).ShouldBeTrue("the provider was never called");

        public void ReleaseOne() => _release.Release();

        public void Dispose() => _release.Release(64);

        [SuppressMessage("Performance", "CA1849:Call async methods when in an async method",
            Justification = "Blocking the calling thread before the first await is the behaviour under test.")]
        private ValueTask<string> Acquire(CancellationToken _)
        {
            _entered.Release();
            _release.Wait(SafetyBound, CancellationToken.None);
            Exception? fault = Fault;
            Interlocked.Increment(ref _returned);
            return fault is null ? ValueTask.FromResult(SyntheticCredentials.Token) : throw fault;
        }
    }
}
