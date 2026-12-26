using System.Reflection;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The catalog is one static list of sets; scripts come only from registered set folders, numbered contiguously from
/// 0001, and any deviation fails when the catalog loads, before a database is touched.
/// </summary>
public sealed class MigrationCatalogLoadTests
{
    // SHA-256 of the production control scripts' LF-normalized UTF-8 text, as databases record them.
    private const string ControlSchemaSha256 = "041AC859E1CFB75ED318B21EAD0307E1CC50C2DDC328F6504ED1A28EE3B39472";
    private const string SchemaMigrationSha256 = "FCD6517BC32FA9AB1BFBE89D87FC2B24920E79546E5014E537AB4C0624C511A5";

    private static readonly Assembly Fixtures = typeof(MigrationCatalogLoadTests).Assembly;

    [Fact]
    public void Default_RegistersTheFourSetsInOrder_WithControlBootstrappingTheHistory()
    {
        MigrationCatalog catalog = MigrationCatalog.Default;

        catalog.Sets.Select(set => set.Name).ShouldBe(["control", "unit", "ledger", "placement"]);
        catalog.Sets[0].Scripts.Select(script => script.Id).ShouldBe(["control/0001_control_schema", "control/0002_schema_migration"]);
        catalog.Sets.Skip(1).ShouldAllBe(set => set.Scripts.Count == 0);
    }

    [Fact]
    public void Default_ControlScripts_KeepTheirAppliedChecksums()
    {
        // Applied scripts never change: a database that ran these records exactly these hashes. Changing a production
        // script breaks every database it was applied to; add a new script instead.
        MigrationCatalog.Default.Sets[0].Scripts
            .Select(script => Convert.ToHexString(script.Sha256.AsSpan()))
            .ShouldBe([ControlSchemaSha256, SchemaMigrationSha256]);
    }

    [Fact]
    public void Default_ControlSchemaScript_IsTheOnlyStatementInItsBatch()
    {
        MigrationCatalog.Default.Sets[0].Scripts[0].Text.ShouldBe("CREATE SCHEMA [control] AUTHORIZATION [dbo];\n");
    }

    [Fact]
    public void Load_OrdersScriptsByVersion_AndLoadsAnEmptySet()
    {
        IReadOnlyList<MigrationSet> sets = MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo", "empty"]);

        sets.Select(set => set.Name).ShouldBe(["control", "demo", "empty"]);
        sets[0].Scripts.Select(script => script.Id).ShouldBe(["control/0001_first", "control/0002_second"]);
        sets[1].Scripts.Select(script => script.Id).ShouldBe(["demo/0001_one", "demo/0002_two"]);
        sets[2].Scripts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("unregistered", "stray")]
    [InlineData("nested", "old")]
    [InlineData("loose", "0001_first.sql")]
    [InlineData("duplicate", "0001")]
    [InlineData("gap", "missing version 0002")]
    [InlineData("late", "missing version 0001")]
    [InlineData("malformed", "0001-First.sql")]
    [InlineData("batch", "GO")]
    public void Load_InvalidFolder_FailsNamingTheProblem(string fixture, string expected)
    {
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationCatalog.Load(Fixtures, $"Fixtures/{fixture}", ["control"]));

        error.Message.ShouldContain(expected);
    }

    [Fact]
    public void Load_SetRegisteredOnlyInTheCatalog_StillRequiresEveryFolderToBeRegistered()
    {
        // Registering 'demo' but not 'control' leaves control's scripts under an unregistered folder.
        Should.Throw<MigrationCatalogException>(() => MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["demo"]))
            .Message.ShouldContain("control");
    }

    [Theory]
    [InlineData("Control")]
    [InlineData("1st")]
    [InlineData("my_set")]
    [InlineData("")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    public void Load_InvalidSetName_Fails(string setName)
    {
        Should.Throw<MigrationCatalogException>(() => MigrationCatalog.Load(Fixtures, "Fixtures/none", [setName]));
    }

    [Fact]
    public void Load_SetNamedTwice_Fails()
    {
        Should.Throw<MigrationCatalogException>(() => MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo", "control"]))
            .Message.ShouldContain("more than once");
    }

    [Fact]
    public void Catalog_MustStartWithControl()
    {
        IReadOnlyList<MigrationSet> sets = MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo"]);

        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([sets[1], sets[0]]));
        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([]));
        new MigrationCatalog(sets).Sets.Count.ShouldBe(2);
    }

    [Fact]
    public void Catalog_RefusesASetTwice()
    {
        IReadOnlyList<MigrationSet> sets = MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo"]);

        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([sets[0], sets[1], sets[1]]))
            .Message.ShouldContain("demo");
    }
}
