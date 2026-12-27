using System.Text;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Verification compares the live schemas with the clean-install manifest the binary embeds (issue #97): a clean
/// install verifies, and every change made outside the runner to a column, key, index, constraint or object in a
/// registered schema is refused as <see cref="PlacementSchemaFailure.SchemaShapeMismatch"/>, also for the runtime
/// identity.
/// </summary>
public sealed class SchemaShapeTests(SqlServerContainer sql)
{
    private const string Runtime = "shape_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        "CREATE TABLE [unit].[Extra] ([Id] int NOT NULL);",
        "[unit].[Extra] (USER_TABLE): found, not in the manifest")]
    [InlineData(
        "CREATE PROCEDURE [ledger].[Purge] AS DELETE FROM [ledger].[OperationIdentity];",
        "[ledger].[Purge] (SQL_STORED_PROCEDURE): found, not in the manifest")]
    [InlineData(
        "DROP TABLE [ledger].[OperationIdentity];",
        "[ledger].[OperationIdentity] (USER_TABLE): expected, not found")]
    [InlineData(
        "EXEC (N'CREATE SCHEMA [placement] AUTHORIZATION [dbo];'); " +
        "CREATE TABLE [placement].[Extra] ([Id] int NOT NULL);",
        "[placement].[Extra] (USER_TABLE): found, not in the manifest")]
    public async Task AChangeOutsideTheRunner_IsASchemaShapeMismatch(string change, string difference)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        IReadOnlyList<string> history = await db.HistoryAsync();
        await db.ExecuteAsync(change);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(db.ConnectionString, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.SchemaShapeMismatch);
        error.Message.ShouldContain(difference);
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
        await PlacementSchema.MigrateAsync(new MigrationCatalog(sets), db.ConnectionString, new(), Ct);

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
        SchemaManifest.Parse(Encoding.UTF8.GetBytes(embedded)).Differences(shapes).ShouldBeEmpty(
            $"The embedded {SchemaManifest.ResourceName} differs from a clean install. Regenerate it: " +
            SchemaManifest.RegenerateCommand);
        embedded.ShouldBe(
            generated,
            $"The embedded {SchemaManifest.ResourceName} is not in canonical form, or its ties are stale. " +
            $"Regenerate it: {SchemaManifest.RegenerateCommand}");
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

    [Fact]
    public async Task TheRuntimeIdentity_WithOnlyItsDocumentedGrants_SeesAndRefusesAChange()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        await PlacementSchema.VerifyAsync(runtime, Ct);

        await db.ExecuteAsync("CREATE INDEX [IX_Intent_State] ON [ledger].[Intent] ([State]);");

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(runtime, Ct));
        error.Kind.ShouldBe(PlacementSchemaFailure.SchemaShapeMismatch);
        error.Message.ShouldContain("[ledger].[Intent] (USER_TABLE) index [IX_Intent_State]");
    }
}
