using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The persisted owner of a placement key: the only source of a <see cref="Target"/>.</summary>
/// <param name="PlacementKey">The placement key.</param>
/// <param name="ShardAlias">The shard that owns the key.</param>
/// <param name="PlacementEpoch">The positive placement epoch; 1 until a future move protocol advances it.</param>
/// <param name="Version">The positive per-key revision, 1 when first claimed.</param>
public sealed record Assignment(PlacementKey PlacementKey, ShardAlias ShardAlias, long PlacementEpoch, long Version)
{
    /// <summary>Gets the placement key.</summary>
    public PlacementKey PlacementKey { get; } = PlacementKey ?? throw new ArgumentNullException(nameof(PlacementKey));

    /// <summary>Gets the shard that owns the key.</summary>
    public ShardAlias ShardAlias { get; } = ShardAlias ?? throw new ArgumentNullException(nameof(ShardAlias));

    /// <summary>Gets the placement epoch.</summary>
    public long PlacementEpoch { get; } = PlacementGuard.Positive(PlacementEpoch, nameof(PlacementEpoch));

    /// <summary>Gets the per-key revision.</summary>
    public long Version { get; } = PlacementGuard.Positive(Version, nameof(Version));
}
