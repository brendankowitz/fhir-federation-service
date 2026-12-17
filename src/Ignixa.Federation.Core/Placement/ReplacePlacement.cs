namespace Ignixa.Federation.Core.Placement;

/// <summary>A replace of an existing identity, with the placement key the host derived for the new content.</summary>
/// <param name="Identity">The exact identity being replaced.</param>
/// <param name="Key">The placement key; a resource key must name the identity's type and id.</param>
public sealed record ReplacePlacement(QualifiedIdentity Identity, PlacementKey Key) : PlacementInput
{
    /// <summary>Gets the exact identity being replaced.</summary>
    public QualifiedIdentity Identity { get; } = Identity ?? throw new ArgumentNullException(nameof(Identity));

    /// <summary>Gets the placement key derived for the new content.</summary>
    public PlacementKey Key { get; } = PlacementGuard.KeyFor(Key, Identity.Type, Identity.Id, nameof(Key));
}
