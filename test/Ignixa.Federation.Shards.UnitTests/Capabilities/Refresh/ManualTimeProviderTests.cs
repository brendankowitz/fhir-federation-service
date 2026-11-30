using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// The test clock other tests lean on: timers fire in due-time order with the clock at each due time, and a timer delivered
/// late, after <see cref="ManualTimeProvider.AdvanceWithoutFiring"/>, still fires every overdue occurrence without the
/// clock ever reading earlier than it already has.
/// </summary>
public sealed class ManualTimeProviderTests
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(5);

    [Fact]
    public void AnOverduePeriodicTimer_FiresEveryMissedOccurrenceInOrder_WithoutTheClockRewinding()
    {
        var clock = new ManualTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();
        var utcSeen = new List<DateTimeOffset>();
        var stampsSeen = new List<long>();
        long startStamp = clock.GetTimestamp();
        using ITimer timer = clock.CreateTimer(
            _ =>
            {
                utcSeen.Add(clock.GetUtcNow());
                stampsSeen.Add(clock.GetTimestamp());
            },
            null,
            Period,
            Period);

        clock.AdvanceWithoutFiring(TimeSpan.FromSeconds(12));
        clock.GetUtcNow().ShouldBe(start + TimeSpan.FromSeconds(12));
        utcSeen.ShouldBeEmpty();
        clock.Advance(TimeSpan.Zero);

        // The occurrences due at 5 and 10 seconds are both delivered, late, and neither sees an earlier time than the 12
        // seconds the clock had already reached.
        utcSeen.Count.ShouldBe(2);
        utcSeen.ShouldAllBe(seen => seen >= start + TimeSpan.FromSeconds(12));
        stampsSeen.ShouldAllBe(seen => seen >= startStamp + TimeSpan.FromSeconds(12).Ticks);
        utcSeen.ShouldBe(utcSeen.Order().ToList());
        clock.GetUtcNow().ShouldBe(start + TimeSpan.FromSeconds(12));
        clock.GetTimestamp().ShouldBe(startStamp + TimeSpan.FromSeconds(12).Ticks);
    }

    [Fact]
    public void ADeliveryAfterALateOne_ResumesTheScheduleFromTheMissedOccurrences()
    {
        var clock = new ManualTimeProvider();
        int fired = 0;
        using ITimer timer = clock.CreateTimer(_ => fired++, null, Period, Period);

        clock.AdvanceWithoutFiring(TimeSpan.FromSeconds(12));
        clock.Advance(TimeSpan.Zero);
        fired.ShouldBe(2);

        // The next occurrence is the one due at 15 seconds.
        clock.Advance(TimeSpan.FromSeconds(2));
        fired.ShouldBe(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        fired.ShouldBe(3);
    }

    [Fact]
    public void WithoutALateDelivery_TimersFireInDueOrderWithTheClockAtEachDueTime()
    {
        var clock = new ManualTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();
        var seen = new List<(string Timer, TimeSpan At)>();
        using ITimer late = clock.CreateTimer(_ => seen.Add(("late", clock.GetUtcNow() - start)), null, TimeSpan.FromSeconds(7), Timeout.InfiniteTimeSpan);
        using ITimer periodic = clock.CreateTimer(_ => seen.Add(("periodic", clock.GetUtcNow() - start)), null, Period, Period);
        using ITimer early = clock.CreateTimer(_ => seen.Add(("early", clock.GetUtcNow() - start)), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(12));

        seen.ShouldBe(
        [
            ("early", TimeSpan.FromSeconds(2)),
            ("periodic", TimeSpan.FromSeconds(5)),
            ("late", TimeSpan.FromSeconds(7)),
            ("periodic", TimeSpan.FromSeconds(10)),
        ]);
        clock.GetUtcNow().ShouldBe(start + TimeSpan.FromSeconds(12));
    }
}
