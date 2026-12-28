using System.Text;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Verification compares the live schemas with the clean-install manifest the binary embeds (issue #97): a clean
/// install verifies, and a change made outside the runner to a compared property (a column, key, index or index option,
/// constraint or object in a registered schema, or a rule or standalone default bound to a registered column) is
/// refused as <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>, also for the runtime identity with only its
/// documented grants.
/// </summary>
public sealed class SchemaShapeTests(SqlServerContainer sql)
{
    /// <summary>
    /// When set, the freshness test writes the manifest a clean install produces to this path whenever it differs from
    /// the embedded one, so CI can publish it as an artifact to review and commit.
    /// </summary>
    private const string ManifestOutputVariable = "IGNIXA_SCHEMA_MANIFEST_OUT";

    private const int ShownDifferences = 20;

    private const string Runtime = "shape_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Writes a refusal's kind and full message to the test output, because an assertion failure on the message may
    /// truncate it, and the CI log is the only place container failures are read.
    /// </summary>
    private static void WriteToTestOutput(PlacementSchemaException error) =>
        TestContext.Current.TestOutputHelper?.WriteLine($"{error.Kind}: {error.Message}");

    [Fact]
    public async Task ACleanInstall_Verifies()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
    }

    [Theory]
    [InlineData(
        "ALTER TABLE [ledger].[Intent] ADD [Extra] binary(32) NULL;",
        "[ledger].[Intent] (USER_TABLE) column [Extra]: expected none, found 'binary(32) NULL'")]
    [InlineData(
        "ALTER TABLE [ledger].[Intent] DROP COLUMN [RowVersion];",
        "[ledger].[Intent] (USER_TABLE) column [RowVersion]: expected 'timestamp NOT NULL', found none")]
    [InlineData(
        "ALTER TABLE [unit].[Activation] ALTER COLUMN [DatabaseName] " +
        "varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL;",
        "found 'varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL'")]
    [InlineData(
        "ALTER TABLE [unit].[Activation] ALTER COLUMN [DatabaseName] " +
        "nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL;",
        "[unit].[Activation] (USER_TABLE) column [DatabaseName]: " +
        "expected 'nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL', " +
        "found 'nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL'")]
    [InlineData(
        "ALTER TABLE [unit].[Activation] ALTER COLUMN [DatabaseName] " +
        "nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;",
        "found 'nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL'")]
    [InlineData(
        "ALTER TABLE [unit].[Activation] ALTER COLUMN [DatabaseName] " +
        "nvarchar(128) COLLATE Latin1_General_BIN2 NOT NULL;",
        "found 'nvarchar(128) COLLATE Latin1_General_BIN2 NOT NULL'")]
    [InlineData(
        "DROP INDEX [IX_OperationIdentity_IdentityKey] ON [ledger].[OperationIdentity];",
        "[ledger].[OperationIdentity] (USER_TABLE) index [IX_OperationIdentity_IdentityKey]: " +
        "expected 'NONCLUSTERED ([IdentityKey] ASC) INCLUDE ([AdmissionId])', found none")]
    [InlineData(
        "CREATE INDEX [IX_Intent_State] ON [ledger].[Intent] ([State]);",
        "[ledger].[Intent] (USER_TABLE) index [IX_Intent_State]: expected none, found 'NONCLUSTERED ([State] ASC)'")]
    [InlineData(
        """
        ALTER TABLE [ledger].[Intent] DROP CONSTRAINT [CK_Intent_FactsKeyVersion];
        ALTER TABLE [ledger].[Intent] ADD CONSTRAINT [CK_Intent_FactsKeyVersion] CHECK ([FactsKeyVersion] >= 0);
        """,
        "[ledger].[CK_Intent_FactsKeyVersion] (CHECK_CONSTRAINT) definition: " +
        "expected 'CHECK ([FactsKeyVersion]>(0))', found 'CHECK ([FactsKeyVersion]>=(0))'")]
    [InlineData(
        "ALTER TABLE [unit].[Activation] NOCHECK CONSTRAINT [CK_Activation_GateState];",
        "[unit].[CK_Activation_GateState] (CHECK_CONSTRAINT) definition: expected")]
    [InlineData(
        """
        ALTER TABLE [unit].[Activation] DROP CONSTRAINT [DF_Activation_Singleton];
        ALTER TABLE [unit].[Activation] ADD CONSTRAINT [DF_Activation_Singleton] DEFAULT (2) FOR [Singleton];
        """,
        "[unit].[DF_Activation_Singleton] (DEFAULT_CONSTRAINT) definition: " +
        "expected 'DEFAULT ((1)) FOR [Singleton]', found 'DEFAULT ((2)) FOR [Singleton]'")]
    [InlineData(
        "CREATE TRIGGER [ledger].[TR_Intent_Audit] ON [ledger].[Intent] AFTER INSERT AS SET NOCOUNT ON;",
        "[ledger].[TR_Intent_Audit] (SQL_TRIGGER): found, not in the manifest")]
    [InlineData(
        // A3.3c-2a's supported boundary: no DML trigger on any [unit] or [placement] table. A trigger on the attempt table
        // could move the counter undetected by the procedures, so verification reports it.
        "CREATE TRIGGER [unit].[TR_Attempt_Insert] ON [unit].[Attempt] AFTER INSERT AS SET NOCOUNT ON;",
        "[unit].[TR_Attempt_Insert] (SQL_TRIGGER): found, not in the manifest")]
    [InlineData(
        "CREATE TRIGGER [placement].[TR_CatalogCounter_Update] ON [placement].[CatalogCounter] AFTER UPDATE AS SET NOCOUNT ON;",
        "[placement].[TR_CatalogCounter_Update] (SQL_TRIGGER): found, not in the manifest")]
    [InlineData(
        // A disabled trigger is reported too: it can be enabled at any time without a migration.
        """
        EXEC (N'CREATE TRIGGER [placement].[TR_CatalogCounter_Disabled] ON [placement].[CatalogCounter] AFTER UPDATE AS SET NOCOUNT ON;');
        DISABLE TRIGGER [placement].[TR_CatalogCounter_Disabled] ON [placement].[CatalogCounter];
        """,
        "[placement].[TR_CatalogCounter_Disabled] (SQL_TRIGGER): found, not in the manifest")]
    [InlineData(
        "CREATE TABLE [unit].[Extra] ([Id] int NOT NULL);",
        "[unit].[Extra] (USER_TABLE): found, not in the manifest")]
    [InlineData(
        "CREATE PROCEDURE [ledger].[Purge] AS DELETE FROM [ledger].[OperationIdentity];",
        "[ledger].[Purge] (SQL_STORED_PROCEDURE): found, not in the manifest")]
    [InlineData(
        "DROP TABLE [ledger].[OperationIdentity];",
        "[ledger].[OperationIdentity] (USER_TABLE): expected, not found")]
    [InlineData(
        "CREATE TABLE [placement].[Extra] ([Id] int NOT NULL);",
        "[placement].[Extra] (USER_TABLE): found, not in the manifest")]
    [InlineData(
        // A rule outside the registered schemas, bound to a registered column. CREATE RULE must be alone in its batch.
        """
        EXEC (N'CREATE RULE [dbo].[Positive] AS @value > 0;');
        EXEC sys.sp_bindrule N'dbo.Positive', N'ledger.Intent.FactsKeyVersion';
        """,
        "[ledger].[Intent] (USER_TABLE) column [FactsKeyVersion]: " +
        "expected 'int NOT NULL', found 'int NOT NULL BOUND RULE [dbo].[Positive]'")]
    [InlineData(
        // A standalone default outside the registered schemas, bound to a registered column that has no default
        // constraint. CREATE DEFAULT must be alone in its batch.
        """
        EXEC (N'CREATE DEFAULT [dbo].[One] AS 1;');
        EXEC sys.sp_bindefault N'dbo.One', N'ledger.Intent.TargetEpoch';
        """,
        "[ledger].[Intent] (USER_TABLE) column [TargetEpoch]: " +
        "expected 'bigint NOT NULL', found 'bigint NOT NULL BOUND DEFAULT [dbo].[One]'")]
    [InlineData(
        // ALTER INDEX cannot set IGNORE_DUP_KEY on a constraint's index, so the constraint is re-created with it.
        """
        ALTER TABLE [ledger].[Intent] DROP CONSTRAINT [UQ_Intent_AdmissionId];
        ALTER TABLE [ledger].[Intent] ADD CONSTRAINT [UQ_Intent_AdmissionId] UNIQUE ([AdmissionId])
            WITH (IGNORE_DUP_KEY = ON);
        """,
        "[ledger].[Intent] (USER_TABLE) index [UQ_Intent_AdmissionId]: " +
        "expected 'UNIQUE CONSTRAINT NONCLUSTERED ([AdmissionId] ASC)', " +
        "found 'UNIQUE CONSTRAINT NONCLUSTERED ([AdmissionId] ASC) IGNORE_DUP_KEY'")]
    [InlineData(
        "ALTER INDEX [PK_Intent] ON [ledger].[Intent] SET (ALLOW_PAGE_LOCKS = OFF);",
        "[ledger].[Intent] (USER_TABLE) index [PK_Intent]: " +
        "expected 'PRIMARY KEY CLUSTERED ([LedgerKey] ASC)', " +
        "found 'PRIMARY KEY CLUSTERED ([LedgerKey] ASC) NO_PAGE_LOCKS'")]
    [InlineData(
        // The test database's collation is case-insensitive, so SCHEMA_ID(N'placement') finds [Placement]. The catalog's
        // procedures (the insert first, since it calls the advance) and tables are dropped first so the schema can be, which the shape check also reports; the schema is re-created
        // through EXEC because CREATE SCHEMA must begin its batch.
        """
        DROP PROCEDURE [placement].[InsertAttempt];
        DROP PROCEDURE [placement].[AdvanceCatalogCounter];
        DROP TABLE [placement].[CreatePair];
        DROP TABLE [placement].[Identity];
        DROP TABLE [placement].[Assignment];
        DROP TABLE [placement].[CatalogCounter];
        DROP SCHEMA [placement];
        EXEC (N'CREATE SCHEMA [Placement] AUTHORIZATION [dbo];');
        """,
        "[placement] (SCHEMA) name: expected 'placement', found 'Placement'")]
    [InlineData(
        // The message shows the first differences only, after the name's: AExtra sorts before every catalog object, so the
        // dropped tables' lines cannot push it out.
        """
        DROP PROCEDURE [placement].[InsertAttempt];
        DROP PROCEDURE [placement].[AdvanceCatalogCounter];
        DROP TABLE [placement].[CreatePair];
        DROP TABLE [placement].[Identity];
        DROP TABLE [placement].[Assignment];
        DROP TABLE [placement].[CatalogCounter];
        DROP SCHEMA [placement];
        EXEC (N'CREATE SCHEMA [Placement] AUTHORIZATION [dbo];');
        EXEC (N'CREATE TABLE [Placement].[AExtra] ([Id] int NOT NULL);');
        """,
        "[placement].[AExtra] (USER_TABLE): found, not in the manifest")]
    public async Task AChangeOutsideTheRunner_IsASchemaShapeMismatch(string change, string difference)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        IReadOnlyList<string> history = await db.HistoryAsync();
        await db.ExecuteAsync(change);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(db.ConnectionString, Ct));
        WriteToTestOutput(error);

        error.Kind.ShouldBe(PlacementSchemaFailure.SchemaShapeMismatch);
        error.Message.ShouldContain(difference, customMessage: error.Message);
        error.Message.ShouldNotContain(db.Name);
        (await db.HistoryAsync()).ShouldBe(history);
    }

    [Fact]
    public async Task TheEmbeddedSchemaManifest_MatchesACleanInstall()
    {
        // The catalog without a manifest, so a stale or missing manifest cannot stop its own regeneration.
        IReadOnlyList<MigrationSet> sets = MigrationCatalog.Load(
            typeof(MigrationCatalog).Assembly, MigrationCatalog.ResourceRoot, MigrationCatalog.RegisteredSets);
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(new MigrationCatalog(sets, manifest: null), db.ConnectionString, new(), Ct);

        // A system-named constraint gets a different generated name in every install, so no manifest could match it.
        (await db.ColumnAsync(
            """
            SELECT [o].[name] FROM [sys].[objects] AS [o]
            WHERE [o].[schema_id] IN
                (SCHEMA_ID(N'control'), SCHEMA_ID(N'unit'), SCHEMA_ID(N'ledger'), SCHEMA_ID(N'placement'))
              AND [o].[object_id] IN
              (
                  SELECT [object_id] FROM [sys].[key_constraints] WHERE [is_system_named] = 1
                  UNION ALL SELECT [object_id] FROM [sys].[check_constraints] WHERE [is_system_named] = 1
                  UNION ALL SELECT [object_id] FROM [sys].[default_constraints] WHERE [is_system_named] = 1
                  UNION ALL SELECT [object_id] FROM [sys].[foreign_keys] WHERE [is_system_named] = 1
              );
            """)).ShouldBeEmpty("Every constraint a migration script creates must be named.");

        IReadOnlyList<SchemaShape> shapes;
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            shapes = await SchemaShapeReader.ReadAsync(connection, MigrationCatalog.RegisteredSets, Ct);
        }

        string generated = SchemaManifest.Create(sets, shapes).ToJson();
        if (Environment.GetEnvironmentVariable(SchemaManifest.RegenerateVariable) == "1")
        {
            string path = Path.Combine(
                FindSolutionDirectory(), "src", "Ignixa.Federation.Placement.Sql", SchemaManifest.ResourceName);
            var noBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(path, generated, noBom, Ct);
            Assert.Fail(
                $"Regenerated {path}. Review the diff, commit it, " +
                $"and rerun without {SchemaManifest.RegenerateVariable}.");
        }

        string embedded = ReadEmbeddedManifest();
        if (embedded == generated)
        {
            return;
        }

        // Written before the embedded manifest is parsed, so even a malformed one leaves CI a replacement to publish.
        string? output = Environment.GetEnvironmentVariable(ManifestOutputVariable);
        string written = string.Empty;
        if (!string.IsNullOrEmpty(output))
        {
            var noBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(output, generated, noBom, Ct);
            written = $" A clean install's manifest was written to {output}.";
        }

        List<string> differences =
            [.. SchemaManifest.Parse(Encoding.UTF8.GetBytes(embedded)).Differences(shapes).Take(ShownDifferences + 1)];
        string shown = differences.Count == 0
            ? "No object differs, so a set's tie or the canonical form does."
            : "First differences, expected against found:\n  " +
              string.Join("\n  ", differences.Take(ShownDifferences)) +
              (differences.Count > ShownDifferences ? "\n  ..." : string.Empty);
        Assert.Fail(
            $"The embedded {SchemaManifest.ResourceName} differs from a clean install.{written}\n{shown}\n" +
            $"{FirstDifferingLine(embedded, generated)}\nRegenerate it: {SchemaManifest.RegenerateCommand}");
    }

    private static string FirstDifferingLine(string embedded, string generated)
    {
        string[] expected = embedded.Split('\n');
        string[] found = generated.Split('\n');
        int line = 0;
        while (line < expected.Length && line < found.Length && expected[line] == found[line])
        {
            line++;
        }

        return $"First differing line {line + 1}: " +
               $"embedded '{Line(expected, line)}', clean install '{Line(found, line)}'.";

        static string Line(string[] lines, int index) => index < lines.Length ? lines[index].Trim() : "<end of file>";
    }

    private static string ReadEmbeddedManifest()
    {
        using Stream stream = typeof(MigrationCatalog).Assembly.GetManifestResourceStream(SchemaManifest.ResourceName)
            ?? throw new InvalidOperationException($"{SchemaManifest.ResourceName} is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // A Windows checkout may convert line ends despite .gitattributes; the manifest's content is what matters.
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static string FindSolutionDirectory()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ignixa.Federation.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Ignixa.Federation.slnx was not found above " + AppContext.BaseDirectory);
    }

    [Theory]
    [InlineData(
        "CREATE INDEX [IX_Intent_State] ON [ledger].[Intent] ([State]);",
        "[ledger].[Intent] (USER_TABLE) index [IX_Intent_State]: expected none")]
    [InlineData(
        "CREATE TABLE [placement].[Extra] ([Id] int NOT NULL);",
        "[placement].[Extra] (USER_TABLE): found, not in the manifest")]
    [InlineData(
        // The runtime identity holds no permission on [dbo].[Counter], so it cannot see the column's type; the column
        // still reads, with a marker in place of the type. ALTER TABLE goes through EXEC because the batch compiles
        // before the type exists.
        """
        CREATE TYPE [dbo].[Counter] FROM int;
        EXEC (N'ALTER TABLE [ledger].[Intent] ADD [Extra] [dbo].[Counter] NULL;');
        """,
        "[ledger].[Intent] (USER_TABLE) column [Extra]: expected none, found '(unresolved type: user_type_id ")]
    [InlineData(
        // The binding is refused whether or not the runtime identity can see [dbo].[Positive]: it reads as the rule's
        // name or as an unresolved marker, never as no binding, so only the prefix both share is asserted.
        """
        EXEC (N'CREATE RULE [dbo].[Positive] AS @value > 0;');
        EXEC sys.sp_bindrule N'dbo.Positive', N'ledger.Intent.FactsKeyVersion';
        """,
        "[ledger].[Intent] (USER_TABLE) column [FactsKeyVersion]: " +
        "expected 'int NOT NULL', found 'int NOT NULL BOUND RULE ")]
    [InlineData(
        """
        EXEC (N'CREATE DEFAULT [dbo].[One] AS 1;');
        EXEC sys.sp_bindefault N'dbo.One', N'ledger.Intent.TargetEpoch';
        """,
        "[ledger].[Intent] (USER_TABLE) column [TargetEpoch]: " +
        "expected 'bigint NOT NULL', found 'bigint NOT NULL BOUND DEFAULT ")]
    public async Task TheRuntimeIdentity_WithOnlyItsDocumentedGrants_SeesAndRefusesAChange(
        string change,
        string difference)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        // The runtime grants docs/vnext/placement-sql.md documents for verification: VIEW DEFINITION scoped to each
        // registered schema, never database-wide.
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        await PlacementSchema.VerifyAsync(runtime, Ct);

        await db.ExecuteAsync(change);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(runtime, Ct));
        WriteToTestOutput(error);
        error.Kind.ShouldBe(PlacementSchemaFailure.SchemaShapeMismatch);
        error.Message.ShouldContain(difference, customMessage: error.Message);
    }

    [Fact]
    public async Task AnExpectedObjectHiddenByAnObjectLevelDeny_StillRefusesVerification()
    {
        // The schema-level grant check cannot see an object-level DENY, and the count backstop reads the same filtered
        // views, so a hidden object is not detected as hidden. An expected one is still missing from the read, so
        // startup is refused; only the reason is misleading, which is why the kind is not asserted.
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        await PlacementSchema.VerifyAsync(runtime, Ct);

        await db.ExecuteAsync($"DENY VIEW DEFINITION ON OBJECT::[ledger].[Intent] TO [{Runtime}];");

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(runtime, Ct),
            "Verification passed although [ledger].[Intent] is hidden from the verifying identity by a DENY.");
        WriteToTestOutput(error);
    }

    [Fact]
    public async Task AHistoryTableThatLostADecodedColumn_IsASchemaShapeMismatch_NotAFailedQuery()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync("ALTER TABLE [control].[SchemaMigration] DROP COLUMN [Name];");

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(db.ConnectionString, Ct));
        WriteToTestOutput(error);

        error.Kind.ShouldBe(PlacementSchemaFailure.SchemaShapeMismatch);
        error.Message.ShouldContain(
            "The history table [control].[SchemaMigration], whose rows verification reads",
            customMessage: error.Message);
        error.Message.ShouldContain(
            "[control].[SchemaMigration] (USER_TABLE) column [Name]: " +
            "expected 'varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL', found none",
            customMessage: error.Message);
    }

    [Fact]
    public async Task TheRuntimeIdentity_WithoutSelectOrViewDefinition_IsStillPending_UnderTheManifest()
    {
        // The history table is hidden from this identity, so the preflight leaves it to the history read, which names
        // the missing grant. FailClosedTests covers the unmigrated database under the default catalog.
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync($"CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';");

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(db.ConnectionStringFor(Runtime, Password), Ct));
        WriteToTestOutput(error);

        error.Kind.ShouldBe(PlacementSchemaFailure.Pending);
        error.Message.ShouldContain("SELECT", customMessage: error.Message);
    }

    [Fact]
    public async Task TheRuntimeIdentity_WithViewDefinitionButNoSelect_StillFailsReadingTheHistory_UnderTheManifest()
    {
        // The preflight sees a correct history table, so the history read runs and fails on the missing SELECT.
        const int PermissionDenied = 229;
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{Runtime}];
            """);

        SqlException error = await Should.ThrowAsync<SqlException>(
            () => PlacementSchema.VerifyAsync(db.ConnectionStringFor(Runtime, Password), Ct));

        error.Number.ShouldBe(PermissionDenied);
    }
}
