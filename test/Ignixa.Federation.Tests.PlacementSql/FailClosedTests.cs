using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Every mismatch between the database and the binary is refused by both migration and verification, with its own
/// failure kind, and the refused call changes nothing.
/// </summary>
public sealed class FailClosedTests(SqlServerContainer sql)
{
    private static readonly PlacementMigrationOptions Options = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ChangedAppliedScript_IsDrift()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, Options, Ct);

        string message = await RefusedByBothAsync(db, Catalogs.For("drifted"), PlacementSchemaFailure.Drift);

        message.ShouldContain("demo/0002_table");
        (await db.ExistsAsync("[demo].[U]")).ShouldBeFalse();
    }

    [Fact]
    public async Task SetUnknownToTheBinary_IsAhead()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, Options, Ct);

        (await RefusedByBothAsync(db, MigrationCatalog.Default, PlacementSchemaFailure.Ahead)).ShouldContain("'demo'");

        // The public entry points use the production catalog, which does not know the demo set.
        (await Should.ThrowAsync<PlacementSchemaException>(() => PlacementSchema.VerifyAsync(db.ConnectionString, Ct)))
            .Kind.ShouldBe(PlacementSchemaFailure.Ahead);
    }

    [Fact]
    public async Task VersionUnknownToTheBinary_IsAhead()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, Options, Ct);

        (await RefusedByBothAsync(db, Catalogs.For("base"), PlacementSchemaFailure.Ahead)).ShouldContain("version 3");
    }

    [Fact]
    public async Task MissingHistoryRow_IsBrokenHistory()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, Options, Ct);
        await db.ExecuteAsync("DELETE FROM [control].[SchemaMigration] WHERE [Set] = 'demo' AND [Version] = 2;");

        (await RefusedByBothAsync(db, Catalogs.For("grown"), PlacementSchemaFailure.BrokenHistory)).ShouldContain("version 2 is missing");
    }

    [Fact]
    public async Task LaterVersionInsertedBeforeAnEarlierOne_IsBrokenHistory()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, Options, Ct);

        // Sequence is an identity, so swapping two rows' values means deleting and re-inserting them explicitly.
        await db.ExecuteAsync(
            """
            DECLARE @rows TABLE ([Set] varchar(32), [Version] int, [Name] varchar(128), [Sha256] binary(32), [Sequence] bigint, [AppliedAtUtc] datetime2(7));
            DELETE FROM [control].[SchemaMigration]
            OUTPUT DELETED.[Set], DELETED.[Version], DELETED.[Name], DELETED.[Sha256], DELETED.[Sequence], DELETED.[AppliedAtUtc] INTO @rows
            WHERE [Set] = 'demo' AND [Version] IN (2, 3);
            SET IDENTITY_INSERT [control].[SchemaMigration] ON;
            INSERT INTO [control].[SchemaMigration] ([Set], [Version], [Name], [Sha256], [Sequence], [AppliedAtUtc])
            SELECT [Set], [Version], [Name], [Sha256], (SELECT MIN([Sequence]) + MAX([Sequence]) FROM @rows) - [Sequence], [AppliedAtUtc] FROM @rows;
            SET IDENTITY_INSERT [control].[SchemaMigration] OFF;
            """);

        (await RefusedByBothAsync(db, Catalogs.For("grown"), PlacementSchemaFailure.BrokenHistory))
            .ShouldContain("version 3 was applied before version 2");
    }

    [Fact]
    public async Task ReadCommittedSnapshotOff_IsRefused_AndTheMigratorDoesNotChangeIt()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(readCommittedSnapshot: false);

        await RefusedByBothAsync(db, MigrationCatalog.Default, PlacementSchemaFailure.ReadCommittedSnapshotOff);

        (await db.SchemaExistsAsync("control")).ShouldBeFalse();
        (await db.ScalarAsync<bool>("SELECT [is_read_committed_snapshot_on] FROM [sys].[databases] WHERE [database_id] = DB_ID();")).ShouldBeFalse();
    }

    // #141: a database that forces delayed durability could lose acknowledged commits; both refuse it and neither changes it.
    [Fact]
    public async Task DelayedDurabilityForced_IsRefused_AndTheMigratorDoesNotChangeIt()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;");

        (await RefusedByBothAsync(db, MigrationCatalog.Default, PlacementSchemaFailure.DelayedDurabilityForced)).ShouldContain("DELAYED_DURABILITY is FORCED");

        (await db.SchemaExistsAsync("control")).ShouldBeFalse();
        (await db.ScalarAsync<int>("SELECT CAST([delayed_durability] AS int) FROM [sys].[databases] WHERE [database_id] = DB_ID();")).ShouldBe(2);
    }

    // #141: a fully migrated database refuses verification once the setting is FORCED, and passes again under ALLOWED.
    [Fact]
    public async Task Verify_RefusesForcedDelayedDurability_OnAMigratedDatabase_AndAcceptsAllowed()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;");
        (await Should.ThrowAsync<PlacementSchemaException>(() => PlacementSchema.VerifyAsync(db.ConnectionString, Ct)))
            .Kind.ShouldBe(PlacementSchemaFailure.DelayedDurabilityForced);

        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = ALLOWED;");
        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
    }

    [Fact]
    public async Task Verify_OnAFreshDatabase_IsPending_AndCreatesNothing()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        (await Should.ThrowAsync<PlacementSchemaException>(() => PlacementSchema.VerifyAsync(db.ConnectionString, Ct)))
            .Kind.ShouldBe(PlacementSchemaFailure.Pending);

        (await db.SchemaExistsAsync("control")).ShouldBeFalse();
    }

    [Fact]
    public async Task Verify_OnAPartlyMigratedDatabase_IsPending()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, Options, Ct);

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("grown"), db.ConnectionString, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.Pending);
        error.Message.ShouldContain("demo/0003_second_table");
    }

    // The internal overloads skip the connection-string preflight, so these reach the check that asks the server which
    // database the session landed in: the one that still refuses a system database the preflight's string comparison missed.
    [Fact]
    public async Task Migrate_OnASystemDatabase_IsRefusedByTheServersAnswer_AndCreatesNothing()
    {
        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(MigrationCatalog.Default, sql.ConnectionString("master"), Options, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.SystemDatabase);
        error.Message.ShouldContain("master");
        await RequireNothingCreatedInMasterAsync();
    }

    [Fact]
    public async Task Verify_OnASystemDatabase_IsRefusedByTheServersAnswer_AndCreatesNothing()
    {
        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(MigrationCatalog.Default, sql.ConnectionString("master"), Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.SystemDatabase);
        error.Message.ShouldContain("master");
        await RequireNothingCreatedInMasterAsync();
    }

    private async Task RequireNothingCreatedInMasterAsync()
    {
        await using var master = new SqlConnection(sql.ConnectionString("master"));
        await master.OpenAsync(Ct);
        await using var command = new SqlCommand(
            "SELECT CONCAT(ISNULL(SCHEMA_ID(N'control'), 0), ISNULL(OBJECT_ID(N'[control].[SchemaMigration]'), 0));",
            master);
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("00", "neither the control schema nor the history table may exist in master");
    }

    /// <summary>
    /// Asserts that verification and then migration with <paramref name="catalog"/> both refuse with
    /// <paramref name="expected"/>, leaving the history unchanged; returns the migration's message.
    /// </summary>
    private static async Task<string> RefusedByBothAsync(TestDatabase db, MigrationCatalog catalog, PlacementSchemaFailure expected)
    {
        IReadOnlyList<string> before = await db.HistoryAsync();

        (await Should.ThrowAsync<PlacementSchemaException>(() => PlacementSchema.VerifyAsync(catalog, db.ConnectionString, Ct)))
            .Kind.ShouldBe(expected);
        PlacementSchemaException refused = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(catalog, db.ConnectionString, Options, Ct));
        refused.Kind.ShouldBe(expected);

        (await db.HistoryAsync()).ShouldBe(before);
        return refused.Message;
    }
}
