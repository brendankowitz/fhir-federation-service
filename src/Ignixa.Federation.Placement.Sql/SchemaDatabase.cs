using System.Collections.Immutable;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// The SQL the runner and the verifier send. Every statement here is read-only except <see cref="ExecuteScriptAsync"/>
/// and <see cref="RecordAsync"/>, and each runs on the caller's connection and, when given, transaction.
/// </summary>
internal static class SchemaDatabase
{
    /// <summary>The history table's two-part name, as <c>OBJECT_ID</c> takes it.</summary>
    internal const string HistoryTable = "[control].[SchemaMigration]";

    /// <summary>The history table's name within the control schema, unquoted.</summary>
    internal const string HistoryTableName = "SchemaMigration";

    /// <summary>The history columns <see cref="ReadHistoryAsync"/> decodes, in the order it selects them.</summary>
    internal static readonly ImmutableArray<string> HistoryColumns = ["Set", "Version", "Name", "Sha256", "Sequence"];

    /// <summary>Reads <c>DB_NAME()</c>: the database the server put the session in, spelled as the server stores it.</summary>
    public static async Task<string> ReadDatabaseNameAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        (await ScalarAsync(connection, transaction: null, "SELECT ISNULL(DB_NAME(), N'');", cancellationToken).ConfigureAwait(false)) as string
        ?? string.Empty;

