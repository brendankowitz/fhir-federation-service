using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// Applies and verifies the placement store's forward-only schema. There is no repair, no down script and no automatic
/// fix: every mismatch the checks can see, in the applied history, the binary-collation rule or READ_COMMITTED_SNAPSHOT,
/// is refused. They do not compare table structure (see <see cref="VerifyAsync(string, CancellationToken)"/>). A refused
/// Verify changes nothing. A refused Migrate applies nothing further, but scripts committed earlier in the run stay applied.
/// </summary>
/// <remarks>
/// <para>
/// Migration is a deployment step run by a migrator identity after writers stop and before the new version starts. This
/// runner requires the migrator to be a member of <c>db_owner</c>: it checks the membership first, and its applock uses
/// the <c>db_owner</c> principal. SQL Server itself needs less for the DDL. A host never migrates on startup; it calls
/// <see cref="VerifyAsync(string, CancellationToken)"/> with its read-only runtime identity and refuses to serve when
/// verification fails.
/// </para>
/// <para>Both methods are safe to call concurrently: migrators serialize on the applock named <see cref="LockResource"/>.</para>
/// </remarks>
public static class PlacementSchema
{
    /// <summary>The database applock every migrator takes, exclusively and session-owned, before reading the history.</summary>
    public const string LockResource = "Ignixa.Federation/migrate";

    /// <summary>
    /// Applies the scripts this binary embeds that the database has not yet applied, in set order and then version order.
    /// Each script commits atomically with its history row.
    /// </summary>
    /// <param name="connectionString">
    /// A migrator identity's connection string. The runner opens its own unpooled connection from it, so closing that
    /// connection always ends the session and releases the applock.
    /// </param>
    /// <param name="options">The applock and statement lock timeouts; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels waiting for the lock or running a script; the running script rolls back.</param>
    /// <returns>The applied scripts' identifiers, such as <c>control/0001_control_schema</c>, in order; empty when current.</returns>
    /// <exception cref="PlacementSchemaException">
    /// The identity is not a migrator, READ_COMMITTED_SNAPSHOT is off, the history shows drift, a newer database or a broken
    /// history, a character column is not _BIN2, a script changed its transaction or database (including ending the
    /// runner's transaction and beginning another), or the session lost the applock. Nothing further is applied; scripts
    /// committed earlier in the same run stay applied, and a script that ended the runner's transaction itself may leave
    /// work committed without a history row.
    /// </exception>
    /// <exception cref="PlacementMigrationLockException">The applock was not granted, usually because another migrator held it for the whole timeout.</exception>
    /// <exception cref="SqlException">
    /// A script or the connection failed, including a statement that waited longer than
    /// <see cref="PlacementMigrationOptions.StatementLockTimeout"/> for a lock (error 1222); that script's transaction rolled
    /// back. The exception is a connection loss while a script commits: the commit may have succeeded, so read the history
    /// again, with <see cref="VerifyAsync(string, CancellationToken)"/> or by rerunning this method, rather than assume
    /// the script failed.
    /// </exception>
    public static Task<IReadOnlyList<string>> MigrateAsync(
        string connectionString,
        PlacementMigrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return MigrateAsync(MigrationCatalog.Default, connectionString, options ?? new PlacementMigrationOptions(), cancellationToken);
    }

