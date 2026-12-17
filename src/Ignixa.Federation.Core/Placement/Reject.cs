namespace Ignixa.Federation.Core.Placement;

/// <summary>A refusal to route. There is never an alternate target.</summary>
/// <param name="Reason">Why the write cannot be routed.</param>
public sealed record Reject(PlacementRejectReason Reason) : PlacementDecision
{
    /// <summary>Gets why the write cannot be routed.</summary>
    public PlacementRejectReason Reason { get; } = Enum.IsDefined(Reason) ? Reason : throw new ArgumentOutOfRangeException(nameof(Reason));
}
