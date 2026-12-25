namespace Ignixa.Federation.Core.Evidence;

/// <summary>Evidence available after authoritative post-lock reads, never a guess from a client error.</summary>
public enum SqlAttempt
{
    /// <summary>Includes stale snapshots, timeouts, failover and an unfinished transaction.</summary>
    Uncertain,
    /// <summary>Canonical SQL membership and manifest receipt verified.</summary>
    Committed,
    /// <summary>Absent on the intact primary after transaction end under all affected locks.</summary>
    ProvenAbsent,
    /// <summary>No surviving committed SQL after a lossy restore; not proof of rollback.</summary>
    MissingAfterRestore,
}

/// <summary>Result of checking the exact seal against its manifest, members and any surviving committed mapping.</summary>
public enum SealStatus
{
    /// <summary>Verification could not complete.</summary>
    Unavailable,
    /// <summary>Present but inconsistent.</summary>
    Invalid,
    /// <summary>Definitively absent in the primary inventory.</summary>
    Absent,
    /// <summary>Complete and valid, including original activation lineage.</summary>
    Verified,
}

/// <summary>Disposition of a physical attempt. None grants permission to send.</summary>
public enum AttemptOutcome
{
    /// <summary>Block conflicts; do not guess.</summary>
    Uncertain,
    /// <summary>Recover the whole unit and finish pending bookkeeping.</summary>
    CommittedSealed,
    /// <summary>Complete the original seal before publication.</summary>
    CommittedPending,
    /// <summary>Leave immutable noncanonical evidence; a fresh attempt may reuse logical positions.</summary>
    ProvenRolledBack,
    /// <summary>Audit an exclusion from a lossy cut, never a rollback.</summary>
    ExcludedAfterFence,
}

/// <summary>Verified conditions for excluding one lost unsealed attempt, not a substitute for obtaining proof.</summary>
public sealed record RecoveryCut(
    bool IrreversiblyFencedAndDrained,
    bool InventoryFinal,
    bool ObligationsSettled,
    bool NoSealedDependent,
    bool NoRequiredGap)
{
    /// <summary>Gets whether the old SQL, writers and dispatchers are fenced and all accepted work drained.</summary>
    public bool IrreversiblyFencedAndDrained { get; } = IrreversiblyFencedAndDrained;

    /// <summary>Gets whether the complete final inventory includes late seals and repairs.</summary>
    public bool InventoryFinal { get; } = InventoryFinal;

    /// <summary>Gets whether all surviving committed obligations have their original seals.</summary>
    public bool ObligationsSettled { get; } = ObligationsSettled;

    /// <summary>Gets whether no sealed unit relies on this attempt.</summary>
    public bool NoSealedDependent { get; } = NoSealedDependent;

    /// <summary>Gets whether exclusion leaves the entire required prefix accounted for.</summary>
    public bool NoRequiredGap { get; } = NoRequiredGap;
}

/// <summary>Pure decision after settlement or incarnation recovery has collected authoritative evidence.</summary>
public static class AttemptSettlement
{
    /// <summary>
    /// Requires the verified durable manifest for this attempt. Pass null if it could not be verified.
    /// Only the provider can establish post-lock SQL observations; no cut justifies ordinary rollback.
    /// </summary>
    public static AttemptOutcome Classify(
        Guid attemptId, EvidenceManifest? manifest, SqlAttempt sql, SealStatus seal, RecoveryCut? cut = null)
    {
        if (manifest is null || manifest.AttemptId != attemptId)
        {
            return AttemptOutcome.Uncertain;
        }

        return (sql, seal) switch
        {
            (SqlAttempt.Committed or SqlAttempt.MissingAfterRestore, SealStatus.Verified) => AttemptOutcome.CommittedSealed,
            (SqlAttempt.Committed, SealStatus.Absent) => AttemptOutcome.CommittedPending,
            (SqlAttempt.ProvenAbsent, SealStatus.Absent) => AttemptOutcome.ProvenRolledBack,
            (SqlAttempt.MissingAfterRestore, SealStatus.Absent) when cut is
            {
                IrreversiblyFencedAndDrained: true,
                InventoryFinal: true,
                ObligationsSettled: true,
                NoSealedDependent: true,
                NoRequiredGap: true,
            } => AttemptOutcome.ExcludedAfterFence,
            _ => AttemptOutcome.Uncertain,
        };
    }
}
