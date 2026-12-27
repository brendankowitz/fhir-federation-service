using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A unit found an unsealed predecessor attempt before any write. The unit is doomed and rolls back;
/// <see cref="PlacementUnitRunner"/> releases it, settles the predecessor and restarts the whole body.
/// </summary>
/// <remarks>
/// <para>
/// The body raises this before any write, when a locked read shows pending membership: a predecessor whose seal is
/// not yet verified. Settling inside the unit would widen or recurse under held locks, so the runner disposes the unit
/// first, releasing every lock and stage, then calls <see cref="Evidence.IEvidenceRecovery.SettleAsync"/> for
/// <see cref="PredecessorAttemptId"/>. That call takes the predecessor's complete manifest K in its own transaction.
/// The restart declares this unit's own lock set again, never the predecessor's keys. Settlement never returns,
/// reissues or uses a send permit.
/// </para>
/// <para>
/// The message is fixed and there is no inner exception, so neither can carry identifiers into logs. The attempt ID is
/// a random GUID, not a resource identity.
/// </para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Constructed only with the attempt it reports; a free message or inner exception could carry identifiers.")]
public sealed class PlacementSettlementRequiredException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementSettlementRequiredException"/> class.</summary>
    /// <param name="predecessorAttemptId">The unsealed predecessor attempt to settle.</param>
    /// <exception cref="ArgumentException"><paramref name="predecessorAttemptId"/> is <see cref="Guid.Empty"/>.</exception>
    public PlacementSettlementRequiredException(Guid predecessorAttemptId)
        : base("The placement unit must restart after settling a predecessor attempt.")
    {
        PredecessorAttemptId = predecessorAttemptId != Guid.Empty
            ? predecessorAttemptId
            : throw new ArgumentException("The predecessor attempt ID must not be empty.", nameof(predecessorAttemptId));
    }

    /// <summary>Gets the unsealed predecessor attempt to settle before the restart.</summary>
    public Guid PredecessorAttemptId { get; }
}
