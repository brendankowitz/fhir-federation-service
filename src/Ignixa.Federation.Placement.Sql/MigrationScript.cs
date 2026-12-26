using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// One embedded migration script: <c>{set}/{NNNN}_{name}.sql</c>, a single T-SQL batch, with the checksum recorded in
/// <c>[control].[SchemaMigration]</c> when it is applied.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Text"/> is the normalized script: UTF-8 decoded, a leading byte order mark removed, and CRLF and lone CR
/// line endings turned into LF. <see cref="Sha256"/> is SHA-256 over <see cref="Text"/> encoded as UTF-8 without a byte
/// order mark, so a checkout's line endings or an editor's BOM never read as drift.
/// </para>
/// <para>
/// A script never contains a <c>GO</c> line: the runner sends it as one batch, and <c>GO</c> is a client tool's batch
/// separator, not T-SQL. A script that creates a schema, procedure, function, view or trigger
/// contains only that one statement, because T-SQL requires each to be the first statement in its batch. No line of a
/// script starts with <c>BEGIN TRAN</c>, <c>BEGIN TRANSACTION</c>, <c>BEGIN DISTRIBUTED</c>, <c>COMMIT</c>,
/// <c>ROLLBACK</c>, <c>SAVE TRAN</c> or <c>USE</c>: the runner owns the transaction and the database.
/// </para>
/// </remarks>
internal sealed partial class MigrationScript
{
    /// <summary>The longest name <c>[control].[SchemaMigration].[Name]</c> holds.</summary>
    internal const int MaxNameLength = 128;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private MigrationScript(string set, int version, string name, string text)
    {
        Set = set;
        Version = version;
        Name = name;
        Text = text;
        Sha256 = [.. SHA256.HashData(StrictUtf8.GetBytes(text))];
    }

    /// <summary>Gets the set that owns this script, which is also the SQL schema the set owns.</summary>
    public string Set { get; }

    /// <summary>Gets the version within the set: 1 for <c>0001</c>, contiguous within the set.</summary>
    public int Version { get; }

    /// <summary>Gets the name after the version, without the extension, such as <c>control_schema</c>.</summary>
    public string Name { get; }

    /// <summary>Gets the normalized script text, which is what the runner executes and what the checksum covers.</summary>
    public string Text { get; }

    /// <summary>Gets the 32-byte SHA-256 of <see cref="Text"/> as UTF-8.</summary>
    public ImmutableArray<byte> Sha256 { get; }

    /// <summary>Gets the script's identifier in messages and results: <c>{set}/{NNNN}_{name}</c>.</summary>
    public string Id => $"{Set}/{Version.ToString("D4", CultureInfo.InvariantCulture)}_{Name}";

    /// <summary>Parses one script from its file name and raw bytes.</summary>
    /// <param name="set">The registered set the script's folder names.</param>
    /// <param name="fileName">The file name, such as <c>0001_control_schema.sql</c>.</param>
    /// <param name="content">The raw resource bytes: UTF-8, with or without a byte order mark.</param>
    /// <exception cref="MigrationCatalogException">
    /// The name is malformed, the bytes are not UTF-8, the script is blank, or it contains a line whose first token is
    /// <c>GO</c>, in any case and whatever follows it, or a line that starts a transaction-control or <c>USE</c> statement.
    /// </exception>
    public static MigrationScript Parse(string set, string fileName, ReadOnlySpan<byte> content)
    {
        Match match = FileNamePattern().Match(fileName);
        if (!match.Success)
        {
            throw new MigrationCatalogException(
                $"Migration script '{set}/{fileName}' is not named NNNN_name.sql (four digits, then lowercase letters, digits and single underscores, then a lowercase .sql extension). Every file under Migrations is embedded, so a misnamed file is refused rather than skipped.");
        }

        int version = int.Parse(match.Groups["version"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        string name = match.Groups["name"].Value;
        if (version == 0)
        {
            throw new MigrationCatalogException($"Migration script '{set}/{fileName}' has version 0000; versions start at 0001.");
        }

        if (name.Length > MaxNameLength)
        {
            throw new MigrationCatalogException(
                $"Migration script '{set}/{fileName}' has a name longer than {MaxNameLength} characters.");
        }

        string text;
        try
        {
            text = Normalize(StrictUtf8.GetString(content));
        }
        catch (DecoderFallbackException)
        {
            throw new MigrationCatalogException($"Migration script '{set}/{fileName}' is not valid UTF-8.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new MigrationCatalogException($"Migration script '{set}/{fileName}' is empty.");
        }

        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (GoLinePattern().IsMatch(lines[i]))
            {
                throw new MigrationCatalogException(
                    $"Migration script '{set}/{fileName}' has a line starting with GO on line {i + 1}. GO is a batch separator, and each script is one batch; split it into separate scripts. The loader refuses any line whose first token is GO, whatever follows it.");
            }

            if (SessionControlLinePattern().Match(lines[i]) is { Success: true } control)
            {
                throw new MigrationCatalogException(
                    $"Migration script '{set}/{fileName}' has a '{control.Groups["statement"].Value}' statement on line {i + 1}. The runner owns each script's transaction and database; a script never begins, commits, rolls back or saves a transaction, or changes database. A procedure, trigger or function body that manages its own transaction needs this rule extended first; see docs/vnext/placement-sql.md.");
            }
        }

        return new MigrationScript(set, version, name, text);
    }

    private static string Normalize(string text)
    {
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    [GeneratedRegex(@"^(?<version>[0-9]{4})_(?<name>[a-z0-9]+(?:_[a-z0-9]+)*)\.sql\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    // A line whose first token is GO is refused, whatever follows it (nothing, a count, "--", "/* */", ";" or anything
    // else), because sqlcmd and SSMS treat such a line as a batch separator and a script that slipped one through would
    // fail only at execution, after earlier scripts had committed. The token ends at end of line or at any character that
    // cannot continue a T-SQL identifier; letters, digits, combining marks, '_', '@', '#' and '$' continue one. So GOTO
    // and GOVERNOR load, while GO;, GO--x, GO/*x*/ and "go 5" are refused. A false refusal, such as GO on a line inside a
    // block comment or string literal, is harmless at load; a missed separator is not.
    [GeneratedRegex(@"^\s*GO(?![\p{L}\p{N}\p{M}_@#$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoLinePattern();

    // A line that starts a transaction-control or USE statement. The runner wraps each script in its own transaction on
    // the migration database, and the post-script session check is the backstop for statements this cannot see.
    [GeneratedRegex(
        @"^\s*(?<statement>BEGIN\s+(TRAN|TRANSACTION|DISTRIBUTED)|COMMIT|ROLLBACK|SAVE\s+(TRANSACTION|TRAN)|USE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionControlLinePattern();
}
