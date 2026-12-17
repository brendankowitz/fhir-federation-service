namespace Ignixa.Federation.Core.Placement;

/// <summary>The outcome of <see cref="IShardRouter.Resolve"/>: exactly <see cref="Target"/> or <see cref="Reject"/>.</summary>
/// <remarks>
/// Only this assembly can declare a variant. The parameterless constructor is <see langword="private protected"/>.
/// C# requires the copy constructor of a non-sealed record to be <see langword="protected"/>, so another assembly can
/// derive through it; it therefore throws unless the instance is one of the variants declared here.
/// </remarks>
public abstract record PlacementDecision
{
    private protected PlacementDecision()
    {
    }

    /// <summary>Copies a variant; used by <see langword="with"/> on the declared variants.</summary>
    /// <param name="original">The instance being copied. PlacementDecision has no state of its own to copy.</param>
    /// <exception cref="InvalidOperationException">The instance is not a variant declared in this assembly.</exception>
    protected PlacementDecision(PlacementDecision original)
    {
        if (this is not (Target or Reject))
        {
            throw new InvalidOperationException("PlacementDecision variants are declared only by Ignixa.Federation.Core.");
        }
    }
}
