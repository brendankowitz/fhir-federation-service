using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// A probe of how SQL Server evaluates the LIKE character classes the migrations use, after #184's first container run
/// refused the fixture key id <c>federation-identity.1</c> at unit/0005's
/// <c>@keyId COLLATE Latin1_General_100_BIN2 LIKE N'%[^A-Za-z0-9._-]%'</c>. For each database default collation the
/// tests use (and a BIN2 one), it evaluates each pattern form against '-', '.' and '_' (each between a letter and a
/// digit) and the fixture key, for an nvarchar and a varchar operand, under an explicit binary collation and under the
/// database default, and checks unit/0002's CK_Activation_KeyId on a hyphenated key. The whole truth table is written to
/// the test output and is the assertion message, so one run shows every cell.
/// </summary>
/// <remarks>
/// The expectation encoded here is the documented reading: inside brackets '-' is literal first or last (or escaped),
/// '.' and '_' are literal, and the class matches only characters outside it. "ranges only" is the control: it must
/// match every punctuation value.
/// <para>
/// Finding (CI run 52309041646): the hyphen-last class <c>[^A-Za-z0-9._-]</c> misbehaves only on an <b>nvarchar</b>
/// operand under <b>Latin1_General_100_BIN2</b>, whether that collation is explicit or the database default: '-' and '_'
/// are then read as outside the class, while '.' is not. Hyphen first, hyphen escaped and the enumerated class are
/// correct there. Every varchar form is correct in every database, Latin1_General_100_BIN2_UTF8 included, so unit/0002's
/// CK_Activation_KeyId (a varchar BIN2_UTF8 column) accepted <c>federation-identity.1</c> in all three databases, the
/// BIN2-default one included. unit/0005 therefore checks the key id by code point, not by any LIKE class. This test
/// pins that finding as its one exception to the documented reading, and fails, with the whole table, on any other cell.
/// </para>
/// </remarks>
public sealed class KeyIdPatternProbeTests(SqlServerContainer sql)
{
    private const string HyphenLast = "%[^A-Za-z0-9._-]%";

    // Pattern forms, without the N prefix; an ESCAPE character where the form needs one. AllowsPunctuation: whether
    // '-', '.' and '_' are in the class, so the documented result for them is "no match" (0).
    private static readonly (string Name, string Pattern, string? Escape, bool AllowsPunctuation)[] Variants =
    [
        ("hyphen last (unit/0002; unit/0005 before the fix)", HyphenLast, null, true),
        ("hyphen first", "%[^-A-Za-z0-9._]%", null, true),
        ("hyphen escaped", "%[^A-Za-z0-9._!-]%", "!", true),
        ("ranges only (control)", "%[^A-Za-z0-9]%", null, false),
        ("enumerated, hyphen first", "%[^-._ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789]%", null, true),
    ];

    // Operand contexts: how the value is typed and collated before LIKE, and whether the pattern is nvarchar.
    private static readonly (string Name, string Operand, bool Unicode)[] Contexts =
    [
        ("nvarchar COLLATE Latin1_General_100_BIN2 (unit/0005)", "CONVERT(nvarchar(100), @v) COLLATE Latin1_General_100_BIN2", true),
        ("varchar COLLATE Latin1_General_100_BIN2_UTF8 (CK_Activation_KeyId)", "CONVERT(varchar(100), @v) COLLATE Latin1_General_100_BIN2_UTF8", false),
        ("nvarchar, database default", "CONVERT(nvarchar(100), @v)", true),
        ("varchar, database default", "CONVERT(varchar(100), @v)", false),
    ];

    private static readonly string[] Values = ["a-1", "a.1", "a_1", "federation-identity.1"];

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Latin1_General_100_CI_AS_SC")]
    [InlineData("Latin1_General_100_BIN2")]
    public async Task TheKeyIdCharacterClass_FollowsTheDocumentedReading_ExceptTheRecordedNvarcharBin2Case(string collation)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(collation: collation);
        var table = new StringBuilder();
        var surprises = new List<string>();
        table.AppendLine(CultureInfo.InvariantCulture, $"database default {collation}; 1 = LIKE matched (a character outside the class)");

