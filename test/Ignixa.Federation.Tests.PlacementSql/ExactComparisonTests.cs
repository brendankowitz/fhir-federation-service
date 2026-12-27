using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// Identities that differ only in case are distinct in a _BIN2 column or as bytes, although the database's default
/// collation folds case; the runner refuses character columns of tables, views, table-valued functions and table types
/// that would fold.
/// </summary>
public sealed class ExactComparisonTests(SqlServerContainer sql)
{
    private const int UniqueKeyViolation = 2627;

    private static readonly PlacementMigrationOptions Options = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("[demo].[ExactText]")]
    [InlineData("[demo].[ExactUnicode]")]
    public async Task Bin2Column_KeepsIdentitiesThatDifferOnlyInCaseDistinct(string table)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("exact"), db.ConnectionString, Options, Ct);

        await db.ExecuteAsync($"INSERT INTO {table} ([Id]) VALUES (N'Patient/abc'), (N'Patient/ABC');");

        (await db.ColumnAsync($"SELECT [Id] FROM {table} WHERE [Id] = N'Patient/abc';")).ShouldBe(["Patient/abc"]);
        (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM {table};")).ShouldBe(2);
    }

    [Fact]
    public async Task DefaultCollationColumn_FoldsTheSameIdentities_TheControlCase()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await db.ExecuteAsync("CREATE TABLE [dbo].[Folding] ([Id] nvarchar(64) NOT NULL CONSTRAINT [UQ_Folding] UNIQUE);");
        await db.ExecuteAsync("INSERT INTO [dbo].[Folding] ([Id]) VALUES (N'Patient/abc');");

        SqlException error = await Should.ThrowAsync<SqlException>(
            () => db.ExecuteAsync("INSERT INTO [dbo].[Folding] ([Id]) VALUES (N'Patient/ABC');"));

        error.Number.ShouldBe(UniqueKeyViolation);
        (await db.ColumnAsync("SELECT [Id] FROM [dbo].[Folding] WHERE [Id] = N'Patient/ABC';")).ShouldBe(["Patient/abc"]);
    }

    [Fact]
    public async Task VarbinaryColumn_KeepsTheUtf8BytesOfBothIdentities()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("exact"), db.ConnectionString, Options, Ct);
        byte[] lower = "Patient/abc"u8.ToArray();
        byte[] upper = "Patient/ABC"u8.ToArray();

        await db.ExecuteAsync(
            "INSERT INTO [demo].[ExactBytes] ([Id]) VALUES (@lower), (@upper);",
            new SqlParameter("@lower", lower),
            new SqlParameter("@upper", upper));

        (await db.ColumnAsync("SELECT CONVERT(varchar(128), [Id], 2) FROM [demo].[ExactBytes] ORDER BY [Id];"))
            .ShouldBe([Convert.ToHexString(upper), Convert.ToHexString(lower)]);
        (await db.ColumnAsync("SELECT CONVERT(varchar(128), [Id], 2) FROM [demo].[ExactBytes] WHERE [Id] = @lower;", new SqlParameter("@lower", lower)))
            .ShouldBe([Convert.ToHexString(lower)]);
    }

    [Theory]
    [InlineData("ALTER TABLE [demo].[ExactText] ADD [Label] nvarchar(10) NULL;", "[demo].[ExactText].[Label]")]
    [InlineData("ALTER TABLE [demo].[ExactText] ADD [Label] nvarchar(10) COLLATE Latin1_General_100_CS_AS NULL;", "[demo].[ExactText].[Label]")]
    [InlineData("CREATE TYPE [demo].[LooseList] AS TABLE ([Name] nvarchar(10) NOT NULL);", "[demo].[LooseList].[Name]")]
    [InlineData("CREATE VIEW [demo].[LooseView] AS SELECT CONVERT(nvarchar(10), N'x') AS [Name];", "[demo].[LooseView].[Name]")]
    [InlineData("CREATE FUNCTION [demo].[LooseRows]() RETURNS TABLE AS RETURN SELECT CONVERT(nvarchar(10), N'x') AS [Name];", "[demo].[LooseRows].[Name]")]
    [InlineData("CREATE FUNCTION [demo].[LooseTable]() RETURNS @rows TABLE ([Name] nvarchar(10) NULL) AS BEGIN RETURN; END;", "[demo].[LooseTable].[Name]")]
    public async Task FoldingColumnAddedOutsideTheRunner_IsRefusedByVerifyAndMigrate(string ddl, string column)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(Catalogs.For("exact"), db.ConnectionString, Options, Ct);
        await db.ExecuteAsync(ddl);
        IReadOnlyList<string> history = await db.HistoryAsync();

        PlacementSchemaException verified = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.VerifyAsync(Catalogs.For("exact"), db.ConnectionString, Ct));
        PlacementSchemaException migrated = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("exact"), db.ConnectionString, Options, Ct));

        verified.Kind.ShouldBe(PlacementSchemaFailure.NonBinaryCollation);
        verified.Message.ShouldContain(column);
        migrated.Kind.ShouldBe(PlacementSchemaFailure.NonBinaryCollation);
        migrated.Message.ShouldContain(column);
        (await db.HistoryAsync()).ShouldBe(history);
    }

    [Fact]
    public async Task Migrate_RefusesAScriptThatCreatesAFoldingColumn_AndCommitsNothingOfIt()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(
            () => PlacementSchema.MigrateAsync(Catalogs.For("loose"), db.ConnectionString, Options, Ct));

        error.Kind.ShouldBe(PlacementSchemaFailure.NonBinaryCollation);
        error.Message.ShouldContain("[demo].[Loose].[Name]");
        (await db.ExistsAsync("[demo].[Loose]")).ShouldBeFalse();
        (await db.AppliedAsync()).ShouldBe(["control/1", "control/2", "demo/1"]);
    }
}
