using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The shard a write must be sent to, backed by a persisted <see cref="Assignment"/>. Admission still commits its
/// reservation and intent before sending.
/// </summary>
/// <param name="ShardAlias">The shard that owns the placement key.</param>
/// <param name="Generation">The positive routing generation the decision was made under.</param>
/// <param name="PlacementEpoch">The positive epoch of the owning assignment.</param>
public sealed record Target(ShardAlias ShardAlias, long Generation, long PlacementEpoch) : PlacementDecision
{
    /// <summary>Gets the shard that owns the placement key.</summary>
    public ShardAlias ShardAlias { get; } = ShardAlias ?? throw new ArgumentNullException(nameof(ShardAlias));

    /// <summary>Gets the routing generation.</summary>
    public long Generation { get; } = PlacementGuard.Positive(Generation, nameof(Generation));

    /// <summary>Gets the epoch of the owning assignment.</summary>
    public long PlacementEpoch { get; } = PlacementGuard.Positive(PlacementEpoch, nameof(PlacementEpoch));
}
