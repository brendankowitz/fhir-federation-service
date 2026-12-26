using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>Migrators exclude one another with an applock; a waiter that times out gets a typed, retryable error.</summary>
public sealed class LockTests(SqlServerContainer sql)
{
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
}
