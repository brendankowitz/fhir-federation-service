using Ignixa.Federation.Placement.Sql;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The runtime identity verifies with exactly the documented grants and cannot migrate; the migrator identity needs
/// only <c>db_owner</c> in its database.
/// </summary>
public sealed class IdentityTests(SqlServerContainer sql)
{
    private const string Runtime = "placement_runtime";
    private const string Migrator = "placement_migrator";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly PlacementMigrationOptions Options = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RuntimeWithTheDocumentedGrants_Verifies_ButCannotMigrate()
    {
        await using TestDatabase db = await MigratedWithRuntimeUserAsync();
        await db.ExecuteAsync(
            $"""
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[demo] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);

        await PlacementSchema.VerifyAsync(Catalogs.For("exact"), runtime, Ct);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("exact"), runtime, Options, Ct));
        error.Kind.ShouldBe(PlacementSchemaFailure.NotMigrator);
    }

    [Fact]
    public async Task RuntimeWithTheDocumentedGrants_StillSeesAFoldingColumn()
    {
        await using TestDatabase db = await MigratedWithRuntimeUserAsync();
        await db.ExecuteAsync(
            $"""
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[demo] TO [{Runtime}];
            ALTER TABLE [demo].[ExactText] ADD [Label] nvarchar(10) NULL;
            """);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("exact"), db.ConnectionStringFor(Runtime, Password), Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.NonBinaryCollation);
        error.Message.ShouldContain("[demo].[ExactText].[Label]");
    }

    [Fact]
    public async Task RuntimeWithoutViewDefinition_IsRefused_RatherThanPassingOnColumnsItCannotSee()
    {
        await using TestDatabase db = await MigratedWithRuntimeUserAsync();
        await db.ExecuteAsync(
            $"""
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            """);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("exact"), db.ConnectionStringFor(Runtime, Password), Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.MetadataNotVisible);
        error.Message.ShouldContain("[demo]");
    }

    [Fact]
    public async Task RuntimeWithoutSelectOrViewDefinition_IsRefusedAsPending()
    {
        await using TestDatabase db = await MigratedWithRuntimeUserAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("exact"), db.ConnectionStringFor(Runtime, Password), Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.Pending);
        error.Message.ShouldContain("SELECT");
    }

    [Fact]
    public async Task RuntimeWithViewDefinitionButNoSelect_FailsReadingTheHistory()
    {
        // VIEW DEFINITION makes the history table visible, so reading it fails on the missing SELECT permission instead.
        const int PermissionDenied = 229;
        await using TestDatabase db = await MigratedWithRuntimeUserAsync();
        await db.ExecuteAsync(
            $"""
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[demo] TO [{Runtime}];
            """);

        Microsoft.Data.SqlClient.SqlException error = await Should.ThrowAsync<Microsoft.Data.SqlClient.SqlException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("exact"), db.ConnectionStringFor(Runtime, Password), Ct));

        error.Number.ShouldBe(PermissionDenied);
    }

    [Fact]
    public async Task MigratorThatIsDbOwner_MigratesAFreshDatabase()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Migrator}] WITH PASSWORD = '{Password}';
            ALTER ROLE [db_owner] ADD MEMBER [{Migrator}];
            """);
        string migrator = db.ConnectionStringFor(Migrator, Password);

        (await PlacementSchema.MigrateAsync(Catalogs.For("exact"), migrator, Options, Ct)).Count.ShouldBe(4);

        await PlacementSchema.VerifyAsync(Catalogs.For("exact"), migrator, Ct);
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1", "demo/2"]);
    }

    /// <summary>A contained database migrated with the <c>exact</c> case, holding a runtime user with no grants yet.</summary>
    private Task<TestDatabase> MigratedWithRuntimeUserAsync() =>
        sql.PreparedDatabaseAsync(
            async db =>
            {
                await PlacementSchema.MigrateAsync(Catalogs.For("exact"), db.ConnectionString, Options, Ct);
                await db.ExecuteAsync($"CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';");
            },
            contained: true);
}
