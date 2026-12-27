using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// Applies and verifies the placement store's forward-only schema. There is no repair, no down script and no automatic
/// fix: every mismatch the checks can see, in the applied history, the binary-collation rule, READ_COMMITTED_SNAPSHOT
/// or the schema shape against the clean-install manifest, is refused (see
/// <see cref="VerifyAsync(string, CancellationToken)"/>). A refused Verify changes nothing. A refused Migrate applies
/// nothing further, but scripts committed earlier in the run stay applied.
/// </summary>
/// <remarks>
/// <para>
/// Migration is a deployment step run by a migrator identity after writers stop and before the new version starts. This
/// runner requires the migrator to be a member of <c>db_owner</c>: it checks the membership first, and its applock uses
/// the <c>db_owner</c> principal. SQL Server itself needs less for the DDL. A host never migrates on startup; it calls
/// <see cref="VerifyAsync(string, CancellationToken)"/> with its runtime identity, which holds no DDL permission, and
/// refuses to serve when verification fails.
/// </para>
/// <para>Both methods are safe to call concurrently: migrators serialize on the applock named <see cref="LockResource"/>.</para>
/// </remarks>
public static class PlacementSchema
{
    /// <summary>The database applock every migrator takes, exclusively and session-owned, before reading the history.</summary>
    public const string LockResource = "Ignixa.Federation/migrate";

    // "Transaction count after EXECUTE indicates a mismatching number of BEGIN and COMMIT statements": raised when an EXEC
    // or procedure call returns with a different @@TRANCOUNT. It does not stop the batch, even under XACT_ABORT.
    private const int TransactionCountMismatch = 266;

