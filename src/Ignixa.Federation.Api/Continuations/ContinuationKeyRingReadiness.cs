using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>How the shared key ring's latest cycle ended (design §7.4.1).</summary>
internal enum KeyRingOutcome
{
    /// <summary>No cycle has finished yet.</summary>
    NotChecked,

    /// <summary>The ring was read and the serving provider probed.</summary>
    Checked,

    /// <summary>The ring's marker is missing, so nothing was read: an outage.</summary>
    NotProvisioned,

    /// <summary>The cycle failed, for example on the share: an outage.</summary>
    Failed,

    /// <summary>The ring, or the key the provider serves, has no usable key.</summary>
    NoUsableKey,

    /// <summary>A key file was found readable by others.</summary>
    Exposed,
}

/// <summary>
/// What the shared key ring cycle knows. Only facts a cycle established change it: a failed or unprovisioned cycle keeps
/// the loaded key and any known lag as they were.
/// </summary>
/// <param name="LoadedUntil">When the key a probe last showed the serving provider holds stops being usable, or <see langword="null"/> when none is known.</param>
/// <param name="Behind">Why this replica is known to lag the current key, which peers already issue links under, until a probe shows it has caught up; <see langword="null"/> when it isn't.</param>
/// <param name="Outcome">How the latest cycle ended.</param>
/// <param name="Problem">Detail for <see cref="KeyRingOutcome.NoUsableKey"/>.</param>
/// <param name="Warnings">Conditions that leave the replica ready but need an operator: a read-only ring, a successor waiting on the lock, an expiring certificate.</param>
internal sealed record KeyRingState(
    DateTimeOffset? LoadedUntil,
    string? Behind,
    KeyRingOutcome Outcome,
    string? Problem,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Gets the state before the first cycle.</summary>
    public static KeyRingState Initial { get; } = new(null, null, KeyRingOutcome.NotChecked, null, []);
}

/// <summary>
/// The one decision of the shared key ring's readiness and of the gate's deadline (design §7.4.1), so the two can't
/// disagree and no path decides either on its own. Ready means this replica can redeem every link its peers issue.
/// </summary>
internal static class ContinuationKeyRingReadiness
{
    /// <summary>The readiness description while a key file is readable by others.</summary>
    public const string ExposedMessage =
        "A continuation key file is a symbolic link, or a plaintext key is readable by other users; keep real key files in the ring directory and restrict them to the gateway's user.";

    /// <summary>Decides readiness at <paramref name="now"/>, and the gate's deadline, from what the cycle knows.</summary>
    /// <param name="state">What the cycle knows.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The readiness result, and when the gate stops protecting and redeeming links (<see langword="null"/>: closed).</returns>
    public static (HealthCheckResult Readiness, DateTimeOffset? GateUntil) Decide(KeyRingState state, DateTimeOffset now)
    {
        DateTimeOffset? gateUntil = state.Outcome is KeyRingOutcome.NoUsableKey or KeyRingOutcome.Exposed ? null : state.LoadedUntil;
        HealthCheckResult readiness = state switch
        {
            { Outcome: KeyRingOutcome.NotChecked } => HealthCheckResult.Unhealthy("The continuation key ring hasn't been checked yet."),
            { Outcome: KeyRingOutcome.Exposed } => HealthCheckResult.Unhealthy(ExposedMessage),
            { Outcome: KeyRingOutcome.NoUsableKey } => HealthCheckResult.Unhealthy(state.Problem ?? "The continuation key ring has no usable key."),
            _ when !(gateUntil > now) => HealthCheckResult.Unhealthy(state.Outcome switch
            {
                KeyRingOutcome.NotProvisioned => ContinuationKeyRingRepository.NotProvisioned,
                KeyRingOutcome.Failed when gateUntil is null => "The continuation key ring can't be read or used.",
                _ => "The loaded continuation key has expired and the ring hasn't been read since.",
            }),

            // Known to lag: peers issue links it can't redeem. Only a probe that shows it has caught up clears this; an
            // outage doesn't.
            { Behind: { } behind } => HealthCheckResult.Unhealthy(behind),
            { Outcome: KeyRingOutcome.NotProvisioned } => HealthCheckResult.Degraded($"{ContinuationKeyRingRepository.NotProvisioned} Serving with the keys already loaded."),
            { Outcome: KeyRingOutcome.Failed } => HealthCheckResult.Degraded("The continuation key ring can't be read; serving with the keys already loaded."),
            { Warnings: [var warning, ..] } => HealthCheckResult.Degraded(warning),
            _ => HealthCheckResult.Healthy(),
        };
        return (readiness, gateUntil);
    }
}
