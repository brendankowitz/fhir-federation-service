using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A unit discovered a dependency outside its declared lock set before any write under it. The unit is doomed and
/// rolls back; <see cref="PlacementUnitRunner"/> restarts the whole body under <see cref="Required"/>.
/// </summary>
/// <remarks>
/// <para>
/// It is raised before any write under the missing key. The other precommit restarts are settlement of an unsealed
/// predecessor and a deadlock victim (<see cref="PlacementDeadlockVictimException"/>); all share one budget.
/// Discovery reads may already have run; under <c>READCOMMITTEDLOCK</c> they take only statement-duration row locks,
/// never a K application lock, so nothing outside K is held.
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
    /// <summary>Initializes a new instance of the <see cref="PlacementLockWideningRequiredException"/> class.</summary>
    /// <param name="locks">The unit's declared set, <see cref="IPlacementUnitOfWork.Locks"/>.</param>
    /// <param name="discovered">The dependencies found so far; at least one must be outside <paramref name="locks"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Nothing in <paramref name="discovered"/> is outside <paramref name="locks"/>, a key is <see langword="null"/>,
    /// or a key comes from another identity-key lineage.
    /// </exception>
    public PlacementLockWideningRequiredException(PlacementLockSet locks, IEnumerable<PlacementLockKey> discovered)
        : base("The placement unit must restart with a wider lock set.")
    {
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(discovered);
        PlacementLockKey[] found = [.. discovered];
        if (Array.IndexOf(found, null) >= 0 || found.All(locks.Covers))
        {
            throw new ArgumentException("At least one discovered key must be outside the declared set.", nameof(discovered));
        }

        Required = locks.Union(PlacementLockSet.Create(found));
    }

    /// <summary>Gets the declared set united with every discovered dependency: the set the restart must declare.</summary>
    public PlacementLockSet Required { get; }
}
