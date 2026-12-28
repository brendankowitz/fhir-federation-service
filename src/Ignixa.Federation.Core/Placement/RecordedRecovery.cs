namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A recovery as a register read found it: the receipt of its latest recorded step and its standing in the shard's
/// history at the time of the read.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Receipt"/> never changes once recorded. <see cref="SupersededBy"/> and <see cref="IsLatest"/> are
/// read-time standing: a later read can show a supersession that an earlier one did not, while the receipt stays
/// equal. Compare receipts, not reads, to recognize a replay.
/// </para>
/// <para>
/// Standing is history, never permission: a superseded recovery, or one that is no longer the latest, authorizes
/// nothing. Constructing one proves nothing; only <see cref="IBackendLineageAuthority"/> returns authoritative reads.
/// </para>
/// </remarks>
public sealed record RecordedRecovery
{
    /// <summary>Creates a recorded-recovery value.</summary>
    /// <param name="receipt">The receipt of the recovery's latest recorded step.</param>
    /// <param name="supersededBy">The recovery that superseded this one, or <see langword="null"/>.</param>
    /// <param name="isLatest">Whether this is the shard's latest recovery.</param>
    /// <exception cref="ArgumentNullException"><paramref name="receipt"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="supersededBy"/> is empty or this recovery's own id; a superseded recovery is the latest or is
    /// at <see cref="LineageRecoveryStep.Reopened"/>, which no recovery can supersede; or a recovery that is not the
    /// latest was neither reopened nor superseded.
    /// </exception>
    public RecordedRecovery(RecoveryReceipt receipt, Guid? supersededBy, bool isLatest)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (supersededBy is { } successor)
        {
            if (successor == Guid.Empty || successor == receipt.Recovery.RecoveryId)
            {
                throw new ArgumentException("A recovery is superseded by another, nonempty recovery id.", nameof(supersededBy));
            }

            if (isLatest || receipt.Recovery.Step == LineageRecoveryStep.Reopened)
            {
                throw new ArgumentException("A superseded recovery is neither the latest nor reopened.", nameof(supersededBy));
            }
        }
        else if (!isLatest && receipt.Recovery.Step != LineageRecoveryStep.Reopened)
        {
            throw new ArgumentException("A recovery that is not the latest was reopened or superseded.", nameof(isLatest));
        }

        Receipt = receipt;
        SupersededBy = supersededBy;
        IsLatest = isLatest;
    }

    /// <summary>Gets the receipt of the recovery's latest recorded step.</summary>
    public RecoveryReceipt Receipt { get; }

    /// <summary>
    /// Gets the id of the recovery whose <see cref="LineageRecoveryStep.Closed"/> superseded this one, as of the read, or
    /// <see langword="null"/> when none had. The register refuses every later step of a superseded recovery.
    /// </summary>
    public Guid? SupersededBy { get; }

    /// <summary>Gets a value indicating whether this was the shard's latest recovery as of the read.</summary>
    public bool IsLatest { get; }
}
