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
    /// <summary>Runs <c>[unit].[BootstrapActivation]</c> and returns its <c>@gateVersion</c>.</summary>
    public static async Task<long?> BootstrapAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid transitionId, Guid activationId, string databaseName, string keyId)
    {
        await using var command = new SqlCommand("[unit].[BootstrapActivation]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(new SqlParameter("@transitionId", transitionId));
        command.Parameters.Add(new SqlParameter("@activationId", activationId));
        // Sizes are left to SqlClient, so a long argument reaches the procedure whole and is refused there, not cut here.
        command.Parameters.Add(new SqlParameter("@databaseName", databaseName));
        command.Parameters.Add(new SqlParameter("@keyId", keyId));
        return await RunAsync(command);
    }

    /// <summary>Runs <c>[unit].[CloseActivation]</c> and returns its <c>@gateVersion</c>.</summary>
    public static async Task<long?> CloseAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid transitionId, Guid activationId, Guid recoveryId, long expectedGateVersion)
    {
        await using var command = new SqlCommand("[unit].[CloseActivation]", connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(new SqlParameter("@transitionId", transitionId));
        command.Parameters.Add(new SqlParameter("@activationId", activationId));
        command.Parameters.Add(new SqlParameter("@recoveryId", recoveryId));
        command.Parameters.Add(new SqlParameter("@expectedGateVersion", expectedGateVersion));
        return await RunAsync(command);
    }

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

    private static async Task<long?> RunAsync(SqlCommand command)
    {
        var version = new SqlParameter("@gateVersion", SqlDbType.BigInt) { Direction = ParameterDirection.Output };
        command.Parameters.Add(version);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return version.Value is long value ? value : null;
    }
}
