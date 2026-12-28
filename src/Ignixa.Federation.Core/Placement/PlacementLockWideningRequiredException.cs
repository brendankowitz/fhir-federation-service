using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A unit discovered a dependency outside its declared lock set, or a need for a control stage it does not hold,
/// before any write under it. The unit is doomed and rolls back; <see cref="PlacementUnitRunner"/> restarts the whole
/// body under <see cref="Required"/> and, when stages are involved, <see cref="RequiredStages"/>.
/// </summary>
/// <remarks>
/// <para>
/// It is raised before any write under the missing key. The other precommit restarts are settlement of an unsealed
/// predecessor and a deadlock victim (<see cref="PlacementDeadlockVictimException"/>); all share one budget.
/// Discovery reads may already have run; under <c>READCOMMITTEDLOCK</c> they take only statement-duration row locks,
/// never a K application lock, so no lock beyond the unit's declared F, stages and K is held.
/// </para>
/// <para>
/// A body also raises it, through the constructor that takes stages, when it discovers it needs an extra or stronger
/// control stage M or E (<see cref="PlacementControlStages"/>): for example E on a shard it has only now routed to, or
/// exclusive M where it holds shared M. Stages are never widened in place, because M and E precede K in the lock
/// order; the restart takes them afresh after F.
/// </para>
/// <para>
/// The message is fixed and there is no inner exception, so neither can carry keyed or raw identifiers into logs.
/// </para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Constructed only with the lock sets it reports; a free message or inner exception could carry identifiers.")]
public sealed class PlacementLockWideningRequiredException : Exception
{
    private const string FixedMessage = "The placement unit must restart with a wider lock set.";

    /// <summary>Initializes a new instance of the <see cref="PlacementLockWideningRequiredException"/> class for K only.</summary>
    /// <remarks><see cref="RequiredStages"/> is <see langword="null"/>; the runner keeps the stages the unit held.</remarks>
    /// <param name="locks">The unit's declared set, <see cref="IPlacementUnitOfWork.Locks"/>.</param>
    /// <param name="discovered">The dependencies found so far; at least one must be outside <paramref name="locks"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Nothing in <paramref name="discovered"/> is outside <paramref name="locks"/>, a key is <see langword="null"/>,
    /// a key comes from another identity-key lineage, or the widened set would hold more than
    /// <see cref="PlacementLockSet.MaxKeys"/> keys.
    /// </exception>
    public PlacementLockWideningRequiredException(PlacementLockSet locks, IEnumerable<PlacementLockKey> discovered)
        : this(locks, stages: null, discovered, discoveredStages: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PlacementLockWideningRequiredException"/> class for keys, control
    /// stages or both.
    /// </summary>
    /// <param name="locks">The unit's declared set, <see cref="IPlacementUnitOfWork.Locks"/>.</param>
    /// <param name="stages">
    /// The unit's declared stages, <see cref="IPlacementUnitOfWork.Stages"/>; <see langword="null"/> for a K-only unit.
    /// </param>
    /// <param name="discovered">The dependencies found so far; may be empty when only stages are needed.</param>
    /// <param name="discoveredStages">
    /// The control stages the body found it needs, or <see langword="null"/> when it needs none beyond
    /// <paramref name="stages"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="locks"/> or <paramref name="discovered"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Nothing widens: every key in <paramref name="discovered"/> is in <paramref name="locks"/> and
    /// <paramref name="stages"/> already holds every stage of <paramref name="discoveredStages"/> in at least its mode.
    /// Also when a key is <see langword="null"/>, comes from another identity-key lineage, or the widened set would hold
    /// more than <see cref="PlacementLockSet.MaxKeys"/> keys.
    /// </exception>
    public PlacementLockWideningRequiredException(
        PlacementLockSet locks,
        PlacementControlStages? stages,
        IEnumerable<PlacementLockKey> discovered,
        PlacementControlStages? discoveredStages)
        : base(FixedMessage)
    {
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(discovered);
        PlacementLockKey[] found = [.. discovered];
        if (Array.IndexOf(found, null) >= 0)
        {
            throw new ArgumentException("A discovered key cannot be null.", nameof(discovered));
        }

        RequiredStages = PlacementControlStages.Combine(stages, discoveredStages);
        bool widensStages = !Equals(RequiredStages, stages);
        if (!widensStages && found.All(locks.Covers))
        {
            throw new ArgumentException(
                "At least one discovered key must be outside the declared set, or a discovered stage outside the declared stages.",
                found.Length == 0 ? nameof(discoveredStages) : nameof(discovered));
        }

        Required = found.Length == 0 ? locks : locks.Union(PlacementLockSet.Create(found));
    }

    /// <summary>Gets the declared set united with every discovered dependency: the set the restart must declare.</summary>
    public PlacementLockSet Required { get; }

    /// <summary>
    /// Gets the declared stages united with every discovered stage, each in its stronger mode: the stages the restart
    /// must declare at least. <see langword="null"/> when neither the unit nor the discovery has any stage.
    /// </summary>
    public PlacementControlStages? RequiredStages { get; }
}
