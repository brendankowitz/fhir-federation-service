namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Runs a placement unit body under a declared lock set and restarts it from scratch when the body discovers an
/// undeclared dependency or an unsealed predecessor, or when the store chose the unit as a deadlock victim.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt opens a fresh unit with <c>IPlacementCatalog.BeginAsync</c>, which returns only after it holds
/// shared F, has verified the activation and database, and holds every declared control stage and every lock in the
/// set. The body then runs in full. When it throws <see cref="PlacementLockWideningRequiredException"/>, the runner
/// disposes the unit (rolling it back and releasing every lock and stage), opens a new unit under the union of the
/// held set and <see cref="PlacementLockWideningRequiredException.Required"/> and, for control stages, the union of
/// the held stages and <see cref="PlacementLockWideningRequiredException.RequiredStages"/>, and runs the whole body
/// again: every read, decision, authorization and provisional mutation repeats. Locks and stages are never widened
/// while held. A held stage is never dropped or weakened by a restart: the stage union keeps each stage in its
/// stronger mode. A unit that held no stage begins its restart through the stages overload of <c>BeginAsync</c> once a
/// widening requires stages; because every lock and stage was released first, the restart still takes F → M → E → K
/// in order.
/// </para>
/// <para>
/// <b>Pending membership.</b> When the body throws <see cref="PlacementSettlementRequiredException"/> before any
/// write, the runner disposes the unit first, releasing every lock and stage, then calls the injected settle delegate
/// (the <see cref="Evidence.IEvidenceRecovery.SettleAsync"/> path) for the predecessor attempt. Settlement takes the
/// predecessor's complete manifest K in its own transaction, so the restart declares this unit's own lock set, never
/// the predecessor's keys. The runner checks cancellation before settling. It restarts only when settlement reports
/// <see cref="Evidence.AttemptOutcome.CommittedSealed"/> or <see cref="Evidence.AttemptOutcome.ProvenRolledBack"/>;
/// any other outcome, an undefined value included, and a settle call that throws, end at once with the payload-free
/// <see cref="PlacementUnavailableException"/>; cancellation propagates. Settlement never returns, reissues or uses a
/// send permit.
/// </para>
/// <para>
/// <b>Deadlock victims.</b> When opening the unit or the live body throws <see cref="PlacementDeadlockVictimException"/>,
/// the store has already rolled the transaction back, so the runner disposes the unit (when there is one) and opens a
/// fresh unit under the same set and control stages (after a widening, the widened set and stages). Like widening,
/// this happens only before <see cref="IPlacementUnitOfWork.CommitStarted"/>. Only <c>IPlacementCatalog.BeginAsync</c>
/// and operations on an open unit raise it; every other catalog, recovery or settlement entry point reports a deadlock
/// as the payload-free <see cref="PlacementUnavailableException"/>, so a settle delegate's deadlock is a 503, never a
/// restart.
/// </para>
/// <para>
/// <b>What survives a restart.</b> Only values the caller froze outside the body, such as the request fingerprint,
/// allocated POST identifiers and frozen transaction mappings. Snapshots, provisional results, locked-read proofs
/// and attempt GUIDs never survive; each unit assigns its own attempt GUID.
/// </para>
/// <para>
/// <b>Bounds.</b> Widening, settlement and deadlock restarts share one budget: at most <see cref="MaxRestarts"/> restarts
/// follow the first attempt, all under the caller's cancellation and deadline; one more request of any kind throws a
/// payload-free <see cref="PlacementUnavailableException"/> (503). Only a request thrown by the live body restarts or
/// settles, only before <see cref="IPlacementUnitOfWork.CommitStarted"/>, which the runner reads before disposing the
/// unit, and only after the unit's disposal succeeds. Once commit has begun COMMIT may have been sent, so a request
/// then also throws the payload-free 503 and the caller settles; it never settles or restarts here. A failure from
/// disposal, a widening or settlement request included, never settles or restarts: it propagates like any other
/// failure. Every other exception, including <see cref="PlacementConflictException"/>,
/// <see cref="PlacementUnavailableException"/> from an uncertain COMMIT (which goes to settlement, never to restart)
/// and <see cref="OperationCanceledException"/>, propagates after the unit is disposed.
/// </para>
/// <para>
/// <b>Body.</b> The body does SQL and Blob evidence work only: no shard I/O, no dispatch, publication or
/// acknowledgement. The one exception is a backend-dependent decision unit's single bounded read of the shard's
/// current lineage from the external lineage register (<c>CurrentAsync</c>), taken inside the unit, after its stages
/// for dispatch authorization: dispatch authorization, holder completion, and monotonic, physical and late-Applied
/// resolution. If that read times out, the unit's transaction aborts and the unit rolls back. A lineage read taken
/// before the stages, or outside the unit, is not acceptable. Shared F keeps the activation closure, and so any
/// recovery advance, out until COMMIT (issue #139). <c>FindRecoveryAsync</c> is for recovery only; no ordinary unit
/// body calls it. The body completes its unit through
/// <see cref="IPlacementUnitOfWork.CommitAsync"/>, with an empty
/// evidence list when it made no effective change. The runner reads <see cref="IPlacementUnitOfWork.Outcome"/> before
/// disposing the unit and returns the body's result only for
/// <see cref="PlacementUnitOutcome.CommittedAndSealed"/> or <see cref="PlacementUnitOutcome.NoEffectiveChange"/>.
/// Any other outcome means the body returned with staged work that is now rolled back, or swallowed a commit failure;
/// that is a programming error, so the runner throws <see cref="InvalidOperationException"/>, never restarts and
/// never maps it to 503. When commit had started, the caller still treats the unit as possibly committed.
/// </para>
/// </remarks>
public static class PlacementUnitRunner
{
    /// <summary>The number of restarts, for widening, settlement and deadlock victims together, allowed after the first attempt.</summary>
    public const int MaxRestarts = 3;

