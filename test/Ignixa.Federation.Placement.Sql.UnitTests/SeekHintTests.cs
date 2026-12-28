using System.Text.RegularExpressions;
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// #178: every read that joins or lists more than one row of a unit or placement table seeks by key (FORCESEEK), with its
/// locking hint kept. The container tests show each read finishes while another transaction holds unrelated rows, but a
/// read that happens to seek without the hint passes them with the hint removed; these pin every table's hint in each
/// statement's text, so removing one fails here. A read of one row by primary key is listed with the hint it keeps.
/// </summary>
public sealed partial class SeekHintTests
{
    private const string Sought = "READCOMMITTEDLOCK, FORCESEEK";

    // Each statement, as the product runs it, and every table it names in order, with that table's hint.
    private static readonly Dictionary<string, (string Text, string[] Tables)> Statements = new(StringComparer.Ordinal)
    {
        ["catalog counter"] = (Enlisted(SqlPlacementCatalog.CounterBranch), ["CatalogCounter"]),
        ["catalog assignment"] = (Enlisted(SqlPlacementCatalog.AssignmentBranch), [$"Assignment {Sought}"]),
        ["catalog owner probe"] = (
            Enlisted(SqlPlacementCatalog.OwnerProbeBranch),
            [$"Assignment {Sought}", $"Identity {Sought}", $"Assignment {Sought}", $"CreatePair {Sought}"]),
        ["catalog identity read"] = (
            Enlisted(SqlPlacementCatalog.IdentityBranch), [$"Identity {Sought}", $"Assignment {Sought}", $"CreatePair {Sought}"]),
        ["catalog head"] = (Enlisted(SqlPlacementCatalog.HeadBranch), [$"ChainHead {Sought}"]),
        ["settlement barrier"] = (Enlisted(SqlPlacementCatalog.Barrier), [$"PendingMembership {Sought}", $"Seal {Sought}"]),
        ["chain head read"] = (
            SqlPlacementUnitOfWork.ReadHead, ["ChainHead READCOMMITTEDLOCK", "Attempt READCOMMITTEDLOCK", $"Receipt {Sought}"]),
        ["unit latest attempt"] = (SqlPlacementUnits.LatestAttempt, [$"Seal {Sought}", $"PendingMembership {Sought}"]),
        ["ledger latest attempt"] = (SqlMutationLedger.LatestLedgerAttempt, [$"Seal {Sought}", $"PendingMembership {Sought}"]),
        ["ledger claim receipts"] = (SqlMutationLedger.ReadClaimReceipts, [$"Receipt {Sought}"]),
        ["settlement attempt"] = (
            SqlAttemptSettler.ReadAttempt,
            ["Attempt UPDLOCK, ROWLOCK", $"PendingMembership {Sought}", $"Receipt {Sought}", "Seal READCOMMITTEDLOCK"]),
        ["settlement position"] = (SqlAttemptSettler.ReadPosition, [$"Receipt {Sought}"]),
        ["settlement manifest hash"] = (SqlAttemptSettler.ReadManifestHash, ["Attempt READCOMMITTEDLOCK"]),
    };

    public static TheoryData<string> StatementNames => [.. Statements.Keys];

    [Theory]
    [MemberData(nameof(StatementNames))]
    public void EveryTableAStatementNames_HasItsHint(string statement)
    {
        (string text, string[] tables) = Statements[statement];

        Tables(text).ShouldBe(tables, statement);
    }

    [Fact]
    public void TheCatalogsHint_SeeksEnlisted_AndIsEmptyStandalone()
    {
        SqlPlacementCatalog.TableHint(enlisted: true).ShouldBe($" WITH ({Sought})");
        SqlPlacementCatalog.TableHint(enlisted: false).ShouldBeEmpty("a standalone read reads a snapshot and waits on no lock");
    }

    // The reader itself: a table with no alias, with an alias, with and without a hint.
    [Fact]
    public void TheTableReader_ReadsEachTablesHint()
    {
        Tables("SELECT 1 FROM [unit].[Seal] s WITH (READCOMMITTEDLOCK, FORCESEEK) JOIN [placement].[Identity] i ON 1 = 1 WHERE EXISTS (SELECT 1 FROM [unit].[Receipt] WITH (READCOMMITTEDLOCK) WHERE 1 = 1)")
            .ShouldBe([$"Seal {Sought}", "Identity", "Receipt READCOMMITTEDLOCK"]);
    }

    private static string Enlisted(string branch) => branch.Replace("{hint}", SqlPlacementCatalog.TableHint(enlisted: true), StringComparison.Ordinal);

    // Every [unit] or [placement] table the text names, in order, with its hint's contents if it has one.
    private static string[] Tables(string text) =>
        [.. TableReference().Matches(text).Select(table =>
            table.Groups["hint"].Success ? $"{table.Groups["table"].Value} {table.Groups["hint"].Value.Trim()}" : table.Groups["table"].Value)];

    [GeneratedRegex(@"\[(?:unit|placement)\]\.\[(?<table>\w+)\](?:\s+(?!(?:WITH|WHERE|ON|JOIN|LEFT|ORDER|CROSS)\b)\w+)?(?:\s+WITH\s*\((?<hint>[^)]*)\))?", RegexOptions.CultureInvariant)]
    private static partial Regex TableReference();
}
