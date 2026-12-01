using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Http;

/// <summary>
/// The call deadline is judged by the time that has elapsed on the deadline clock, not by whether the timer callback that
/// cancels the call has been delivered; on a starved thread pool that callback is late. The deadline clock here moves
/// without delivering its timers (<see cref="ManualTimeProvider.AdvanceWithoutFiring"/>), so the elapsed time reaches the
/// deadline while the call's expiry token stays uncancelled.
/// </summary>
public sealed class HttpShardClientDeadlineBoundaryTests
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACredentialFinishingAtTheDeadline_WhoseTimerIsUndelivered_IsATimeoutThatIsNeverSentAndTheBreakerDoesNotCount()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        shard.Credentials.Acquire = _ =>
        {
            deadline.AdvanceWithoutFiring(CallTimeout);
            return ValueTask.FromResult(SyntheticCredentials.Token);
        };

        // More calls than the breaker's throughput would open the circuit if the credential's timeout counted against it.
        for (int i = 0; i < ShardResilience.MinimumThroughput; i++)
        {
            ShardCallException failure = await Should.ThrowAsync<ShardCallException>(
                () => Guard(shard.Client.SearchAsync(shard.SarahRequest(ShardSearchMethod.PostSearch), Ct)));
            failure.Failure.ShouldBe(ShardCallFailure.Timeout);
        }

        shard.Meter.Sends.ShouldBeEmpty();
        shard.Server.Requests.ShouldBeEmpty();

        shard.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));
        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));

        shard.Server.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACredentialFinishingJustBeforeTheDeadline_Succeeds()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        shard.Credentials.Acquire = _ =>
        {
            deadline.AdvanceWithoutFiring(CallTimeout - TimeSpan.FromTicks(1));
            return ValueTask.FromResult(SyntheticCredentials.Token);
        };
        shard.Server.Respond(ScriptedResponse.Json(shard.SarahPage()));

        await Guard(shard.Client.SearchAsync(shard.SarahRequest(), Ct));

        shard.Meter.Sends.ShouldHaveSingleItem();
        shard.Server.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CallerCancellation_WinsOverADeadlineThatHasAlsoElapsed()
    {
        var deadline = new ManualTimeProvider();
        await using var shard = ShardHarness.Start(callTimeout: CallTimeout, clock: new ManualTimeProvider(), deadlineClock: deadline);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        shard.Credentials.Acquire = async _ =>
        {
            deadline.AdvanceWithoutFiring(CallTimeout);
            await caller.CancelAsync();
            return SyntheticCredentials.Token;
        };

        OperationCanceledException canceled = await Should.ThrowAsync<OperationCanceledException>(
            () => Guard(shard.Client.SearchAsync(shard.SarahRequest(), caller.Token)));

        canceled.CancellationToken.ShouldBe(caller.Token);
        shard.Meter.Sends.ShouldBeEmpty();
        shard.Server.Requests.ShouldBeEmpty();
    }

    // Every await on a call is bounded, so a regression fails the test rather than hanging the run.
    private static Task<T> Guard<T>(Task<T> call) => call.WaitAsync(TimeSpan.FromSeconds(15), Ct);
}
