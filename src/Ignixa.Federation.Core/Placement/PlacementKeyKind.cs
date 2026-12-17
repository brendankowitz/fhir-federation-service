namespace Ignixa.Federation.Core.Placement;

/// <summary>What a placement key groups: a whole partition, or a single resource.</summary>
/// <remarks>
/// A patient-compartment kind is deliberately absent: Patient co-location is deferred until the compartment extractor
/// is certified and the dependency is proven (design §1, ruling R1).
/// </remarks>
public enum PlacementKeyKind
{
    /// <summary>Every resource of the type in a scope shares one placement.</summary>
    Partition = 0,

    /// <summary>Each resource is placed by its own type and id.</summary>
    Resource = 1,
}
