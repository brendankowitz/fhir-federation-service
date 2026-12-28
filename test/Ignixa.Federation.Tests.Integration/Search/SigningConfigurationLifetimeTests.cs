using System.Diagnostics.Metrics;
using System.Net;
using Ignixa.Federation.Api.Authentication;
using Microsoft.Extensions.DependencyInjection;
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

    // Every fetch fails, as an authority the test never reaches would.
    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
