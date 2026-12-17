namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One catalog transaction that several <see cref="IPlacementCatalog"/> calls share, so a claim, a re-read and a
/// reservation commit or roll back together.
/// </summary>
/// <remarks>
/// <para>
/// Created by <see cref="IPlacementCatalog.BeginAsync"/>. Every call that receives the unit borrows the same connection
/// and transaction and never commits or disposes it. Reads inside the unit see its own provisional changes.
/// </para>
/// <para>
/// Disposing without a successful <see cref="CommitAsync"/> rolls back. The unit has a single sequential caller: no
/// concurrent use, no nesting, no ambient enlistment, and no network calls to shards while it is open. A failed
/// operation dooms the unit; later operations and commit are rejected.
/// </para>
/// </remarks>
public interface IPlacementUnitOfWork : IAsyncDisposable
{
    /// <summary>Commits the unit's changes. A unit commits at most once.</summary>
    /// <param name="cancellationToken">Cancels the commit. Cancellation is not proof of rollback.</param>
    /// <returns>A task that completes once the commit is durable.</returns>
    /// <exception cref="InvalidOperationException">The unit was already committed, disposed or doomed.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The commit outcome is unknown. The caller must not dispatch and must re-read its original ledger key.
    /// </exception>
    Task CommitAsync(CancellationToken cancellationToken = default);
}
