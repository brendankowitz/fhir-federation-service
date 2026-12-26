namespace Ignixa.Federation.Core.Placement;

/// <summary>Decides where a write goes from a directory snapshot alone.</summary>
public interface IShardRouter
{
    /// <summary>
    /// Resolves <paramref name="input"/> against <paramref name="snapshot"/>. Pure: no clock, I/O, id allocation,
    /// seeding or grant lookup, and the same arguments always give the same decision.
    /// </summary>
    /// <param name="input">The write to place.</param>
    /// <param name="snapshot">The directory facts read for <paramref name="input"/>.</param>
    /// <returns>
    /// A <see cref="Target"/> backed by a persisted assignment, or a <see cref="Reject"/>. A
    /// <see cref="PlacementRejectReason.Unassigned"/> reject sends a create to admission to claim, re-read and resolve
    /// again; it is not permission to dispatch.
    /// </returns>
    PlacementDecision Resolve(PlacementInput input, RoutingSnapshot snapshot);
}
