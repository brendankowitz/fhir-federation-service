using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One catalog transaction that several <see cref="IPlacementCatalog"/> calls share, so a claim, a re-read and a
/// reservation commit or roll back together, after their evidence is durable.
/// </summary>
/// <remarks>
/// <para>
/// Created by <see cref="IPlacementCatalog.BeginAsync"/>, which verifies the provider's bound activation and database
/// against the persisted control state inside the unit's transaction before returning it; a mismatch or missing value
/// fails closed with <see cref="PlacementUnavailableException"/> and yields no unit. Every call that receives the unit
/// borrows the same connection and transaction and never commits or disposes it. Reads inside the unit see its own provisional changes. Every
/// catalog mutation requires a unit, and its result is provisional and private to the unit until
/// <see cref="CommitAsync"/> succeeds.
/// </para>
/// <para>
/// <see cref="CommitAsync"/> is the only place a unit's evidence is appended and its transaction committed, always in
/// this order: freeze the unit, durably append the evidence through the provider's
/// <see cref="IEvidenceWriter"/> in the order given, then commit. So evidence for every change is durable before the
/// change itself is, and nothing the unit did is visible outside it while evidence is missing.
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
    /// <summary>Gets the activation this unit's transaction verified; every record it commits must carry it.</summary>
    /// <remarks>
    /// The provider's externally configured expectation, never read from the store and never <see cref="Guid.Empty"/>.
    /// It is the <see cref="EvidenceRecord.ActivationId"/> of each record passed to <see cref="CommitAsync"/>.
    /// </remarks>
    Guid ActivationId { get; }

    /// <summary>
    /// Freezes the unit, durably appends <paramref name="evidence"/>, then commits the transaction. A unit commits at
    /// most once.
    /// </summary>
    /// <param name="evidence">
    /// The records for every change the unit made, in dependency order: a record follows any record it depends on,
    /// including its chain predecessor. Appended one at a time, each awaited to its durable receipt before the next.
    /// Empty only for a unit that made no effective change.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the commit. Cancellation is not proof of rollback; the commit may still have become durable.
    /// </param>
    /// <returns>A task that completes once every record and then the commit are durable.</returns>
    /// <remarks>
    /// Freezing comes first: from the moment the call starts, the unit rejects every further operation, so the
    /// appended evidence describes exactly what commits. A failed or uncertain append, or a cancellation before the
    /// transaction commit is sent, dooms the unit: it rolls back and throws <see cref="PlacementUnavailableException"/>,
    /// and the commit is never sent. Records already appended stay durable; they prove a decision, never a commit.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="evidence"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="evidence"/> holds a <see langword="null"/> record or one whose
    /// <see cref="EvidenceRecord.ActivationId"/> is not <see cref="ActivationId"/>, or is empty although the unit made
    /// an effective change. Rejected before any append; the unit is doomed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The unit was already committed, disposed or doomed. The rejected call initiates no further commit, but proves
    /// nothing about any earlier <see cref="CommitAsync"/>: if that call's outcome is uncertain, the caller still must
    /// not dispatch and must re-read its original ledger key.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// An append failed or was uncertain, so the unit rolled back without committing; or the commit outcome is unknown,
    /// and disposal does not roll it back. The two look alike to the caller, which in both cases must not dispatch and
    /// must re-read its original ledger key.
    /// </exception>
    Task CommitAsync(IReadOnlyList<EvidenceRecord> evidence, CancellationToken cancellationToken = default);
}