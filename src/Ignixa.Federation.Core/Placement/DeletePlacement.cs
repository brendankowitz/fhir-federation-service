namespace Ignixa.Federation.Core.Placement;

/// <summary>A delete of an existing identity.</summary>
/// <param name="Identity">The exact identity being deleted.</param>
public sealed record DeletePlacement(QualifiedIdentity Identity) : PlacementInput
{
    /// <summary>Gets the exact identity being deleted.</summary>
    public QualifiedIdentity Identity { get; } = Identity ?? throw new ArgumentNullException(nameof(Identity));
}
