using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One shard's recovery, in the only legal order: close the activation, exclude old execution, advance the generation,
/// install and verify the witness, seal evidence, reopen. Each step carries the SHA-256 hex of its sealed evidence.
/// A recovery that stops anywhere before <see cref="LineageRecoveryStep.Reopened"/> keeps the shard closed; it is
/// resumed, never restarted, and no step adopts an observed generation. The restore itself is not a step: it runs
/// after <see cref="LineageRecoveryStep.Excluded"/> and completes before
/// <see cref="LineageRecoveryStep.GenerationAdvanced"/>. A later restore needs a new recovery from closure, which
/// supersedes this one (see <see cref="IBackendLineageAuthority"/>).
/// </summary>
/// <remarks>
/// <para>
/// Immutable: each step returns the next recovery and leaves this one unchanged. The value only orders steps and
/// checks their shape; trust comes from <see cref="IBackendLineageAuthority"/>, which verifies each step's sealed
/// evidence and records it durably. A step takes effect only when the register records it: a value built here or by
/// <see cref="Restore"/> authorizes nothing, including reopening.
/// </para>
/// <para>
/// Two recoveries are equal when their id, <see cref="From"/>, step and every step evidence hash are equal. That is the
/// identity of a replay: the register replays an identical re-record of any step and returns its original receipt,
/// superseded recoveries included, and refuses any other request that reuses a recorded (shard, id, step). A replayed
/// receipt is history only and never restores authority.
/// </para>
/// </remarks>
public sealed class LineageRecovery : IEquatable<LineageRecovery>
{
    private LineageRecovery(Guid recoveryId, BackendLineage from, LineageRecoveryStep step, string[] stepEvidence)
    {
        RecoveryId = recoveryId;
        From = from;
        Step = step;
        StepEvidence = Array.AsReadOnly(stepEvidence);
        To = step >= LineageRecoveryStep.GenerationAdvanced ? new BackendLineage(from.Shard, from.LineageToken, from.Generation + 1) : null;
    }

    /// <summary>Gets the recovery's identifier, the same at every step.</summary>
    public Guid RecoveryId { get; }

    /// <summary>Gets the lineage the shard was on when the recovery began.</summary>
    public BackendLineage From { get; }

    /// <summary>
    /// Gets the lineage the generation advance targets, from <see cref="LineageRecoveryStep.GenerationAdvanced"/> on:
    /// always <see cref="From"/> with its generation plus one; otherwise <see langword="null"/>.
    /// </summary>
    public BackendLineage? To { get; }

    /// <summary>Gets the last step reached.</summary>
    public LineageRecoveryStep Step { get; }

    /// <summary>Gets one evidence hash per step reached, in step order.</summary>
    public IReadOnlyList<string> StepEvidence { get; }

    /// <summary>
    /// Builds the first step request, <see cref="LineageRecoveryStep.Closed"/>, for closing the shard's write
    /// activation. The register records it only through <see cref="IBackendLineageAuthority.CloseAsync"/>, with the
    /// single-use <see cref="LineageClosureAuthority"/> for this shard and recovery.
    /// </summary>
    /// <param name="recoveryId">
    /// The recovery's identifier, SQL's active recovery id, one the register has never recorded for the shard; a
    /// request with a recorded id is only an idempotent retry. One recovery may cover several shards.
    /// </param>
    /// <param name="from">
    /// The shard's current lineage; while a recovery being superseded is open, its <see cref="From"/> before the
    /// advance and its <see cref="To"/> from then on.
    /// </param>
    /// <param name="closureEvidenceHash">The SHA-256 hex of the closure evidence.</param>
    /// <returns>The recovery at <see cref="LineageRecoveryStep.Closed"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The id is empty or the hash is not 64 lowercase hex characters.</exception>
    public static LineageRecovery Close(Guid recoveryId, BackendLineage from, string closureEvidenceHash)
    {
        ArgumentNullException.ThrowIfNull(from);
        return new LineageRecovery(
            EvidenceGuard.Nonempty(recoveryId, nameof(recoveryId)),
            from,
            LineageRecoveryStep.Closed,
            [EvidenceGuard.Sha256Hex(closureEvidenceHash, nameof(closureEvidenceHash))]);
    }

