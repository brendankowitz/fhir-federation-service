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
/// Disposing rolls back only a transaction known not to have committed: one on which <see cref="CommitAsync"/> was
/// never called, or which was doomed before any call to it. Once <see cref="CommitAsync"/> has been called and has
/// not completed successfully (it failed, was cancelled or its outcome is unknown), the transaction may have committed
/// durably, and disposal does not establish rollback. The caller must not dispatch and must re-read its original
/// ledger key to learn the outcome.
/// </para>
/// <para>
/// The unit has a single sequential caller: no concurrent use, no nesting, no ambient enlistment, and no network calls
/// to shards while it is open. A failed operation dooms the unit; later operations and commit are rejected.
/// </para>
/// </remarks>
public interface IPlacementUnitOfWork : IAsyncDisposable
{
    /// <summary>Commits the unit's changes. A unit commits at most once.</summary>
    /// <param name="cancellationToken">
    /// Cancels the commit. Cancellation is not proof of rollback; the commit may still have become durable.
    /// </param>
    /// <returns>A task that completes once the commit is durable.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit was already committed, disposed or doomed. The rejected call initiates no further commit, but proves
    /// nothing about any earlier <see cref="CommitAsync"/>: if that call's outcome is uncertain, the caller still must
    /// not dispatch and must re-read its original ledger key.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// The commit outcome is unknown. Disposal does not roll it back; the caller must not dispatch and must re-read its
    /// original ledger key.
    /// </exception>
    Task CommitAsync(CancellationToken cancellationToken = default);
}
