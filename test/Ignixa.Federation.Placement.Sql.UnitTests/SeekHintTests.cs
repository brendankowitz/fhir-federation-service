using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Ignixa.Federation.Placement.Sql.Catalog;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// #178: every read that joins or lists more than one row of a <c>[unit]</c>, <c>[placement]</c> or <c>[ledger]</c> table
/// seeks by key (FORCESEEK), with its locking hint kept.
/// </summary>
/// <remarks>
/// The container tests show each read finishes while another transaction holds unrelated rows, but a read that happens to
/// seek without its hint passes them with the hint removed. Two checks close that. The inventory finds NEW statements:
/// every text in the assembly that names one of those tables must be listed, and every listed one must still exist. The
/// pinned text covers the listed ones: each lists every table it names, in order, with that table's hint, whether it is
/// sought or exempt (with the reason it needs no seek), so adding a hint, removing one or naming another table in any
/// listed statement fails until it is reclassified.
/// <para>
/// What is found: every string constant, read from its metadata (no type initializer runs), and every other string
/// literal in a method body, read from the IL (<c>ldstr</c>): a static field's initializer, a literal built into a
/// <c>StringBuilder</c> or an interpolated string. Not found: text the assembly does not hold as a literal (a string
/// computed from data, which it has none of), and the migration scripts, which are resources run by the migrator, not
/// by a unit.
/// </para>
/// </remarks>
public sealed partial class SeekHintTests
{
    private const string Sought = "READCOMMITTEDLOCK, FORCESEEK";

