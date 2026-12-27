using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard's alias and stable registry id, as a write activation persists them. Only the activation's persisted
/// record binds the alias, permanently from then on; this value binds nothing.
/// </summary>
/// <param name="Alias">The shard's alias.</param>
/// <param name="Shard">The shard's stable registry id.</param>
public sealed record ShardAliasBinding(ShardAlias Alias, ShardId Shard)
{
    /// <summary>Gets the shard's alias.</summary>
    public ShardAlias Alias { get; } = Alias ?? throw new ArgumentNullException(nameof(Alias));

    /// <summary>Gets the shard's stable registry id.</summary>
    public ShardId Shard { get; } = Shard ?? throw new ArgumentNullException(nameof(Shard));
}
