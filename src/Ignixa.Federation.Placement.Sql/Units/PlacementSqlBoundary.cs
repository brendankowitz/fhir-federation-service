using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The boundary around SqlClient I/O: SqlClient's non-SQL failures, an <see cref="InvalidOperationException"/> (a broken
/// or closed connection, a reader already open, an exhausted pool, a disposed object) or a cancellation the caller did not
/// ask for, become a payload-free <see cref="PlacementUnavailableException"/>. The caller's own cancellation stays an
/// <see cref="OperationCanceledException"/>, and anything else passes through as itself.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule is by origin, not by message.</b> Wrap only SqlClient I/O, so every
/// <see cref="InvalidOperationException"/> and <see cref="OperationCanceledException"/> inside the boundary is SqlClient's.
/// Never wrap a unit's members (its "no longer usable" refusal is an <see cref="InvalidOperationException"/> too) or a
/// deliberate refusal, such as a check on what a statement returned: decide those outside, after the I/O returns. A
/// message or source match cannot separate the two (SqlClient's "This SqlTransaction has completed; it is no longer
/// usable." reads like the unit's own).
/// </para>
/// <para>
/// A <see cref="SqlException"/> passes through: it can quote key values, so its caller maps it, and a unit decides a
/// deadlock victim from it. Deadlock handling and dooming a unit stay with the callers; this boundary does neither.
/// </para>
/// </remarks>
internal static class PlacementSqlBoundary
{
    /// <summary>Runs SqlClient I/O under the boundary.</summary>
    /// <typeparam name="T">What the I/O returns.</typeparam>
    /// <param name="sqlIo">SqlClient calls only.</param>
    /// <param name="callerToken">The caller's token: its own cancellation stays an <see cref="OperationCanceledException"/>.</param>
    /// <returns>What <paramref name="sqlIo"/> returned.</returns>
    /// <exception cref="PlacementUnavailableException">SqlClient failed other than by a SQL error, or was cancelled by something other than the caller.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal static async Task<T> RunAsync<T>(Func<Task<T>> sqlIo, CancellationToken callerToken)
    {
        try
        {
            return await sqlIo().ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is InvalidOperationException or OperationCanceledException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>Runs SqlClient I/O that returns nothing under the boundary.</summary>
    /// <param name="sqlIo">SqlClient calls only.</param>
    /// <param name="callerToken">The caller's token: its own cancellation stays an <see cref="OperationCanceledException"/>.</param>
    /// <returns>A task that completes when <paramref name="sqlIo"/> has.</returns>
    /// <exception cref="PlacementUnavailableException">SqlClient failed other than by a SQL error, or was cancelled by something other than the caller.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal static Task RunAsync(Func<Task> sqlIo, CancellationToken callerToken) =>
        RunAsync(
            async () =>
            {
                await sqlIo().ConfigureAwait(false);
                return true;
            },
            callerToken);
}
