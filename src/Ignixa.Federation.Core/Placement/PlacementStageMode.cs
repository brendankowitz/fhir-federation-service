namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// How a unit holds a control stage (membership M or a shard's dispatch epoch E); see
/// <see cref="PlacementControlStages"/>.
/// </summary>
/// <remarks>The numeric order is the strength order: a stronger mode subsumes a weaker one.</remarks>
public enum PlacementStageMode
{
    /// <summary>The stage is not taken.</summary>
    None = 0,

    /// <summary>Taken shared: compatible with other shared holders, excluded by an exclusive holder.</summary>
    Shared = 1,

    /// <summary>Taken exclusively: excludes every other holder.</summary>
    Exclusive = 2,
}
