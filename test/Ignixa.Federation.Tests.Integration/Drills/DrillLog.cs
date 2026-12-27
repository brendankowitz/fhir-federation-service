using System.Diagnostics;
using System.Globalization;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>The four phases every drill reports, in the order an operator meets them.</summary>
internal enum DrillPhase
{
    /// <summary>The failure is injected and the alert's series or the readiness check shows it.</summary>
    Detect,

    /// <summary>What callers observe while the failure lasts.</summary>
    Impact,

    /// <summary>The operator's fix, up to the first request that works again.</summary>
    Recover,

    /// <summary>The checks that the service is whole again.</summary>
    Verify,
}

/// <summary>
/// A drill's timed log, written to the test output: each phase's elapsed milliseconds, named measurements and notes, all
/// labelled with where they were measured. The times are evidence for the runbook, not production recovery times.
/// </summary>
internal sealed class DrillLog
{
    /// <summary>Where every drill runs; every logged time carries it.</summary>
    public const string Setting = "in-process replicas, one machine";

    private readonly string _name;

    public DrillLog(string drill, string scenario)
    {
        _name = $"{drill}/{scenario}";
        Write($"[{_name}] ({Setting})");
    }

    /// <summary>Starts a phase; disposing it logs its elapsed time, also when the phase fails.</summary>
    public PhaseTimer Phase(DrillPhase phase, string what) => new(this, phase, what);

    /// <summary>Logs a phase whose time was accumulated piecewise, such as retries interleaved with the failures they answer.</summary>
    public void Phase(DrillPhase phase, TimeSpan elapsed, string what) =>
        Write($"[{_name}] phase {Name(phase)}: {elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms - {what}");

    /// <summary>Logs a named duration, such as a recovery time.</summary>
    public void Measure(string name, TimeSpan elapsed) =>
        Write($"[{_name}] measure {name}: {elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms ({Setting})");

    /// <summary>Logs a duration that passed on the host's simulated clock rather than in real time.</summary>
    public void MeasureSimulated(string name, TimeSpan elapsed) =>
        Write($"[{_name}] measure {name}: {elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)} s of simulated host time ({Setting})");

    public void Note(string text) => Write($"[{_name}] note: {text}");

    private static void Write(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static string Name(DrillPhase phase) => phase switch
    {
        DrillPhase.Detect => "detect",
        DrillPhase.Impact => "impact",
        DrillPhase.Recover => "recover",
        _ => "verify",
    };

    /// <summary>One running phase.</summary>
    internal sealed class PhaseTimer(DrillLog log, DrillPhase phase, string what) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();

        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

        public void Dispose() => log.Phase(phase, Elapsed, what);
    }
}
