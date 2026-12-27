using System.Diagnostics;
using System.Net;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>
/// The drills run alone: the federation meter and the published readiness gauge are process-wide, and the catalog tests
/// use the same shard aliases, so a parallel test would add to the series a drill asserts.
/// </summary>
[CollectionDefinition(nameof(DrillIsolation), DisableParallelization = true)]
public sealed class DrillIsolation;

/// <summary>What an operator or a load balancer reads from a replica, and waiting on it.</summary>
internal static class DrillChecks
{
    /// <summary>The status <c>/health/ready</c> answers, as a load balancer probe sees it.</summary>
    public static async Task<HttpStatusCode> ReadyAsync(SearchHost host)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    /// <summary>One readiness check's status, which the readiness publisher reports per check.</summary>
    public static async Task<HealthStatus> CheckAsync(SearchHost host, string name)
    {
        HealthReport report = await host.Services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(r => r.Name == name, TestContext.Current.CancellationToken);
        return report.Entries[name].Status;
    }

    /// <summary>Polls until the condition holds and returns how long that took; fails after the timeout.</summary>
    public static async Task<TimeSpan> UntilAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        long started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(seconds))
            {
                throw new ShouldAssertException($"Timed out after {seconds} s waiting until {what}.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        return Stopwatch.GetElapsedTime(started);
    }

    /// <summary>A whole-request failure: an OperationOutcome with no entries, no total and no next link.</summary>
    public static void ShouldBeOutcome(SearchResult result, HttpStatusCode status, string issue)
    {
        result.StatusCode.ShouldBe(status, result.Body);
        result.MediaType.ShouldBe("application/fhir+json");
        result.IssueCode.ShouldBe(issue, result.Body);
        result.Json.TryGetProperty("total", out _).ShouldBeFalse();
        result.Entries.ShouldBeEmpty();
        result.Link("next").ShouldBeNull();
    }
}
