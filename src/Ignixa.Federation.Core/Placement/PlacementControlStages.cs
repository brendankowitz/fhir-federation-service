using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The control stages a unit takes before its mutation locks K: membership stage M and, per shard, the
/// dispatch-epoch stage E. Built only by the factories, never empty, with <see cref="Epochs"/> in canonical shard order.
/// </summary>
/// <remarks>
/// <para>
/// Acquisition order is F → M → E → K → C: shared activation fence F, then M, then each E in <see cref="Epochs"/>
/// order (ordinal on <see cref="ShardAlias.Value"/>), then K (<see cref="PlacementLockSet"/>), then counter C. M and E
/// are control stages, not mutation locks: they are never part of K, never persisted in a manifest's affected keys and
/// never held while awaiting egress acknowledgement, drain, shard I/O or any other process. The only I/O under them is
/// the unit's own bounded SQL and Blob evidence work (freeze, append, commit and seal steps 1–4), which aborts the
/// transaction on timeout, as under K. The one exception is a dispatch authorization unit's single bounded,
/// authorization-only read of the shard's current lineage from the external lineage register
/// (<see cref="IBackendLineageAuthority.CurrentAsync"/>, or <see cref="IBackendLineageAuthority.FindRecoveryAsync"/>
/// while a recovery is open), taken inside the unit after its stages; if that read times out, the unit's transaction
/// aborts and the unit rolls back. A lineage read taken before the stages, or outside the unit, is not acceptable,
/// because a recovery can advance between that read and the commit. Even under the stages the exclusion is unproven:
/// nothing yet ties lineage recovery's closure to exclusive E or exclusive F, so authorization's exclusion of an
/// advance is also open (issue #139). Holder completion and resolution do not share this exception; how their units
/// read current lineage is part of issue #139.
/// </para>
/// <para>
/// The factories fix the modes. Dispatch authorization takes shared M and shared E on the target shard. A membership
/// join or removal takes exclusive M and shared E on each shard the member uses. Fence initiation, and the reopen of
/// one fenced shard, take exclusive M and exclusive E on each affected shard. A shard set given to a factory must be
/// nonempty; duplicate shards are collapsed into one stage. <see cref="Union"/> keeps the stronger mode of each stage.
/// </para>
/// <para>
/// A unit holds its stages only for its own transaction, but a control change is sealed later in a fresh unit. So a
/// unit that changes control state persists its pending-seal membership under control keys (classes 5 and 6, never
/// mutation locks) in the same transaction, and a unit that relies on control state reads that membership latest
/// committed only after its stages are held, settling any unsealed control attempt instead of refusing.
/// </para>
/// <para>Instances are immutable and safe to share across threads. Shard aliases are log labels, not secrets.</para>
/// </remarks>
public sealed class PlacementControlStages : IEquatable<PlacementControlStages>
{
    private readonly PlacementEpochStage[] _epochs;

    private PlacementControlStages(PlacementStageMode membership, PlacementEpochStage[] canonicalEpochs)
    {
        Membership = membership;
        _epochs = canonicalEpochs;
        Epochs = Array.AsReadOnly(canonicalEpochs);
    }

    /// <summary>Gets how membership stage M is held; never <see cref="PlacementStageMode.None"/>.</summary>
    public PlacementStageMode Membership { get; }

    /// <summary>Gets the dispatch-epoch stages, one per shard, in canonical shard order; never empty.</summary>
    public IReadOnlyList<PlacementEpochStage> Epochs { get; }

    /// <summary>The stages that authorize a dispatch to <paramref name="shard"/>: shared M and shared E on it.</summary>
    /// <remarks>
    /// Under these stages, authorization reads pending-seal membership latest committed under the issuer's membership
    /// control key and the shard's dispatch-epoch control key, settles an unsealed control attempt there through
    /// <see cref="PlacementSettlementRequiredException"/>, and records the sealed control attempts it relied on.
    /// </remarks>
    /// <param name="shard">The dispatch's target shard.</param>
    /// <returns>The stages.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> is <see langword="null"/>.</exception>
    public static PlacementControlStages ForAuthorization(ShardAlias shard)
    {
        ArgumentNullException.ThrowIfNull(shard);
        return new(PlacementStageMode.Shared, [new PlacementEpochStage(shard, PlacementStageMode.Shared)]);
    }