    /// <summary>Builds the <see cref="LineageRecoveryStep.Excluded"/> step request.</summary>
    /// <param name="exclusionEvidenceHash">The SHA-256 hex of the exclusion evidence.</param>
    /// <returns>The recovery at <see cref="LineageRecoveryStep.Excluded"/>.</returns>
    /// <remarks>The evidence must show old execution is technically excluded (not a runbook step).</remarks>
    /// <exception cref="InvalidOperationException">The recovery is not at <see cref="LineageRecoveryStep.Closed"/>.</exception>
    /// <exception cref="ArgumentException">The hash is not 64 lowercase hex characters.</exception>
    public LineageRecovery Exclude(string exclusionEvidenceHash) =>
        Advance(LineageRecoveryStep.Excluded, exclusionEvidenceHash, nameof(exclusionEvidenceHash));

    /// <summary>
    /// Builds the <see cref="LineageRecoveryStep.GenerationAdvanced"/> step request, to <c>From.Generation + 1</c>; the
    /// caller cannot choose the generation.
    /// </summary>
    /// <param name="advanceEvidenceHash">The SHA-256 hex of the advance request's sealed evidence.</param>
    /// <returns>The recovery at <see cref="LineageRecoveryStep.GenerationAdvanced"/>, with <see cref="To"/> set.</returns>
    /// <remarks>
    /// This only builds the request. The register's durable <see cref="IBackendLineageAuthority.RecordAsync"/> of the
    /// returned step <em>is</em> the advance, and its result is the receipt. The register records it as a
    /// compare-and-set on <c>From.Generation</c>, so two concurrent recoveries never both advance from the same
    /// generation: the loser gets <see cref="InvalidOperationException"/>, or <see cref="PlacementUnavailableException"/>
    /// when the outcome is unknown.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The recovery is not at <see cref="LineageRecoveryStep.Excluded"/>.</exception>
    /// <exception cref="ArgumentException">The hash is not 64 lowercase hex characters.</exception>
    public LineageRecovery AdvanceGeneration(string advanceEvidenceHash) =>
        Advance(LineageRecoveryStep.GenerationAdvanced, advanceEvidenceHash, nameof(advanceEvidenceHash));

    /// <summary>
    /// Builds the <see cref="LineageRecoveryStep.WitnessVerified"/> step request, refusing a witness whose lineage is
    /// not <see cref="To"/>.
    /// </summary>
    /// <param name="witness">The observation of the shard's lineage marker.</param>
    /// <param name="observationHash">The SHA-256 hex of the observation evidence.</param>
    /// <returns>The recovery at <see cref="LineageRecoveryStep.WitnessVerified"/>.</returns>
    /// <remarks>
    /// Grants nothing: it is a lineage consistency check only. The register verifies the witness itself, including the
    /// exact registered marker, before <see cref="IBackendLineageAuthority.RecordAsync"/> records
    /// <see cref="LineageRecoveryStep.WitnessVerified"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="witness"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The recovery is not at <see cref="LineageRecoveryStep.GenerationAdvanced"/>, or the witness does not confirm
    /// <see cref="To"/>.
    /// </exception>
    /// <exception cref="ArgumentException">The hash is not 64 lowercase hex characters.</exception>
    public LineageRecovery VerifyWitness(LineageWitness witness, string observationHash)
    {
        ArgumentNullException.ThrowIfNull(witness);
        RequireAt(LineageRecoveryStep.GenerationAdvanced);
        return witness.Confirms(To!)
            ? Advance(LineageRecoveryStep.WitnessVerified, observationHash, nameof(observationHash))
            : throw new InvalidOperationException("The witness does not confirm the advanced lineage.");
    }

    /// <summary>
    /// Builds the <see cref="LineageRecoveryStep.Sealed"/> step request, carrying the seal over the recovery's evidence.
    /// </summary>
    /// <param name="evidenceSealHash">The SHA-256 hex of the evidence seal.</param>
    /// <returns>The recovery at <see cref="LineageRecoveryStep.Sealed"/>.</returns>
    /// <exception cref="InvalidOperationException">The recovery is not at <see cref="LineageRecoveryStep.WitnessVerified"/>.</exception>
    /// <exception cref="ArgumentException">The hash is not 64 lowercase hex characters.</exception>
    public LineageRecovery Seal(string evidenceSealHash) =>
        Advance(LineageRecoveryStep.Sealed, evidenceSealHash, nameof(evidenceSealHash));

