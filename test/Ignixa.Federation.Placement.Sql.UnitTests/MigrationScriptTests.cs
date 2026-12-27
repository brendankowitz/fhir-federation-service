using System.Security.Cryptography;
using System.Text;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// A script's checksum depends only on its text, never on the line endings or byte order mark a checkout or editor gave
/// it; a script is one batch, so a GO line is refused when the catalog loads; and the runner owns each script's
/// transaction and database, so a line that begins, commits, rolls back or saves a transaction, or changes database, is
/// refused too.
/// </summary>
public sealed class MigrationScriptTests
{
    private const string Lf = "-- demo\nCREATE TABLE [demo].[T] ([Id] int NOT NULL);\nSELECT 1;\n";

    public static TheoryData<byte[]> SameScriptEncodings() => new()
    {
        Encoding.UTF8.GetBytes(Lf),
        Encoding.UTF8.GetBytes(Lf.Replace("\n", "\r\n", StringComparison.Ordinal)),
        Encoding.UTF8.GetBytes(Lf.Replace('\n', '\r')),
        WithByteOrderMark(Lf),
        WithByteOrderMark(Lf.Replace("\n", "\r\n", StringComparison.Ordinal)),
        Encoding.UTF8.GetBytes("-- demo\r\nCREATE TABLE [demo].[T] ([Id] int NOT NULL);\rSELECT 1;\n"),
    };

