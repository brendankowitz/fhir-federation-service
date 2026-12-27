using System.Collections.Frozen;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// Opens the migration connection, retrying a transient failure a bounded number of times.
/// </summary>
/// <remarks>
/// The migration connection sets <c>ConnectRetryCount=0</c> so that a broken session is never silently replaced by one
/// without the applock. That also turns off SqlClient's retry of a failed open, which this restores for the open alone. It
/// runs before the applock or any transaction exists, so a retry can never lose either; nothing after the open is retried.
/// </remarks>
internal static class ConnectionOpener
{
    // The waits before the second and third attempts.
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    // Errors after which a later open can succeed: the database or service is briefly unavailable, busy or throttled
    // (4060, 40197, 40501, 40613, 49918-49920, 10928, 10929), or the network failed or timed out (-2, 233, 10053, 10054, 10060).
    private static readonly FrozenSet<int> TransientNumbers =
        new[] { 4060, 40197, 40501, 40613, 49918, 49919, 49920, 10928, 10929, -2, 233, 10053, 10054, 10060 }.ToFrozenSet();

    /// <summary>Opens <paramref name="connection"/>, making at most three attempts when each failure is transient.</summary>
    /// <param name="connection">A closed connection.</param>
    /// <param name="cancellationToken">Cancels an attempt or the wait between attempts; cancellation is never retried.</param>
    /// <returns>A task that completes when the connection is open.</returns>
    /// <exception cref="SqlException">A failure that is not transient, or the third transient failure.</exception>
    public static Task OpenAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        OpenAsync(connection.OpenAsync, IsTransient, TimeProvider.System, cancellationToken);

    /// <summary>
    /// The retry loop of <see cref="OpenAsync(SqlConnection, CancellationToken)"/>, over any open, classifier and clock.
    /// </summary>
    /// <remarks>
    /// The classifier is a parameter only because a <see cref="SqlException"/> cannot be constructed outside SqlClient;
    /// tests pass their own exception and classifier, and production always passes <see cref="IsTransient(Exception)"/>.
    /// </remarks>
    /// <param name="open">Makes one attempt to open the connection.</param>
    /// <param name="isTransient">Whether a later attempt can succeed after a failed one.</param>
    /// <param name="time">The clock the waits between attempts run on.</param>
    /// <param name="cancellationToken">Cancels an attempt or the wait between attempts; cancellation is never retried.</param>
    /// <returns>A task that completes when an attempt succeeds.</returns>
    /// <exception cref="Exception">A failure that is not transient, or the third transient failure, as thrown.</exception>
    internal static async Task OpenAsync(
        Func<CancellationToken, Task> open,
        Func<Exception, bool> isTransient,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await open(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (
                attempt < Backoff.Length && !cancellationToken.IsCancellationRequested && isTransient(error))
            {
                await Task.Delay(Backoff[attempt], time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Whether a later open can succeed after <paramref name="number"/>, a SQL Server or network error number.</summary>
    /// <param name="number">The <see cref="SqlError.Number"/> of an error.</param>
    /// <returns><see langword="true"/> when the error is transient.</returns>
    public static bool IsTransient(int number) => TransientNumbers.Contains(number);

    // Only a SqlException is classified; anything else, including cancellation, fails at once.
    internal static bool IsTransient(Exception error) =>
        error is SqlException sql && sql.Errors.Cast<SqlError>().Any(item => IsTransient(item.Number));
}
