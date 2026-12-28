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
/// <param name="Record">What the latest check knows of the revocation record.</param>
internal sealed record KeyRingState(
    DateTimeOffset? LoadedUntil,
    string? Behind,
    KeyRingOutcome Outcome,
    string? Problem,
    IReadOnlyList<string> Warnings,
    RevocationRecordState Record)
{
    /// <summary>Gets the state before the first cycle.</summary>
    public static KeyRingState Initial { get; } = new(null, null, KeyRingOutcome.NotChecked, null, [], RevocationRecordState.NotConfigured);
}

/// <summary>How the latest check found the revocation record (design §7.4.1, #134).</summary>
internal enum RevocationRecordStatus
{
    /// <summary>The shared ring has no <c>RevocationsPath</c>: a restored ring backup can reinstate a revoked key.</summary>
    NotConfigured,

    /// <summary>The marker and every entry were read.</summary>
    Read,

    /// <summary>The marker is missing, or the directory or an entry can't be read or is refused by the permission rules.</summary>
    Unavailable,

    /// <summary>
    /// A file that looks like an entry has a name that can't be read as one, an entry revokes every key created before a
    /// date beyond the clock's skew window, or the record is placed inside the ring: no key is honoured. An entry whose
    /// content is damaged is not this; it is honoured from its name and reported through <see cref="RevocationRecordState.Damaged"/>.
    /// </summary>
    Invalid,
}

/// <summary>What the key ring cycle knows of the revocation record.</summary>
/// <param name="Status">How the latest check found the record.</param>
/// <param name="ReconciledSinceStart">
/// Whether a check since this process started has read the record and the ring and published their union to the gate.
/// Until then the replica can't know which keys a restored ring has reinstated, so a record it can't read closes the gate.
/// </param>
/// <param name="Problem">Why the record is unavailable or invalid; names settings, never paths.</param>
internal sealed record RevocationRecordState(RevocationRecordStatus Status, bool ReconciledSinceStart, string? Problem)
{
    /// <summary>Gets the state of a shared ring without a revocation record.</summary>
    public static RevocationRecordState NotConfigured { get; } = new(RevocationRecordStatus.NotConfigured, false, null);

    /// <summary>
    /// Gets what is damaged in the record's entries, each honoured from its name, or <see langword="null"/>. It changes
    /// nothing about what is refused; it needs an operator.
    /// </summary>
    public string? Damaged { get; init; }

    /// <summary>Gets a value indicating whether the record keeps the gate closed: invalid, or not yet reconciled since start.</summary>
    public bool ClosesGate => Status == RevocationRecordStatus.Invalid
        || (Status != RevocationRecordStatus.NotConfigured && !ReconciledSinceStart);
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

    /// <summary>The readiness description of a shared ring without a revocation record.</summary>
    public const string RecordNotConfiguredMessage =
        $"No revocation record: set {ContinuationKeyRingSettings.SectionName}:RevocationsPath, or a ring restored from a backup reinstates every key revoked since.";

    /// <summary>The readiness description before the revocation record has been reconciled since start.</summary>
    public const string RecordNotReconciledMessage =
        $"The revocation record ({ContinuationKeyRingSettings.SectionName}:RevocationsPath) hasn't been reconciled with the continuation key ring since this replica started: no check has yet read both.";

    /// <summary>Decides readiness at <paramref name="now"/>, and the gate's deadline, from what the cycle knows.</summary>
    /// <param name="state">What the cycle knows.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The readiness result, and when the gate stops protecting and redeeming links (<see langword="null"/>: closed).</returns>
    public static (HealthCheckResult Readiness, DateTimeOffset? GateUntil) Decide(KeyRingState state, DateTimeOffset now)
    {
        DateTimeOffset? gateUntil = state.Outcome is KeyRingOutcome.NoUsableKey or KeyRingOutcome.Exposed || state.Record.ClosesGate
            ? null
            : state.LoadedUntil;
        HealthCheckResult readiness = state switch
        {
            // A restored ring may have reinstated a revoked key: while the record holds an entry that can't be trusted, or
            // can't be read before it has been reconciled since start, no key is honoured. A check that stopped there is
            // still a check, so this comes first.
            { Record: { ClosesGate: true, Status: RevocationRecordStatus.Invalid or RevocationRecordStatus.Unavailable } } =>
                HealthCheckResult.Unhealthy(state.Record.Problem ?? RecordNotReconciledMessage),
            { Outcome: KeyRingOutcome.NotChecked } => HealthCheckResult.Unhealthy("The continuation key ring hasn't been checked yet."),
            { Outcome: KeyRingOutcome.Exposed } => HealthCheckResult.Unhealthy(ExposedMessage),
            { Outcome: KeyRingOutcome.NoUsableKey } => HealthCheckResult.Unhealthy(state.Problem ?? "The continuation key ring has no usable key."),
            _ when !(gateUntil > now) => HealthCheckResult.Unhealthy(state.Outcome switch
            {
                KeyRingOutcome.NotProvisioned => ContinuationKeyRingRepository.NotProvisioned,
                KeyRingOutcome.Checked when state.Record.ClosesGate => RecordNotReconciledMessage,
                KeyRingOutcome.Failed when gateUntil is null => state.Problem ?? "The continuation key ring can't be read or used.",
                _ => "The loaded continuation key has expired and the ring hasn't been read since.",
            }),

            // Known to lag: peers issue links it can't redeem. Only a probe that shows it has caught up clears this; an
            // outage doesn't.
            { Behind: { } behind } => HealthCheckResult.Unhealthy(behind),

            // Ready. Every condition that needs an operator is named, so one never hides another.
            _ when DegradedReasons(state) is { Count: > 0 } reasons => HealthCheckResult.Degraded(string.Join(" ", reasons)),
            _ => HealthCheckResult.Healthy(),
        };

        // A not-ready replica names the conditions that need an operator too (a revocation waiting to be recorded, say), so
        // one never hides behind another. They never change the status.
        if (readiness.Status == HealthStatus.Unhealthy && state.Warnings.Count > 0)
        {
            readiness = HealthCheckResult.Unhealthy(string.Join(" ", [readiness.Description, .. state.Warnings]));
        }

        return (readiness, gateUntil);
    }

    private static List<string> DegradedReasons(KeyRingState state)
    {
        var reasons = new List<string>();
        switch (state.Outcome)
        {
            case KeyRingOutcome.NotProvisioned:
                reasons.Add($"{ContinuationKeyRingRepository.NotProvisioned} Serving with the keys already loaded.");
                break;
            case KeyRingOutcome.Failed:
                reasons.Add("The continuation key ring can't be read; serving with the keys already loaded.");
                break;
        }

        switch (state.Record.Status)
        {
            case RevocationRecordStatus.Unavailable:
                reasons.Add($"{state.Record.Problem ?? "The revocation record can't be read."} Refusing the revocations already known; new revocations in the ring still apply.");
                break;
            case RevocationRecordStatus.NotConfigured:
                reasons.Add(RecordNotConfiguredMessage);
                break;
        }

        if (state.Record.Damaged is { } damaged)
        {
            reasons.Add(damaged);
        }

        reasons.AddRange(state.Warnings);
        return reasons;
    }
}