    /// <summary>Reads the database's READ_COMMITTED_SNAPSHOT setting; <see langword="null"/> when the row is not visible.</summary>
    /// <remarks>A connection can always see its own database's row in <c>sys.databases</c>, so this needs no grant.</remarks>
    public static async Task<bool?> ReadCommittedSnapshotAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(
            connection,
            transaction: null,
            "SELECT [is_read_committed_snapshot_on] FROM [sys].[databases] WHERE [database_id] = DB_ID();",
            cancellationToken).ConfigureAwait(false);
        return value is bool on ? on : null;
    }

    /// <summary>
    /// Reads the database's <c>delayed_durability</c> setting (0 DISABLED, 1 ALLOWED, 2 FORCED); <see langword="null"/> when
    /// the row is not visible.
    /// </summary>
    public static async Task<int?> ReadDelayedDurabilityAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        await ScalarAsync(
            connection,
            transaction: null,
            "SELECT CAST([delayed_durability] AS int) FROM [sys].[databases] WHERE [database_id] = DB_ID();",
            cancellationToken).ConfigureAwait(false) as int?;

    /// <summary>Returns whether the session's user is a member of <c>db_owner</c>, the migrator role.</summary>
    public static async Task<bool> IsMigratorAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(connection, transaction: null, "SELECT IS_ROLEMEMBER(N'db_owner');", cancellationToken)
            .ConfigureAwait(false);
        return value is int member && member == 1;
    }

    /// <summary>Returns whether the history table exists and is visible to the session.</summary>
    public static async Task<bool> HistoryExistsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(
            connection,
            transaction,
            $"SELECT OBJECT_ID(N'{HistoryTable}', N'U');",
            cancellationToken).ConfigureAwait(false);
        return value is int;
    }

    /// <summary>Reads every history row, or <see langword="null"/> when the history table does not exist or is not visible.</summary>
    public static async Task<IReadOnlyList<AppliedMigration>?> ReadHistoryAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await HistoryExistsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using SqlCommand command = Command(
            connection,
            transaction: null,
            $"SELECT {string.Join(", ", HistoryColumns.Select(column => $"[{column}]"))} FROM {HistoryTable};");
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<AppliedMigration>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            byte[] sha256 = await reader.GetFieldValueAsync<byte[]>(3, cancellationToken).ConfigureAwait(false);
            rows.Add(new AppliedMigration(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), [.. sha256], reader.GetInt64(4)));
        }

        return rows;
    }

    /// <summary>Returns whether the session holds <c>VIEW DEFINITION</c> on <paramref name="schema"/>.</summary>
    /// <remarks>
    /// Without <c>VIEW DEFINITION</c>, <c>sys.columns</c> silently omits tables the identity has no permission on, and the
    /// collation check would pass on what it cannot see. A schema that does not exist also reads as not visible. The
    /// permission is checked on the schema only, so it does not prove that every object in it is visible: an
    /// object-level <c>DENY</c> still hides that object.
    /// </remarks>
    public static async Task<bool> CanViewDefinitionAsync(
        SqlConnection connection,
        string schema,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(
            connection,
            transaction: null,
            "SELECT HAS_PERMS_BY_NAME(@schema, N'SCHEMA', N'VIEW DEFINITION');",
            cancellationToken,
            new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema }).ConfigureAwait(false);
        return value is int granted && granted == 1;
    }

    /// <summary>
    /// Lists the visible character columns in <paramref name="schemas"/> whose collation is not <c>_BIN2</c> or
    /// <c>_BIN2_UTF8</c>, as <c>[schema].[object].[column] (collation)</c>. It covers the columns of tables, views,
    /// table-valued functions and user-defined table types, the objects whose columns can hold or carry an identity.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindNonBinaryColumnsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        IEnumerable<string> schemas,
        CancellationToken cancellationToken)
    {
        // Set names are lowercase letters and digits, so a comma never occurs inside one. Schemas are matched by id, not
        // by name: SCHEMA_ID resolves under the catalog collation, which can differ from the database collation that
        // STRING_SPLIT's values carry (contained databases, or Azure SQL with CATALOG_COLLATION), so comparing the
        // names directly is a collation conflict there. A table type's columns hang off its type_table_object_id, whose
        // sys.objects row has a generated name, so table types take their name and schema from sys.table_types.
        await using SqlCommand command = Command(
            connection,
            transaction,
            """
            SELECT [s].[name], [o].[name], [c].[name], [c].[collation_name]
            FROM [sys].[columns] AS [c]
            JOIN
            (
                SELECT [object_id], [schema_id], [name] FROM [sys].[objects] WHERE [type] IN ('U', 'V', 'IF', 'TF')
                UNION ALL
                SELECT [type_table_object_id], [schema_id], [name] FROM [sys].[table_types]
            ) AS [o] ON [o].[object_id] = [c].[object_id]
            JOIN [sys].[schemas] AS [s] ON [s].[schema_id] = [o].[schema_id]
            WHERE [c].[collation_name] IS NOT NULL
              AND [o].[schema_id] IN (SELECT SCHEMA_ID([value]) FROM STRING_SPLIT(@schemas, N','))
            ORDER BY [s].[name], [o].[name], [c].[column_id];
            """);
        command.Parameters.Add(new SqlParameter("@schemas", SqlDbType.NVarChar, -1) { Value = string.Join(',', schemas) });
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var violations = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string collation = reader.GetString(3);
            if (!collation.EndsWith("_BIN2", StringComparison.OrdinalIgnoreCase)
                && !collation.EndsWith("_BIN2_UTF8", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"[{reader.GetString(0)}].[{reader.GetString(1)}].[{reader.GetString(2)}] ({collation})");
            }
        }

        return violations;
    }

    /// <summary>
    /// Takes the session-owned exclusive migration applock, waiting up to <paramref name="timeout"/>, and returns
    /// <c>sp_getapplock</c>'s result: 0 or 1 when granted, negative when not.
    /// </summary>
    public static async Task<int> GetMigrationLockAsync(
        SqlConnection connection,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        int milliseconds = PlacementMigrationOptions.Milliseconds(timeout);
        await using SqlCommand command = Command(
            connection,
            transaction: null,
            """
            DECLARE @result int;
            EXEC @result = [sys].[sp_getapplock]
                @Resource = @resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Session',
                @LockTimeout = @timeout,
                @DbPrincipal = N'db_owner';
            SELECT @result;
            """);
        command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = PlacementSchema.LockResource });
        command.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = milliseconds });

        // The server enforces the lock timeout; the command timeout only bounds a server that stops answering.
        command.CommandTimeout = (milliseconds / 1000) + 30;
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is int result ? result : -999;
    }

    /// <summary>Releases the session-owned migration applock.</summary>
    public static async Task ReleaseMigrationLockAsync(SqlConnection connection)
    {
        await using SqlCommand command = Command(
            connection,
            transaction: null,
            """
            EXEC [sys].[sp_releaseapplock]
                @Resource = @resource,
                @LockOwner = N'Session',
                @DbPrincipal = N'db_owner';
            """);
        command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = PlacementSchema.LockResource });
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Returns whether this session still holds the migration applock exclusively.</summary>
    /// <remarks>
    /// The lock belongs to the session, so it is gone if the session was replaced, or if a script released it, even
    /// though the connection object looks the same.
    /// </remarks>
    public static async Task<bool> HoldsMigrationLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        object? mode = await ScalarAsync(
            connection,
            transaction,
            "SELECT APPLOCK_MODE(N'db_owner', @resource, N'Session');",
            cancellationToken,
            new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = PlacementSchema.LockResource }).ConfigureAwait(false);
        return mode is string held && string.Equals(held, "Exclusive", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads <c>CURRENT_TRANSACTION_ID()</c>, which identifies the open transaction: a script that commits or rolls back
    /// the runner's and begins another leaves <c>@@TRANCOUNT</c> and <c>XACT_STATE()</c> at 1, but not this.
    /// </summary>
    public static async Task<long> ReadTransactionIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken) =>
        (long)(await ScalarAsync(connection, transaction, "SELECT CURRENT_TRANSACTION_ID();", cancellationToken)
            .ConfigureAwait(false))!;

    /// <summary>
    /// Reads the session's transaction count, <c>XACT_STATE()</c>, current database and transaction id, to prove a script
    /// left the session as the runner set it up: the same open, committable transaction on the migration database.
    /// </summary>
    public static async Task<(int TransactionCount, int TransactionState, string Database, long TransactionId)> ReadSessionStateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = Command(
            connection,
            transaction,
            "SELECT @@TRANCOUNT, CONVERT(int, XACT_STATE()), ISNULL(DB_NAME(), N''), CURRENT_TRANSACTION_ID();");
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3));
    }

    /// <summary>
    /// Sends <c>SET XACT_ABORT ON</c> and <c>SET LOCK_TIMEOUT</c>, then the script as its own batch, unchanged. Any error
    /// then dooms the transaction, so a failed script leaves neither partial DDL nor a history row, and a statement that
    /// waits longer than <paramref name="statementLockTimeout"/> for a lock fails rather than holding the applock forever.
    /// </summary>
    public static async Task ExecuteScriptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        MigrationScript script,
        TimeSpan statementLockTimeout,
        CancellationToken cancellationToken)
    {
        // SET LOCK_TIMEOUT takes a literal; the value is a validated int.
        string setup = string.Create(
            CultureInfo.InvariantCulture,
            $"SET XACT_ABORT ON; SET LOCK_TIMEOUT {PlacementMigrationOptions.Milliseconds(statementLockTimeout)};");
        await using (SqlCommand session = Command(connection, transaction, setup))
        {
            await session.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using SqlCommand command = Command(connection, transaction, script.Text);

        // DDL on a large table may run long; cancellation, not a timeout, bounds a migration.
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Inserts the history row for <paramref name="script"/> in <paramref name="transaction"/>.</summary>
    public static async Task RecordAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        MigrationScript script,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = Command(
            connection,
            transaction,
            $"""
            INSERT INTO {HistoryTable} ([Set], [Version], [Name], [Sha256], [AppliedAtUtc])
            VALUES (@set, @version, @name, @sha256, SYSUTCDATETIME());
            """);
        command.Parameters.Add(new SqlParameter("@set", SqlDbType.VarChar, MigrationCatalog.MaxSetNameLength) { Value = script.Set });
        command.Parameters.Add(new SqlParameter("@version", SqlDbType.Int) { Value = script.Version });
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, MigrationScript.MaxNameLength) { Value = script.Name });
        command.Parameters.Add(new SqlParameter("@sha256", SqlDbType.Binary, 32) { Value = script.Sha256.ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string text,
        CancellationToken cancellationToken,
        params SqlParameter[] parameters)
    {
        await using SqlCommand command = Command(connection, transaction, text);
        command.Parameters.AddRange(parameters);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DBNull ? null : value;
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Text is either a constant here or an embedded migration script compiled into this assembly; values are parameters.")]
    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string text) =>
        new(text, connection, transaction);
}
