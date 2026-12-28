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
        catalog.Sets[1].Scripts.Select(script => script.Id).ShouldBe(["unit/0001_unit_schema", "unit/0002_activation", "unit/0003_attempt_tables", "unit/0004_activation_gate", "unit/0005_bootstrap_activation", "unit/0006_close_activation", "unit/0007_gate_transition_predecessor", "unit/0008_rekey_activation", "unit/0009_repin_activation", "unit/0010_raise_seal_key_floor"]);
        catalog.Sets[2].Scripts.Select(script => script.Id).ShouldBe(["ledger/0001_ledger_schema", "ledger/0002_intent", "ledger/0003_encryption_counter"]);
        catalog.Sets[3].Scripts.Select(script => script.Id).ShouldBe(["placement/0001_placement_schema", "placement/0002_catalog", "placement/0003_advance_catalog_counter", "placement/0004_insert_attempt"]);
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

    [Theory]
    [InlineData(1, "unit")]
    [InlineData(2, "ledger")]
    public void Default_UnitAndLedgerSchemaScripts_CreateTheirSchemaAlone(int set, string schema)
    {
        MigrationCatalog.Default.Sets[set].Scripts[0].Text.ShouldBe($"EXEC (N'CREATE SCHEMA [{schema}] AUTHORIZATION [dbo];');\n");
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
    [InlineData("badext-last", "0002_b.sql.bak")]
    [InlineData("badname-middle", "0002_B.SQL")]
    [InlineData("badcase", "0001_Name.sql")]
    [InlineData("badtext", "notes.txt")]
    [InlineData("loose-text", "README.md")]
    [InlineData("culture-last", "control/0002_b.fr.sql")]
    [InlineData("culture-enus", "control/0002_b.en-US.bak")]
    public void Load_InvalidFolder_FailsNamingTheProblem(string fixture, string expected)
    {
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationCatalog.Load(Fixtures, $"Fixtures/{fixture}", ["control"]));

        error.Message.ShouldContain(expected);
    }

    [Fact]
    public void Load_BadExtensionOnTheLastScript_IsRefusedEvenThoughNoGapShows()
    {
        // 0001_a.sql plus 0002_b.sql.bak: were the .bak skipped, the set would be contiguous and load as one script.
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationCatalog.Load(Fixtures, "Fixtures/badext-last", ["control"]));

        error.Message.ShouldContain("is not named NNNN_name.sql");
        error.Message.ShouldContain("control/0002_b.sql.bak");
    }

    [Fact]
    public void Load_BadNameInTheMiddle_IsRefusedForItsNameNotAsAGap()
    {
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationCatalog.Load(Fixtures, "Fixtures/badname-middle", ["control"]));

        error.Message.ShouldContain("is not named NNNN_name.sql");
        error.Message.ShouldContain("control/0002_B.SQL");
        error.Message.ShouldNotContain("missing version");
    }

    [Fact]
    public void Shipped_EmbeddedMigrationResources_EqualTheFilesUnderTheSourceMigrationsFolder()
    {
        // Catches a build change that stops embedding a file: the shipped assembly must carry exactly the source tree's
        // Migrations files under their logical names, nothing missing and nothing extra.
        string[] embedded =
        [
            .. typeof(MigrationCatalog).Assembly.GetManifestResourceNames()
                .Select(name => name.Replace('\\', '/'))
                .Where(name => name.StartsWith("Migrations/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
        ];

        string migrations = Path.Combine(FindSolutionDirectory(), "src", "Ignixa.Federation.Placement.Sql", "Migrations");
        string[] onDisk =
        [
            .. Directory.EnumerateFiles(migrations, "*", SearchOption.AllDirectories)
                .Select(path => "Migrations/" + Path.GetRelativePath(migrations, path).Replace('\\', '/'))
                .Order(StringComparer.Ordinal),
        ];

        onDisk.ShouldNotBeEmpty();
        string[] missing = [.. onDisk.Except(embedded, StringComparer.Ordinal)];
        string[] extra = [.. embedded.Except(onDisk, StringComparer.Ordinal)];
        (missing.Length + extra.Length).ShouldBe(
            0,
            $"The shipped assembly's Migrations resources differ from the source tree. Missing from the assembly: [{string.Join(", ", missing)}]. Extra in the assembly: [{string.Join(", ", extra)}].");
    }

    private static string FindSolutionDirectory()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ignixa.Federation.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            $"No directory containing Ignixa.Federation.slnx is above '{AppContext.BaseDirectory}'; the shipped-resource parity test cannot locate the source tree.");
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

        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([sets[1], sets[0]], manifest: null));
        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([], manifest: null));
        new MigrationCatalog(sets, manifest: null).Sets.Count.ShouldBe(2);
    }

    [Fact]
    public void Catalog_RefusesASetTwice()
    {
        IReadOnlyList<MigrationSet> sets = MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo"]);

        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog([sets[0], sets[1], sets[1]], manifest: null))
            .Message.ShouldContain("demo");
    }
}
