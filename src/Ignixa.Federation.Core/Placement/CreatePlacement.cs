using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>A create of a resource whose placement key the host derived from validated scope.</summary>
/// <param name="Type">The resource type.</param>
/// <param name="Id">The logical id the resource will have.</param>
/// <param name="Key">The placement key; a resource key must name the same type and id.</param>
/// <param name="RequestedShard">
/// The shard a qualified create addresses, or <see langword="null"/> for routed planning. A null shard is not an
/// unqualified instance API.
/// </param>
public sealed record CreatePlacement(ResourceType Type, ResourceId Id, PlacementKey Key, ShardAlias? RequestedShard) : PlacementInput
{
    /// <summary>Gets the resource type.</summary>
    public ResourceType Type { get; } = Type ?? throw new ArgumentNullException(nameof(Type));

    /// <summary>Gets the logical id the resource will have.</summary>
    public ResourceId Id { get; } = Id ?? throw new ArgumentNullException(nameof(Id));

    /// <summary>Gets the placement key.</summary>
    public PlacementKey Key { get; } = PlacementGuard.KeyFor(Key, Type, Id, nameof(Key));

    /// <summary>Gets the shard a qualified create addresses, if any.</summary>
    public ShardAlias? RequestedShard { get; } = RequestedShard;
}
