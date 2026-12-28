namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A recovery as the register recorded it: the recovery at one recorded step, the position of the log entry that
/// recorded that step, and the recovery's standing in the shard's history when it was read.
/// </summary>
/// <remarks>
/// <para>
/// This is the step's receipt. <see cref="Recovery"/> and <see cref="Position"/> never change once recorded: an
/// identical re-record of the step, superseded recoveries included, returns them unchanged. <see cref="SupersededBy"/>
/// and <see cref="IsLatest"/> report the recovery's standing at the time of the read, so a replayed receipt shows a
/// later supersession.
/// </para>
/// <para>
/// A receipt is history, never permission: a superseded recovery, or one that is no longer the latest, authorizes
/// nothing, and a caller relies on a receipt only after sealing it. Constructing one proves nothing; only
/// <see cref="IBackendLineageAuthority"/> returns authoritative receipts.
/// </para>
/// </remarks>
public sealed record RecordedRecovery
{
    /// <summary>Creates a recorded-recovery value.</summary>
    /// <param name="recovery">The recovery at the recorded step.</param>
    /// <param name="position">The position of the log entry that recorded that step.</param>
    /// <param name="supersededBy">The recovery that superseded this one, or <see langword="null"/>.</param>
    /// <param name="isLatest">Whether this is the shard's latest recovery.</param>
    /// <exception cref="ArgumentNullException"><paramref name="recovery"/> or <paramref name="position"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="supersededBy"/> is empty or this recovery's own id; a superseded recovery is the latest or is at
    /// <see cref="LineageRecoveryStep.Reopened"/>, which no recovery can supersede; or the position's sequence does not
    /// follow the shard's establishment and the recovery's earlier steps.
    /// </exception>
    public RecordedRecovery(LineageRecovery recovery, RegisterPosition position, Guid? supersededBy, bool isLatest)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(position);
        if (position.Sequence <= (long)recovery.Step)
        {
            throw new ArgumentException("A step's entry follows the establishment and the recovery's earlier steps.", nameof(position));
        }

        if (supersededBy is { } successor)
        {
            if (successor == Guid.Empty || successor == recovery.RecoveryId)
            {
                throw new ArgumentException("A recovery is superseded by another, nonempty recovery id.", nameof(supersededBy));
            }

            if (isLatest || recovery.Step == LineageRecoveryStep.Reopened)
            {
                throw new ArgumentException("A superseded recovery is neither the latest nor reopened.", nameof(supersededBy));
            }
        }

        Recovery = recovery;
        Position = position;
        SupersededBy = supersededBy;
        IsLatest = isLatest;
    }

    /// <summary>Gets the recovery at the recorded step.</summary>
    public LineageRecovery Recovery { get; }

    /// <summary>Gets the position of the log entry that recorded <see cref="Recovery"/>'s step.</summary>
    public RegisterPosition Position { get; }

    /// <summary>
    /// Gets the id of the recovery whose <see cref="LineageRecoveryStep.Closed"/> superseded this one, or
    /// <see langword="null"/> when none did. The register refuses every later step of a superseded recovery.
    /// </summary>
    public Guid? SupersededBy { get; }

    /// <summary>Gets a value indicating whether this is the shard's latest recovery.</summary>
    public bool IsLatest { get; }
}
