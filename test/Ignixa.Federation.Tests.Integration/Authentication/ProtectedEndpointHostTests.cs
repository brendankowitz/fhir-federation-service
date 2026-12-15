using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Authentication;

/// <summary>The protected endpoint host owns its application until its start succeeds.</summary>
public sealed class ProtectedEndpointHostTests
{
    /// <summary>
    /// The application fails to start and then fails to dispose: both failures are reported, the start's never masked by the
    /// disposal's.
    /// </summary>
    [Fact]
    public async Task AStartThatFailsAndThenFailsToDispose_ReportsBothFailures()
    {
        using var provider = new SyntheticIdentityProvider();

        AggregateException failed = await Should.ThrowAsync<AggregateException>(() => ProtectedEndpointHost.StartAsync(
            provider,
            configureServices: services => services.AddSingleton<IHostedService>(_ => new FailingService())));

        failed.InnerExceptions.Select(e => e.Message).ShouldBe([FailingService.StartFailure, FailingService.DisposeFailure], ignoreOrder: true);
    }

    // Fails the host's start, and then its own disposal when the application disposes its services.
    private sealed class FailingService : IHostedService, IAsyncDisposable
    {
        public const string StartFailure = "the service failed to start";
        public const string DisposeFailure = "the service failed to dispose";

        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(StartFailure);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => throw new InvalidOperationException(DisposeFailure);
    }
}
