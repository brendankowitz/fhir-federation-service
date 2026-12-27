using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The schema-level rules the reader applies to what it read: a missing schema, a schema spelled differently, and the
/// count backstop that turns a row the read could not place into a difference instead of an omission. The query itself
/// runs only against SQL Server, in the PlacementSql container tests.
/// </summary>
public sealed class SchemaShapeReaderTests
{
    private static readonly SchemaObjectShape[] Read =
    [
        new("Intent", "USER_TABLE", [Part("column [A]", "int NOT NULL"), Part("column [B]", "int NULL"),
            Part("column order", "[A], [B]")]),
        new("PK_Intent", "PRIMARY_KEY_CONSTRAINT", [Part("table", "[Intent]")]),
        new("Counter", "TYPE", []),
    ];

    [Fact]
    public void Discrepancies_AreNone_WhenTheSchemaIsSpelledAsTheSet_AndTheCountsAgree()
    {
        SchemaShapeReader.Discrepancies("ledger", "ledger", catalogObjects: 2, catalogColumns: 2, Read)
            .ShouldBeEmpty();
    }

    [Fact]
    public void Discrepancies_ReportAMissingSchema_AndNothingElse()
    {
        SchemaShapeReader.Discrepancies("placement", schemaName: null, catalogObjects: 0, catalogColumns: 0, [])
            .ShouldBe(["[placement] (SCHEMA): expected, not found"]);
    }

    [Fact]
    public void Discrepancies_ReportASchemaSpelledInAnotherCase()
    {
        SchemaShapeReader.Discrepancies("placement", "Placement", catalogObjects: 0, catalogColumns: 0, [])
            .ShouldBe(["[placement] (SCHEMA) name: expected 'placement', found 'Placement'"]);
    }

    [Fact]
    public void Discrepancies_ReportAnObjectTheReadCouldNotPlace_NotCountingTypes()
    {
        SchemaShapeReader.Discrepancies("ledger", "ledger", catalogObjects: 3, catalogColumns: 2, Read)
            .ShouldBe(["[ledger] (SCHEMA) object count: the catalog lists 3, the shape holds 2"]);
    }

    [Fact]
    public void Discrepancies_ReportAColumnTheReadCouldNotPlace_NotCountingTheColumnOrder()
    {
        SchemaShapeReader.Discrepancies("ledger", "ledger", catalogObjects: 2, catalogColumns: 3, Read)
            .ShouldBe(["[ledger] (SCHEMA) column count: the catalog lists 3, the shape holds 2"]);
    }

    private static KeyValuePair<string, string> Part(string key, string value) => KeyValuePair.Create(key, value);
}
