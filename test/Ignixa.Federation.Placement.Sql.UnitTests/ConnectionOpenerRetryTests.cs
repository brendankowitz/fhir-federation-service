using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The open is retried after a transient failure, waiting 1 s and then 3 s, for at most three attempts. A failure that
/// is not transient, or any cancellation, stops it at once. The waits run on a fake clock, so nothing here really waits.
/// </summary>
public sealed class ConnectionOpenerRetryTests
{
    // Stand-ins for a transient and a permanent SqlException, which cannot be constructed outside SqlClient.
    private static readonly Func<Exception, bool> TimeoutIsTransient = error => error is TimeoutException;

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void TransientFailureThenSuccess_OpensOnTheSecondAttempt_AfterOneSecond()
    {
        Attempts open = new(_time, new TimeoutException("first"), null);

        Task opening = ConnectionOpener.OpenAsync(open.OpenAsync, TimeoutIsTransient, _time, CancellationToken.None);

        open.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromMilliseconds(999));
        open.Count.ShouldBe(1);
        opening.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromMilliseconds(1));
        opening.IsCompletedSuccessfully.ShouldBeTrue();
        open.Elapsed.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(1)]);
    }

    [Fact]
    public async Task ThreeTransientFailures_WaitOneThenThreeSeconds_AndThrowTheThird_WithoutAFourthAttempt()
    {
        TimeoutException third = new("third");
        Attempts open = new(_time, new TimeoutException("first"), new TimeoutException("second"), third, null);

        Task opening = ConnectionOpener.OpenAsync(open.OpenAsync, TimeoutIsTransient, _time, CancellationToken.None);

        _time.Advance(TimeSpan.FromSeconds(1));
        open.Count.ShouldBe(2);
        _time.Advance(TimeSpan.FromMilliseconds(2999));
        open.Count.ShouldBe(2);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        (await Should.ThrowAsync<TimeoutException>(Settled(opening))).ShouldBeSameAs(third);
        _time.Advance(TimeSpan.FromHours(1));
        open.Elapsed.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)]);
    }

    [Fact]
    public async Task FailureThatIsNotTransient_IsThrownAtOnce_WithoutRetrying()
    {
        InvalidOperationException permanent = new("permanent");
        Attempts open = new(_time, permanent, null);

        Task opening = ConnectionOpener.OpenAsync(open.OpenAsync, TimeoutIsTransient, _time, CancellationToken.None);

        (await Should.ThrowAsync<InvalidOperationException>(Settled(opening))).ShouldBeSameAs(permanent);
        _time.Advance(TimeSpan.FromHours(1));
        open.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CancellationDuringTheWait_StopsAtOnce_WithoutAnotherAttempt()
    {
        using CancellationTokenSource cancel = new();
        Attempts open = new(_time, new TimeoutException("first"), null);

        Task opening = ConnectionOpener.OpenAsync(open.OpenAsync, TimeoutIsTransient, _time, cancel.Token);
        opening.IsCompleted.ShouldBeFalse();
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(Settled(opening));
        _time.Advance(TimeSpan.FromHours(1));
        open.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TransientFailureOnceCancelled_IsThrown_WithoutWaitingOrRetrying()
    {
        using CancellationTokenSource cancel = new();
        TimeoutException failure = new("first");
        int count = 0;

        Task opening = ConnectionOpener.OpenAsync(
            async _ =>
            {
                count++;
                await cancel.CancelAsync();
                throw failure;
            },
            TimeoutIsTransient,
            _time,
            cancel.Token);

        (await Should.ThrowAsync<TimeoutException>(Settled(opening))).ShouldBeSameAs(failure);
        _time.Advance(TimeSpan.FromHours(1));
        count.ShouldBe(1);
    }

    [Fact]
    public async Task AttemptCancelledByItsToken_IsNotRetried()
    {
        using CancellationTokenSource cancel = new();
        await cancel.CancelAsync();
        int count = 0;

        Task opening = ConnectionOpener.OpenAsync(
            token =>
            {
                count++;
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            _ => true,
            _time,
            cancel.Token);

        await Should.ThrowAsync<OperationCanceledException>(Settled(opening));
        count.ShouldBe(1);
    }

    [Fact]
    public void ProductionClassifier_RetriesOnlyASqlException()
    {
        ConnectionOpener.IsTransient(new TimeoutException()).ShouldBeFalse();
        ConnectionOpener.IsTransient(new OperationCanceledException()).ShouldBeFalse();
    }

    // Bounds the await in real time: a wait that ignored its token would otherwise never end on the fake clock. A correct
    // opener has already settled, so this never really waits.
    private static Task Settled(Task opening) => opening.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System);

    // Each attempt takes the next outcome (null succeeds) and records when, on the fake clock, it was made.
    private sealed class Attempts(FakeTimeProvider time, params Exception?[] outcomes)
    {
        private readonly DateTimeOffset _start = time.GetUtcNow();
        private readonly List<TimeSpan> _elapsed = [];

        public int Count => _elapsed.Count;

        public IReadOnlyList<TimeSpan> Elapsed => _elapsed;

        public Task OpenAsync(CancellationToken cancellationToken)
        {
            Exception? outcome = outcomes[_elapsed.Count];
            _elapsed.Add(time.GetUtcNow() - _start);
            return outcome is null ? Task.CompletedTask : Task.FromException(outcome);
        }
    }
}
