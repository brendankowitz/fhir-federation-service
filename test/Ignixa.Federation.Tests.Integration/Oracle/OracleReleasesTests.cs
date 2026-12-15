using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// A scenario owns containers, a network, gateway hosts and a certificate. Every release is attempted even when an earlier
/// one fails, and a release failure is reported with the failure that caused the release, never instead of it.
/// </summary>
public sealed class OracleReleasesTests
{
    [Fact]
    public async Task EveryRelease_IsAttempted_AfterAnEarlierOneFails_AndEveryFailureIsReported()
    {
        var released = new List<string>();

        AggregateException failed = await Should.ThrowAsync<AggregateException>(() => OracleReleases.ReleaseAllAsync(
            null,
            () => throw new InvalidOperationException("gateway"),
            () => { released.Add("passthrough"); return ValueTask.CompletedTask; },
            async () => { await Task.Yield(); throw new InvalidOperationException("containers"); },
            () => { released.Add("certificate"); return ValueTask.CompletedTask; }));

        released.ShouldBe(["passthrough", "certificate"]);
        failed.InnerExceptions.Select(e => e.Message).ShouldBe(["gateway", "containers"]);
    }

    [Fact]
    public async Task AReleaseFailureAfterAFailedStart_IsReportedWithTheStartFailure_StartFirst()
    {
        var startup = new InvalidOperationException("startup");

        AggregateException failed = await Should.ThrowAsync<AggregateException>(() => OracleReleases.ReleaseAllAsync(
            startup,
            () => throw new InvalidOperationException("diagnostics"),
            () => ValueTask.CompletedTask));

        failed.InnerExceptions.ShouldBe([startup, failed.InnerExceptions[1]]);
        failed.InnerExceptions[1].Message.ShouldBe("diagnostics");
    }

    [Fact]
    public async Task CleanReleases_AfterAFailedStart_LeaveTheCallerToRethrowItsOwnFailure()
    {
        var released = 0;

        await OracleReleases.ReleaseAllAsync(new InvalidOperationException("startup"), () => { released++; return ValueTask.CompletedTask; });

        released.ShouldBe(1);
    }

    [Fact]
    public void TheSynchronousForm_AttemptsEveryRelease_AndReportsEveryFailure()
    {
        var released = new List<string>();

        AggregateException failed = Should.Throw<AggregateException>(() => OracleReleases.ReleaseAll(
            null,
            () => throw new InvalidOperationException("client"),
            () => released.Add("factory"),
            () => throw new InvalidOperationException("content root")));

        released.ShouldBe(["factory"]);
        failed.InnerExceptions.Select(e => e.Message).ShouldBe(["client", "content root"]);
    }
}
