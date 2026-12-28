using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The kinds of backend-changing operation a lineage recovery may bind. The values are persisted tags and never change.
/// </summary>
/// <remarks>
/// Every kind is bound in the register after <see cref="LineageRecoveryStep.Excluded"/> and before it executes. An
/// uncontrolled rollback or failover that occurred before exclusion is a recovery discrepancy, not a qualifying
/// operation, and can never be bound.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never an operation kind.")]
public enum RestoreOperationKind
{
    /// <summary>A restore into a new backend.</summary>
    RestoreToNew = 1,

    /// <summary>A replacement of the shard's backend.</summary>
    Replacement = 2,

    /// <summary>A route-point change of the shard's backend.</summary>
    RoutePoint = 3,

    /// <summary>An in-place restore of the shard's backend.</summary>
    InPlaceRestore = 4,

    /// <summary>A controlled platform failover, bound and started only after exclusion; never an uncontrolled one.</summary>
    PlatformFailover = 5,
}
