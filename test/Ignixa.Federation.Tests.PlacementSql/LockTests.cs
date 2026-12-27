using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Migrators exclude one another with an applock; a waiter that times out gets a typed, retryable error; a script that
/// loses the applock is not recorded; and a script blocked on a table lock fails after the statement lock timeout.
/// </summary>
public sealed class LockTests(SqlServerContainer sql)
{
    private const int LockRequestTimeout = 1222;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoConcurrentMigrators_ApplyEachScriptOnce_AndBothSucceed()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        MigrationCatalog catalog = Catalogs.For("slow");
        var options = new PlacementMigrationOptions { LockTimeout = TimeSpan.FromSeconds(60) };

        IReadOnlyList<string>[] results = await Task.WhenAll(
            Task.Run(() => PlacementSchema.MigrateAsync(catalog, db.ConnectionString, options, Ct), Ct),
            Task.Run(() => PlacementSchema.MigrateAsync(catalog, db.ConnectionString, options, Ct), Ct));

        // One applied everything; the other waited on the lock, then found nothing pending.
        results.Select(result => result.Count).Order().ShouldBe([0, 4]);
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1", "demo/2"]);
        await PlacementSchema.VerifyAsync(catalog, db.ConnectionString, Ct);
    }

    [Fact]
    public async Task LockHeldElsewhere_TimesOutWithATypedError_AndAppliesNothing()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await TestDatabase.ExecuteAsync(
            holder,
            "EXEC sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0, @DbPrincipal = 'db_owner';",
            new SqlParameter("@resource", PlacementSchema.LockResource));

        var options = new PlacementMigrationOptions { LockTimeout = TimeSpan.FromSeconds(1) };
        PlacementMigrationLockException error = await Should.ThrowAsync<PlacementMigrationLockException>(
            () => PlacementSchema.MigrateAsync(db.ConnectionString, options, Ct));

        error.Resource.ShouldBe(PlacementSchema.LockResource);
        error.Timeout.ShouldBe(TimeSpan.FromSeconds(1));
        error.Result.ShouldBe(-1);
        (await db.SchemaExistsAsync("control")).ShouldBeFalse();
    }

    [Fact]
    public async Task ScriptThatReleasesTheApplock_IsLockLost_AndNeitherItsTableNorItsHistoryRowCommits()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("released"), db.ConnectionString, new PlacementMigrationOptions(), Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.LockLost);
        error.Message.ShouldContain("demo/0002_released_table");
        (await db.ExistsAsync("[demo].[Released]")).ShouldBeFalse();
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
    }

    [Fact]
    public async Task TriggerThatReleasesTheApplockDuringTheHistoryInsert_IsLockLost_AndNeitherTheScriptNorItsHistoryRowCommits()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, new PlacementMigrationOptions(), Ct);

        // Created by the test's own setup: the build gate refuses CREATE TRIGGER in a migration script. It fires on the
        // runner's INSERT of the next script's history row, after the runner's pre-record lock check has passed.
        await db.ExecuteAsync(
            $"""
            CREATE TRIGGER [control].[ReleaseApplockOnRecord] ON [control].[SchemaMigration] AFTER INSERT AS
            BEGIN
                EXEC [sys].[sp_releaseapplock] @Resource = N'{PlacementSchema.LockResource}', @LockOwner = N'Session', @DbPrincipal = N'db_owner';
            END;
            """);
        try
        {
            PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
                () => PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, new PlacementMigrationOptions(), Ct));

            error.Kind.ShouldBe(PlacementSchemaFailure.LockLost);
            error.Message.ShouldContain("demo/0003_second_table");
            (await db.ExistsAsync("[demo].[U]")).ShouldBeFalse();
            (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1", "demo/2"]);
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER [control].[ReleaseApplockOnRecord];");
        }
    }

    [Fact]
    public async Task TriggerThatCommitsAndBeginsAnotherTransactionDuringTheHistoryInsert_IsScriptChangedSession_NotACommitFailure()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, new PlacementMigrationOptions(), Ct);

        // Keeps @@TRANCOUNT and XACT_STATE() at 1, so only the transaction id shows that the runner's transaction ended.
        await db.ExecuteAsync(
            """
            CREATE TRIGGER [control].[ReplaceTransactionOnRecord] ON [control].[SchemaMigration] AFTER INSERT AS
            BEGIN
                COMMIT TRANSACTION;
                BEGIN TRANSACTION;
            END;
            """);
        try
        {
            PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
                () => PlacementSchema.MigrateAsync(Catalogs.For("grown"), db.ConnectionString, new PlacementMigrationOptions(), Ct));

            error.Kind.ShouldBe(PlacementSchemaFailure.ScriptChangedSession);
            error.Message.ShouldContain("A trigger on the history table ended the runner's transaction");
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER [control].[ReplaceTransactionOnRecord];");
        }
    }

    [Fact]
    public async Task ScriptBlockedByAnUndrainedWriter_FailsAfterTheStatementLockTimeout_AndRollsBack()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, new PlacementMigrationOptions(), Ct);

        // A writer holds a table lock that the next script's ALTER TABLE must wait for.
        await using var writer = new SqlConnection(db.ConnectionString);
        await writer.OpenAsync(Ct);
        await using var writing = (SqlTransaction)await writer.BeginTransactionAsync(Ct);
        await using (var command = new SqlCommand("SELECT COUNT(*) FROM [demo].[T] WITH (TABLOCKX, HOLDLOCK);", writer, writing))
        {
            await command.ExecuteScalarAsync(Ct);
        }

        var options = new PlacementMigrationOptions { StatementLockTimeout = TimeSpan.FromSeconds(1) };
        SqlException error = await Should.ThrowAsync<SqlException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("blocked"), db.ConnectionString, options, Ct));

        error.Number.ShouldBe(LockRequestTimeout);
        await writing.RollbackAsync(Ct);
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1", "demo/2"]);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [sys].[columns] WHERE [object_id] = OBJECT_ID(N'[demo].[T]') AND [name] = N'Note';")).ShouldBe(0);
    }
}
