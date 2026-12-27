namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// One set's entry in the <see cref="SchemaManifest"/>: the schema shape a clean install of the set produces, and the
/// last script that shape was generated from.
/// </summary>
/// <remarks>
/// The tie to the last script is what keeps the manifest honest: <see cref="MigrationCatalog"/> refuses to load when a
/// set's last script id or checksum differs from the tie, so adding or editing a script without regenerating the
/// manifest fails every load, in every test, rather than failing verification against real databases.
/// </remarks>
internal sealed class SchemaManifestSet
{
    /// <param name="lastScript">The id of the set's last script, such as <c>control/0002_schema_migration</c>; null
    /// when the set has no scripts.</param>
    /// <param name="lastScriptSha256">That script's SHA-256 as 64 lowercase hex digits; null exactly when
    /// <paramref name="lastScript"/> is.</param>
    /// <param name="shape">The shape a clean install of the set produces.</param>
    /// <exception cref="ArgumentException">Only one of the tie values is null, or the checksum is not 64 lowercase hex
    /// digits.</exception>
    public SchemaManifestSet(string? lastScript, string? lastScriptSha256, SchemaShape shape)
    {
        if ((lastScript is null) != (lastScriptSha256 is null))
        {
            throw new ArgumentException(
                $"Set '{shape.Set}' must name both its last script and that script's checksum, or neither.",
                nameof(lastScriptSha256));
        }

        if (lastScriptSha256 is not null
            && (lastScriptSha256.Length != 64 || !lastScriptSha256.All(char.IsAsciiHexDigitLower)))
        {
            throw new ArgumentException(
                $"Set '{shape.Set}' records last-script checksum '{lastScriptSha256}', which is not 64 lowercase " +
                "hex digits.",
                nameof(lastScriptSha256));
        }

        LastScript = lastScript;
        LastScriptSha256 = lastScriptSha256;
        Shape = shape;
    }

    /// <summary>Gets the set's name, which is the schema it owns.</summary>
    public string Name => Shape.Set;

    /// <summary>Gets the id of the set's last script when the manifest was generated; null when it had none.</summary>
    public string? LastScript { get; }

    /// <summary>Gets that script's SHA-256 as 64 lowercase hex digits; null when <see cref="LastScript"/> is.</summary>
    public string? LastScriptSha256 { get; }

    /// <summary>Gets the shape a clean install of the set produces.</summary>
    public SchemaShape Shape { get; }

    /// <summary>Creates the entry for <paramref name="set"/>, tied to its current last script.</summary>
    /// <param name="set">The migration set.</param>
    /// <param name="shape">The shape a clean install of <paramref name="set"/> produced.</param>
    public static SchemaManifestSet For(MigrationSet set, SchemaShape shape)
    {
        var last = set.Scripts.Count == 0 ? null : set.Scripts[^1];
        return new SchemaManifestSet(last?.Id, last is null ? null : Hex(last), shape);
    }

    /// <summary>Gets whether this entry names <paramref name="set"/> and is tied to its current last script.</summary>
    /// <param name="set">The migration set.</param>
    public bool IsTiedTo(MigrationSet set)
    {
        var last = set.Scripts.Count == 0 ? null : set.Scripts[^1];
        return string.Equals(Name, set.Name, StringComparison.Ordinal)
            && string.Equals(LastScript, last?.Id, StringComparison.Ordinal)
            && string.Equals(LastScriptSha256, last is null ? null : Hex(last), StringComparison.Ordinal);
    }

    private static string Hex(MigrationScript script) => Convert.ToHexStringLower(script.Sha256.AsSpan());
}
