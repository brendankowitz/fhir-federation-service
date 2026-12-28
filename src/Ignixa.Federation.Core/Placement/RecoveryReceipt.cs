namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The register's receipt for one recorded recovery step: the recovery at that step and the position of the log entry
/// that recorded it.
/// </summary>
/// <remarks>
/// <para>
/// A receipt never changes once recorded, and its identity is exactly this pair: an identical re-record of the step,
/// superseded recoveries included, returns an equal receipt. Standing that can change later, such as supersession, is
/// not part of it; <see cref="RecordedRecovery"/> reports that at the time of a read.
/// </para>
/// <para>
/// A receipt is history, never permission, and a caller relies on one only after sealing it. Constructing one proves
/// nothing; only <see cref="IBackendLineageAuthority"/> returns authoritative receipts.
/// </para>
/// </remarks>
public sealed record RecoveryReceipt
{
    /// <summary>Creates a recovery-receipt value.</summary>
    /// <param name="recovery">The recovery at the recorded step.</param>
    /// <param name="position">The position of the log entry that recorded that step.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The position's sequence does not follow establishment, all prior generation advances, the recovery's earlier steps, its restore
    /// binding (from <see cref="LineageRecoveryStep.GenerationAdvanced"/>) and its marker registration (from
    /// <see cref="LineageRecoveryStep.WitnessVerified"/>).
    /// </exception>
    public RecoveryReceipt(LineageRecovery recovery, RegisterPosition position)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(position);
        if (!position.HasRoomFor(recovery.From.Generation, FirstGenerationMinimum(recovery.Step)))
        {
            throw new ArgumentException("The position leaves too few entries for this step's prerequisites.", nameof(position));
        }

        Recovery = recovery;
        Position = position;
    }

    /// <summary>Gets the recovery at the recorded step.</summary>
    public LineageRecovery Recovery { get; }

    /// <summary>Gets the position of the log entry that recorded <see cref="Recovery"/>'s step.</summary>
    public RegisterPosition Position { get; }

    private static long FirstGenerationMinimum(LineageRecoveryStep step) => step switch
    {
        LineageRecoveryStep.Closed => 2,
        LineageRecoveryStep.Excluded => 3,
        LineageRecoveryStep.GenerationAdvanced => 5,
        LineageRecoveryStep.WitnessVerified => 7,
        LineageRecoveryStep.Sealed => 8,
        LineageRecoveryStep.Reopened => 9,
        _ => throw new ArgumentOutOfRangeException(nameof(step)),
    };
}