        foreach ((string contextName, string operand, bool unicode) in Contexts)
        {
            foreach ((string variant, string pattern, string? escape, bool allowsPunctuation) in Variants)
            {
                var row = new StringBuilder();
                foreach (string value in Values)
                {
                    string literal = (unicode ? "N'" : "'") + pattern + "'";
                    string escapeClause = escape is null ? string.Empty : $" ESCAPE '{escape}'";
                    int matched = await db.ScalarAsync<int>(
                        $"SELECT CASE WHEN {operand} LIKE {literal}{escapeClause} THEN 1 ELSE 0 END;",
                        new SqlParameter("@v", value));
                    row.Append(CultureInfo.InvariantCulture, $" {value}={matched}");
                    int documented = allowsPunctuation ? 0 : 1;

                    // The finding this test pins: hyphen last, on an nvarchar operand under Latin1_General_100_BIN2
                    // (explicit, or as the database default), reads '-' and '_' as outside the class.
                    bool nvarcharBin2 = unicode
                        && ((operand.Contains("Latin1_General_100_BIN2", StringComparison.Ordinal) && !operand.Contains("_UTF8", StringComparison.Ordinal))
                            || (!operand.Contains("COLLATE", StringComparison.Ordinal) && collation == "Latin1_General_100_BIN2"));
                    if (nvarcharBin2 && pattern == HyphenLast)
                    {
                        documented = value.Contains('-', StringComparison.Ordinal) || value.Contains('_', StringComparison.Ordinal) ? 1 : 0;
                    }
                    if (matched != documented)
                    {
                        surprises.Add($"{contextName} | {variant} | {value}: {matched}, documented {documented}");
                    }
                }

                table.AppendLine(CultureInfo.InvariantCulture, $"{contextName} | {variant} |{row}");
            }
        }

        // placement/0002's hex class, ranges only, under the varchar binary collation its column uses.
        foreach ((string value, int documented) in new[] { ("0a9f", 0), ("0g9f", 1) })
        {
            int matched = await db.ScalarAsync<int>(
                "SELECT CASE WHEN CONVERT(varchar(100), @v) COLLATE Latin1_General_100_BIN2_UTF8 LIKE '%[^0-9a-f]%' THEN 1 ELSE 0 END;",
                new SqlParameter("@v", value));
            table.AppendLine(CultureInfo.InvariantCulture, $"placement/0002 hex class | {value}={matched}");
            if (matched != documented)
            {
                surprises.Add($"placement/0002 hex class | {value}: {matched}, documented {documented}");
            }
        }

        // Written now, so the output holds the truth table even if the check below throws.
        TestContext.Current.TestOutputHelper?.WriteLine(table.ToString());

        // unit/0002's CK_Activation_KeyId, verbatim, on a column declared as [unit].[Activation].[KeyId] is, in this
        // database (a dbo table, so it needs no migration and runs even when the schema manifest is stale).
        string check;
        try
        {
            await db.ExecuteAsync(
                """
                CREATE TABLE [dbo].[KeyIdCheckProbe]
                (
                    [KeyId] varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                    CONSTRAINT [CK_KeyIdCheckProbe] CHECK (LEN([KeyId]) BETWEEN 1 AND 64 AND [KeyId] NOT LIKE '%[^A-Za-z0-9._-]%')
                );
                """);
            await db.ExecuteAsync("INSERT INTO [dbo].[KeyIdCheckProbe] ([KeyId]) VALUES (@k);", new SqlParameter("@k", "federation-identity.1"));
            check = "accepted";
        }
        catch (SqlException error)
        {
            check = "refused: " + error.Message;
            surprises.Add("CK_Activation_KeyId on federation-identity.1: " + check);
        }

        table.AppendLine(CultureInfo.InvariantCulture, $"CK_Activation_KeyId, federation-identity.1: {check}");
        TestContext.Current.TestOutputHelper?.WriteLine($"CK_Activation_KeyId, federation-identity.1 ({collation}): {check}");

        surprises.ShouldBeEmpty(table.ToString());
    }
}
