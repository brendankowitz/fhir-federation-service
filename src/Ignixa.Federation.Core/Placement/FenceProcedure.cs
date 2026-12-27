using System.Collections.Frozen;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One dispatch fence over one or more shards of an activation: each shard's epoch before the fence, and the egress
/// membership snapshotted when the fence began.
/// </summary>
/// <remarks>
/// The provider persists a procedure in the same unit that closes each shard and advances its epoch to one above its
/// <see cref="Prior"/> epoch, under exclusive membership and exclusive epoch stages
/// (<see cref="PlacementControlStages.ForFenceInitiation"/>). If any of its shards is already closed, the provider
/// refuses the whole initiation atomically: no shard is closed or advanced and nothing is persisted. The procedure is
/// immutable and survives a coordinator crash, so the fence resumes rather than reopening. Each shard later reopens in
/// its own unit, only while its <see cref="ShardDispatchFence.ClosedByFence"/> is this procedure's
/// <see cref="FenceId"/> and its epoch is still the one this procedure advanced it to. Constructing one proves
/// nothing: it is the plan the <see cref="DispatchFenceProof"/> must complete, and only
/// <see cref="IDispatchFence.VerifyAsync"/> establishes that a persisted procedure matches it.
/// </remarks>
public sealed record FenceProcedure
{
    /// <summary>Creates a procedure value, for example one read back from the persisted procedure.</summary>
    /// <param name="fenceId">The fence procedure's ID.</param>
    /// <param name="activationId">The activation whose dispatches the fence closes.</param>
    /// <param name="prior">Each fenced shard's epoch before the fence; one per shard.</param>
    /// <param name="membershipSnapshot">The egress members joined when the fence began.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="prior"/> or <paramref name="membershipSnapshot"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// An ID is empty; <paramref name="prior"/> is empty, holds a <see langword="null"/> epoch or two epochs of one
    /// shard; or <paramref name="membershipSnapshot"/> is empty, holds a <see langword="null"/> incarnation or holds an
    /// incarnation twice.
    /// </exception>
    public FenceProcedure(
        Guid fenceId,
        Guid activationId,
        IReadOnlyList<DispatchEpoch> prior,
        IReadOnlyCollection<ProcessIncarnation> membershipSnapshot)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(membershipSnapshot);
        FenceId = EvidenceGuard.Nonempty(fenceId, nameof(fenceId));
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        if (prior.Count == 0 || prior.Any(epoch => epoch is null)
            || prior.Select(epoch => epoch.Shard).Distinct().Count() != prior.Count)
        {
            throw new ArgumentException("Expected one prior epoch for each of one or more distinct shards.", nameof(prior));
        }

        Prior = Array.AsReadOnly([.. prior.OrderBy(epoch => epoch.Shard.Value, StringComparer.Ordinal)]);
        if (membershipSnapshot.Count == 0 || membershipSnapshot.Any(member => member is null))
        {
            throw new ArgumentException("Expected a non-empty membership snapshot.", nameof(membershipSnapshot));
        }

        MembershipSnapshot = membershipSnapshot.ToFrozenSet();
        if (MembershipSnapshot.Count != membershipSnapshot.Count)
        {
            throw new ArgumentException("Expected each snapshot member once.", nameof(membershipSnapshot));
        }
    }

    /// <summary>Gets the fence procedure's ID.</summary>
    public Guid FenceId { get; }

    /// <summary>Gets the activation whose dispatches the fence closes.</summary>
    public Guid ActivationId { get; }

    /// <summary>
    /// Gets each fenced shard's epoch before the fence, in canonical shard order. The fence installs the epoch one above
    /// it, so a dispatch authorized on that shard at or below it is fenced.
    /// </summary>
    public IReadOnlyList<DispatchEpoch> Prior { get; }

    /// <summary>Gets the egress members joined when the fence began, each of which the proof must account for.</summary>
    public FrozenSet<ProcessIncarnation> MembershipSnapshot { get; }
}