    // Never the placement store. Without a database the login's default is used, which may be any of these or another
    // application's database.
    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "tempdb"];

    /// <summary>
    /// Applies the scripts this binary embeds that the database has not yet applied, in set order and then version order.
    /// Each script commits atomically with its history row.
    /// </summary>
    /// <param name="connectionString">
    /// A migrator identity's connection string, naming the placement database with <c>Initial Catalog</c> or
    /// <c>Database</c>. The runner opens its own unpooled connection from it, so closing that connection always ends the
    /// session and releases the applock. The connection never joins an ambient <c>System.Transactions</c> transaction
    /// (<c>Enlist=false</c>, whatever the string says): each script commits in the runner's own transaction even inside a
    /// caller's <c>TransactionScope</c>, and that scope's rollback does not undo it.
    /// </param>
    /// <param name="options">The applock and statement lock timeouts; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels waiting for the lock or running a script; the running script rolls back.</param>
    /// <returns>The applied scripts' identifiers, such as <c>control/0001_control_schema</c>, in order; empty when current.</returns>
    /// <exception cref="PlacementSchemaException">
    /// The server puts the session in a system database (<see cref="PlacementSchemaFailure.SystemDatabase"/>, the second of
    /// two checks), the identity is not a migrator, READ_COMMITTED_SNAPSHOT is off, the history shows drift, a newer database or a broken
    /// history, a character column is not _BIN2, a script or the history-table inserts changed the transaction or database, or the session lost the
    /// applock, including to a trigger on the history table that releases it during those inserts (rechecked just before
    /// the commit). Nothing further is applied; scripts committed earlier in the same run stay applied. A script that ended the
    /// runner's transaction may leave work committed without a history row: one that did so in its own statements, or
    /// through an EXEC or procedure call that kept the transaction count (a COMMIT then a BEGIN TRAN), is found after it
    /// runs by the changed transaction count or <c>CURRENT_TRANSACTION_ID()</c>; one whose EXEC or procedure call changed
    /// the count raises SQL Server error 266, which is converted here, with that <see cref="SqlException"/> as the inner
    /// exception.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString"/> is blank or does not parse, or does not name an application database: its
    /// <c>Initial Catalog</c> is missing, blank or a system database (<c>master</c>, <c>model</c>, <c>msdb</c> or
    /// <c>tempdb</c>). This is the first of two system-database checks and compares only the caller's spelling, thrown
    /// before any connection is opened; the second is <see cref="PlacementSchemaFailure.SystemDatabase"/>.
    /// </exception>
    /// <exception cref="PlacementMigrationLockException">The applock was not granted, usually because another migrator held it for the whole timeout.</exception>
    /// <exception cref="SqlException">
    /// A script or the connection failed, including a statement that waited longer than
    /// <see cref="PlacementMigrationOptions.StatementLockTimeout"/> for a lock (error 1222); that script's transaction rolled
    /// back. Three exceptions: a connection loss while a script commits, where the commit may have succeeded, so read the
    /// history again, with <see cref="VerifyAsync(string, CancellationToken)"/> or by rerunning this method, rather than
    /// assume the script failed; a script that ended the runner's transaction and then failed in the same batch (a
    /// <c>COMMIT</c> followed by a failing statement); and a trigger that ended the runner's transaction (SQL Server error
    /// 3609, which aborts the batch). In the last two, the script's work before the failure may be committed. The build
    /// gate refuses scripts that do either; it cannot see a trigger created outside the migrations.
    /// </exception>
    public static Task<IReadOnlyList<string>> MigrateAsync(
        string connectionString,
        PlacementMigrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RequireApplicationDatabase(connectionString);
        return MigrateAsync(MigrationCatalog.Default, connectionString, options ?? new PlacementMigrationOptions(), cancellationToken);
    }

    /// <summary>
    /// Checks, read-only, the applied history and the rules this binary can check: every embedded script is applied with
    /// the same checksum, in order, and nothing else is; READ_COMMITTED_SNAPSHOT is on; every character column in a
    /// registered schema compares exactly (_BIN2); and the registered schemas have exactly the shape a clean install
    /// produces, as recorded in the embedded schema manifest.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shape check compares the objects in each registered schema with the manifest: columns (type, collation,
    /// identity, computed definition, nullability and order), keys and indexes (with <c>IGNORE_DUP_KEY</c> and the
    /// row and page lock options), check, default and foreign key constraints (definition, enabled and trusted state),
    /// modules and triggers, user-defined types and table types. It refuses any difference in the compared properties
    /// as <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>. It does not compare, among others, permissions,
    /// statistics, storage options, sequence properties, alias-type definitions, indexes on table types,
    /// <c>NOT FOR REPLICATION</c>, XML schema collections, row-level security predicates defined in another schema, or
    /// anything else outside the registered schemas; docs/vnext/placement-sql.md, "What verification proves", lists
    /// them all.
    /// </para>
    /// <para>
    /// The checks run in this order: system database, READ_COMMITTED_SNAPSHOT, the history table's shape, the applied
    /// history, metadata visibility, exact collations, then the full shape. The history table is compared first, on
    /// the columns verification decodes, so drift there is a <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>
    /// rather than a failed query; a history table that is missing or hidden from the identity still reads as
    /// <see cref="PlacementSchemaFailure.Pending"/>. A value the identity cannot resolve, such as a column of a type it
    /// cannot see, a schema spelled in another case on a case-insensitive catalog, or a gap between the catalog's
    /// object or column counts and what the read placed, is a <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>
    /// too, never a silent omission. The check detects accidental drift, not objects hidden from it: the schema-level
    /// <c>VIEW DEFINITION</c> check does not prove every object is visible, so an extra object hidden from the identity
    /// by an object-level <c>DENY</c> passes, and an expected one hidden by it is refused as drift.
    /// </para>
    /// </remarks>
    /// <param name="connectionString">
    /// The runtime identity's connection string, naming the placement database with <c>Initial Catalog</c> or
    /// <c>Database</c>. It needs <c>SELECT</c> on <c>[control].[SchemaMigration]</c> and <c>VIEW DEFINITION</c> on each
    /// registered schema (<c>control</c>, <c>unit</c>, <c>ledger</c> and <c>placement</c>), and no object-level
    /// <c>DENY</c> in those schemas. The connection never joins an ambient <c>System.Transactions</c> transaction
    /// (<c>Enlist=false</c>, whatever the string says).
    /// </param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString"/> is blank or does not parse, or does not name an application database: its
    /// <c>Initial Catalog</c> is missing, blank or a system database (<c>master</c>, <c>model</c>, <c>msdb</c> or
    /// <c>tempdb</c>). This is the first of two system-database checks and compares only the caller's spelling, thrown
    /// before any connection is opened; the second is <see cref="PlacementSchemaFailure.SystemDatabase"/>.
    /// </exception>
    /// <exception cref="PlacementSchemaException">
    /// The database does not match; <see cref="PlacementSchemaException.Kind"/> says how. That includes
    /// <see cref="PlacementSchemaFailure.SystemDatabase"/>, when the server reports that the opened session is in
    /// <c>master</c>, <c>model</c>, <c>msdb</c> or <c>tempdb</c>: the second check, made straight after the connection
    /// opens and before anything else is read, because the server resolves the name by its own collation. It also
    /// includes <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>, whose message lists the first differences.
    /// </exception>
    /// <exception cref="SqlException">The connection or a metadata query failed.</exception>
    public static Task VerifyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        RequireApplicationDatabase(connectionString);
        return VerifyAsync(MigrationCatalog.Default, connectionString, cancellationToken);
    }

    /// <summary>
    /// Parses <paramref name="connectionString"/> with enlistment in an ambient <c>System.Transactions</c> transaction
    /// forced off, whatever the caller set. Each script must commit in the runner's own transaction: enlisted, the
    /// connection would join the caller's transaction, which nests the runner's and decides whether anything commits.
    /// </summary>
    /// <param name="connectionString">The caller's connection string.</param>
    /// <returns>A builder for the connection the runner or verifier opens.</returns>
    internal static SqlConnectionStringBuilder Unenlisted(string connectionString) =>
        new(connectionString) { Enlist = false };

    // Both entry points check this synchronously, before any connection exists. Without a database the session would
    // land in the login's default database, which may belong to another application, and the schema would be created or
    // checked there. SqlConnectionStringBuilder keeps the value as written, so whitespace and one pair of enclosing
    // brackets are removed before comparing.
    private static void RequireApplicationDatabase(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        string database = new SqlConnectionStringBuilder(connectionString).InitialCatalog.Trim();
        if (database.Length >= 2 && database[0] == '[' && database[^1] == ']')
        {
            database = database[1..^1].Replace("]]", "]", StringComparison.Ordinal).Trim();
        }

        if (database.Length == 0)
        {
            throw new ArgumentException(
                "The connection string must name the placement database with Initial Catalog or Database; without one the session uses the login's default database, which may belong to another application.",
                nameof(connectionString));
        }

        if (SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"The connection string names the system database '{database}'; it must name the placement database."),
                nameof(connectionString));
        }
    }

    // The connection-string check above compares the caller's spelling, but SQL Server resolves a database name by the
    // instance collation, so an accent- or width-equivalent spelling of a system database passes it. Asked straight after
    // the open, before the applock, any check or any DDL, the server's own answer is canonical.
    private static async Task RequireNotSystemDatabaseAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        string database = await SchemaDatabase.ReadDatabaseNameAsync(connection, cancellationToken).ConfigureAwait(false);
        if (SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.SystemDatabase,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The connection is in the system database '{database}'; it must be the placement database. Nothing was read or changed."));
        }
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
        SqlConnectionStringBuilder builder = Unenlisted(connectionString);
        builder.Pooling = false;
        builder.ConnectRetryCount = 0;
        await using var connection = new SqlConnection(builder.ConnectionString);
        await ConnectionOpener.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        await RequireNotSystemDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);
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
            await RequireDurableCommitsAsync(connection, cancellationToken).ConfigureAwait(false);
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
    /// <param name="connectionString">The runtime identity's connection string, used as given except that enlistment is off.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <returns>A task that completes when the database is verified.</returns>
    internal static async Task VerifyAsync(MigrationCatalog catalog, string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(Unenlisted(connectionString).ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await RequireNotSystemDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);

        await RequireReadCommittedSnapshotAsync(connection, cancellationToken).ConfigureAwait(false);
        await RequireDurableCommitsAsync(connection, cancellationToken).ConfigureAwait(false);
        if (catalog.Manifest is { } historyManifest)
        {
            await RequireReadableHistoryAsync(connection, historyManifest, cancellationToken).ConfigureAwait(false);
        }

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
                    $"Schema [{schema}] has applied scripts but is missing, or this identity cannot read its " +
                    "definitions, so the exact-comparison rule and the schema shape cannot be checked; without " +
                    "VIEW DEFINITION the two look the same. If the schema exists, grant VIEW DEFINITION ON " +
                    $"SCHEMA::[{schema}]; if it was dropped outside the runner, repair the database.");
            }
        }

        await RequireBinaryCollationsAsync(connection, transaction: null, catalog, cancellationToken).ConfigureAwait(false);
        if (catalog.Manifest is { } manifest)
        {
            await RequireManifestShapeAsync(connection, manifest, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refuses a history table whose decoded columns differ from the manifest's before the history is read, so drift
    /// there is a <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/> rather than a failed query.
    /// </summary>
    /// <remarks>
    /// Only an existing table this identity can see is compared. A table that is missing, or hidden because the
    /// identity has neither <c>SELECT</c> on it nor <c>VIEW DEFINITION</c> on its schema, is left to the history read,
    /// which reports <see cref="PlacementSchemaFailure.Pending"/> and names the missing grant. Only the columns
    /// <see cref="SchemaDatabase.ReadHistoryAsync"/> decodes are compared, so a later script that adds a history column
    /// still reads as pending on a database that lacks it; the full check compares the rest.
    /// </remarks>
    private static async Task RequireReadableHistoryAsync(
        SqlConnection connection,
        SchemaManifest manifest,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SchemaShape> read = await SchemaShapeReader
            .ReadAsync(connection, [MigrationCatalog.ControlSet], cancellationToken)
            .ConfigureAwait(false);
        if (HistoryTable(read[0]) is not { } found)
        {
            return;
        }

        SchemaShape expected = manifest.Sets.First(set => set.Name == MigrationCatalog.ControlSet).Shape;
        SchemaObjectShape wanted = HistoryTable(expected)
            ?? throw new InvalidOperationException(
                $"The schema manifest's '{MigrationCatalog.ControlSet}' set has no {SchemaDatabase.HistoryTable}.");
        string[] differences =
        [
            .. new SchemaShape(MigrationCatalog.ControlSet, [DecodedColumns(wanted)])
                .Differences(new SchemaShape(MigrationCatalog.ControlSet, [DecodedColumns(found)])),
        ];
        if (differences.Length > 0)
        {
            throw ShapeMismatch(
                $"The history table {SchemaDatabase.HistoryTable}, whose rows verification reads, differs from the " +
                "clean-install schema manifest",
                differences);
        }

        static SchemaObjectShape? HistoryTable(SchemaShape shape) =>
            shape.Objects.FirstOrDefault(o => o.Name == SchemaDatabase.HistoryTableName && o.Type == "USER_TABLE");

        static SchemaObjectShape DecodedColumns(SchemaObjectShape table) =>
            new(
                table.Name,
                table.Type,
                table.Parts.Where(part =>
                    SchemaDatabase.HistoryColumns.Any(column => part.Key == $"column [{column}]")));
    }

    private static async Task RequireManifestShapeAsync(
        SqlConnection connection,
        SchemaManifest manifest,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SchemaShape> found = await SchemaShapeReader
            .ReadAsync(connection, [.. manifest.Sets.Select(set => set.Name)], cancellationToken)
            .ConfigureAwait(false);
        string[] differences = [.. manifest.Differences(found)];
        if (differences.Length > 0)
        {
            throw ShapeMismatch("The placement schemas differ from the clean-install schema manifest", differences);
        }
    }

    private static PlacementSchemaException ShapeMismatch(string subject, string[] differences)
    {
        const int Shown = 5;
        string count = differences.Length.ToString(CultureInfo.InvariantCulture);
        string more = differences.Length > Shown
            ? $"; and {(differences.Length - Shown).ToString(CultureInfo.InvariantCulture)} more"
            : string.Empty;
        return new PlacementSchemaException(
            PlacementSchemaFailure.SchemaShapeMismatch,
            $"{subject} in {count} place(s): " +
            $"{string.Join("; ", differences.Take(Shown))}{more}. The schema changes only through migration scripts; " +
            "undo the change made outside them, or rebuild the database from the migrations.");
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

                try
                {
                    await SchemaDatabase.ExecuteScriptAsync(connection, transaction, script, statementLockTimeout, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SqlException error) when (error.Errors.Cast<SqlError>().Any(sqlError => sqlError.Number == TransactionCountMismatch))
                {
                    // A COMMIT, ROLLBACK or BEGIN TRAN inside EXEC or a called procedure: SQL Server ran the rest of the
                    // batch after the error, so the post-script check is skipped and the outcome is unknown. Leaving the
                    // try releases the transaction and, in MigrateAsync, the lock, as for any other failure.
                    throw new PlacementSchemaException(
                        PlacementSchemaFailure.ScriptChangedSession,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Script '{script.Id}' changed the transaction count across an EXECUTE (SQL Server error 266: {error.Message}). A script never controls its transaction, including through EXEC or a procedure it calls. SQL Server runs the rest of the script after that error, so its work, before the call or after it, may be committed without a history row. Nothing is recorded for it. Inspect the set's schema and repair by hand before rerunning."),
                        error);
                }

                await RequireIntactSessionAsync(connection, transaction, transactionId, script, database, afterRecording: false, cancellationToken)
                    .ConfigureAwait(false);
                unrecorded.Add(script);

                historyExists = historyExists
                    || await SchemaDatabase.HistoryExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                if (!historyExists)
                {
                    continue;
                }

                await RequireBinaryCollationsAsync(connection, transaction, catalog, cancellationToken).ConfigureAwait(false);

                // Without the lock, another migrator may have read the same history and be applying the same scripts. Also
                // checked after the inserts below; this earlier check keeps a session that lost the lock from running
                // history-table triggers at all.
                await RequireLockHeldAsync(connection, transaction, script, "running", cancellationToken).ConfigureAwait(false);

                foreach (MigrationScript row in unrecorded)
                {
                    await SchemaDatabase.RecordAsync(connection, transaction, row, cancellationToken).ConfigureAwait(false);
                }

                // A trigger on the history table ran inside those inserts, outside the build gate: it could have released
                // the lock or ended or replaced the runner's transaction. Last look before the commit, so the checks
                // above are not stale by the time it happens.
                await RequireIntactSessionAsync(connection, transaction, transactionId, script, database, afterRecording: true, cancellationToken)
                    .ConfigureAwait(false);
                await RequireLockHeldAsync(connection, transaction, script, "recording", cancellationToken).ConfigureAwait(false);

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

    // Without the lock, another migrator may be running the same scripts, so nothing may commit.
    private static async Task RequireLockHeldAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        MigrationScript script,
        string after,
        CancellationToken cancellationToken)
    {
        if (!await SchemaDatabase.HoldsMigrationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false))
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.LockLost,
                $"The migration session no longer holds the applock '{LockResource}' after {after} '{script.Id}', so another migrator could be running. '{script.Id}' was rolled back; scripts committed earlier in this run stay applied. Rerun the migration.");
        }
    }

    private static async Task RequireIntactSessionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long transactionId,
        MigrationScript script,
        string database,
        bool afterRecording,
        CancellationToken cancellationToken)
    {
        (int count, int state, string current, long currentId) = await SchemaDatabase
            .ReadSessionStateAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);

        // The runner's transaction ended inside the script when none is left, or when another one is open: a script that
        // commits and begins again can then leave any count, state or database, so the id decides, not the count.
        bool ended = count == 0 || currentId != transactionId;
        if (!ended && count == 1 && state == 1 && string.Equals(current, database, StringComparison.Ordinal))
        {
            return;
        }

        // When it ended, SqlClient has already abandoned the runner's SqlTransaction, so nothing further is recorded or
        // committed and nothing of the script's can be rolled back; any transaction still open is the script's, and
        // closing the connection rolls that back. Otherwise the runner's own transaction rolls back with the script.
        // After the history inserts only a trigger on the history table could have ended it, and the script's work and
        // history rows before that may be committed.
        string outcome = (ended, afterRecording) switch
        {
            (false, false) => "Its transaction was rolled back; scripts committed earlier in this run stay applied.",
            (false, true) => "Its transaction was rolled back, history rows included; scripts committed earlier in this run stay applied.",
            (true, false) => (count == 0
                    ? "The script ended the runner's transaction itself."
                    : "The script ended the runner's transaction itself and began another.")
                + " Its work, before its COMMIT or after its ROLLBACK, may be committed without a history row. Nothing is recorded for it. Inspect the set's schema and repair by hand before rerunning.",
            (true, true) => (count == 0
                    ? "A trigger on the history table ended the runner's transaction."
                    : "A trigger on the history table ended the runner's transaction and began another.")
                + " The script and its history rows may be committed. Inspect the set's schema and the history, and repair by hand before rerunning.",
        };
        throw new PlacementSchemaException(
            PlacementSchemaFailure.ScriptChangedSession,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{(afterRecording ? "Recording" : "Script")} '{script.Id}' left the session changed: @@TRANCOUNT {count}, XACT_STATE() {state}, database '{current}', CURRENT_TRANSACTION_ID() {currentId}, where the runner expects 1, 1, '{database}' and {transactionId}. {(afterRecording ? "Nothing on the history table may control the runner's transaction or change database." : "A script never controls its transaction or changes database.")} {outcome}"));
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

    private static async Task RequireDurableCommitsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (await SchemaDatabase.ReadDelayedDurabilityAsync(connection, cancellationToken).ConfigureAwait(false) is not (0 or 1))
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.DelayedDurabilityForced,
                "DELAYED_DURABILITY is FORCED for this database (or not visible). The placement store requires DISABLED or ALLOWED: forced delayed durability acknowledges commits before they are on disk, so a crash can lose ledger commits and encryption counts already acted on. The migrator never changes it.");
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
