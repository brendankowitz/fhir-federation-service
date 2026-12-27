using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One shard's persisted dispatch-fence record: its current dispatch epoch and, while a fence procedure is open on it,
/// that procedure's ID.
/// </summary>
/// <remarks>
/// This is a read of the record, not authority over it. The fence provider owns its invariants, which this value
/// cannot enforce:
/// <list type="bullet">
/// <item><see cref="Current"/> only increases. Fence initiation advances it by one, together with closing the shard,
/// under exclusive membership and exclusive epoch stages (<see cref="PlacementControlStages.ForFenceInitiation"/>).
/// Fence initiation refuses a shard that is already closed, so a second fence never moves the epoch past the one the
/// open fence awaits.</item>
/// <item>While <see cref="IsClosed"/>, dispatch authorization on the shard refuses.</item>
/// <item>The shard reopens only in its own unit under exclusive membership and exclusive epoch stages on it. A reopen
/// for fence A decides in order: it settles any attempt on the shard's dispatch-epoch control key; if A's reopen of the
/// shard is durably recorded and sealed, it returns that recorded result and changes nothing, even if a later fence
/// has closed the shard since (the reopen happened, not that the shard is open now); otherwise it reads this record
/// latest committed and reopens only when <see cref="ClosedByFence"/> is A's procedure ID, <see cref="Current"/> is
/// the epoch A advanced the shard to, and A's <see cref="DispatchFenceProof"/> is verified and sealed; otherwise it
/// refuses with no change.</item>
/// </list>
/// </remarks>
public sealed record ShardDispatchFence
{
    /// <summary>Creates a fence-record value, for example one read back from the persisted record.</summary>
    /// <param name="current">The shard's current dispatch epoch.</param>
    /// <param name="closedByFence">
    /// The ID of the fence procedure that closed the shard, or <see langword="null"/> when it is open.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="current"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="closedByFence"/> is <see cref="Guid.Empty"/>.</exception>
    public ShardDispatchFence(DispatchEpoch current, Guid? closedByFence)
    {
        ArgumentNullException.ThrowIfNull(current);
        Current = current;
        ClosedByFence = closedByFence is { } fenceId ? EvidenceGuard.Nonempty(fenceId, nameof(closedByFence)) : null;
    }

    /// <summary>Gets the shard's current dispatch epoch.</summary>
    public DispatchEpoch Current { get; }

    /// <summary>
    /// Gets the ID of the fence procedure that closed the shard; <see langword="null"/> when open. Only that
    /// procedure's reopen clears it.
    /// </summary>
    public Guid? ClosedByFence { get; }

    /// <summary>Gets the shard the record belongs to.</summary>
    public ShardAlias Shard => Current.Shard;

    /// <summary>
    /// Gets whether a fence procedure has closed the shard, so dispatch authorization on it refuses. It stays closed
    /// until that procedure's own reopen, not merely until some proof is sealed.
    /// </summary>
    public bool IsClosed => ClosedByFence is not null;
}
