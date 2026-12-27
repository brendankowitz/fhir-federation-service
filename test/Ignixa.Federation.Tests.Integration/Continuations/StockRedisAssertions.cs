using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

internal static class StockRedisAssertions
{
    internal static void Redacted(string text, string credential)
    {
        // Never hand the body, exception text or credential to assertion formatting.
        bool leaked = text.Contains(credential, StringComparison.Ordinal);
        leaked.ShouldBeFalse("Synthetic Redis credential was disclosed.");
    }

    internal static async Task UnavailableAsync(Func<Task> operation, string credential)
    {
        Exception? error = await Record.ExceptionAsync(operation);
        Redacted(error?.ToString() ?? string.Empty, credential);
        (error is ContinuationCacheUnavailableException).ShouldBeTrue();
    }

    // Aggregate readiness no longer proves the store is usable (a store outage is only Degraded, #132), so a test that
    // needs the store waits, within a bound, for the store's own check to be Healthy, and for the replica to be ready.
    internal static async Task StoreHealthyAsync(SearchHost host)
    {
        await host.WaitForReadinessAsync();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var health = host.Services.GetRequiredService<HealthCheckService>();
        while ((await health.CheckHealthAsync(r => r.Name == "continuation-redis", guard.Token)).Status != HealthStatus.Healthy)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), guard.Token);
        }
    }

    // A store outage leaves the replica ready (#132): continuation-redis is Degraded, everything else Healthy, and
    // /health/ready answers 200, so reads and inline paging keep being served while cached links get 503.
    internal static async Task OnlyRedisIsDegradedAsync(SearchHost host, string credential)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(15));
        var health = host.Services.GetRequiredService<HealthCheckService>();
        while (true)
        {
            HealthReport others = await health.CheckHealthAsync(r => r.Tags.Contains("ready") && r.Name != "continuation-redis", guard.Token);
            if (others.Status == HealthStatus.Healthy)
            {
                others.Entries.Keys.ShouldContain("caller-signing");
                others.Entries.Keys.ShouldContain("search-capabilities");
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), guard.Token);
        }

        HealthReport report = await health.CheckHealthAsync(r => r.Tags.Contains("ready"), guard.Token);
        report.Entries["continuation-redis"].Status.ShouldBe(HealthStatus.Degraded);
        foreach (var (name, entry) in report.Entries)
        {
            Redacted(entry.Exception?.ToString() ?? string.Empty, credential);
            if (name != "continuation-redis")
            {
                entry.Status.ShouldBe(HealthStatus.Healthy, name);
            }
        }

        using HttpResponseMessage live = await host.Client.GetAsync(new Uri("/health/live", UriKind.Relative), guard.Token);
        live.StatusCode.ShouldBe(HttpStatusCode.OK);
        using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), guard.Token);
        Redacted(await ready.Content.ReadAsStringAsync(guard.Token), credential);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
