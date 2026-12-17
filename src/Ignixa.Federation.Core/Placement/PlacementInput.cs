namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A write to place: exactly <see cref="CreatePlacement"/>, <see cref="ReplacePlacement"/> or
/// <see cref="DeletePlacement"/>.
/// </summary>
/// <remarks>
/// Only this assembly can declare a variant. The parameterless constructor is <see langword="private protected"/>.
/// C# requires the copy constructor of a non-sealed record to be <see langword="protected"/>, so another assembly can
/// derive through it; it therefore throws unless the instance is one of the variants declared here.
/// </remarks>
public abstract record PlacementInput
{
    private protected PlacementInput()
    {
    }

    /// <summary>Copies a variant; used by <see langword="with"/> on the declared variants.</summary>
    /// <param name="original">The instance being copied. PlacementInput has no state of its own to copy.</param>
    /// <exception cref="InvalidOperationException">The instance is not a variant declared in this assembly.</exception>
    protected PlacementInput(PlacementInput original)
    {
        if (this is not (CreatePlacement or ReplacePlacement or DeletePlacement))
        {
            throw new InvalidOperationException("PlacementInput variants are declared only by Ignixa.Federation.Core.");
        }
    }
}