    /// <summary>
    /// Builds the <see cref="LineageRecoveryStep.Reopened"/> step request only. The shard may reopen only on the
    /// register's durable record of <see cref="LineageRecoveryStep.Reopened"/>. A
    /// <see cref="IBackendLineageAuthority.RecordAsync"/> whose outcome is unknown doesn't count: the shard stays closed
    /// until the register confirms the record (issue #109).
    /// </summary>
    /// <param name="reopenEvidenceHash">The SHA-256 hex of the reopen evidence.</param>
    /// <returns>
    /// The recovery at <see cref="LineageRecoveryStep.Reopened"/>: a request for the register, which authorizes
    /// nothing. No <see cref="LineageRecovery"/> value, including one rebuilt by <see cref="Restore"/>, authorizes
    /// reopening.
    /// </returns>
    /// <exception cref="InvalidOperationException">The recovery is not at <see cref="LineageRecoveryStep.Sealed"/>.</exception>
    /// <exception cref="ArgumentException">The hash is not 64 lowercase hex characters.</exception>
    public LineageRecovery Reopen(string reopenEvidenceHash) =>
        Advance(LineageRecoveryStep.Reopened, reopenEvidenceHash, nameof(reopenEvidenceHash));

    /// <summary>Rebuilds a persisted recovery, checking consistency only; trust comes from the authority.</summary>
    /// <param name="recoveryId">The recovery's identifier.</param>
    /// <param name="from">The lineage the recovery began from.</param>
    /// <param name="step">The last step reached.</param>
    /// <param name="stepEvidence">One evidence hash per step reached, in step order.</param>
    /// <returns>The recovery at <paramref name="step"/>.</returns>
    /// <remarks>
    /// A restored recovery carries no trust, like any recovery value, whatever built it; all trust comes from the
    /// register's own check. The register checks every step against the recovery it has persisted itself, the step's
    /// sealed evidence and the authenticated witness, the same way however the value was built, so a recovery resumed
    /// with <see cref="Restore"/> after a restart gets the same check and can proceed.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is not a defined step.</exception>
    /// <exception cref="ArgumentException">
    /// The id is empty, the evidence count differs from the step, or a hash is not 64 lowercase hex characters.
    /// </exception>
    public static LineageRecovery Restore(Guid recoveryId, BackendLineage from, LineageRecoveryStep step, IReadOnlyList<string> stepEvidence)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(stepEvidence);
        if (!Enum.IsDefined(step))
        {
            throw new ArgumentOutOfRangeException(nameof(step), "Expected a defined recovery step.");
        }

        if (stepEvidence.Count != (int)step)
        {
            throw new ArgumentException("Expected one evidence hash per step reached.", nameof(stepEvidence));
        }

        return new LineageRecovery(
            EvidenceGuard.Nonempty(recoveryId, nameof(recoveryId)),
            from,
            step,
            [.. stepEvidence.Select(hash => EvidenceGuard.Sha256Hex(hash, nameof(stepEvidence)))]);
    }

    /// <summary>
    /// Returns whether <paramref name="other"/> is the same recovery request: the same id, <see cref="From"/>, step and
    /// step evidence, compared ordinally. Equality grants nothing.
    /// </summary>
    /// <param name="other">The recovery to compare with.</param>
    /// <returns><see langword="true"/> when the two are identical requests.</returns>
    public bool Equals(LineageRecovery? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (RecoveryId == other.RecoveryId && From == other.From && Step == other.Step && StepEvidence.SequenceEqual(other.StepEvidence, StringComparer.Ordinal)));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as LineageRecovery);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(RecoveryId, From, Step, StepEvidence[^1]);

    private LineageRecovery Advance(LineageRecoveryStep next, string evidenceHash, string name)
    {
        RequireAt(next - 1);
        return new LineageRecovery(RecoveryId, From, next, [.. StepEvidence, EvidenceGuard.Sha256Hex(evidenceHash, name)]);
    }

    private void RequireAt(LineageRecoveryStep predecessor)
    {
        if (Step != predecessor)
        {
            throw new InvalidOperationException($"A recovery at {Step} cannot take the step after {predecessor}.");
        }
    }
}
