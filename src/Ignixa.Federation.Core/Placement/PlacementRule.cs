namespace Ignixa.Federation.Core.Placement;

/// <summary>How an allowlisted resource type is placed (ruling R1).</summary>
public enum PlacementRule
{
    /// <summary>Every resource of the type in a scope shares one <see cref="PlacementKeyKind.Partition"/> key.</summary>
    Partition = 0,

    /// <summary>Each resource has its own <see cref="PlacementKeyKind.Resource"/> key, hashed from its type and id.</summary>
    IdHash = 1,
}