    [Theory]
    [MemberData(nameof(SameScriptEncodings))]
    public void LineEndingsAndByteOrderMark_DoNotChangeTheTextOrChecksum(byte[] content)
    {
        MigrationScript script = MigrationScript.Parse("demo", "0001_create_t.sql", content);

        script.Text.ShouldBe(Lf);
        Convert.ToHexString(script.Sha256.AsSpan()).ShouldBe(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Lf))));
    }

    [Fact]
    public void OneCharacterChange_ChangesTheChecksum()
    {
        MigrationScript original = MigrationScript.Parse("demo", "0001_create_t.sql", Encoding.UTF8.GetBytes(Lf));
        MigrationScript changed = MigrationScript.Parse("demo", "0001_create_t.sql", Encoding.UTF8.GetBytes(Lf.Replace("SELECT 1", "SELECT 2", StringComparison.Ordinal)));

        changed.Sha256.AsSpan().SequenceEqual(original.Sha256.AsSpan()).ShouldBeFalse();
    }

    [Fact]
    public void FileName_GivesTheSetVersionNameAndId()
    {
        MigrationScript script = MigrationScript.Parse("ledger", "0012_add_index_2.sql", Encoding.UTF8.GetBytes(Lf));

        script.Set.ShouldBe("ledger");
        script.Version.ShouldBe(12);
        script.Name.ShouldBe("add_index_2");
        script.Id.ShouldBe("ledger/0012_add_index_2");
        script.Sha256.Length.ShouldBe(32);
    }

    [Theory]
    [InlineData("GO")]
    [InlineData("go")]
    [InlineData("Go")]
    [InlineData("gO")]
    [InlineData("  GO  ")]
    [InlineData("\tGO 5")]
    [InlineData("\tGO")]
    [InlineData("GO 10 ")]
    [InlineData("GO -- comment")]
    [InlineData("GO 2 -- comment")]
    [InlineData("GO /* block */")]
    [InlineData("GO;")]
    [InlineData("GO--x")]
    [InlineData("GO/*x*/")]
    [InlineData("go 5")]
    [InlineData("GO 5 x")]
    public void GoLine_IsRefused(string line)
    {
        byte[] content = Encoding.UTF8.GetBytes($"SELECT 1;\r\n{line}\r\nSELECT 2;\r\n");

        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationScript.Parse("demo", "0001_split.sql", content));

        error.Message.ShouldContain("demo/0001_split.sql");
        error.Message.ShouldContain("line 2");
    }

    [Theory]
    [InlineData("GOTO done")]
    [InlineData("GOTO done;")]
    [InlineData("GOAL")]
    [InlineData("GOVERNOR")]
    [InlineData("GO_ON")]
    [InlineData("GO1")]
    [InlineData("-- GO")]
    [InlineData("SELECT 'GO';")]
    [InlineData("SELECT 1 AS GOAL")]
    [InlineData("SELECT 1; GO")]
    [InlineData("LOGO")]
    public void LineWhoseFirstTokenIsNotGo_IsAccepted(string line)
    {
        byte[] content = Encoding.UTF8.GetBytes($"SELECT 1;\n{line}\n");

        MigrationScript.Parse("demo", "0001_ok.sql", content).Text.ShouldContain(line);
    }

    [Theory]
    [InlineData("BEGIN TRAN", "BEGIN TRAN")]
    [InlineData("BEGIN TRANSACTION;", "BEGIN TRANSACTION")]
    [InlineData("  begin distributed transaction", "begin distributed")]
    [InlineData("COMMIT;", "COMMIT")]
    [InlineData("\tCOMMIT TRANSACTION", "COMMIT")]
    [InlineData("ROLLBACK", "ROLLBACK")]
    [InlineData("rollback tran;", "rollback")]
    [InlineData("SAVE TRAN before_index;", "SAVE TRAN")]
    [InlineData("SAVE TRANSACTION before_index;", "SAVE TRANSACTION")]
    [InlineData("USE master;", "USE")]
    [InlineData("   use [other]", "use")]
    public void LineThatControlsTheTransactionOrDatabase_IsRefused(string line, string statement)
    {
        byte[] content = Encoding.UTF8.GetBytes($"SELECT 1;\n{line}\nSELECT 2;\n");

        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationScript.Parse("demo", "0001_session.sql", content));

        error.Message.ShouldContain("demo/0001_session.sql");
        error.Message.ShouldContain($"'{statement}'");
        error.Message.ShouldContain("line 2");
        error.Message.ShouldContain("needs this rule extended first; see docs/vnext/placement-sql.md");
    }

    [Theory]
    [InlineData("-- COMMIT")]
    [InlineData("SELECT 'USE';")]
    [InlineData("SELECT USER_NAME();")]
    [InlineData("COMMITTED")]
    [InlineData("USERS")]
    [InlineData("BEGIN")]
    [InlineData("BEGIN TRY")]
    [InlineData("    BEGIN CATCH")]
    [InlineData("ROLLBACKS")]
    [InlineData("SAVEPOINT")]
    public void LineThatOnlyMentionsAControlWord_IsAccepted(string line)
    {
        byte[] content = Encoding.UTF8.GetBytes($"SELECT 1;\n{line}\n");

        MigrationScript.Parse("demo", "0001_ok.sql", content).Text.ShouldContain(line);
    }

    [Theory]
    [InlineData("1_short.sql")]
    [InlineData("00001_five_digits.sql")]
    [InlineData("0001-dash.sql")]
    [InlineData("0001_Upper.sql")]
    [InlineData("0001_double__underscore.sql")]
    [InlineData("0001_trailing_.sql")]
    [InlineData("0001_.sql")]
    [InlineData("0001_name.SQL")]
    [InlineData("0001_name.sql.bak")]
    [InlineData("0001_name.Sql")]
    [InlineData("0001_name.txt")]
    [InlineData("0001_name")]
    [InlineData("0001_name.sql\n")]
    [InlineData("0001_name.sql ")]
    [InlineData("0000_zero.sql")]
    public void MalformedFileName_IsRefused(string fileName)
    {
        MigrationCatalogException error = Should.Throw<MigrationCatalogException>(
            () => MigrationScript.Parse("demo", fileName, Encoding.UTF8.GetBytes(Lf)));

        error.Message.ShouldContain(fileName);
    }

    [Fact]
    public void NameLongerThanTheHistoryColumn_IsRefused()
    {
        string fileName = $"0001_{new string('a', MigrationScript.MaxNameLength + 1)}.sql";

        Should.Throw<MigrationCatalogException>(() => MigrationScript.Parse("demo", fileName, Encoding.UTF8.GetBytes(Lf)));
        MigrationScript.Parse("demo", $"0001_{new string('a', MigrationScript.MaxNameLength)}.sql", Encoding.UTF8.GetBytes(Lf))
            .Name.Length.ShouldBe(MigrationScript.MaxNameLength);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF })]
    [InlineData(new byte[] { 0x20, 0x0D, 0x0A, 0x09 })]
    public void BlankScript_IsRefused(byte[] content)
    {
        Should.Throw<MigrationCatalogException>(() => MigrationScript.Parse("demo", "0001_blank.sql", content))
            .Message.ShouldContain("empty");
    }

    [Fact]
    public void InvalidUtf8_IsRefused()
    {
        byte[] latin1 = [.. "SELECT '"u8, 0xE9, .. "';"u8];

        Should.Throw<MigrationCatalogException>(() => MigrationScript.Parse("demo", "0001_latin1.sql", latin1))
            .Message.ShouldContain("UTF-8");
    }

    private static byte[] WithByteOrderMark(string text) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)];
}
