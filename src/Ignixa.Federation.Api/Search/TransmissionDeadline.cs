namespace Ignixa.Federation.Api.Search;

/// <summary>
/// Aborts a request once its response has been transmitting for longer than a deadline. The platform timer accepts at most
/// about 49.7 days per wait, so the timer is rearmed from the remaining monotonic time, as <see cref="Budgets.RequestBudget"/>
/// does; any configured request timeout is honoured. Thread-safe; disposing stops it.
/// </summary>
internal sealed class TransmissionDeadline : IDisposable
{
    private readonly Lock _gate = new();
    private readonly HttpContext _context;
    private readonly TimeProvider _time;
    private readonly TimeSpan _deadline;
    private readonly long _startTimestamp;
    private readonly ITimer _timer;
    private bool _disposed;

    private TransmissionDeadline(HttpContext context, TimeProvider time, TimeSpan deadline)
    {
        _context = context;
        _time = time;
        _deadline = deadline;
        _startTimestamp = time.GetTimestamp();
        _timer = time.CreateTimer(static self => ((TransmissionDeadline)self!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Starts the deadline now; it lives until disposed.</summary>
    public static TransmissionDeadline Start(HttpContext context, TimeProvider time, TimeSpan deadline)
    {
        var started = new TransmissionDeadline(context, time, deadline);
        lock (started._gate)
        {
            started._timer.Change(Budgets.RequestBudget.NextSlice(deadline), Timeout.InfiniteTimeSpan);
        }

        return started;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            TimeSpan remaining = _deadline - _time.GetElapsedTime(_startTimestamp);
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(Budgets.RequestBudget.NextSlice(remaining), Timeout.InfiniteTimeSpan);
                return;
            }
        }

        _context.Abort();
    }
}
