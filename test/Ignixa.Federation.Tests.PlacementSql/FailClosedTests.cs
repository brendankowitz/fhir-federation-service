using Ignixa.Federation.Placement.Sql;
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
    public async Task LaterVersionRecordedBeforeAnEarlierOne_IsBrokenHistory()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, Options, Ct);
        await db.ExecuteAsync(
            """
            UPDATE [control].[SchemaMigration]
            SET [AppliedAtUtc] = DATEADD(MINUTE, -1, (SELECT [AppliedAtUtc] FROM [control].[SchemaMigration] WHERE [Set] = 'demo' AND [Version] = 2))
            WHERE [Set] = 'demo' AND [Version] = 3;
            """);

        (await RefusedByBothAsync(db, Catalogs.For("grown"), PlacementSchemaFailure.BrokenHistory)).ShouldContain("out of order");
    }

    [Fact]
    public async Task ReadCommittedSnapshotOff_IsRefused_AndTheMigratorDoesNotChangeIt()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(readCommittedSnapshot: false);

        await RefusedByBothAsync(db, MigrationCatalog.Default, PlacementSchemaFailure.ReadCommittedSnapshotOff);

        (await db.SchemaExistsAsync("control")).ShouldBeFalse();
        (await db.ScalarAsync<bool>("SELECT [is_read_committed_snapshot_on] FROM [sys].[databases] WHERE [database_id] = DB_ID();")).ShouldBeFalse();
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
