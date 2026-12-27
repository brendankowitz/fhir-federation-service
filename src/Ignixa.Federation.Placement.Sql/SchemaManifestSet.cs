using System.Security.Cryptography;
using System.Text;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// One set's entry in the <see cref="SchemaManifest"/>: the schema shape a clean install of the set produces, and the
/// scripts that shape was generated from.
/// </summary>
/// <remarks>
/// The tie to the scripts is what keeps the manifest honest: <see cref="MigrationCatalog"/> refuses to load when a
/// set's last script or <see cref="ScriptsSha256"/> differs from its current scripts, so adding or editing any script
/// without regenerating the manifest fails every load, in every test, rather than failing verification against real
/// databases. The tie covers only the set's own scripts; a script that changes another set's schema is caught by the
/// container freshness test, which compares the manifest with a clean install.
/// </remarks>
internal sealed class SchemaManifestSet
{
    /// <param name="lastScript">The id of the set's last script, such as <c>control/0002_schema_migration</c>; null
    /// when the set has no scripts. It names the tie in messages.</param>
    /// <param name="scriptsSha256">The set's <see cref="ScriptsHash"/> as 64 lowercase hex digits; null exactly when
    /// <paramref name="lastScript"/> is.</param>
    /// <param name="shape">The shape a clean install of the set produces.</param>
    /// <exception cref="ArgumentException">Only one of the tie values is null, or the hash is not 64 lowercase hex
    /// digits.</exception>
    public SchemaManifestSet(string? lastScript, string? scriptsSha256, SchemaShape shape)
    {
        if ((lastScript is null) != (scriptsSha256 is null))
        {
            throw new ArgumentException(
                $"Set '{shape.Set}' must name both its last script and its scripts' hash, or neither.",
                nameof(scriptsSha256));
        }

        if (scriptsSha256 is not null
            && (scriptsSha256.Length != 64 || !scriptsSha256.All(char.IsAsciiHexDigitLower)))
        {
            throw new ArgumentException(
                $"Set '{shape.Set}' records scripts hash '{scriptsSha256}', which is not 64 lowercase hex digits.",
                nameof(scriptsSha256));
        }

        LastScript = lastScript;
        ScriptsSha256 = scriptsSha256;
        Shape = shape;
    }

    /// <summary>Gets the set's name, which is the schema it owns.</summary>
    public string Name => Shape.Set;

    /// <summary>Gets the id of the set's last script when the manifest was generated; null when it had none.</summary>
    public string? LastScript { get; }

    /// <summary>
    /// Gets the set's <see cref="ScriptsHash"/> when the manifest was generated; null when <see cref="LastScript"/> is.
    /// </summary>
    public string? ScriptsSha256 { get; }

    /// <summary>Gets the shape a clean install of the set produces.</summary>
    public SchemaShape Shape { get; }

    /// <summary>Creates the entry for <paramref name="set"/>, tied to its current scripts.</summary>
    /// <param name="set">The migration set.</param>
    /// <param name="shape">The shape a clean install of <paramref name="set"/> produced.</param>
    public static SchemaManifestSet For(MigrationSet set, SchemaShape shape) =>
        new(set.Scripts.Count == 0 ? null : set.Scripts[^1].Id, ScriptsHash(set), shape);

    /// <summary>
    /// Hashes every script of <paramref name="set"/>, in order: SHA-256 over the UTF-8 lines <c>{id}</c> and
    /// <c>{script SHA-256 as lowercase hex}</c> for each script, each line ending in LF.
    /// </summary>
    /// <param name="set">The migration set.</param>
    /// <returns>The hash as 64 lowercase hex digits; null when the set has no scripts.</returns>
    public static string? ScriptsHash(MigrationSet set)
    {
        if (set.Scripts.Count == 0)
        {
            return null;
        }

        var lines = new StringBuilder();
        foreach (var script in set.Scripts)
        {
            lines.Append(script.Id).Append('\n')
                .Append(Convert.ToHexStringLower(script.Sha256.AsSpan())).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    /// <summary>Gets whether this entry names <paramref name="set"/> and is tied to its current scripts.</summary>
    /// <param name="set">The migration set.</param>
    public bool IsTiedTo(MigrationSet set) =>
        string.Equals(Name, set.Name, StringComparison.Ordinal)
        && string.Equals(LastScript, set.Scripts.Count == 0 ? null : set.Scripts[^1].Id, StringComparison.Ordinal)
        && string.Equals(ScriptsSha256, ScriptsHash(set), StringComparison.Ordinal);
}
