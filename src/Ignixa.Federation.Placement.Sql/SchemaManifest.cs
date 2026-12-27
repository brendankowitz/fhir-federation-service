using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// The schema a clean install produces: for each registered set, in application order, its objects and their parts,
/// tied to the set's scripts. <see cref="PlacementSchema.VerifyAsync(string, CancellationToken)"/> compares a
/// database with it and refuses any difference in the compared properties (<see cref="SchemaShapeReader"/>).
/// </summary>
/// <remarks>
/// <para>
/// The manifest is <c>schema-manifest.json</c>, checked in beside the project and embedded in the assembly. It is
/// generated, never edited by hand: the container test <c>TheEmbeddedSchemaManifest_MatchesACleanInstall</c> migrates
/// an empty database, reads its shape, and fails when the file differs; run with <see cref="RegenerateVariable"/> set
/// to <c>1</c>, it rewrites the file instead (<see cref="RegenerateCommand"/>).
/// </para>
/// <para>
/// The JSON is canonical, so a regeneration diff shows only real changes: sets in application order, objects in ordinal
/// order of name then type, parts in ordinal order, two-space indents, LF line ends and a final LF.
/// </para>
/// </remarks>
internal sealed class SchemaManifest
{
    /// <summary>The manifest's embedded resource name.</summary>
    public const string ResourceName = "schema-manifest.json";

    /// <summary>The environment variable that makes the freshness test rewrite the manifest.</summary>
    public const string RegenerateVariable = "IGNIXA_UPDATE_SCHEMA_MANIFEST";

    /// <summary>How to regenerate the manifest from the repository root; needs Docker.</summary>
    public const string RegenerateCommand =
        RegenerateVariable + "=1 dotnet test --project " +
        "test/Ignixa.Federation.Tests.PlacementSql/Ignixa.Federation.Tests.PlacementSql.csproj -c Release " +
        "--filter-method \"*SchemaManifest*\"";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        NewLine = "\n",

        // Definitions hold '<', '>', '\'' and '+'; the manifest is read by people and diffed, never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private SchemaManifest(ImmutableArray<SchemaManifestSet> sets)
    {
        Sets = sets;
    }

    /// <summary>Gets one entry per set, in application order.</summary>
    public ImmutableArray<SchemaManifestSet> Sets { get; }

    /// <summary>
    /// Creates the manifest for <paramref name="sets"/> from the shapes a clean install of them produced.
    /// </summary>
    /// <param name="sets">The catalog's sets, in application order.</param>
    /// <param name="shapes">One shape per set, in the same order, each fully resolved.</param>
    /// <exception cref="ArgumentException">
    /// The shapes do not name the sets, in order, or one has <see cref="SchemaShape.Discrepancies"/>: a manifest holds
    /// objects only, so writing it would drop them, and a clean install that the reader cannot fully resolve is a
    /// reader defect.
    /// </exception>
    public static SchemaManifest Create(IReadOnlyList<MigrationSet> sets, IReadOnlyList<SchemaShape> shapes)
    {
        if (!sets.Select(set => set.Name).SequenceEqual(shapes.Select(shape => shape.Set), StringComparer.Ordinal))
        {
            throw new ArgumentException(
                "The shapes must name the catalog's sets, in application order.", nameof(shapes));
        }

        string[] discrepancies = [.. shapes.SelectMany(shape => shape.Discrepancies)];
        if (discrepancies.Length > 0)
        {
            throw new ArgumentException(
                "The shapes are not fully resolved, so no manifest can record them: " +
                $"{string.Join("; ", discrepancies)}.",
                nameof(shapes));
        }

        return new SchemaManifest([.. sets.Zip(shapes, SchemaManifestSet.For)]);
    }

    /// <summary>Parses a manifest from its UTF-8 JSON.</summary>
    /// <param name="json">The manifest's bytes.</param>
    /// <exception cref="MigrationCatalogException">The bytes are not a well-formed manifest.</exception>
    public static SchemaManifest Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var sets = Property(document.RootElement, "sets", JsonValueKind.Array).EnumerateArray().Select(ParseSet);
            var manifest = new SchemaManifest([.. sets]);
            if (manifest.Sets.GroupBy(set => set.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)
                is { } repeated)
            {
                throw new FormatException($"set '{repeated.Key}' appears more than once");
            }

