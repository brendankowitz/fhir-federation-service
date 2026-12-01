namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// A clock that moves only when a test calls <see cref="Advance"/> or <see cref="AdvanceWithoutFiring"/>, and never
/// backwards. <see cref="Advance"/> fires timers synchronously on the advancing thread, in due-time order with the clock at
/// each due time, and every due occurrence of a periodic timer fires, so a test can skip several ticks at once.
/// <see cref="AdvanceWithoutFiring"/> moves the clock and fires nothing, as when timer callbacks wait for a pool thread; the
/// next <see cref="Advance"/> delivers those overdue occurrences late, in due order, each seeing the time the clock had
/// already reached. <see cref="GetTimestamp"/> reads the same manual time, so elapsed time agrees with the timers.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.Ticks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>
    /// Moves the clock forward without firing any timer, as when a due timer's callback is still waiting for a pool thread.
    /// A later <see cref="Advance"/> delivers it.
    /// </summary>
    /// <param name="by">How far to move; not negative.</param>
    public void AdvanceWithoutFiring(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
        }
    }

    /// <summary>Moves the clock forward, firing every timer occurrence that falls due on the way.</summary>
    /// <param name="by">How far to move; not negative.</param>
    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_gate)
        {
            target = _now + by;
        }

        while (true)
        {
            ManualTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due is { } due && due <= target).MinBy(t => t.Due);

                // A timer made overdue by AdvanceWithoutFiring is delivered late, at the time the clock already reached, never
                // at its earlier due time: the clock does not go backwards.
                DateTimeOffset reached = next?.Due ?? target;
                if (reached > _now)
                {
                    _now = reached;
                }
            }

            if (next is null)
            {
                return;
            }

            next.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public DateTimeOffset? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                _period = period;
                return true;
            }
        }

        public void Fire()
        {
            lock (owner._gate)
            {
                Due = _period > TimeSpan.Zero ? Due + _period : null;
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                Due = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
