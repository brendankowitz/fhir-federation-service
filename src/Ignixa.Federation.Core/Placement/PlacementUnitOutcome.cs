namespace Ignixa.Federation.Core.Placement;

/// <summary>How an <see cref="IPlacementUnitOfWork"/> ended, as reported by the unit itself.</summary>
/// <remarks>
/// Only a successful <see cref="IPlacementUnitOfWork.CommitAsync"/> sets a terminal value; the body cannot set it.
/// <see cref="PlacementUnitRunner"/> releases a body's result only for a terminal value.
/// </remarks>
public enum PlacementUnitOutcome
{
    /// <summary>
    /// No successful <see cref="IPlacementUnitOfWork.CommitAsync"/>: it was never called, has not returned, or failed.
    /// Anything the unit staged is provisional and is rolled back, or, after a failed commit, its outcome is uncertain.
    /// </summary>
    NotFinished = 0,

    /// <summary>
    /// <see cref="IPlacementUnitOfWork.CommitAsync"/> succeeded for a frozen set with at least one effective change:
    /// confirmed COMMIT, verified seal and pending cleanup.
    /// </summary>
    CommittedAndSealed,

    /// <summary>
    /// <see cref="IPlacementUnitOfWork.CommitAsync"/> succeeded for an empty frozen set of effective changes, with an
    /// empty evidence list; there was nothing to commit or seal.
    /// </summary>
    NoEffectiveChange,
}
