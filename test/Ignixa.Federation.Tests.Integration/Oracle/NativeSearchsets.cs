using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Turns shards' own searchset pages into the single page an emulated Passthrough federation answers. Every page is
/// checked first: a page that is not a searchset of well-formed entries fails, so it can never pass as an empty answer.
/// </summary>
internal static class NativeSearchsets
{
    /// <summary>Validates every shard's pages, resolves relative fullUrls against each owner's base, and merges the entries.</summary>
    /// <exception cref="InvalidDataException">A page is not a searchset of entries with a fullUrl, a resource and a search mode.</exception>
    public static JsonNode Merge(IReadOnlyList<(string Owner, string BaseUrl, IReadOnlyList<JsonNode> Pages)> shards)
    {
        foreach ((string owner, _, IReadOnlyList<JsonNode> pages) in shards)
        {
            for (int index = 0; index < pages.Count; index++)
            {
                Validate(pages[index], $"{owner} page {index + 1}");
            }
        }

        var entries = new JsonArray();
        foreach ((_, string baseUrl, IReadOnlyList<JsonNode> pages) in shards)
        {
            foreach (JsonNode page in pages)
            {
                foreach (JsonNode? entry in (JsonArray?)Resolve(page, baseUrl)["entry"] ?? [])
                {
                    entries.Add(entry!.DeepClone());
                }
            }
        }

        return new JsonObject { ["resourceType"] = "Bundle", ["type"] = "searchset", ["entry"] = entries };
    }

    /// <summary>
    /// A copy of a server's page whose relative fullUrls (Ignixa returns <c>Type/id</c> on some searches) are resolved
    /// against the base the page was fetched from, as a client reads them. Absolute fullUrls are kept exactly as returned.
    /// </summary>
    public static JsonNode Resolve(JsonNode page, string baseUrl)
    {
        JsonNode copy = page.DeepClone();
        foreach (JsonObject entry in (copy["entry"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)entry["fullUrl"] is { } fullUrl && !fullUrl.Contains("://", StringComparison.Ordinal))
            {
                entry["fullUrl"] = $"{baseUrl.TrimEnd('/')}/{fullUrl.TrimStart('/')}";
            }
        }

        return copy;
    }

    private static void Validate(JsonNode page, string where)
    {
        if (page is not JsonObject bundle || (string?)bundle["resourceType"] != "Bundle" || (string?)bundle["type"] != "searchset")
        {
            throw new InvalidDataException($"The {where} is not a searchset Bundle.");
        }

        if (bundle["entry"] is null)
        {
            return;
        }

        if (bundle["entry"] is not JsonArray entries)
        {
            throw new InvalidDataException($"The {where} entry is not an array.");
        }

        for (int index = 0; index < entries.Count; index++)
        {
            if (entries[index] is not JsonObject entry
                || entry["fullUrl"] is not JsonValue fullUrl || !fullUrl.TryGetValue(out string? _)
                || entry["resource"] is not JsonObject
                || entry["search"]?["mode"] is not JsonValue mode || !mode.TryGetValue(out string? _))
            {
                throw new InvalidDataException($"The {where} entry {index + 1} lacks a string fullUrl, a resource or a search mode.");
            }
        }
    }
}
