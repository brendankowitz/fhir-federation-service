using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Ignixa.Federation.Core.Diagnostics;

namespace Ignixa.Federation.Shards.UnitTests.Http;

/// <summary>
/// Records the federation meter's measurements made inside <see cref="Observe{T}"/>'s asynchronous flow only, so tests that
/// run in parallel against the same shard alias do not see each other's calls.
/// </summary>
internal sealed class FlowMetrics : IDisposable
{
    private readonly AsyncLocal<bool> _observing = new();
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(string Instrument, KeyValuePair<string, object?>[] Tags)> _seen = new();

    public FlowMetrics()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FederationTelemetry.Name)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((i, _, t, _) => Add(i, t));
        _listener.SetMeasurementEventCallback<double>((i, _, t, _) => Add(i, t));
        _listener.Start();
    }

    /// <summary>Runs <paramref name="call"/> with its measurements recorded.</summary>
    public async Task<T> Observe<T>(Func<Task<T>> call)
    {
        _observing.Value = true;
        try
        {
            return await call();
        }
        finally
        {
            _observing.Value = false;
        }
    }

    public int Count(string instrument, params (string Key, object Value)[] tags) =>
        _seen.Count(m => m.Instrument == instrument && tags.All(tag => m.Tags.Any(t => t.Key == tag.Key && Equals(t.Value, tag.Value))));

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (_observing.Value)
        {
            _seen.Enqueue((instrument.Name, tags.ToArray()));
        }
    }
}
