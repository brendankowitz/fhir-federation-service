namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Runs a placement unit body under a declared lock set and restarts it from scratch under a wider set when the
/// body discovers an undeclared dependency.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt opens a fresh unit with <see cref="IPlacementCatalog.BeginAsync"/>, which returns only after it holds
/// shared F, has verified the activation and database, and holds every lock in the set. The body then runs in full.
/// When it throws <see cref="PlacementLockWideningRequiredException"/>, the runner disposes the unit (rolling it back
/// and releasing every lock), opens a new unit under the union of the held set and
/// <see cref="PlacementLockWideningRequiredException.Required"/>, and runs the whole body again: every read, decision,
/// authorization and provisional mutation repeats. Locks are never widened while held.
/// </para>
/// <para>
/// <b>What survives a restart.</b> Only values the caller froze outside the body, such as the request fingerprint,
/// allocated POST identifiers and frozen transaction mappings. Snapshots, provisional results, locked-read proofs
/// and attempt GUIDs never survive; each unit assigns its own attempt GUID.
/// </para>
/// <para>
/// <b>Bounds.</b> At most <see cref="MaxRestarts"/> restarts follow the first attempt, all under the caller's
/// cancellation and deadline; one more widening request throws a payload-free
/// <see cref="PlacementUnavailableException"/> (503). Only the widening exception restarts, and only before
/// <see cref="IPlacementUnitOfWork.CommitStarted"/>, which the runner reads before disposing the unit: once commit has
/// begun COMMIT may have been sent, so a widening
/// request then also throws the payload-free 503 and the caller settles; it never restarts. Every other exception,
/// including <see cref="PlacementConflictException"/>, <see cref="PlacementUnavailableException"/> from an uncertain
/// COMMIT (which goes to settlement, never to restart) and <see cref="OperationCanceledException"/>, propagates after
/// the unit is disposed.
/// </para>
/// <para>
/// <b>Pending membership.</b> A body that finds an unsealed predecessor ends its unit, settles the whole predecessor
/// in a separate unit under fresh F and all of that predecessor's manifest K (see
/// <see cref="Evidence.IEvidenceRecovery.SettleAsync"/>), then restarts and revalidates. The runner does not settle.
/// </para>
/// <para>
/// <b>Body.</b> The body does SQL and Blob evidence work only: no shard I/O, no dispatch, publication or
/// acknowledgement. Its result leaves the body only after the unit reported confirmed commit and verified seal, or
/// when the unit made no effective change.
/// </para>
/// </remarks>
public static class PlacementUnitRunner
{
    /// <summary>The number of restarts allowed after the first attempt.</summary>
    public const int MaxRestarts = 3;

    /// <summary>Runs <paramref name="body"/> in a unit under <paramref name="initial"/>, restarting on widening.</summary>
    /// <typeparam name="T">The body's result.</typeparam>
    /// <param name="catalog">The catalog that opens each unit.</param>
    /// <param name="initial">The lock set the first attempt declares.</param>
    /// <param name="body">The unit body; it receives the open unit and <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">Cancels before each attempt, and is passed to the catalog and the body.</param>
    /// <returns>The result of the attempt that completed.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The body still required widening after <see cref="MaxRestarts"/> restarts, or required it after
    /// <see cref="IPlacementUnitOfWork.CommitStarted"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<T> RunAsync<T>(
        IPlacementCatalog catalog,
        PlacementLockSet initial,
        Func<IPlacementUnitOfWork, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(body);

        PlacementLockSet locks = initial;
        for (int restarts = 0; ; restarts++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool commitStarted = false;
            try
            {
                IPlacementUnitOfWork unit = await catalog.BeginAsync(locks, cancellationToken).ConfigureAwait(false);
                await using (unit.ConfigureAwait(false))
                {
                    try
                    {
                        return await body(unit, cancellationToken).ConfigureAwait(false);
                    }
                    catch (PlacementLockWideningRequiredException)
                    {
                        // Read the phase while the unit is live; a disposed provider need not answer.
                        commitStarted = unit.CommitStarted;
                        throw;
                    }
                }
            }
            catch (PlacementLockWideningRequiredException widening)
            {
                // Once commit has begun, COMMIT may have been sent: the outcome is uncertain and goes to settlement.
                if (commitStarted || restarts == MaxRestarts)
                {
                    throw new PlacementUnavailableException();
                }

                locks = locks.Union(widening.Required);
            }
        }
    }
}
