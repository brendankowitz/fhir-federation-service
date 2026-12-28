using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// Runs one evidence store call under a bound: the one bounded evidence-call helper of this assembly.
/// </summary>
/// <remarks>
/// The bound covers only the task the store returns, which is why <see cref="IEvidenceWriter"/> requires its
/// implementations to return promptly and never block before their first await. A call whose task is still running at the
/// bound is abandoned, whether or not the store honours cancellation, and its outcome, whenever it comes, is observed and
/// dropped, so a late fault never surfaces as an <see cref="TaskScheduler.UnobservedTaskException"/>.
/// </remarks>
internal static class BoundedEvidenceCall
{
    /// <summary>Runs <paramref name="call"/>, bounded by <paramref name="bound"/>.</summary>
    /// <param name="call">The store call, given a token cancelled at the bound or by the caller.</param>
    /// <param name="bound">How long the returned task may run.</param>
    /// <param name="cancellationToken">The caller's own cancellation.</param>
    /// <returns>The call's result.</returns>
    /// <exception cref="OperationCanceledException">The caller's own token was cancelled.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The bound passed, or the call was cancelled by anything but the caller (the store's own timeout or cancellation
    /// included).
    /// </exception>
    /// <remarks>Any other failure of the call propagates unchanged; a caller that needs it as 503 maps it itself.</remarks>
    internal static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, TimeSpan bound, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(bound);
        Task<T>? pending = null;
        try
        {
            pending = call(deadline.Token);
            return await pending.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Observe(pending);
            throw new PlacementUnavailableException();
        }
        catch
        {
            Observe(pending);
            throw;
        }
    }

    // A call given up on: its outcome, whenever it comes, is observed and dropped.
    private static void Observe(Task? abandoned) =>
        abandoned?.ContinueWith(
            static late => _ = late.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