    private static readonly Assembly Product = typeof(SqlPlacementCatalog).Assembly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => field.GetValue(null))
        .OfType<OpCode>()
        .ToDictionary(code => code.Value);

    // Every text that names a [unit], [placement] or [ledger] table, with every table it names in order and that table's
    // hint (a catalog statement as the product composes it, enlisted): sought, or exempt with why it needs no seek. An
    // exempt text is pinned as closely as a sought one, so changing its tables or hints fails until it is reclassified.
    private static readonly Dictionary<string, Classification> Classified = new(StringComparer.Ordinal)
    {
        // The catalog (enlisted; a standalone read takes no hint, see below).
        ["SqlPlacementCatalog.CounterBranch"] = Exempt("one row by primary key (Singleton = 1), never hinted: it reads the committed counter as a row version, so it does not wait on another unit's row lock (schema-stability locks still apply)", "CatalogCounter"),
        ["SqlPlacementCatalog.AssignmentBranch"] = Seek($"Assignment {Sought}"),
        ["SqlPlacementCatalog.OwnerProbeBranch"] = Seek($"Assignment {Sought}", $"Identity {Sought}", $"Assignment {Sought}", $"CreatePair {Sought}"),
        ["SqlPlacementCatalog.IdentityBranch"] = Seek($"Identity {Sought}", $"Assignment {Sought}", $"CreatePair {Sought}"),
        ["SqlPlacementCatalog.IdentityJoins"] = Exempt("a fragment of OwnerProbeBranch and IdentityBranch, checked in both", $"Assignment {Sought}", $"CreatePair {Sought}"),
        ["SqlPlacementCatalog.HeadBranch"] = Seek($"ChainHead {Sought}"),
        ["SqlPlacementCatalog.Barrier"] = Seek($"PendingMembership {Sought}", $"Seal {Sought}"),
        ["SqlPlacementCatalog.InsertAssignment"] = Exempt("a write of the unit's own new row", "Assignment"),
        ["SqlPlacementCatalog.InsertPair"] = Exempt("a write of the unit's own new rows", "Identity", "CreatePair"),
        ["SqlPlacementCatalog.UpdateState"] = Exempt("a write of one row by primary key", "Identity"),

        // The freeze-time read-back (#175).
        ["CatalogReadBack.AssignmentSelect"] = Seek($"Assignment {Sought}"),
        ["CatalogReadBack.IdentitySelect"] = Seek($"Identity {Sought}"),
        ["CatalogReadBack.PairSelect"] = Seek($"CreatePair {Sought}"),

        // Units.
        ["SqlPlacementUnits.Fence"] = Exempt("one row by primary key (Singleton = 1), held to the end of the unit (HOLDLOCK, ROWLOCK)", "Activation HOLDLOCK, ROWLOCK"),
        ["SqlPlacementUnits.LatestAttempt"] = Seek($"Seal {Sought}", $"PendingMembership {Sought}"),
        ["SqlPlacementUnitOfWork.ReadHead"] = Seek("ChainHead READCOMMITTEDLOCK", "Attempt READCOMMITTEDLOCK", $"Receipt {Sought}"),
        ["SqlPlacementUnitOfWork.InsertAttempt"] = Exempt("the attempt insert procedure's name, not a table", "InsertAttempt"),
        ["SqlPlacementUnitOfWork.InsertReceipt"] = Exempt("a write of the unit's own new rows", "Receipt"),
        ["SqlPlacementUnitOfWork.InsertHead"] = Exempt("a write of the unit's own new row", "ChainHead"),
        ["SqlPlacementUnitOfWork.AdvanceHead"] = Exempt("a compare-and-set write of one row by primary key", "ChainHead"),
        ["SqlPlacementUnitOfWork.InsertMembership"] = Exempt("a write of the unit's own new rows", "PendingMembership"),
        ["SqlPlacementUnitOfWork.CountWritten"] = Exempt("unhinted, so a row-version read under READ_COMMITTED_SNAPSHOT: it counts the unit's own rows and does not wait on another unit's row lock (schema-stability locks still apply). A locking hint here would make it the multi-row read this test exists to catch", "Receipt", "PendingMembership"),
        ["SqlAttemptSettler.ReadAttempt"] = Seek("Attempt UPDLOCK, ROWLOCK", $"PendingMembership {Sought}", $"Receipt {Sought}", "Seal READCOMMITTEDLOCK"),
        ["SqlAttemptSettler.ReadPosition"] = Seek($"Receipt {Sought}"),
        ["SqlAttemptSettler.ReadManifestHash"] = Exempt("one row by primary key (AttemptId)", "Attempt READCOMMITTEDLOCK"),
        ["SqlAttemptSettler.InsertSeal"] = Exempt("a write of one new row", "Seal"),

        // The ledger.
        ["SqlMutationLedger.InsertIntent"] = Exempt("a write of one new row; its existence check is one row by primary key (UPDLOCK, HOLDLOCK)", "Intent", "Intent UPDLOCK, HOLDLOCK"),
        ["SqlMutationLedger.VerifyIdentities"] = Seek($"OperationIdentity {Sought}"),
        ["SqlMutationLedger.LatestLedgerAttempt"] = Seek($"Seal {Sought}", $"PendingMembership {Sought}"),
        ["SqlMutationLedger.ReadClaimReceipts"] = Seek($"Receipt {Sought}"),
        ["SqlMutationLedger.ReadIntent"] = Seek("Intent READCOMMITTEDLOCK", $"OperationIdentity {Sought}"),
        ["SqlMutationLedger: INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey]) VALUES"] =
            Exempt("a write of the claim's own new rows, built with one VALUES row per identity", "OperationIdentity"),
        ["SqlEncryptionCounter.Reserve"] = Exempt("one row by primary key (KeyVersion), read and updated", "EncryptionCounter", "EncryptionCounter"),
    };

    public static TheoryData<string> ClassifiedStatements => [.. Classified.Keys];

    [Fact]
    public void EveryTextNamingAUnitPlacementOrLedgerTable_IsClassified()
    {
        IReadOnlyDictionary<string, string> found = Found();

        found.Keys.Except(Classified.Keys).ShouldBeEmpty("unclassified: each needs its tables' hints, or a reason it needs no seek");
        Classified.Keys.Except(found.Keys).ShouldBeEmpty("classified, but no longer in the assembly");
        Classified.Values.Where(entry => entry.Reason is not null).ShouldAllBe(entry => !string.IsNullOrWhiteSpace(entry.Reason));
    }

    [Theory]
    [MemberData(nameof(ClassifiedStatements))]
    public void EveryListedStatement_NamesExactlyItsPinnedTablesAndHints(string statement)
    {
        string text = Found()[statement].Replace("{hint}", SqlPlacementCatalog.TableHint(enlisted: true), StringComparison.Ordinal);

        Tables(text).ShouldBe(Classified[statement].Tables, statement);
    }

    [Fact]
    public void TheCatalogsHint_SeeksEnlisted_AndIsEmptyStandalone()
    {
        SqlPlacementCatalog.TableHint(enlisted: true).ShouldBe($" WITH ({Sought})");
        SqlPlacementCatalog.TableHint(enlisted: false).ShouldBeEmpty("a standalone read reads a snapshot and waits on no other unit's row locks");
    }

    // The reader itself: every schema, a table with no alias, with an alias, with and without a hint, and an alias after AS.
    [Fact]
    public void TheTableReader_ReadsEachTablesHint()
    {
        Tables("SELECT 1 FROM [unit].[Seal] s WITH (READCOMMITTEDLOCK, FORCESEEK) JOIN [placement].[Identity] i ON 1 = 1 WHERE EXISTS (SELECT 1 FROM [ledger].[Intent] WITH (READCOMMITTEDLOCK) WHERE 1 = 1)")
            .ShouldBe([$"Seal {Sought}", "Identity", "Intent READCOMMITTEDLOCK"]);

        // An alias after an optional AS: a hint after "AS c" is that table's, and an AS alias with no hint reads as none.
        Tables("SELECT 1 FROM [ledger].[EncryptionCounter] AS c WITH (READCOMMITTEDLOCK, FORCESEEK) LEFT JOIN [unit].[Seal] AS s ON 1 = 1")
            .ShouldBe([$"EncryptionCounter {Sought}", "Seal"]);
    }

    // The IL reader itself: a literal in a method body is found, keyed by its type and first line.
    [Fact]
    public void TheLiteralReader_FindsALiteralBuiltInAMethodBody()
    {
        Found().ShouldContainKey("SqlMutationLedger: INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey]) VALUES");
    }

    private static Classification Seek(params string[] tables) => new(tables, null);

    private static Classification Exempt(string reason, params string[] tables) => new(tables, reason);

    // Every text in the assembly that names a [unit], [placement] or [ledger] table: each string constant as "Type.Field",
    // and every other literal in a method body as "OutermostType: its first line".
    private static Dictionary<string, string> Found()
    {
        const BindingFlags Declared = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Type[] types = Product.GetTypes();
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Type type in types)
        {
            foreach (FieldInfo field in type.GetFields(Declared).Where(field => field.IsLiteral && field.FieldType == typeof(string)))
            {
                if (field.GetRawConstantValue() is string text && NamesATable(text))
                {
                    found[$"{type.Name}.{field.Name}"] = text;
                }
            }
        }

        HashSet<string> constants = [.. found.Values];
        foreach (Type type in types)
        {
            foreach (MethodBase method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            {
                foreach (string literal in Literals(method).Where(literal => NamesATable(literal) && !constants.Contains(literal)))
                {
                    found[$"{Outermost(type).Name}: {literal.Split('\n')[0].Trim()}"] = literal;
                }
            }
        }

        return found;
    }

    private static bool NamesATable(string text) => TableReference().IsMatch(text);

    private static Type Outermost(Type type) => type.DeclaringType is { } outer ? Outermost(outer) : type;

    // Every ldstr operand in the method's IL, walking it one instruction at a time.
    private static IEnumerable<string> Literals(MethodBase method)
    {
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        int at = 0;
        while (at < il.Length)
        {
            short value = il[at] == 0xFE ? unchecked((short)(0xFE00 | il[at + 1])) : il[at];
            at += il[at] == 0xFE ? 2 : 1;
            OpCode code = OpCodesByValue[value];
            if (code == OpCodes.Ldstr)
            {
                yield return method.Module.ResolveString(BitConverter.ToInt32(il, at));
            }

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
                _ => 4,
            };
        }
    }

    // Every [unit], [placement] or [ledger] table the text names, in order, with its hint's contents if it has one. An alias,
    // with or without AS, may stand between the table and its hint.
    private static string[] Tables(string text) =>
        [.. TableReference().Matches(text).Select(table =>
            table.Groups["hint"].Success ? $"{table.Groups["table"].Value} {table.Groups["hint"].Value.Trim()}" : table.Groups["table"].Value)];

    [GeneratedRegex(@"\[(?:unit|placement|ledger)\]\.\[(?<table>\w+)\](?:\s+(?:AS\s+)?(?!(?:WITH|WHERE|ON|JOIN|LEFT|ORDER|CROSS|OUTPUT|SET|VALUES)\b)\w+)?(?:\s+WITH\s*\((?<hint>[^)]*)\))?", RegexOptions.CultureInvariant)]
    private static partial Regex TableReference();

    private sealed record Classification(string[] Tables, string? Reason);
}
