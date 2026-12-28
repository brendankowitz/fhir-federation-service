using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The one mapping of a failure on a placement SQL path to what its caller may see: SqlClient's own failures never leave
/// as they are, because a <see cref="SqlException"/> can quote key values and an <see cref="InvalidOperationException"/>
/// from SqlClient reports its internal state (an exhausted pool, a broken connection, a completed transaction).
/// </summary>
internal static class PlacementSqlFailures
{
    private static readonly System.Reflection.Assembly SqlClient = typeof(SqlConnection).Assembly;

    /// <summary>Returns the exception to throw for <paramref name="exception"/>.</summary>
    /// <param name="exception">The failure caught.</param>
    /// <param name="callerToken">The caller's own cancellation token.</param>
    /// <returns>
    /// <list type="bullet">
    /// <item>An <see cref="OperationCanceledException"/> when the caller's token is cancelled, which is the caller's own
    /// cancellation: <paramref name="exception"/> itself, or, for a SqlClient failure, a new one for that token.</item>
    /// <item>A payload-free <see cref="PlacementUnavailableException"/> for a cancellation that is not the caller's own (a
    /// store's or protector's own timeout or cancellation), a <see cref="SqlException"/>, or an
    /// <see cref="InvalidOperationException"/> SqlClient raised.</item>
    /// <item><paramref name="exception"/> itself for anything else, including an <see cref="InvalidOperationException"/>
    /// raised by this code, such as a doomed unit's: it stays distinguishable from SqlClient's.</item>
    /// </list>
    /// When the result is <paramref name="exception"/> itself, rethrow it with <c>throw;</c> to keep its stack.
    /// </returns>
    /// <remarks>
    /// An <see cref="InvalidOperationException"/> is SqlClient's when the method that threw it is in SqlClient's assembly.
    /// One SqlClient raised without ever throwing it from its own code (so with no SqlClient frame) would pass through
    /// unchanged.
    /// </remarks>
    internal static Exception Translate(Exception exception, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        bool fromSqlClient = exception is SqlException
            || (exception is InvalidOperationException && exception.TargetSite?.Module.Assembly == SqlClient);
        return exception switch
        {
            OperationCanceledException when callerToken.IsCancellationRequested => exception,
            OperationCanceledException => new PlacementUnavailableException(),
            _ when fromSqlClient && callerToken.IsCancellationRequested => new OperationCanceledException(callerToken),
            _ when fromSqlClient => new PlacementUnavailableException(),
            _ => exception,
        };
    }
}
