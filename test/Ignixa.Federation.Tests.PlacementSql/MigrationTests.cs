using Ignixa.Federation.Placement.Sql;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The runner applies what is pending, one transaction per script with its history row, sends each script as one
/// batch, leaves nothing behind when a script fails, and refuses a script that changes its transaction or database.
/// </summary>
public sealed class MigrationTests(SqlServerContainer sql)
{
    private static readonly PlacementMigrationOptions Options = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreshInstall_AppliesTheControlSet_RecordsTheEmbeddedChecksums_AndVerifies()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        IReadOnlyList<string> applied = await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        applied.ShouldBe(["control/0001_control_schema", "control/0002_schema_migration"]);
        (await db.ColumnAsync("SELECT CONCAT([Set], '/', [Version], ' ', [Name], ' ', CONVERT(varchar(64), [Sha256], 2)) FROM [control].[SchemaMigration] ORDER BY [Version];"))
            .ShouldBe(MigrationCatalog.Default.Sets[0].Scripts.Select(script => $"control/{script.Version} {script.Name} {Convert.ToHexString(script.Sha256.AsSpan())}"));
        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
    }

    [Fact]
    public async Task Rerun_AppliesNothing_AndLeavesTheHistoryAsItWas()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        MigrationCatalog catalog = Catalogs.For("grown");
        (await PlacementSchema.MigrateAsync(catalog, db.ConnectionString, Options, Ct)).Count.ShouldBe(5);
        IReadOnlyList<string> history = await db.HistoryAsync();

        (await PlacementSchema.MigrateAsync(catalog, db.ConnectionString, Options, Ct)).ShouldBeEmpty();

        (await db.HistoryAsync()).ShouldBe(history);
        await PlacementSchema.VerifyAsync(catalog, db.ConnectionString, Ct);
    }

    [Fact]
    public async Task FailedScript_LeavesNoHistoryRowOrPartialDdl_AndTheNextMigratorGetsTheLockAtOnce()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        await Should.ThrowAsync<Microsoft.Data.SqlClient.SqlException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("failing"), db.ConnectionString, Options, Ct));

        // Scripts before the failing one committed; the failing one left neither its table nor its history row.
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
        (await db.ExistsAsync("[demo].[Partial]")).ShouldBeFalse();

        // The failed migrator's session has ended, so the lock is free now: a 1 ms wait is enough to take it.
        var shortWait = new PlacementMigrationOptions { LockTimeout = TimeSpan.FromMilliseconds(1) };
        (await PlacementSchema.MigrateAsync(Catalogs.For("base"), db.ConnectionString, shortWait, Ct)).ShouldBe(["demo/0002_table"]);
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1", "demo/2"]);
    }

    [Fact]
    public async Task SchemaProcedureAndViewOnlyScripts_ApplyAsWholeBatches()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        (await PlacementSchema.MigrateAsync(Catalogs.For("batches"), db.ConnectionString, Options, Ct))
            .ShouldBe(["control/0001_control_schema", "control/0002_schema_migration", "demo/0001_demo_schema", "demo/0002_answer_procedure", "demo/0003_answer_view"]);

        (await db.ScalarAsync<int>("EXEC [demo].[Answer];")).ShouldBe(42);
        (await db.ScalarAsync<int>("SELECT [Answer] FROM [demo].[AnswerView];")).ShouldBe(42);
        await PlacementSchema.VerifyAsync(Catalogs.For("batches"), db.ConnectionString, Ct);
    }

    // The load-time rule only reads line starts, so these scripts reach the server; the post-script check refuses them.
    [Theory]
    [InlineData("nested", "[demo].[Nested]", "@@TRANCOUNT 2")]
    [InlineData("switched", "[demo].[Switched]", "database 'master'")]
    public async Task ScriptThatChangesItsTransactionOrDatabase_IsRefused_AndRollsBack(string @case, string table, string observed)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For(@case), db.ConnectionString, Options, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.ScriptChangedSession);
        error.Message.ShouldContain(observed);
        (await db.ExistsAsync(table)).ShouldBeFalse();
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
    }

    // Detection, not accepted behaviour: the build gate (TransactionControlGate in the unit tests) keeps a script with a
    // COMMIT or ROLLBACK from shipping, and these test-only catalogs bypass it on purpose. A mid-line COMMIT or ROLLBACK
    // ends the runner's transaction, so work before the COMMIT, or after the ROLLBACK, is already committed when the
    // post-script check runs; the runner cannot undo it. It refuses, says the schema needs inspecting, and writes no
    // history row.
    [Theory]
    [InlineData("committed", "[demo].[Committed]", null)]
    [InlineData("rolledback", "[demo].[Orphan]", "[demo].[Discarded]")]
    public async Task ScriptThatEndsTheRunnersTransaction_IsDetected_WhichTheBuildGatePrevents_ItsCommittedWorkStaysUnrecorded(
        string @case,
        string committedTable,
        string? discardedTable)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For(@case), db.ConnectionString, Options, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.ScriptChangedSession);
        error.Message.ShouldContain("@@TRANCOUNT 0");
        error.Message.ShouldContain("The script ended the runner's transaction itself.");
        error.Message.ShouldContain("Inspect the set's schema and repair by hand before rerunning.");
        error.Message.ShouldNotContain("was rolled back");
        (await db.ExistsAsync(committedTable)).ShouldBeTrue();
        if (discardedTable is not null)
        {
            (await db.ExistsAsync(discardedTable)).ShouldBeFalse();
        }

        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
    }

    // Detection, not accepted behaviour, as above. COMMIT; BEGIN TRAN; leaves @@TRANCOUNT and XACT_STATE() at 1, so only
    // CURRENT_TRANSACTION_ID() shows that the runner's transaction ended and another began.
    [Fact]
    public async Task ScriptThatCommitsAndBeginsAnotherTransaction_IsDetectedByItsTransactionId_ItsCommittedWorkStaysUnrecorded()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("recommitted"), db.ConnectionString, Options, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.ScriptChangedSession);
        error.Message.ShouldMatch(@"CURRENT_TRANSACTION_ID\(\) was \d+ before the script and is \d+ after it");
        error.Message.ShouldContain("ended the runner's transaction and began another");
        error.Message.ShouldContain("Nothing is recorded for it.");
        error.Message.ShouldContain("Inspect the set's schema and repair by hand before rerunning.");
        (await db.ExistsAsync("[demo].[Recommitted]")).ShouldBeTrue();
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
    }
}