    /// <summary>
    /// Runs <paramref name="body"/> in a unit under <paramref name="initial"/>, restarting on widening, after settling an
    /// unsealed predecessor, or when the unit was chosen as a deadlock victim.
    /// </summary>
    /// <remarks>
    /// Attempts open K-only units with <see cref="IPlacementCatalog.BeginAsync(PlacementLockSet, CancellationToken)"/>
    /// until a widening requires control stages; from then on every attempt opens through the stages overload with
    /// at least those stages.
    /// </remarks>
    /// <typeparam name="T">The body's result.</typeparam>
    /// <param name="catalog">The catalog that opens each unit.</param>
    /// <param name="initial">The lock set the first attempt declares.</param>
    /// <param name="body">The unit body; it receives the open unit and <paramref name="cancellationToken"/>.</param>
    /// <param name="settle">
    /// Settles a predecessor attempt in its own transaction, normally <see cref="Evidence.IEvidenceRecovery.SettleAsync"/>.
    /// It is called only while this runner holds no unit and returns the attempt's settled disposition; only
    /// <see cref="Evidence.AttemptOutcome.CommittedSealed"/> and <see cref="Evidence.AttemptOutcome.ProvenRolledBack"/>
    /// let the runner restart.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before each attempt, and is passed to the catalog, the body and <paramref name="settle"/>.
    /// </param>
    /// <returns>The result of the attempt that completed.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// Opening the unit or the body still required widening, settlement or a deadlock-victim restart after
    /// <see cref="MaxRestarts"/> restarts, the body required any of the three after
    /// <see cref="IPlacementUnitOfWork.CommitStarted"/>, or settlement threw or reported any outcome other than
    /// <see cref="Evidence.AttemptOutcome.CommittedSealed"/> or <see cref="Evidence.AttemptOutcome.ProvenRolledBack"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">
    /// The body returned while <see cref="IPlacementUnitOfWork.Outcome"/> was not terminal.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A widening would make the lock set hold more than <see cref="PlacementLockSet.MaxKeys"/> keys, so the unit can
    /// never be declared: the unit is disposed, rolling it back with nothing appended, and the runner does not restart.
    /// Like any other over-cap unit this is a caller error, never <see cref="PlacementUnavailableException"/>; the
    /// request limit belongs at admission.
    /// </exception>
    public static async Task<T> RunAsync<T>(
        IPlacementCatalog catalog,
        PlacementLockSet initial,
        Func<IPlacementUnitOfWork, CancellationToken, Task<T>> body,
        Func<Guid, CancellationToken, Task<Evidence.AttemptOutcome>> settle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(settle);
        return await RunCoreAsync(catalog, stages: null, initial, body, settle, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="body"/> in a unit that holds <paramref name="stages"/> and <paramref name="initial"/>,
    /// restarting on widening, after settling an unsealed predecessor, or when the unit was chosen as a deadlock
    /// victim.
    /// </summary>
    /// <remarks>
    /// Every attempt, each restart included, opens its unit with
    /// <see cref="IPlacementCatalog.BeginAsync(PlacementControlStages, PlacementLockSet, CancellationToken)"/>. A
    /// widened restart declares the union of the held stages and
    /// <see cref="PlacementLockWideningRequiredException.RequiredStages"/>, each stage in its stronger mode, so a restart
    /// may add or strengthen a stage but never drops or weakens one. A restart after settlement or a deadlock victim
    /// keeps the held stages.
    /// Restart, settlement, bounds and outcome rules are those of the K-only overload.
    /// </remarks>
    /// <typeparam name="T">The body's result.</typeparam>
    /// <param name="catalog">The catalog that opens each unit.</param>
    /// <param name="stages">The control stages M and E the first attempt declares; every attempt holds at least these.</param>
    /// <param name="initial">The lock set the first attempt declares.</param>
    /// <param name="body">The unit body; it receives the open unit and <paramref name="cancellationToken"/>.</param>
    /// <param name="settle">Settles a predecessor attempt in its own transaction, as for the K-only overload.</param>
    /// <param name="cancellationToken">
    /// Cancels before each attempt, and is passed to the catalog, the body and <paramref name="settle"/>.
    /// </param>
    /// <returns>The result of the attempt that completed.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">As for the K-only overload.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">
    /// The body returned while <see cref="IPlacementUnitOfWork.Outcome"/> was not terminal.
    /// </exception>
    /// <exception cref="ArgumentException">As for the K-only overload.</exception>
    public static async Task<T> RunAsync<T>(
        IPlacementCatalog catalog,
        PlacementControlStages stages,
        PlacementLockSet initial,
        Func<IPlacementUnitOfWork, CancellationToken, Task<T>> body,
        Func<Guid, CancellationToken, Task<Evidence.AttemptOutcome>> settle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(settle);
        return await RunCoreAsync(catalog, stages, initial, body, settle, cancellationToken).ConfigureAwait(false);
    }

    // A run holds no stages until its declaration or a widening requires some; once held, a stage is carried into every
    // later attempt, widened, post-settlement and deadlock-victim restarts alike, and only ever strengthened.
    private static async Task<T> RunCoreAsync<T>(
        IPlacementCatalog catalog,
        PlacementControlStages? stages,
        PlacementLockSet initial,
        Func<IPlacementUnitOfWork, CancellationToken, Task<T>> body,
        Func<Guid, CancellationToken, Task<Evidence.AttemptOutcome>> settle,
        CancellationToken cancellationToken)
    {
        PlacementLockSet locks = initial;
        for (int restarts = 0; ; restarts++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlacementLockSet next = locks;
            PlacementControlStages? nextStages = stages;
            Guid? predecessor = null;
            IPlacementUnitOfWork unit;
            try
            {
                unit = await (stages is null
                    ? catalog.BeginAsync(locks, cancellationToken)
                    : catalog.BeginAsync(stages, locks, cancellationToken)).ConfigureAwait(false);
            }
            catch (PlacementDeadlockVictimException)
            {
                // The provider rolled the opening transaction back before throwing, so nothing is held: restart under
                // the current set and stages, the widened ones after a widening.
                ThrowIfRestartRefused(unit: null, restarts);
                continue;
            }

            await using (unit.ConfigureAwait(false))
            {
                try
                {
                    T result = await body(unit, cancellationToken).ConfigureAwait(false);

                    // Read while the unit is live. A body that returns with staged work it never committed, or that
                    // swallowed a commit failure, has no terminal outcome: a programming error, never a restart or 503.
                    return unit.Outcome is PlacementUnitOutcome.CommittedAndSealed or PlacementUnitOutcome.NoEffectiveChange
                        ? result
                        : throw new InvalidOperationException("The placement unit body returned without a committed and sealed or no-change outcome.");
                }
                catch (PlacementLockWideningRequiredException widening)
                {
                    ThrowIfRestartRefused(unit, restarts);
                    next = locks.Union(widening.Required);

                    // Unite with the stages this run holds, not only the body's report, so no held stage is dropped
                    // even if the body built the exception from the wrong unit's stages.
                    nextStages = PlacementControlStages.Combine(stages, widening.RequiredStages);
                }
                catch (PlacementSettlementRequiredException pending)
                {
                    ThrowIfRestartRefused(unit, restarts);
                    predecessor = pending.PredecessorAttemptId;
                }
                catch (PlacementDeadlockVictimException)
                {
                    ThrowIfRestartRefused(unit, restarts);
                }
            }

            // Reached only when the live body asked to widen, settle or restart as a deadlock victim and disposal then
            // succeeded, so no lock is held here; a disposal failure, any such request included, propagated above like
            // any other failure.
            if (predecessor is Guid attempt)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await SettleAsync(settle, attempt, cancellationToken).ConfigureAwait(false);
            }

            locks = next;
            stages = nextStages;
        }
    }

    // Read the phase while the unit is live: once commit has begun COMMIT may have been sent, so the outcome goes to
    // settlement by the caller, never to a restart here.
    private static void ThrowIfRestartRefused(IPlacementUnitOfWork? unit, int restarts)
    {
        if (unit?.CommitStarted == true || restarts == MaxRestarts)
        {
            throw new PlacementUnavailableException();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any settlement failure is uncertain and maps to the payload-free 503; its detail must not leak.")]
    private static async Task SettleAsync(
        Func<Guid, CancellationToken, Task<Evidence.AttemptOutcome>> settle, Guid attempt, CancellationToken cancellationToken)
    {
        Evidence.AttemptOutcome outcome;
        try
        {
            outcome = await settle(attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new PlacementUnavailableException();
        }

        // Only a sealed commit or a proven rollback settles the predecessor; pending, excluded, uncertain and any
        // undefined value leave its conflicts blocked, so the request ends now rather than spending the budget.
        if (outcome is not (Evidence.AttemptOutcome.CommittedSealed or Evidence.AttemptOutcome.ProvenRolledBack))
        {
            throw new PlacementUnavailableException();
        }
    }
}
