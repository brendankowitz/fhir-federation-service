using System.Diagnostics.Metrics;
using System.Net;
using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Tests.Integration.Budgets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The caller-signing worker against its host's lifetime: it takes everything it needs from the container (its backchannel
/// and its meter) while the host starts it, so a refresh loop that first runs after the host has been disposed never touches
/// the container, and it stops quietly rather than failing with a disposed container.
/// </summary>
public sealed class SigningConfigurationLifetimeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

    // The worker's retry cooldown after a failed refresh.
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheContainerIsReadBeforeStartReturns_SoALoopThatRunsAfterTheHostIsDisposed_StopsQuietly()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var unavailable = new Unavailable();
        ServiceProvider container = new ServiceCollection().AddMetrics().AddSingleton<HttpMessageHandler>(unavailable).BuildServiceProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(initialState: false);
        HttpMessageHandler? ReadContainer()
        {
            entered.TrySetResult();
            release.Wait(Guard, token);
            return container.GetRequiredService<HttpMessageHandler>();
        }

        var signing = new SigningConfiguration(
            new Uri("https://login.example.test/tenant/"), "https://login.example.test/tenant/", TimeProvider.System, ReadContainer,
            container.GetRequiredService<IMeterFactory>(), NullLogger<SigningConfiguration>.Instance);
        bool startReturnedFirst;
        try
        {
            Task start = Task.Run(() => signing.StartAsync(token), token);
            await entered.Task.WaitAsync(Guard, token);

            // The container read is held. If the host can finish starting the service meanwhile, the read belongs to the
            // loop, which may run after a refused startup has disposed the host: force exactly that ordering.
            startReturnedFirst = await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(1), token)) == start;
            if (startReturnedFirst)
            {
                await container.DisposeAsync();
            }

            release.Set();
            await start.WaitAsync(Guard, token);
        }
        finally
        {
            release.Set();
            await container.DisposeAsync();
            await signing.StopAsync(token);
        }

        Task loop = signing.ExecuteTask.ShouldNotBeNull();
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        startReturnedFirst.ShouldBeFalse("the container must be read before the host considers the service started");
        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        signing.Dispose();
    }

    // The container disposes the backchannel it owns while a refresh is in flight, and the host then stops the loop; the
    // refresh fails with the disposed handler only after stopping was requested, and the loop ends quietly. The refresh
    // ignores its token, so the order is the test's: dispose, stop, then fail.
    [Fact]
    public async Task ABackchannelDisposedByTheContainer_FailingAsTheHostStops_EndsTheLoopQuietly()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var backchannel = new HeldBackchannel();
        await using ServiceProvider container = new ServiceCollection().AddMetrics().AddSingleton<HttpMessageHandler>(_ => backchannel).BuildServiceProvider();
        using SigningConfiguration signing = Start(container, NullLogger<SigningConfiguration>.Instance, new ManualTimeProvider());
        await signing.StartAsync(token);
        Task loop = signing.ExecuteTask.ShouldNotBeNull();

        await backchannel.Entered.WaitAsync(Guard, token);
        await container.DisposeAsync();
        backchannel.IsDisposed.ShouldBeTrue();
        Task stop = signing.StopAsync(token);
        loop.IsCompleted.ShouldBeFalse(loop.Exception?.ToString() ?? loop.Status.ToString());
        backchannel.Release();

        (await backchannel.Failed.WaitAsync(Guard, token)).ShouldBeTrue("the disposed backchannel must fail with stopping already requested");
        await stop.WaitAsync(Guard, token);
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
    }

    // Disposed by the container while the loop is not stopping, the backchannel fails a refresh like an unreachable
    // authority: logged, and retried once the cooldown has passed on the worker's clock, instead of faulting the service.
    // Stopping then ends it.
    [Fact]
    public async Task ABackchannelDisposedByTheContainer_BeforeStopping_IsAFailedRefresh_RetriedAfterTheCooldown()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var backchannel = new HeldBackchannel();
        var log = new FirstWarning();
        var clock = new ManualTimeProvider();
        var cooldown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerCreated += due =>
        {
            if (due == Cooldown)
            {
                cooldown.TrySetResult();
            }
        };
        await using ServiceProvider container = new ServiceCollection().AddMetrics().AddSingleton<HttpMessageHandler>(_ => backchannel).BuildServiceProvider();
        using SigningConfiguration signing = Start(container, log, clock);
        await signing.StartAsync(token);
        Task loop = signing.ExecuteTask.ShouldNotBeNull();

        await backchannel.Entered.WaitAsync(Guard, token);
        await container.DisposeAsync();
        backchannel.IsDisposed.ShouldBeTrue();
        backchannel.Release();

        (await backchannel.Failed.WaitAsync(Guard, token)).ShouldBeFalse("the disposed backchannel must fail before stopping is requested");
        await Task.WhenAny(log.Logged, loop).WaitAsync(Guard, token);
        log.Logged.IsCompleted.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        backchannel.SecondSend.IsCompleted.ShouldBeFalse("the retry must wait for the cooldown");

        // The clock has not moved since the attempt started, so the cooldown is registered as exactly 30 seconds on the
        // worker's clock. Waiting for that registration keeps a clock move from landing before it; a worker with no
        // cooldown never registers it.
        await Task.WhenAny(cooldown.Task, loop).WaitAsync(Guard, token);
        cooldown.Task.IsCompleted.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        clock.Advance(Cooldown - TimeSpan.FromTicks(1));
        backchannel.SecondSend.IsCompleted.ShouldBeFalse("the retry must not run before the cooldown has passed");

        // The retry is the backchannel's second request.
        clock.Advance(TimeSpan.FromTicks(1));
        await Task.WhenAny(backchannel.SecondSend, loop).WaitAsync(Guard, token);
        backchannel.SecondSend.IsCompleted.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        loop.IsCompleted.ShouldBeFalse(loop.Exception?.ToString() ?? loop.Status.ToString());

        await signing.StopAsync(token);
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
    }

    // The container owns a backchannel it supplies; the worker only borrows it, so ending the loop never disposes it.
    [Fact]
    public async Task ASuppliedBackchannel_IsNotDisposedWhenTheLoopEnds()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var backchannel = new HeldBackchannel();
        await using ServiceProvider container = new ServiceCollection().AddMetrics().AddSingleton<HttpMessageHandler>(_ => backchannel).BuildServiceProvider();
        using SigningConfiguration signing = Start(container, NullLogger<SigningConfiguration>.Instance, new ManualTimeProvider());
        await signing.StartAsync(token);
        Task loop = signing.ExecuteTask.ShouldNotBeNull();

        await backchannel.Entered.WaitAsync(Guard, token);
        Task stop = signing.StopAsync(token);
        backchannel.Release();
        await stop.WaitAsync(Guard, token);
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
        backchannel.IsDisposed.ShouldBeFalse("the worker disposed a backchannel the container owns");
    }

    // Anything the loop does once stopping is requested, its setup included, ends it quietly. The loop's first act, starting
    // its failure counter at zero, is held by a meter listener until the test has requested the stop, and then fails.
    [Fact]
    public async Task AFailureInTheLoopsSetup_RaisedAfterStop_EndsTheLoopQuietly()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var backchannel = new HeldBackchannel();
        await using ServiceProvider container = new ServiceCollection().AddMetrics().AddSingleton<HttpMessageHandler>(_ => backchannel).BuildServiceProvider();
        IMeterFactory meters = container.GetRequiredService<IMeterFactory>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(initialState: false);
        int armed = 1;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Name == SigningConfiguration.RefreshFailuresName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                entered.TrySetResult();
                release.Wait(Guard, CancellationToken.None);
                raised.TrySetResult();
                throw new InvalidOperationException("A meter listener failed.");
            }
        });
        listener.Start();

        using SigningConfiguration signing = Start(container, NullLogger<SigningConfiguration>.Instance, new ManualTimeProvider());
        await signing.StartAsync(token);
        Task loop = signing.ExecuteTask.ShouldNotBeNull();
        try
        {
            await entered.Task.WaitAsync(Guard, token);
            Task stop = signing.StopAsync(token);
            loop.IsCompleted.ShouldBeFalse("only the held setup can end the loop");
            release.Set();

            await raised.Task.WaitAsync(Guard, token);
            await stop.WaitAsync(Guard, token);
            await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            loop.IsCompletedSuccessfully.ShouldBeTrue(loop.Exception?.ToString() ?? loop.Status.ToString());
            backchannel.Entered.IsCompleted.ShouldBeFalse("the failure was in the setup, before any refresh");
        }
        finally
        {
            release.Set();
            await raised.Task.WaitAsync(Guard, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    // The worker runs on a clock only the test moves, so nothing but stopping (no refresh deadline) can cancel a held request.
    private static SigningConfiguration Start(ServiceProvider container, ILogger<SigningConfiguration> logger, ManualTimeProvider time) =>
        new(
            new Uri("https://login.example.test/tenant/"), "https://login.example.test/tenant/", time,
            container.GetRequiredService<HttpMessageHandler>, container.GetRequiredService<IMeterFactory>(), logger);

    // A backchannel the container owns. Its first request is held, ignoring cancellation, until the test releases it; it
    // then fails as a disposed SocketsHttpHandler does when the container has disposed it meanwhile. Later requests are not
    // held; the second is signalled.
    private sealed class HeldBackchannel : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;
        private int _sends;

        public Task Entered => _entered.Task;

        /// <summary>Gets whether stopping was requested when the held request failed with the disposed handler.</summary>
        public Task<bool> Failed => _failed.Task;

        public Task SecondSend => _second.Task;

        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _sends) == 1)
            {
                _entered.TrySetResult();
                await _released.Task.ConfigureAwait(false);
            }
            else
            {
                _second.TrySetResult();
            }

            if (IsDisposed)
            {
                _failed.TrySetResult(cancellationToken.IsCancellationRequested);
                throw new ObjectDisposedException(nameof(HeldBackchannel));
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        protected override void Dispose(bool disposing)
        {
            Volatile.Write(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    // Records that the worker logged a warning: a failed refresh.
    private sealed class FirstWarning : ILogger<SigningConfiguration>
    {
        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Logged => _logged.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _logged.TrySetResult();
            }
        }
    }

    // Every fetch fails, as an authority the test never reaches would.
    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
