using System.Text;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The recorded history either is a prefix of each set's scripts, with the same names and checksums, applied in
/// version order; or the database is refused, never repaired.
/// </summary>
public sealed class MigrationCatalogPendingTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly MigrationCatalog Catalog = new(
    [
        new MigrationSet("control", [Script("control", 1, "schema"), Script("control", 2, "history")]),
        new MigrationSet("demo", [Script("demo", 1, "one"), Script("demo", 2, "two"), Script("demo", 3, "three")]),
        new MigrationSet("empty", []),
    ]);

    [Fact]
    public void EmptyHistory_PendsEveryScript_InSetThenVersionOrder()
    {
        Catalog.Pending([]).Select(script => script.Id)
            .ShouldBe(["control/0001_schema", "control/0002_history", "demo/0001_one", "demo/0002_two", "demo/0003_three"]);
    }

    [Fact]
    public void PartialHistory_PendsTheRestOfEachSet()
    {
        Catalog.Pending(Applied(("control", 1), ("control", 2), ("demo", 1))).Select(script => script.Id)
            .ShouldBe(["demo/0002_two", "demo/0003_three"]);
    }

    [Fact]
    public void CompleteHistory_InAnyRowOrder_PendsNothing()
    {
        Catalog.Pending(Applied(("demo", 1), ("demo", 2), ("demo", 3), ("control", 1), ("control", 2)).Reverse().ToArray())
            .ShouldBeEmpty();
    }

    [Fact]
    public void UnknownSet_IsAhead()
    {
        Refusal(Applied(("control", 1), ("control", 2), ("future", 1)), PlacementSchemaFailure.Ahead).ShouldContain("future");
    }

    [Fact]
    public void VersionBeyondTheEmbeddedScripts_IsAhead()
    {
        Refusal(Applied(("control", 1), ("control", 2), ("control", 3)), PlacementSchemaFailure.Ahead).ShouldContain("control");
        Refusal(Applied(("control", 1), ("control", 2), ("empty", 1)), PlacementSchemaFailure.Ahead).ShouldContain("empty");
    }

    [Fact]
    public void GapWithinASet_IsBrokenHistory()
    {
        Refusal(Applied(("control", 1), ("control", 2), ("demo", 1), ("demo", 3)), PlacementSchemaFailure.BrokenHistory)
            .ShouldContain("version 2 is missing");
    }

    [Fact]
    public void HistoryNotStartingAtOne_IsBrokenHistory()
    {
        Refusal(Applied(("control", 2)), PlacementSchemaFailure.BrokenHistory).ShouldContain("version 1 is missing");
    }

    [Fact]
    public void LaterVersionAppliedBeforeAnEarlierOne_IsBrokenHistory()
    {
        AppliedMigration[] history = Applied(("control", 1), ("control", 2), ("demo", 1), ("demo", 2));
        history[3] = history[3] with { AppliedAtUtc = history[2].AppliedAtUtc.AddTicks(-1) };

        Refusal(history, PlacementSchemaFailure.BrokenHistory).ShouldContain("out of order");
    }

    [Fact]
    public void VersionsAppliedInOneTransaction_ShareATimestamp()
    {
        // The bootstrap records control 0001 and 0002 in one transaction, so their timestamps can be equal.
        AppliedMigration[] history = Applied(("control", 1), ("control", 2));
        history[1] = history[1] with { AppliedAtUtc = history[0].AppliedAtUtc };

        Catalog.Pending(history).Count.ShouldBe(3);
    }

    [Fact]
    public void ChangedChecksum_IsDrift()
    {
        AppliedMigration[] history = Applied(("control", 1), ("control", 2), ("demo", 1));
        history[2] = history[2] with { Sha256 = Script("demo", 1, "one", "SELECT 'changed';").Sha256 };

        Refusal(history, PlacementSchemaFailure.Drift).ShouldContain("demo/0001_one");
    }

    [Fact]
    public void RenamedScript_IsDrift()
    {
        AppliedMigration[] history = Applied(("control", 1), ("control", 2));
        history[1] = history[1] with { Name = "renamed" };

        Refusal(history, PlacementSchemaFailure.Drift).ShouldContain("renamed");
    }

    private static string Refusal(IReadOnlyCollection<AppliedMigration> history, PlacementSchemaFailure expected)
    {
        PlacementSchemaException error = Should.Throw<PlacementSchemaException>(() => Catalog.Pending(history));
        error.Kind.ShouldBe(expected);
        return error.Message;
    }

    // History rows exactly as the runner records the catalog's scripts, one second apart in the given order.
    private static AppliedMigration[] Applied(params (string Set, int Version)[] rows) =>
        [.. rows.Select((row, index) => Recorded(row.Set, row.Version, Start.AddSeconds(index)))];

    private static AppliedMigration Recorded(string set, int version, DateTime appliedAtUtc)
    {
        MigrationScript? script = Catalog.Sets.SingleOrDefault(candidate => candidate.Name == set)?.Scripts.ElementAtOrDefault(version - 1);
        return script is null
            ? new AppliedMigration(set, version, "unknown", [.. new byte[32]], appliedAtUtc)
            : new AppliedMigration(set, version, script.Name, script.Sha256, appliedAtUtc);
    }

    private static MigrationScript Script(string set, int version, string name, string? text = null) =>
        MigrationScript.Parse(set, $"{version:D4}_{name}.sql", Encoding.UTF8.GetBytes(text ?? $"SELECT '{set}/{version}';"));
}
