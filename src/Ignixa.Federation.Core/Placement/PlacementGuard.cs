using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Construction checks shared by the placement records.</summary>
internal static class PlacementGuard
{
    public static long Positive(long value, string name) =>
        value >= 1 ? value : throw new ArgumentOutOfRangeException(name, value, "Must be positive.");

    /// <summary>
    /// Requires a <see cref="PlacementKeyKind.Resource"/> key to name exactly the resource it places; a partition key
    /// places any resource in its scope.
    /// </summary>
    public static PlacementKey KeyFor(PlacementKey key, ResourceType type, ResourceId id, string name)
    {
        ArgumentNullException.ThrowIfNull(key, name);
        return key.Kind != PlacementKeyKind.Resource || (key.Type == type && key.Id == id)
            ? key
            : throw new ArgumentException("A resource placement key must name the same resource type and id.", name);
    }
}
