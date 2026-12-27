using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>One shard's dispatch-epoch stage E in a <see cref="PlacementControlStages"/>: the shard and its mode.</summary>
/// <remarks>
/// Built only by <see cref="PlacementControlStages"/>, so <see cref="Mode"/> is always <see cref="PlacementStageMode.Shared"/>
/// or <see cref="PlacementStageMode.Exclusive"/>; a shard whose stage is not taken has no entry.
/// </remarks>
public sealed record PlacementEpochStage
{
    internal PlacementEpochStage(ShardAlias shard, PlacementStageMode mode)
    {
        Shard = shard;
        Mode = mode;
    }

    /// <summary>Gets the shard whose dispatch-epoch stage this is.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets how the stage is held; never <see cref="PlacementStageMode.None"/>.</summary>
    public PlacementStageMode Mode { get; }
}
