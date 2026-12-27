using System.Reflection;
using System.Text;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The schema manifest (issue #97) is generated, canonical and tied to each set's last script: the catalog refuses a
/// malformed, mismatched or stale manifest when it loads, before a database is touched, and the shape comparison names
/// every missing object, extra object and differing part.
/// </summary>
public sealed class SchemaManifestTests
{
    private static readonly Assembly Fixtures = typeof(SchemaManifestTests).Assembly;

    [Fact]
    public void Default_CarriesTheEmbeddedManifest_TiedToEveryRegisteredSet()
    {
        MigrationCatalog catalog = MigrationCatalog.Default;

        catalog.Manifest.ShouldNotBeNull();
        catalog.Manifest.Sets.Select(set => set.Name).ShouldBe(MigrationCatalog.RegisteredSets);
        catalog.Manifest.Sets.Zip(catalog.Sets).ShouldAllBe(pair => pair.First.IsTiedTo(pair.Second));
    }

    [Fact]
    public void EmbeddedManifest_IsCanonical_AndEqualsTheCheckedInFile()
    {
        byte[] embedded = EmbeddedManifest();
        string text = Encoding.UTF8.GetString(embedded);

        embedded.AsSpan().StartsWith(Encoding.UTF8.Preamble).ShouldBeFalse("The manifest is UTF-8 without a BOM.");
        text.ShouldNotContain("\r");
        text.ShouldEndWith("}\n");
        SchemaManifest.Parse(embedded).ToJson()
            .ShouldBe(text, "The manifest is generated; regenerate it, do not edit it.");

        string onDisk = Path.Combine(
            FindSolutionDirectory(), "src", "Ignixa.Federation.Placement.Sql", SchemaManifest.ResourceName);
        File.ReadAllBytes(onDisk).ShouldBe(embedded, "The assembly must embed the checked-in manifest byte for byte.");
    }

    [Fact]
    public void Catalog_AcceptsAManifestTiedToItsSets()
    {
        IReadOnlyList<MigrationSet> sets = ValidSets();
        SchemaManifest manifest = SchemaManifest.Create(sets, [.. sets.Select(set => Shape(set.Name))]);

        new MigrationCatalog(sets, manifest).Manifest.ShouldBeSameAs(manifest);
        new MigrationCatalog(sets).Manifest.ShouldBeNull();
    }

    [Theory]
    [InlineData("demo/0001_one", false, "ending at 'demo/0001_one'")]
    [InlineData(
        "demo/0002_two",
        true,
        "ending at 'demo/0002_two', but the set now ends at 'demo/0002_two', or that script changed")]
    [InlineData(null, false, "ending at no script")]
    public void Catalog_RefusesAStaleManifest(string? lastScript, bool otherChecksum, string expected)
    {
        IReadOnlyList<MigrationSet> sets = ValidSets();
        string demo = lastScript is null
            ? Set("demo", null, null)
            : Set("demo", lastScript, otherChecksum ? new string('0', 64) : Sha(sets[1]));
        SchemaManifest manifest = Parse(Set("control", "control/0002_second", Sha(sets[0])), demo);

        MigrationCatalogException error =
            Should.Throw<MigrationCatalogException>(() => new MigrationCatalog(sets, manifest));

        error.Message.ShouldContain("set 'demo'");
        error.Message.ShouldContain(expected);
        error.Message.ShouldContain("now ends at 'demo/0002_two'");
        error.Message.ShouldContain(SchemaManifest.RegenerateCommand);
    }

    [Fact]
    public void Catalog_RefusesAManifestForOtherSets_OrInAnotherOrder()
    {
        IReadOnlyList<MigrationSet> sets = ValidSets();
        string control = Set("control", "control/0002_second", Sha(sets[0]));
        string demo = Set("demo", "demo/0002_two", Sha(sets[1]));

        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog(sets, Parse(control)))
            .Message.ShouldContain("names sets [control], but the catalog registers [control, demo]");
        Should.Throw<MigrationCatalogException>(() => new MigrationCatalog(sets, Parse(demo, control)))
            .Message.ShouldContain("names sets [demo, control]");
        new MigrationCatalog(sets, Parse(control, demo)).Manifest.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("not json", "malformed")]
    [InlineData("{}", "lacks 'sets'")]
    [InlineData("""{"sets":{}}""", "'sets' is not a JSON Array")]
    [InlineData("""{"sets":[],"sets":[]}""", "malformed")]
    [InlineData("""{"sets":[{"name":"control","lastScript":null,"objects":[]}]}""", "lacks 'lastScriptSha256'")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":"control/0001_a","lastScriptSha256":null,"objects":[]}]}""",
        "or neither")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":"control/0001_a","lastScriptSha256":"ABC","objects":[]}]}""",
        "not 64 lowercase hex digits")]
    [InlineData(
        """{"sets":[{"name":"","lastScript":null,"lastScriptSha256":null,"objects":[]}]}""",
        "'name' is not a non-empty string")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":null,"lastScriptSha256":null,"objects":[""" +
        """{"name":"T","type":"USER_TABLE","parts":{"column [A]":""}}]}]}""",
        "part 'column [A]' is not a non-empty string")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":null,"lastScriptSha256":null,"objects":[""" +
        """{"name":"T","type":"USER_TABLE","parts":{"a":"x","a":"y"}}]}]}""",
        "malformed")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":null,"lastScriptSha256":null,"objects":[""" +
        """{"name":"T","type":"USER_TABLE","parts":{}},{"name":"T","type":"USER_TABLE","parts":{}}]}]}""",
        "names [control].[T] (USER_TABLE) twice")]
    [InlineData(
        """{"sets":[{"name":"control","lastScript":null,"lastScriptSha256":null,"objects":[]},""" +
        """{"name":"control","lastScript":null,"lastScriptSha256":null,"objects":[]}]}""",
        "set 'control' appears more than once")]
    public void Parse_RefusesAMalformedManifest_NamingTheProblemAndTheFix(string json, string expected)
    {
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => SchemaManifest.Parse(Encoding.UTF8.GetBytes(json)));

        error.Message.ShouldContain($"The embedded {SchemaManifest.ResourceName} is malformed");
        error.Message.ShouldContain(expected);
        error.Message.ShouldContain(SchemaManifest.RegenerateCommand);
    }

    [Fact]
    public void ToJson_RoundTripsThroughParse_InCanonicalOrder()
    {
        IReadOnlyList<MigrationSet> sets = ValidSets();
        SchemaManifest manifest = SchemaManifest.Create(
            sets,
            [
                Shape("control", Table("b", ("column [Z]", "int NOT NULL"), ("column [A]", "bit NULL")), Table("a")),
                Shape("demo"),
            ]);

        string json = manifest.ToJson();

        SchemaManifest.Parse(Encoding.UTF8.GetBytes(json)).ToJson().ShouldBe(json);
        json.IndexOf("\"a\"", StringComparison.Ordinal)
            .ShouldBeLessThan(json.IndexOf("\"b\"", StringComparison.Ordinal));
        json.IndexOf("column [A]", StringComparison.Ordinal)
            .ShouldBeLessThan(json.IndexOf("column [Z]", StringComparison.Ordinal));
        json.ShouldContain("\"lastScriptSha256\": \"" + Sha(sets[0]) + "\"");
        json.ShouldNotContain("\r");
    }

    [Fact]
    public void Create_RefusesShapesThatDoNotNameTheSetsInOrder()
    {
        IReadOnlyList<MigrationSet> sets = ValidSets();

        Should.Throw<ArgumentException>(() => SchemaManifest.Create(sets, [Shape("demo"), Shape("control")]));
        Should.Throw<ArgumentException>(() => SchemaManifest.Create(sets, [Shape("control")]));
    }

    [Fact]
    public void Differences_NameEveryMissingObject_ExtraObject_AndDifferingPart()
    {
        SchemaShape expected = Shape(
            "ledger",
            Table("Gone"),
            Table(
                "Kept",
                ("column [A]", "int NOT NULL"),
                ("column [B]", "bit NULL"),
                ("column [C]", "bigint NOT NULL")),
            new SchemaObjectShape("Same", "USER_TABLE", []),
            new SchemaObjectShape("Same", "TYPE", []));
        SchemaShape found = Shape(
            "ledger",
            Table(
                "Kept",
                ("column [A]", "int NULL"),
                ("column [C]", "bigint NOT NULL"),
                ("column [D]", "int NOT NULL")),
            new SchemaObjectShape("New", "SQL_TRIGGER", []),
            new SchemaObjectShape("Same", "USER_TABLE", []));

        expected.Differences(found).ShouldBe(
        [
            "[ledger].[Gone] (USER_TABLE): expected, not found",
            "[ledger].[Kept] (USER_TABLE) column [A]: expected 'int NOT NULL', found 'int NULL'",
            "[ledger].[Kept] (USER_TABLE) column [B]: expected 'bit NULL', found none",
            "[ledger].[Kept] (USER_TABLE) column [D]: expected none, found 'int NOT NULL'",
            "[ledger].[New] (SQL_TRIGGER): found, not in the manifest",
            "[ledger].[Same] (TYPE): expected, not found",
        ]);
        expected.Differences(expected).ShouldBeEmpty();
    }

    private static IReadOnlyList<MigrationSet> ValidSets() =>
        MigrationCatalog.Load(Fixtures, "Fixtures/valid", ["control", "demo"]);

    private static string Sha(MigrationSet set) => Convert.ToHexStringLower(set.Scripts[^1].Sha256.AsSpan());

    private static SchemaShape Shape(string set, params SchemaObjectShape[] objects) => new(set, objects);

    private static SchemaObjectShape Table(string name, params (string Key, string Value)[] parts) =>
        new(name, "USER_TABLE", parts.Select(part => KeyValuePair.Create(part.Key, part.Value)));

    private static string Set(string name, string? lastScript, string? sha256) =>
        $$"""{"name":"{{name}}","lastScript":{{Json(lastScript)}},"lastScriptSha256":{{Json(sha256)}},"objects":[]}""";

    private static string Json(string? value) => value is null ? "null" : $"\"{value}\"";

    private static SchemaManifest Parse(params string[] sets) =>
        SchemaManifest.Parse(Encoding.UTF8.GetBytes($$"""{"sets":[{{string.Join(",", sets)}}]}"""));

    private static byte[] EmbeddedManifest()
    {
        using Stream stream = typeof(MigrationCatalog).Assembly.GetManifestResourceStream(SchemaManifest.ResourceName)
            ?? throw new InvalidOperationException($"The assembly does not embed {SchemaManifest.ResourceName}.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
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

        throw new DirectoryNotFoundException(
            $"No directory containing Ignixa.Federation.slnx is above '{AppContext.BaseDirectory}'.");
    }
}
