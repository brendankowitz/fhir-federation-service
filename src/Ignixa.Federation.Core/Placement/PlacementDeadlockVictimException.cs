using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The store chose a unit's transaction as a deadlock victim before COMMIT was sent, while it was opening (taking F, a
/// control stage or K) or while its body ran. The transaction was rolled back and every lock and stage it held
/// released; <see cref="PlacementUnitRunner"/> reruns the whole body in a fresh unit under the same lock set and
/// control stages, within the one restart budget it shares with widening and settlement.
/// </summary>
/// <remarks>
/// <para>
/// Only the <c>IPlacementCatalog.BeginAsync</c> overloads and operations on an open unit raise it; every other catalog,
/// recovery or settlement entry point reports a deadlock as <see cref="PlacementUnavailableException"/>.
/// A provider raises it only for a deadlock it observed before COMMIT was sent, translated from its own error (on SQL
/// Server, <c>sp_getapplock</c> returning <c>-3</c> or error <c>1205</c>). Once <see cref="IPlacementUnitOfWork.CommitStarted"/>
/// is set the runner never restarts on it: the outcome goes to settlement as a payload-free <c>503</c>, like widening
/// and settlement requests after commit began. Nothing survives the restart except what the caller froze outside the
/// body.
/// </para>
/// <para>
/// The message is fixed and there is no inner exception, so neither can carry keyed or raw identifiers into logs.
/// </para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Payload-free by design: a message or inner exception could carry identifiers from the provider.")]
public sealed class PlacementDeadlockVictimException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementDeadlockVictimException"/> class.</summary>
    public PlacementDeadlockVictimException()
        : base("The placement unit was chosen as a deadlock victim and rolled back; it must restart.")
    {
    }
}
