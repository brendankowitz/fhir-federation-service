using Ignixa.Federation.Placement.Sql;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>Test-only catalogs: the production control set, then one <c>demo</c> set from <c>Cases/{case}/demo</c>.</summary>
internal static class Catalogs
{
    /// <summary>The demo set's schema, which each case's 0001 script creates.</summary>
    public const string Demo = "demo";

    public static MigrationCatalog For(string caseName) => new(
    [
        MigrationCatalog.Default.Sets[0],
        .. MigrationCatalog.Load(typeof(Catalogs).Assembly, $"Cases/{caseName}", [Demo]),
    ]);
}
