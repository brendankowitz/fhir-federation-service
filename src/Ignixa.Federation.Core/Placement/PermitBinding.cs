using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Everything a send permit is bound to: the dispatch scope, the target shard's dispatch epoch, the issuing process
/// incarnation, the backend lineage and the frozen dispatch digest. A <see cref="PermitCommitment"/> covers every
/// field, so a permit verifies only against the exact authority it was issued under.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FrozenDispatchDigest"/> is the lowercase hex SHA-256 over the framed
/// <see cref="PlacementFrame.Exact"/> of each target the admission mutates, followed by
/// <see cref="PlacementFrame.Exact"/> of the sentinel frozen for each create entry
/// (<see cref="AdmissionBinding.Sentinels"/>), so a changed target or sentinel changes the commitment.
/// </para>
/// <para>
/// The epoch and the lineage name the same shard, <see cref="Shard"/>. The binding has no target, so
/// <see cref="DispatchState"/> refuses an authority whose shard is not its admission's target shard. Constructing a
/// binding proves nothing: the epoch, incarnation and lineage are authoritative only as the unit read them under its
/// stages. Instances are immutable; record equality compares every field.
/// </para>
/// </remarks>
public sealed record PermitBinding
{
    /// <summary>Creates a permit binding.</summary>
    /// <param name="scope">The dispatch identifiers, including the permit ID.</param>
    /// <param name="epoch">The target shard's dispatch epoch the permit is issued under.</param>
    /// <param name="incarnation">The process incarnation that issues and holds the permit.</param>
    /// <param name="lineage">The target shard's backend lineage the permit is issued under.</param>
    /// <param name="frozenDispatchDigest">The 64-character lowercase hex digest of the frozen dispatch.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The epoch and the lineage name different shards, or the digest is not 64 lowercase hex characters.
    /// </exception>
    public PermitBinding(
        DispatchScope scope,
        DispatchEpoch epoch,
        ProcessIncarnation incarnation,
        BackendLineage lineage,
        string frozenDispatchDigest)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(epoch);
        ArgumentNullException.ThrowIfNull(incarnation);
        ArgumentNullException.ThrowIfNull(lineage);
        if (epoch.Shard != lineage.Shard)
        {
            throw new ArgumentException("The epoch and the lineage name different shards.", nameof(lineage));
        }

        Scope = scope;
        Epoch = epoch;
        Incarnation = incarnation;
        Lineage = lineage;
        FrozenDispatchDigest = EvidenceGuard.Sha256Hex(frozenDispatchDigest, nameof(frozenDispatchDigest));
    }

    /// <summary>Gets the dispatch identifiers: activation, admission, permit and dispatch.</summary>
    public DispatchScope Scope { get; }

    /// <summary>Gets the target shard's dispatch epoch.</summary>
    public DispatchEpoch Epoch { get; }

    /// <summary>Gets the process incarnation that issues and holds the permit.</summary>
    public ProcessIncarnation Incarnation { get; }

    /// <summary>Gets the target shard's backend lineage.</summary>
    public BackendLineage Lineage { get; }

    /// <summary>Gets the lowercase hex SHA-256 of the frozen dispatch, including its sentinel frames.</summary>
    public string FrozenDispatchDigest { get; }

    /// <summary>Gets the shard both <see cref="Epoch"/> and <see cref="Lineage"/> name.</summary>
    public ShardAlias Shard => Epoch.Shard;
}
