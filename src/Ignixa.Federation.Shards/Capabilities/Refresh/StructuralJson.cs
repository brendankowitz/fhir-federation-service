using System.Text.Json;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// Compares two JSON resources structurally: only representation may differ, namely member order, whitespace and string
/// escaping. Array order, every member, decoded string values and each number's exact text (decimal precision is significant
/// in FHIR) must match, and a repeated member in either document is never a match.
/// </summary>
internal static class StructuralJson
{
    /// <summary>Whether both documents parse and are the same resource; an unreadable document is never equal.</summary>
    public static bool Equal(ReadOnlyMemory<byte> expected, ReadOnlyMemory<byte> actual)
    {
        try
        {
            using JsonDocument left = JsonDocument.Parse(expected);
            using JsonDocument right = JsonDocument.Parse(actual);
            return SameElement(left.RootElement, right.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool SameElement(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                return Members(left) is { } leftMembers
                    && Members(right) is { } rightMembers
                    && leftMembers.Count == rightMembers.Count
                    && leftMembers.All(member => rightMembers.TryGetValue(member.Key, out JsonElement other) && SameElement(member.Value, other));
            case JsonValueKind.Array:
                return left.GetArrayLength() == right.GetArrayLength()
                    && left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => SameElement(pair.First, pair.Second));
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
            default:
                return true;
        }
    }

    // The object's members by decoded name, or null when a name repeats.
    private static Dictionary<string, JsonElement>? Members(JsonElement element)
    {
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!members.TryAdd(property.Name, property.Value))
            {
                return null;
            }
        }

        return members;
    }
}