    /// <summary>
    /// The stages that join or remove an egress member: exclusive M and shared E on each shard the member uses.
    /// </summary>
    /// <remarks>
    /// The unit persists its pending-seal membership under the member's membership control key in the same transaction
    /// as the join or removal.
    /// </remarks>
    /// <param name="memberShards">The shards the member uses; duplicates are collapsed.</param>
    /// <returns>The stages.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="memberShards"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="memberShards"/> is empty or holds a <see langword="null"/> shard.</exception>
    public static PlacementControlStages ForMembershipChange(IEnumerable<ShardAlias> memberShards) =>
        Over(PlacementStageMode.Exclusive, memberShards, PlacementStageMode.Shared, nameof(memberShards));

    /// <summary>
    /// The stages that initiate a dispatch fence, or reopen a fenced shard: exclusive M and exclusive E on each
    /// affected shard.
    /// </summary>
    /// <remarks>
    /// The unit persists its pending-seal membership under each affected shard's dispatch-epoch control key in the same
    /// transaction as the closure or reopen. A reopen runs in its own unit over the one shard it reopens.
    /// </remarks>
    /// <param name="affectedShards">
    /// The shards the fence closes, or the shard it reopens; duplicates are collapsed.
    /// </param>
    /// <returns>The stages.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="affectedShards"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="affectedShards"/> is empty or holds a <see langword="null"/> shard.</exception>
    public static PlacementControlStages ForFenceInitiation(IEnumerable<ShardAlias> affectedShards) =>
        Over(PlacementStageMode.Exclusive, affectedShards, PlacementStageMode.Exclusive, nameof(affectedShards));

    /// <summary>
    /// Returns the union of this and <paramref name="other"/>: every stage either holds, each in the stronger of its
    /// two modes, in canonical shard order.
    /// </summary>
    /// <param name="other">The stages to add.</param>
    /// <returns>The union.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    public PlacementControlStages Union(PlacementControlStages other)
    {
        ArgumentNullException.ThrowIfNull(other);
        PlacementEpochStage[] epochs =
        [
            .. _epochs.Concat(other._epochs)
                .GroupBy(e => e.Shard)
                .Select(g => new PlacementEpochStage(g.Key, g.Max(e => e.Mode)))
                .OrderBy(e => e.Shard.Value, StringComparer.Ordinal),
        ];
        return new(Membership >= other.Membership ? Membership : other.Membership, epochs);
    }

    /// <summary>
    /// Returns the union of two optional stage sets, where <see langword="null"/> means no stage: the other operand
    /// when one is <see langword="null"/>, <see langword="null"/> when both are, otherwise
    /// <paramref name="left"/>.<see cref="Union"/>(<paramref name="right"/>).
    /// </summary>
    /// <param name="left">One set, or <see langword="null"/>.</param>
    /// <param name="right">The other set, or <see langword="null"/>.</param>
    /// <returns>The union, or <see langword="null"/> when neither has a stage.</returns>
    public static PlacementControlStages? Combine(PlacementControlStages? left, PlacementControlStages? right) =>
        left is null ? right : right is null ? left : left.Union(right);

    /// <inheritdoc/>
    public bool Equals(PlacementControlStages? other) =>
        other is not null &&
        (ReferenceEquals(this, other) || (Membership == other.Membership && _epochs.AsSpan().SequenceEqual(other._epochs)));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlacementControlStages);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Membership);
        foreach (PlacementEpochStage epoch in _epochs)
        {
            hash.Add(epoch);
        }

        return hash.ToHashCode();
    }

    /// <summary>Returns a description listing the membership mode and each shard's epoch mode.</summary>
    /// <returns>The description.</returns>
    public override string ToString() =>
        $"PlacementControlStages {{ Membership = {Membership}, Epochs = [{string.Join(", ", _epochs.Select(e => $"{e.Shard.Value}: {e.Mode}"))}] }}";

    private static PlacementControlStages Over(
        PlacementStageMode membership, IEnumerable<ShardAlias> shards, PlacementStageMode epochMode, string paramName)
    {
        ArgumentNullException.ThrowIfNull(shards, paramName);
        ShardAlias[] copy = [.. shards];
        if (copy.Length == 0)
        {
            throw new ArgumentException("At least one shard is required.", paramName);
        }

        if (Array.IndexOf(copy, null) >= 0)
        {
            throw new ArgumentException("A shard cannot be null.", paramName);
        }

        PlacementEpochStage[] epochs =
        [
            .. copy.Distinct()
                .OrderBy(s => s.Value, StringComparer.Ordinal)
                .Select(s => new PlacementEpochStage(s, epochMode)),
        ];
        return new(membership, epochs);
    }
}