            return manifest;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw new MigrationCatalogException(
                $"The embedded {ResourceName} is malformed: {exception.Message}. Regenerate it: {RegenerateCommand}");
        }
    }

    /// <summary>
    /// Refuses this manifest unless it names exactly <paramref name="sets"/>, in order, each tied to its current
    /// scripts.
    /// </summary>
    /// <param name="sets">The catalog's sets, in application order.</param>
    /// <exception cref="MigrationCatalogException">The manifest is stale or names other sets.</exception>
    public void RequireTiedTo(IReadOnlyList<MigrationSet> sets)
    {
        if (!Sets.Select(set => set.Name).SequenceEqual(sets.Select(set => set.Name), StringComparer.Ordinal))
        {
            var manifestSets = string.Join(", ", Sets.Select(set => set.Name));
            var catalogSets = string.Join(", ", sets.Select(set => set.Name));
            throw new MigrationCatalogException(
                $"The embedded {ResourceName} names sets [{manifestSets}], " +
                $"but the catalog registers [{catalogSets}]. Regenerate it: {RegenerateCommand}");
        }

        if (Sets.Zip(sets).FirstOrDefault(pair => !pair.First.IsTiedTo(pair.Second)) is ({ } stale, { } set))
        {
            var was = stale.LastScript is null ? "no script" : $"'{stale.LastScript}'";
            var now = set.Scripts.Count == 0 ? "no script" : $"'{set.Scripts[^1].Id}'";
            throw new MigrationCatalogException(
                $"The embedded {ResourceName} was generated with set '{set.Name}' ending at {was}, but the set now " +
                $"ends at {now}, or one of its scripts changed. Regenerate it: {RegenerateCommand}");
        }
    }

    /// <summary>
    /// Lists how <paramref name="found"/> differs from this manifest, set by set in application order.
    /// </summary>
    /// <param name="found">The shapes read from a database, one per manifest set, in the same order.</param>
    /// <returns>The differences; empty when the database has exactly the manifest's shape.</returns>
    public IEnumerable<string> Differences(IReadOnlyList<SchemaShape> found) =>
        Sets.Zip(found, (expected, actual) => expected.Shape.Differences(actual)).SelectMany(lines => lines);

    /// <summary>Writes this manifest as canonical JSON, ending with a line feed.</summary>
    public string ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("sets");
            foreach (var set in Sets)
            {
                writer.WriteStartObject();
                writer.WriteString("name", set.Name);
                writer.WriteString("lastScript", set.LastScript);
                writer.WriteString("scriptsSha256", set.ScriptsSha256);
                writer.WriteStartArray("objects");
                foreach (var shape in set.Shape.Objects)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", shape.Name);
                    writer.WriteString("type", shape.Type);
                    writer.WriteStartObject("parts");
                    foreach (var (key, value) in shape.Parts)
                    {
                        writer.WriteString(key, value);
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static SchemaManifestSet ParseSet(JsonElement set)
    {
        var name = String(set, "name");
        var objects = Property(set, "objects", JsonValueKind.Array).EnumerateArray().Select(element =>
            new SchemaObjectShape(
                String(element, "name"),
                String(element, "type"),
                Property(element, "parts", JsonValueKind.Object).EnumerateObject().Select(part =>
                    KeyValuePair.Create(part.Name, Text(part.Value, $"part '{part.Name}'")))));
        return new SchemaManifestSet(
            NullableString(set, "lastScript"), NullableString(set, "scriptsSha256"), new SchemaShape(name, objects));
    }

    private static JsonElement Property(JsonElement element, string name, JsonValueKind kind)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            throw new FormatException($"an object lacks '{name}'");
        }

        return value.ValueKind == kind ? value : throw new FormatException($"'{name}' is not a JSON {kind}");
    }

    private static string String(JsonElement element, string name) =>
        Text(Property(element, name, JsonValueKind.String), $"'{name}'");

    private static string? NullableString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null
            ? null
            : String(element, name);

    private static string Text(JsonElement value, string what) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new FormatException($"{what} is not a non-empty string");
}
