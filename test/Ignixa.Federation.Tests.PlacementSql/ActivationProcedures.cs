using System.Data;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Calls the recovery identity's gate procedures (vNext A3.4a-2) as a caller must: inside a transaction, with
/// <c>ExecuteNonQuery</c>, reading the outcome only from the <c>@gateVersion</c> OUTPUT parameter and ignoring any result
/// set.
/// </summary>
internal static class ActivationProcedures
{
    /// <summary>Runs <c>[unit].[BootstrapActivation]</c> and returns its <c>@gateVersion</c>; a null argument is sent as a typed NULL.</summary>
    public static async Task<long?> BootstrapAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid? transitionId, Guid? activationId, string? databaseName, string? keyId, CancellationToken cancellationToken = default)
    {
        await using var command = new SqlCommand("[unit].[BootstrapActivation]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(Id("@transitionId", transitionId));
        command.Parameters.Add(Id("@activationId", activationId));
        command.Parameters.Add(Text("@databaseName", databaseName));
        command.Parameters.Add(Text("@keyId", keyId));
        return await RunAsync(command, cancellationToken);
    }

    /// <summary>Runs <c>[unit].[CloseActivation]</c> and returns its <c>@gateVersion</c>; a null argument is sent as a typed NULL.</summary>
    public static async Task<long?> CloseAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid? transitionId,
        Guid? activationId,
        Guid? recoveryId,
        long? expectedGateVersion,
        string? databaseName,
        CancellationToken cancellationToken = default)
    {
        await using var command = new SqlCommand("[unit].[CloseActivation]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(Id("@transitionId", transitionId));
        command.Parameters.Add(Id("@activationId", activationId));
        command.Parameters.Add(Id("@recoveryId", recoveryId));
        command.Parameters.Add(new SqlParameter("@expectedGateVersion", SqlDbType.BigInt) { Value = expectedGateVersion is { } version ? version : DBNull.Value });
        command.Parameters.Add(Text("@databaseName", databaseName));
        return await RunAsync(command, cancellationToken);
    }

    private static SqlParameter Id(string name, Guid? value) =>
        new(name, SqlDbType.UniqueIdentifier) { Value = value is { } id ? id : DBNull.Value };

    // nvarchar(max), so a long argument reaches the procedure whole and is refused there, never cut here.
    private static SqlParameter Text(string name, string? value) =>
        new(name, SqlDbType.NVarChar, -1) { Value = value is null ? DBNull.Value : value };

    /// <summary>Runs <paramref name="call"/> in its own committed transaction as the given connection string's identity.</summary>
    public static async Task<long?> InTransactionAsync(string connectionString, Func<SqlConnection, SqlTransaction, Task<long?>> call)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        long? version = await call(connection, transaction);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        return version;
    }

    /// <summary>
    /// Cancels <paramref name="call"/> if it is still pending and waits for it to end, observing but not rethrowing its
    /// outcome, so its connection is idle before the caller disposes the transaction and the connection. A test runs it in
    /// a <c>finally</c> around a pending call, so the first failure surfaces rather than a disposal error.
    /// </summary>
    public static async Task DrainAsync(Task call, CancellationTokenSource cancel)
    {
        if (!call.IsCompleted)
        {
            await cancel.CancelAsync();
        }

        await call.ContinueWith(ended => _ = ended.Exception, TaskScheduler.Default);
    }

    private static async Task<long?> RunAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, cancellationToken);
        var version = new SqlParameter("@gateVersion", SqlDbType.BigInt) { Direction = ParameterDirection.Output };
        command.Parameters.Add(version);
        await command.ExecuteNonQueryAsync(linked.Token);
        return version.Value is long value ? value : null;
    }
}
