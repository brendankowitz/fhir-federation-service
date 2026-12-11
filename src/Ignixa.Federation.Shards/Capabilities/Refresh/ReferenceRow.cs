using System.Collections.Immutable;
using System.Text.Json;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One inventoried resource: its entry, which unprojected results must reproduce structurally, and what the reference
/// certification reads from it: the stored subject literal (or that a present one is malformed), codes and names.
/// </summary>
internal sealed record ReferenceRow(ShardEntry Entry, string? Subject, bool SubjectMalformed, ImmutableArray<string> Codes, ImmutableArray<string> Names)
{
    public string Id => Entry.Key.Id.Value;

    /// <summary>Gets the first non-empty family name, the value the forward-chain probe searches.</summary>
    public string? Name => Names.FirstOrDefault(name => name.StartsWith("family:", StringComparison.Ordinal))?["family:".Length..] is { Length: > 0 } family
        ? family
        : null;

    /// <summary>Reads an inventoried resource; an undecodable body breaks the shard's contract, and its value is never kept.</summary>
    /// <exception cref="ShardFailureException">The body cannot be read.</exception>
    public static ReferenceRow Read(ShardEntry entry) =>
        TryRead(entry) ?? throw new ShardFailureException(entry.Key.Shard, ShardFailureReason.ContractViolation, null);

    // A subject that is absent, or a Reference without a literal, is an absent literal. A subject or reference that is
    // present but not the expected JSON shape is malformed, which no classifier may read as naming nothing.
    public static ReferenceRow? TryRead(ShardEntry entry)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(entry.Resource);
            JsonElement root = document.RootElement;
            string? subject = null;
            bool malformed = false;
            if (root.TryGetProperty("subject", out JsonElement reference))
            {
                if (reference.ValueKind != JsonValueKind.Object)
                {
                    malformed = true;
                }
                else if (reference.TryGetProperty("reference", out JsonElement value))
                {
                    malformed = value.ValueKind != JsonValueKind.String;
                    subject = malformed ? null : value.GetString();
                }
            }

            return new ReferenceRow(entry, subject, malformed, [.. Strings(root, "code", "coding", "code")], [.. NamesOf(root)]);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="returned"/> is this row: its key, version and instant, and the entire resource compared
    /// structurally (see <see cref="StructuralJson"/>).
    /// </summary>
    public bool SameAs(ShardEntry returned) =>
        returned.Key == Entry.Key
        && string.Equals(returned.VersionId, Entry.VersionId, StringComparison.Ordinal)
        && returned.LastUpdated == Entry.LastUpdated
        && StructuralJson.Equal(Entry.Resource, returned.Resource);

    private static IEnumerable<string> Strings(JsonElement root, string property, string array, string leaf)
    {
        if (!root.TryGetProperty(property, out JsonElement element) || element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(array, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(leaf, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                yield return value.GetString()!;
            }
        }
    }

    private static IEnumerable<string> NamesOf(JsonElement root)
    {
        if (!root.TryGetProperty("name", out JsonElement names) || names.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement name in names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object))
        {
            if (name.TryGetProperty("family", out JsonElement family) && family.ValueKind == JsonValueKind.String)
            {
                yield return "family:" + family.GetString();
            }

            if (name.TryGetProperty("given", out JsonElement given) && given.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in given.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.String))
                {
                    yield return "given:" + part.GetString();
                }
            }
        }
    }
}
