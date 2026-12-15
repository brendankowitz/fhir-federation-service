using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Turns shards' own searchset pages into the single page an emulated Passthrough federation answers. Every page is
/// checked first: a page that is not a searchset of well-formed entries fails, so it can never pass as an empty answer.
/// </summary>
internal static class NativeSearchsets
{
    /// <summary>
    /// Validates every shard's pages, resolves relative fullUrls against each owner's base, and merges the entries. Each
    /// owner's pages must be one whole search: every page but the last links its <c>next</c>, and the last links none.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A page is not a searchset of entries with a fullUrl, a resource and a search mode; a <c>next</c> link is malformed
    /// (see <see cref="NextLink"/>); or the pages end before the search does, or continue after it ended.
    /// </exception>
    public static JsonNode Merge(IReadOnlyList<(string Owner, string BaseUrl, IReadOnlyList<JsonNode> Pages)> shards)
    {
        foreach ((string owner, string baseUrl, IReadOnlyList<JsonNode> pages) in shards)
        {
            for (int index = 0; index < pages.Count; index++)
            {
                string where = $"{owner} page {index + 1}";
                Validate(pages[index], where);
                bool last = index == pages.Count - 1;
                if ((NextLink(pages[index], baseUrl, where) is null) != last)
                {
                    throw new InvalidDataException(last
                        ? $"The {where} links a next page, so the {owner} search is incomplete."
                        : $"The {where} links no next page, but {pages.Count - index - 1} more page(s) follow it.");
                }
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

    /// <summary>
    /// The page's <c>next</c> link, or null when it has no <c>next</c> relation (the search is complete). A <c>next</c>
    /// must be followable on the shard the page came from, or a truncated search could pass as a complete one.
    /// </summary>
    /// <param name="baseUrl">The shard base the page was fetched from.</param>
    /// <param name="where">Names the page in the failure message.</param>
    /// <exception cref="InvalidDataException">
    /// A <c>link</c> that is present but not an array of objects each with a string <c>relation</c>; more than one
    /// <c>next</c> relation; or a <c>next</c> whose url is missing, empty, not absolute, or not under
    /// <paramref name="baseUrl"/> (another scheme, host, port or base path).
    /// </exception>
    public static string? NextLink(JsonNode page, string baseUrl, string where)
    {
        JsonObject[] next = [.. Links(page, where).Where(link => string.Equals((string)link["relation"]!, "next", StringComparison.OrdinalIgnoreCase))];
        if (next.Length == 0)
        {
            return null;
        }

        if (next.Length > 1)
        {
            throw new InvalidDataException($"The {where} has {next.Length} next links.");
        }

        string? url = next[0]["url"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        if (string.IsNullOrEmpty(url))
        {
            throw new InvalidDataException($"The {where} has a next link without a url.");
        }

        string root = baseUrl.TrimEnd('/') + "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? target) || !Uri.TryCreate(root, UriKind.Absolute, out Uri? shard)
            || !string.Equals(target.Scheme, shard.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.Authority, shard.Authority, StringComparison.OrdinalIgnoreCase)
            || !target.AbsolutePath.StartsWith(shard.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"The {where} has a next link that is not an absolute url under the shard base it was fetched from.");
        }

        return url;
    }

    // An absent link key is no links; a present one (null included) must be an array of objects with a string relation,
    // so a malformed one can't hide a next and pass the page off as the last.
    private static IEnumerable<JsonObject> Links(JsonNode page, string where)
    {
        if (page is not JsonObject bundle)
        {
            throw new InvalidDataException($"The {where} is not a JSON object.");
        }

        if (!bundle.TryGetPropertyValue("link", out JsonNode? links))
        {
            return [];
        }

        if (links is not JsonArray array)
        {
            throw new InvalidDataException($"The {where} link is not an array.");
        }

        for (int index = 0; index < array.Count; index++)
        {
            if (array[index] is not JsonObject link || link["relation"] is not JsonValue relation || !relation.TryGetValue(out string? _))
            {
                throw new InvalidDataException($"The {where} link {index + 1} is not an object with a string relation.");
            }
        }

        return array.Cast<JsonObject>();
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
