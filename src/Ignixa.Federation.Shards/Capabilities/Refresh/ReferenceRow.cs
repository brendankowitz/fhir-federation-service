using System.Collections.Immutable;
using System.Text.Json;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One inventoried resource: its entry, which unprojected results must reproduce structurally, and what the reference
/// certification reads from it: the stored subject literal (or that a present one is malformed) and the names.
/// </summary>
/// <param name="Entry">The entry as the inventory read it.</param>
/// <param name="Subject">The stored <c>subject.reference</c> literal, or <see langword="null"/> when absent or malformed.</param>
/// <param name="SubjectMalformed">Whether a present subject or reference is not the expected JSON shape.</param>
/// <param name="Name">The first family name, the value the forward-chain probe searches; <see langword="null"/> when absent or empty.</param>
/// <param name="NameParts">Every family and given name, in order: what a <c>name</c> search can match.</param>
internal sealed record ReferenceRow(ShardEntry Entry, string? Subject, bool SubjectMalformed, string? Name, ImmutableArray<string> NameParts)
{
    public string Id => Entry.Key.Id.Value;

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

            // Every coding and name string is decoded, though only the first family is kept: a row holding one that cannot be
            // decoded is not a row the gateway could serve, wherever it sits.
            DecodeEvery(root, "code", "coding", "code");
            (string Part, bool Family)[] names = [.. NamesOf(root)];
            return new ReferenceRow(
                entry, subject, malformed, names.FirstOrDefault(name => name.Family).Part is { Length: > 0 } family ? family : null, [.. names.Select(name => name.Part)]);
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

    // Decodes every string leaf of root.property.array[*].leaf; an undecodable one throws InvalidOperationException.
    private static void DecodeEvery(JsonElement root, string property, string array, string leaf)
    {
        if (!root.TryGetProperty(property, out JsonElement element) || element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(array, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(leaf, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                _ = value.GetString();
            }
        }
    }

    // Every family and given name, in order; an undecodable string throws InvalidOperationException.
    private static IEnumerable<(string Part, bool Family)> NamesOf(JsonElement root)
    {
        if (!root.TryGetProperty("name", out JsonElement names) || names.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement name in names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object))
        {
            if (name.TryGetProperty("family", out JsonElement family) && family.ValueKind == JsonValueKind.String)
            {
                yield return (family.GetString()!, true);
            }

            if (name.TryGetProperty("given", out JsonElement given) && given.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in given.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.String))
                {
                    yield return (part.GetString()!, false);
                }
            }
        }
    }
}