    /// <summary>
    /// Checks, read-only, the applied history and the rules this binary can check: every embedded script is applied with
    /// the same checksum, in order, and nothing else is; READ_COMMITTED_SNAPSHOT is on; and every character column in a
    /// registered schema compares exactly (_BIN2).
    /// </summary>
    /// <remarks>
    /// It does not prove the tables are unaltered: it compares no columns, keys, constraints or indexes against what the
    /// scripts create. A structural check against a clean-install manifest is a required follow-up (issue #97) before the
    /// ledger is used.
    /// </remarks>
    /// <param name="connectionString">
    /// The runtime identity's connection string. It needs <c>SELECT</c> on <c>[control].[SchemaMigration]</c> and
    /// <c>VIEW DEFINITION</c> on each registered schema that has applied scripts.
    /// </param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <exception cref="PlacementSchemaException">The database does not match; <see cref="PlacementSchemaException.Kind"/> says how.</exception>
    /// <exception cref="SqlException">The connection or a metadata query failed.</exception>
    public static Task VerifyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return VerifyAsync(MigrationCatalog.Default, connectionString, cancellationToken);
    }

    /// <summary>Applies <paramref name="catalog"/>; the public overload passes <see cref="MigrationCatalog.Default"/>.</summary>
    /// <param name="catalog">The sets to apply.</param>
    /// <param name="connectionString">A migrator identity's connection string.</param>
    /// <param name="options">The applock and statement lock timeouts.</param>
    /// <param name="cancellationToken">Cancels waiting for the lock or running a script.</param>
    /// <returns>The applied scripts' identifiers, in order.</returns>
    internal static async Task<IReadOnlyList<string>> MigrateAsync(
        MigrationCatalog catalog,
        string connectionString,
        PlacementMigrationOptions options,
        CancellationToken cancellationToken)
    {
        // The applock belongs to the session. Connection resiliency could silently reopen a broken connection as a new
        // session without the lock, so it is off: a broken connection fails the migration instead. Only the open, before
        // the lock exists, is retried.
        var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectRetryCount = 0 };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await ConnectionOpener.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        string database = connection.Database;

        if (!await SchemaDatabase.IsMigratorAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.NotMigrator,
                "Migration needs a migrator identity: a member of db_owner in this database, which this runner requires. The runtime identity can only verify the schema.");
        }

        int lockResult = await SchemaDatabase.GetMigrationLockAsync(connection, options.LockTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (lockResult < 0)
        {
            throw new PlacementMigrationLockException(LockResource, options.LockTimeout, lockResult);
        }

        try
        {
            await RequireReadCommittedSnapshotAsync(connection, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AppliedMigration>? history =
                await SchemaDatabase.ReadHistoryAsync(connection, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<MigrationScript> pending = catalog.Pending(history ?? []);

            // Checked even when nothing is pending, so a column added outside the runner is refused here as in verification.
            await RequireBinaryCollationsAsync(connection, transaction: null, catalog, cancellationToken).ConfigureAwait(false);
            return await ApplyAsync(
                connection,
                catalog,
                database,
                options.StatementLockTimeout,
                pending,
                historyExists: history is not null,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (connection.State == System.Data.ConnectionState.Open)
            {
                try
                {
                    await SchemaDatabase.ReleaseMigrationLockAsync(connection).ConfigureAwait(false);
                }
                catch (Exception error) when (error is SqlException or InvalidOperationException)
                {
                    // The lock may already be gone or the connection broken. The connection is unpooled, so disposing it
                    // ends the session, which releases the lock regardless; the original failure, if any, propagates.
                }
            }
        }
    }

    /// <summary>Verifies against <paramref name="catalog"/>; the public overload passes <see cref="MigrationCatalog.Default"/>.</summary>
    /// <param name="catalog">The sets to verify against.</param>
    /// <param name="connectionString">The runtime identity's connection string, used as given.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <returns>A task that completes when the database is verified.</returns>
    internal static async Task VerifyAsync(MigrationCatalog catalog, string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await RequireReadCommittedSnapshotAsync(connection, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AppliedMigration> history =
            await SchemaDatabase.ReadHistoryAsync(connection, cancellationToken).ConfigureAwait(false) ?? [];
        IReadOnlyList<MigrationScript> pending = catalog.Pending(history);
        if (pending.Count > 0)
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.Pending,
                $"{pending.Count} embedded migration script(s) are not applied, starting with '{pending[0].Id}': the database is behind this binary. Run the migration first. If it has run, this identity may lack SELECT on {SchemaDatabase.HistoryTable}.");
        }

        foreach (string schema in history.Select(row => row.Set).Distinct(StringComparer.Ordinal))
        {
            if (!await SchemaDatabase.CanViewDefinitionAsync(connection, schema, cancellationToken).ConfigureAwait(false))
            {
                throw new PlacementSchemaException(
                    PlacementSchemaFailure.MetadataNotVisible,
                    $"This identity cannot read the definitions in schema [{schema}], so the exact-comparison rule cannot be checked. Grant VIEW DEFINITION ON SCHEMA::[{schema}].");
            }
        }

        await RequireBinaryCollationsAsync(connection, transaction: null, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ApplyAsync(
        SqlConnection connection,
        MigrationCatalog catalog,
        string database,
        TimeSpan statementLockTimeout,
        IReadOnlyList<MigrationScript> pending,
        bool historyExists,
        CancellationToken cancellationToken)
    {
        var applied = new List<string>();

        // Scripts whose history rows wait for the history table: only control's bootstrap scripts, which therefore share
        // one transaction with the script that creates the table.
        var unrecorded = new List<MigrationScript>();
        SqlTransaction? transaction = null;

        // The runner's transaction, by id: a script that ends it and begins another restores @@TRANCOUNT, not this.
        long transactionId = 0;
        try
        {
            foreach (MigrationScript script in pending)
            {
                if (transaction is null)
                {
                    transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                    transactionId = await SchemaDatabase.ReadTransactionIdAsync(connection, transaction, cancellationToken)
                        .ConfigureAwait(false);
                }

                await SchemaDatabase.ExecuteScriptAsync(connection, transaction, script, statementLockTimeout, cancellationToken)
                    .ConfigureAwait(false);
                await RequireIntactSessionAsync(connection, transaction, transactionId, script, database, cancellationToken)
                    .ConfigureAwait(false);
                unrecorded.Add(script);

                historyExists = historyExists
                    || await SchemaDatabase.HistoryExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                if (!historyExists)
                {
                    continue;
                }

                await RequireBinaryCollationsAsync(connection, transaction, catalog, cancellationToken).ConfigureAwait(false);

                // Without the lock, another migrator may have read the same history and be applying the same scripts.
                if (!await SchemaDatabase.HoldsMigrationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false))
                {
                    throw new PlacementSchemaException(
                        PlacementSchemaFailure.LockLost,
                        $"The migration session no longer holds the applock '{LockResource}' after running '{script.Id}', so another migrator could be running. '{script.Id}' was rolled back; scripts committed earlier in this run stay applied. Rerun the migration.");
                }

                foreach (MigrationScript row in unrecorded)
                {
                    await SchemaDatabase.RecordAsync(connection, transaction, row, cancellationToken).ConfigureAwait(false);
                }

                // Past this point the script is applied; cancelling the commit could only leave its outcome unknown.
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                await transaction.DisposeAsync().ConfigureAwait(false);
                transaction = null;
                applied.AddRange(unrecorded.Select(row => row.Id));
                unrecorded.Clear();
            }

            if (transaction is not null)
            {
                throw new MigrationCatalogException(
                    $"The '{MigrationCatalog.ControlSet}' set's scripts did not create {SchemaDatabase.HistoryTable}; nothing was committed.");
            }

            return applied;
        }
        finally
        {
            // Disposing an uncommitted transaction rolls it back; under XACT_ABORT the server may already have.
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task RequireIntactSessionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long transactionId,
        MigrationScript script,
        string database,
        CancellationToken cancellationToken)
    {
        (int count, int state, string current, long currentId) = await SchemaDatabase
            .ReadSessionStateAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        if (count != 1 || state != 1 || !string.Equals(current, database, StringComparison.Ordinal))
        {
            // With no transaction left, the script's own COMMIT or ROLLBACK ended the runner's: there is nothing to roll back.
            string outcome = count == 0
                ? "The script ended the runner's transaction itself. Work before its COMMIT, or after its ROLLBACK, may be committed without a history row. Inspect the set's schema and repair by hand before rerunning."
                : "Its transaction was rolled back; scripts committed earlier in this run stay applied.";
            throw new PlacementSchemaException(
                PlacementSchemaFailure.ScriptChangedSession,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Script '{script.Id}' left the session changed: @@TRANCOUNT {count}, XACT_STATE() {state}, database '{current}', where the runner expects 1, 1 and '{database}'. A script never controls its transaction or changes database. {outcome}"));
        }

        // Checked second: when the count is 0 the message above says more. SqlClient has already abandoned the runner's
        // SqlTransaction here, so nothing is recorded or committed; the open transaction is the script's, and closing the
        // connection rolls it back.
        if (currentId != transactionId)
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.ScriptChangedSession,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Script '{script.Id}' ended the runner's transaction and began another: @@TRANCOUNT and XACT_STATE() are back to 1, but CURRENT_TRANSACTION_ID() was {transactionId} before the script and is {currentId} after it. A script never controls its transaction. Its work before that may be committed without a history row. Nothing is recorded for it. Inspect the set's schema and repair by hand before rerunning."));
        }
    }

    private static async Task RequireReadCommittedSnapshotAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (await SchemaDatabase.ReadCommittedSnapshotAsync(connection, cancellationToken).ConfigureAwait(false) != true)
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.ReadCommittedSnapshotOff,
                "READ_COMMITTED_SNAPSHOT is OFF for this database (or not visible). The placement store requires it ON, the Azure SQL Database default; the migrator never changes it.");
        }
    }

    private static async Task RequireBinaryCollationsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        MigrationCatalog catalog,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> violations = await SchemaDatabase
            .FindNonBinaryColumnsAsync(connection, transaction, catalog.Sets.Select(set => set.Name), cancellationToken)
            .ConfigureAwait(false);
        if (violations.Count > 0)
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.NonBinaryCollation,
                $"Character columns in the placement schemas must declare a _BIN2 collation (Latin1_General_100_BIN2, or Latin1_General_100_BIN2_UTF8 for varchar): {string.Join(", ", violations)}.");
        }
    }
}
