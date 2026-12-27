using System.Text;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The recorded history either is a prefix of each set's scripts, with the same names and checksums, applied in
/// version order (by the history's insertion sequence, not its clock); or the database is refused, never repaired.
/// </summary>
public sealed class MigrationCatalogPendingTests
{
    private static readonly MigrationCatalog Catalog = new(
    [
        new MigrationSet("control", [Script("control", 1, "schema"), Script("control", 2, "history")]),
        new MigrationSet("demo", [Script("demo", 1, "one"), Script("demo", 2, "two"), Script("demo", 3, "three")]),
        new MigrationSet("empty", []),
    ],
    manifest: null);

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
    public void LaterVersionInsertedBeforeAnEarlierOne_IsBrokenHistory()
    {
        AppliedMigration[] history = Applied(("control", 1), ("control", 2), ("demo", 1), ("demo", 2));
        (history[2], history[3]) = (history[2] with { Sequence = history[3].Sequence }, history[3] with { Sequence = history[2].Sequence });

        Refusal(history, PlacementSchemaFailure.BrokenHistory).ShouldContain("out of order");
    }

    [Fact]
    public void TwoVersionsWithOneSequence_IsBrokenHistory()
    {
        // Sequence is an identity, so two rows never share a value; equal values mean the history was edited.
        AppliedMigration[] history = Applied(("control", 1), ("control", 2));
        history[1] = history[1] with { Sequence = history[0].Sequence };

        Refusal(history, PlacementSchemaFailure.BrokenHistory).ShouldContain("out of order");
    }

    [Fact]
    public void SequenceGaps_AreAccepted()
    {
        // An identity skips values after a rollback or a restart; only the order matters.
        AppliedMigration[] history = Applied(("control", 1), ("control", 2), ("demo", 1));
        history[1] = history[1] with { Sequence = 1000 };
        history[2] = history[2] with { Sequence = 5000 };

        Catalog.Pending(history).Select(script => script.Id).ShouldBe(["demo/0002_two", "demo/0003_three"]);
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

    // History rows exactly as the runner records the catalog's scripts, with ascending sequence values in the given order.
    private static AppliedMigration[] Applied(params (string Set, int Version)[] rows) =>
        [.. rows.Select((row, index) => Recorded(row.Set, row.Version, index + 1))];

    private static AppliedMigration Recorded(string set, int version, long sequence)
    {
        MigrationScript? script = Catalog.Sets.SingleOrDefault(candidate => candidate.Name == set)?.Scripts.ElementAtOrDefault(version - 1);
        return script is null
            ? new AppliedMigration(set, version, "unknown", [.. new byte[32]], sequence)
            : new AppliedMigration(set, version, script.Name, script.Sha256, sequence);
    }

    private static MigrationScript Script(string set, int version, string name, string? text = null) =>
        MigrationScript.Parse(set, $"{version:D4}_{name}.sql", Encoding.UTF8.GetBytes(text ?? $"SELECT '{set}/{version}';"));
}
