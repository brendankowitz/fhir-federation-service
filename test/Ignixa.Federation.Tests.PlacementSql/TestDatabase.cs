using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>A database one test owns, dropped when the test ends. Helpers run as <c>sa</c> unless they say otherwise.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly SqlServerContainer _server;

    internal TestDatabase(SqlServerContainer server, string name)
    {
        _server = server;
        Name = name;
        ConnectionString = server.ConnectionString(name);
    }

    /// <summary>Gets the database's name.</summary>
    public string Name { get; }

    /// <summary>Gets an <c>sa</c> connection string for the database: the migrator in most tests.</summary>
    public string ConnectionString { get; }

    /// <summary>Gets a connection string for a contained user of this database.</summary>
    public string ConnectionStringFor(string user, string password) => _server.ConnectionString(Name, user, password);

    /// <summary>Runs <paramref name="sql"/> as <c>sa</c>, with optional parameters.</summary>
    public async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, sql, parameters);
    }

    /// <summary>Runs <paramref name="sql"/> as <c>sa</c> and returns the first column of the first row.</summary>
    public async Task<T> ScalarAsync<T>(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using SqlCommand command = Command(connection, sql);
        command.Parameters.AddRange(parameters);
        object? value = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return (T)value!;
    }

    /// <summary>Runs <paramref name="sql"/> as <c>sa</c> and returns the first column of every row, as strings.</summary>
    public async Task<IReadOnlyList<string>> ColumnAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using SqlCommand command = Command(connection, sql);
        command.Parameters.AddRange(parameters);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var values = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return values;
    }

    /// <summary>
    /// Returns the history as <c>set/version name sha256 sequence appliedAtUtc</c> lines in key order, to prove a refused
    /// call changed nothing; empty when the history table does not exist.
    /// </summary>
    public async Task<IReadOnlyList<string>> HistoryAsync()
    {
        if (!await ExistsAsync("[control].[SchemaMigration]"))
        {
            return [];
        }

        return await ColumnAsync(
            """
            SELECT CONCAT([Set], '/', [Version], ' ', [Name], ' ', CONVERT(varchar(64), [Sha256], 2), ' ', [Sequence], ' ', CONVERT(varchar(33), [AppliedAtUtc], 126))
            FROM [control].[SchemaMigration]
            ORDER BY [Set], [Version];
            """);
    }

    /// <summary>Returns the applied scripts as <c>set/version</c>, in key order.</summary>
    public Task<IReadOnlyList<string>> AppliedAsync() =>
        ColumnAsync("SELECT CONCAT([Set], '/', [Version]) FROM [control].[SchemaMigration] ORDER BY [Set], [Version];");

    /// <summary>Returns whether a table, view or procedure with the two-part <paramref name="name"/> exists.</summary>
    public async Task<bool> ExistsAsync(string name) =>
        await ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(@name) IS NULL THEN 0 ELSE 1 END;", new SqlParameter("@name", name)) == 1;

    /// <summary>Returns whether the schema exists.</summary>
    public async Task<bool> SchemaExistsAsync(string schema) =>
        await ScalarAsync<int>("SELECT CASE WHEN SCHEMA_ID(@schema) IS NULL THEN 0 ELSE 1 END;", new SqlParameter("@schema", schema)) == 1;

    public async ValueTask DisposeAsync()
    {
        // ROLLBACK IMMEDIATE below disconnects every session in the database, pooled or not. Clear only this database's own
        // pool, never every pool in the process: tests running in parallel hold idle pooled connections they rely on (a
        // relay test arms on its warmed connection), and clearing them would make those tests reconnect mid-scenario.
        using (var own = new SqlConnection(ConnectionString))
        {
            SqlConnection.ClearPool(own);
        }

        await using var master = new SqlConnection(_server.ConnectionString("master"));
        await master.OpenAsync(CancellationToken.None);
        await ExecuteAsync(master, $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}];");
    }

    internal static async Task ExecuteAsync(SqlConnection connection, string sql, params SqlParameter[] parameters)
    {
        await using SqlCommand command = Command(connection, sql);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test-authored SQL; database names are generated GUIDs and values are parameters.")]
    private static SqlCommand Command(SqlConnection connection, string sql) => new(sql, connection);
}
