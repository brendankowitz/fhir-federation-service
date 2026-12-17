using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// Judges an observed gateway walk against a case's authoritative answer. Returns typed findings in a stable order;
/// exactly empty means the observation is the authoritative answer. Any malformed or incomplete page is reported as
/// <see cref="FindingReason.InvalidArtifact"/> and nothing else is compared, so a broken walk never passes in part.
/// </summary>
internal static class AuthoritativeCopyDetector
{
    /// <param name="gatewayRoot">
    /// The gateway base every <c>next</c> link must continue under, as <c>{root}/{Type}?ct=token</c>, and under which the
    /// self link of every page names the case's request, as <c>{root}/{Query}</c>.
    /// </param>
    /// <param name="companion">
    /// The observed row walk of <see cref="PlacementCase.Companion"/>, judged with the count because a missing row
    /// and a leaked one can cancel in a total. Its absence, when the case has a companion, is an invalid artifact.
    /// </param>
    /// <exception cref="ArgumentException">A companion walk is supplied for a case that has none.</exception>
    public static IReadOnlyList<Finding> Judge(PlacementCase @case, string gatewayRoot, IReadOnlyList<ObservedPage> pages, IReadOnlyList<ObservedPage>? companion = null)
    {
        if (companion is not null && @case.Companion is null)
        {
            throw new ArgumentException($"Case '{@case.Id}' pairs with no companion walk.", nameof(companion));
        }

        var walk = new Walk(@case, gatewayRoot);
        List<Page> normal = walk.Normalize(pages);
        List<Finding> invalid = [.. walk.Invalid];
        IReadOnlyList<Finding> paired = [];
        if (@case.Companion is { } companionCase)
        {
            if (companion is null)
            {
                invalid.Add(new Finding(@case.Surface, FindingReason.InvalidArtifact, null, null, null, 0, 0, $"The count requires its companion walk '{companionCase.Id}'."));
            }
            else
            {
                paired = Judge(companionCase, gatewayRoot, companion);
                invalid.AddRange(paired.Where(finding => finding.Reason == FindingReason.InvalidArtifact));
            }
        }

        if (invalid.Count > 0)
        {
            return Ordered(invalid);
        }

        var findings = new List<Finding>(paired);
        if (@case.CountForm != CountForm.CountOnly)
        {
            new Tally(@case.Snapshot, @case.RowSurface == Surface.Chain ? Surface.Chain : Surface.Search, null, findings)
                .Compare(@case.Expected.Matches, [.. normal.SelectMany(page => page.Matches)]);
        }

        if (@case.RowSurface is Surface.Include or Surface.RevInclude)
        {
            foreach (Page page in normal)
            {
                CompareIncludes(@case, page, findings);
            }
        }

        foreach (Page page in normal)
        {
            if (page.Total is { } total && total != @case.ExpectedTotal)
            {
                FindingReason reason = total < @case.ExpectedTotal ? FindingReason.CountDeficit : FindingReason.CountExcess;
                findings.Add(new Finding(Surface.Count, reason, page.Number, null, null, @case.ExpectedTotal, total));
            }
        }

        return Ordered(findings);
    }

    /// <summary>
    /// The page's due includes are the fixture edges of its actual matches minus those matches, each once. An include
    /// that repeats one of the page's own matches, or is a receipted copy of one, is a duplicate of that match rather
    /// than an extra identity or a lone stand-in.
    /// </summary>
    private static void CompareIncludes(PlacementCase @case, Page page, List<Finding> findings)
    {
        HashSet<ResourceKey> matched = [.. page.Matches.Select(row => row.Key)];
        ResourceKey[] due =
        [
            .. @case.Expected.Edges.Where(edge => matched.Contains(edge.Match)).Select(edge => edge.Target).Distinct().Where(target => !matched.Contains(target)),
        ];
        new Tally(@case.Snapshot, @case.RowSurface, page.Number, findings).Compare(due, [.. page.Includes.Where(row => MatchOf(row) is null)]);
        foreach (IGrouping<ResourceKey, Row> repeated in page.Includes.Where(row => MatchOf(row) is not null).GroupBy(row => MatchOf(row)!))
        {
            findings.AddRange(repeated.Select(row => new Finding(@case.RowSurface, FindingReason.DuplicateAuthoritativeCopy, page.Number, row.Key, repeated.Key, 1, 1 + repeated.Count())));
        }

        ResourceKey? MatchOf(Row row) =>
            matched.Contains(row.Key) ? row.Key
            : !@case.Snapshot.IsLive(row.Copy) && @case.Snapshot.ReceiptFor(row.Copy)?.Source.Key is { } source && matched.Contains(source) ? source
            : null;
    }

    private static List<Finding> Ordered(IEnumerable<Finding> findings) =>
    [
        .. findings
            .OrderBy(finding => finding.Surface)
            .ThenBy(finding => finding.Page ?? 0)
            .ThenBy(finding => finding.Reason)
            .ThenBy(finding => finding.Key?.ToString(), StringComparer.Ordinal)
            .ThenBy(finding => finding.Authoritative?.ToString(), StringComparer.Ordinal)
            .ThenBy(finding => finding.Detail, StringComparer.Ordinal),
    ];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>One admitted entry: its public key and the exact physical row its shard's base serves for it.</summary>
    private sealed record Row(ResourceKey Key, PhysicalCopy Copy);

    /// <param name="Total">The page's <c>Bundle.total</c>, present exactly when the case's count form requests one.</param>
    private sealed record Page(int Number, int? Total, List<Row> Matches, List<Row> Includes);

    /// <summary>
    /// Compares observed rows with the expected keys of one surface, and of one page when <c>page</c> is given. A
    /// receipted copy of an expected key counts against that key (a duplicate beside it, a non-authoritative stand-in
    /// without it); a missing member of an expected same type/id group whose other member is present is a conflation
    /// rather than a plain loss.
    /// </summary>
    private sealed class Tally(PlacementSnapshot snapshot, Surface surface, int? page, List<Finding> findings)
    {
        public void Compare(IReadOnlyCollection<ResourceKey> expected, IReadOnlyList<Row> observed)
        {
            var direct = new Dictionary<ResourceKey, int>();
            var replicas = new Dictionary<ResourceKey, List<ResourceKey>>();
            foreach (Row row in observed)
            {
                if (snapshot.IsLive(row.Copy))
                {
                    direct[row.Key] = direct.GetValueOrDefault(row.Key) + 1;
                }
                else
                {
                    ResourceKey? source = snapshot.ReceiptFor(row.Copy) is { } receipt ? receipt.Source.Key : null;
                    if (source is null || !expected.Contains(source))
                    {
                        Add(FindingReason.NonAuthoritativeCopy, row.Key, source, 0, 1);
                    }
                    else if (replicas.TryGetValue(source, out List<ResourceKey>? copies))
                    {
                        copies.Add(row.Key);
                    }
                    else
                    {
                        replicas[source] = [row.Key];
                    }
                }
            }

            foreach ((ResourceKey key, int count) in direct.Where(pair => !expected.Contains(pair.Key)))
            {
                Add(FindingReason.UnexpectedMatch, key, null, 0, count);
            }

            foreach (ResourceKey key in expected)
            {
                int count = direct.GetValueOrDefault(key);
                List<ResourceKey> copies = replicas.GetValueOrDefault(key) ?? [];
                if (count > 0)
                {
                    int actual = count + copies.Count;
                    foreach (ResourceKey excess in Enumerable.Repeat(key, count - 1).Concat(copies))
                    {
                        Add(FindingReason.DuplicateAuthoritativeCopy, excess, key, 1, actual);
                    }

                    continue;
                }

                foreach (ResourceKey copy in copies)
                {
                    Add(FindingReason.NonAuthoritativeCopy, copy, key, 0, 1);
                }

                bool conflated = expected.Any(other => other != key && other.Type == key.Type && other.Id == key.Id && direct.ContainsKey(other));
                Add(conflated ? FindingReason.SameIdConflation : FindingReason.MissingAuthoritativeCopy, key, null, 1, 0);
            }
        }

        private void Add(FindingReason reason, ResourceKey key, ResourceKey? authoritative, int expected, int actual) =>
            findings.Add(new Finding(surface, reason, page, key, authoritative, expected, actual));
    }

    /// <summary>Normalizes the pages of one walk, collecting every malformation instead of stopping at the first.</summary>
    private sealed class Walk(PlacementCase @case, string gatewayRoot)
    {
        // Throws rather than substituting U+FFFD, so a raw lone surrogate in a page body is caught, not laundered.
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private readonly PlacementSnapshot _snapshot = @case.Snapshot;

        private readonly string _continuation = $"{gatewayRoot.TrimEnd('/')}/{@case.ResourceType}?ct=";

        private readonly string _request = $"{gatewayRoot.TrimEnd('/')}/{@case.Query}";

        public List<Finding> Invalid { get; } = [];

        public List<Page> Normalize(IReadOnlyList<ObservedPage> pages)
        {
            if (pages.Count == 0)
            {
                Reject(null, null, "No page was observed.");
                return [];
            }

            if (@case.CountForm == CountForm.CountOnly && pages.Count != 1)
            {
                Reject(null, null, $"A count-only answer is {pages.Count} pages, not one.");
                return [];
            }

            var result = new List<Page>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < pages.Count; index++)
            {
                if (Normalize(index + 1, pages[index], terminal: index == pages.Count - 1, cursors) is { } page)
                {
                    result.Add(page);
                }
            }

            return result;
        }

        private Page? Normalize(int number, ObservedPage observed, bool terminal, HashSet<string> cursors)
        {
            if (observed.Status != 200)
            {
                return Reject(number, null, $"The page has status {observed.Status}, not 200.");
            }

            if (!TryParse(observed.Body, out JsonObject? bundle, out string? unparsable))
            {
                return Reject(number, null, unparsable);
            }

            if (Text(bundle["resourceType"]) != "Bundle" || Text(bundle["type"]) != "searchset")
            {
                return Reject(number, null, "The page is not a searchset Bundle.");
            }

            string? next;
            try
            {
                next = NativeSearchsets.NextLink(bundle, gatewayRoot, $"page {number}");
            }
            catch (InvalidDataException malformed)
            {
                return Reject(number, null, malformed.Message);
            }

            if (bundle["link"] is JsonArray links && links.Any(link => Text(link?["relation"]) is not ("self" or "next")))
            {
                return Reject(number, null, "A link relation is neither self nor next.");
            }

            // The gateway echoes the request it answers as the self link of every page, continuations included. Without
            // binding each page, a count or a companion walk (or any later page of one) of another predicate with the
            // same cardinality would vouch for this case.
            if (!NamesTheRequest(bundle))
            {
                return Reject(number, null, "The page does not carry exactly one self link naming the case's request.");
            }

            if (next is not null && !IsContinuation(next))
            {
                return Reject(number, null, $"The next link is not an opaque continuation of the gateway search for {@case.ResourceType}.");
            }

            if (@case.CountForm == CountForm.CountOnly && next is not null)
            {
                return Reject(number, null, "The count-only page has a next link.");
            }

            if (terminal && next is not null)
            {
                return Reject(number, null, "The last observed page has a next link, so the walk is truncated.");
            }

            if (!terminal && next is null)
            {
                return Reject(number, null, "The page has no next link, but another page follows.");
            }

            if (next is not null)
            {
                // The server redeems the ct value as its query parser decodes it, so ct=1 and ct=%31 are one cursor and a
                // value that parser refuses is no continuation at all; the decoded payload itself stays opaque.
                if (Cursor(next[_continuation.Length..]) is not { } cursor)
                {
                    return Reject(number, null, "The next link token is not a percent-encoded UTF-8 query value.");
                }

                if (!cursors.Add(cursor))
                {
                    return Reject(number, null, "The page repeats an earlier next link.");
                }
            }

            // A present key (null included) must have the shape its role needs; only an absent key is absence.
            int? total = null;
            if (bundle.TryGetPropertyValue("total", out JsonNode? reported))
            {
                if (@case.CountForm == CountForm.None)
                {
                    return Reject(number, null, "The page carries a total, but none was requested.");
                }

                // R4 Bundle.total is an unsignedInt: a JSON string, fraction or negative is not one.
                if (reported is not JsonValue value || !value.TryGetValue(out int count) || count < 0)
                {
                    return Reject(number, null, "The page total is not a nonnegative integer.");
                }

                total = count;
            }
            else if (@case.CountForm != CountForm.None)
            {
                return Reject(number, null, "The page has no total, but one was requested.");
            }

            bool hasEntries = bundle.TryGetPropertyValue("entry", out JsonNode? entries);
            if (hasEntries && (entries is not JsonArray array || array.Any(entry => entry is not JsonObject)))
            {
                return Reject(number, null, "The entry element is not an array of objects.");
            }

            if (@case.CountForm == CountForm.CountOnly && hasEntries)
            {
                return Reject(number, null, "The count-only page carries entries.");
            }

            var page = new Page(number, total, [], []);
            int invalidBefore = Invalid.Count;
            foreach ((JsonObject entry, int position) in (entries as JsonArray ?? []).Cast<JsonObject>().Select((entry, index) => (entry, index + 1)))
            {
                Admit(page, position, entry);
            }

            if (Invalid.Count > invalidBefore)
            {
                return null;
            }

            if (@case.CountForm != CountForm.CountOnly)
            {
                int size = @case.PageSize;
                if (!terminal && page.Matches.Count != size)
                {
                    return Reject(number, null, $"The page has {page.Matches.Count} matches, not the page size {size}.");
                }

                if (terminal && page.Matches.Count > size)
                {
                    return Reject(number, null, $"The last page has {page.Matches.Count} matches, more than the page size {size}.");
                }
            }

            return page;
        }

        private void Admit(Page page, int position, JsonObject entry)
        {
            if (entry.TryGetPropertyValue("search", out JsonNode? search) && search is not JsonObject)
            {
                Reject(page.Number, null, $"Entry {position} search is not an object.");
                return;
            }

            string? mode = Text(search?["mode"]);
            if (mode is not ("match" or "include"))
            {
                Reject(page.Number, null, $"Entry {position} has a search mode other than match or include.");
                return;
            }

            if (Text(entry["fullUrl"]) is not { } fullUrl || OracleUrl.Canonicalize(fullUrl) is not { } canonical || _snapshot.Resolve(canonical) is not { } key)
            {
                Reject(page.Number, null, $"Entry {position} fullUrl is not an absolute url on a known shard base.");
                return;
            }

            if (entry["resource"] is not JsonObject resource || Text(resource["resourceType"]) != key.Type || Text(resource["id"]) != key.Id)
            {
                Reject(page.Number, key, $"Entry {position} resource is not the one its fullUrl names.");
                return;
            }

            FixtureShard shard = _snapshot.Shard(key.Shard);
            JsonObject[] sourceShards =
            [
                .. (entry["extension"] as JsonArray ?? []).OfType<JsonObject>().Where(extension => Text(extension["url"]) == WireEntry.SourceShardUrl),
            ];
            if (sourceShards is not [{ } sourceShard] || Text(sourceShard["valueString"]) != shard.Alias)
            {
                Reject(page.Number, key, $"Entry {position} does not carry exactly one source-shard extension with its shard's alias.");
                return;
            }

            if (_snapshot.CopyAt(shard.Id, key.Type, key.Id) is not { } copy)
            {
                Reject(page.Number, key, $"Entry {position} names no physical row on its shard.");
                return;
            }

            if (resource.TryGetPropertyValue("meta", out JsonNode? metaNode) && metaNode is not JsonObject)
            {
                Reject(page.Number, key, $"Entry {position} resource meta is not an object.");
                return;
            }

            JsonObject? meta = metaNode as JsonObject;
            string? drift =
                Text(meta?["versionId"]) != copy.VersionId ? "versionId"
                : !(WireInstant.TryParse(Text(meta?["lastUpdated"]), out DateTimeOffset instant) && instant == copy.LastUpdated) ? "lastUpdated"
                : ResourceMarker.Of(resource) != _snapshot.Marker(copy) ? "marker"
                : null;
            if (drift is not null)
            {
                Reject(page.Number, key, $"Entry {position} {drift} differs from its physical row.");
                return;
            }

            if (mode == "include" && @case.RowSurface is not (Surface.Include or Surface.RevInclude))
            {
                Reject(page.Number, key, $"Entry {position} is an include, but the query requested none.");
                return;
            }

            (mode == "match" ? page.Matches : page.Includes).Add(new Row(key, copy));
        }

        // NativeSearchsets.NextLink has already checked that any link element is an array of objects with a string relation.
        private bool NamesTheRequest(JsonObject bundle) =>
            (bundle["link"] as JsonArray ?? []).Where(link => Text(link!["relation"]) == "self").ToArray() is [{ } self]
            && string.Equals(Text(self["url"]), _request, StringComparison.Ordinal);

        private bool IsContinuation(string next) =>
            next.StartsWith(_continuation, StringComparison.Ordinal)
            && next.Length > _continuation.Length
            && next.IndexOfAny(['&', '#'], _continuation.Length) < 0;

        /// <summary>
        /// Decodes a query value exactly as the gateway's query parser does (src/Ignixa.Federation.Core/Search/SearchQuery.cs
        /// TryDecode): printable ASCII other than '#', '+' as a space, each <c>%XX</c> as one byte, the bytes strict UTF-8.
        /// </summary>
        /// <returns>The decoded value, or null for any value that parser refuses.</returns>
        private static string? Cursor(string token)
        {
            var bytes = new byte[token.Length];
            int length = 0;
            for (int index = 0; index < token.Length; index++)
            {
                char c = token[index];
                if (c is < '!' or > '~' or '#')
                {
                    return null;
                }

                if (c != '%')
                {
                    bytes[length++] = c == '+' ? (byte)' ' : (byte)c;
                    continue;
                }

                if (token.Length - index < 3 || !char.IsAsciiHexDigit(token[index + 1]) || !char.IsAsciiHexDigit(token[index + 2]))
                {
                    return null;
                }

                bytes[length++] = byte.Parse(token.AsSpan(index + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                index += 2;
            }

            return Utf8.IsValid(bytes.AsSpan(0, length)) ? Encoding.UTF8.GetString(bytes, 0, length) : null;
        }

        private Page? Reject(int? page, ResourceKey? key, string detail)
        {
            Invalid.Add(new Finding(@case.Surface, FindingReason.InvalidArtifact, page, key, null, 0, 0, detail));
            return null;
        }

        /// <summary>
        /// Parses a page body into its bundle object, or names why it is not one. Lone surrogates, raw or escaped,
        /// are refused here so that no later read of a property name or string value can throw; duplicate keys are
        /// refused at any depth because JsonObject would otherwise throw on first access.
        /// </summary>
        private static bool TryParse(string body, [NotNullWhen(true)] out JsonObject? bundle, [NotNullWhen(false)] out string? failure)
        {
            const string NotText = "The page body is not well-formed Unicode text.";
            const string NotObject = "The page body is not a JSON object.";
            bundle = null;
            byte[] utf8;
            try
            {
                utf8 = StrictUtf8.GetBytes(body);
            }
            catch (EncoderFallbackException)
            {
                failure = NotText;
                return false;
            }

            try
            {
                var reader = new Utf8JsonReader(utf8);
                while (reader.Read())
                {
                    if ((reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String) && reader.ValueIsEscaped)
                    {
                        _ = reader.GetString();
                    }
                }

                bundle = JsonNode.Parse(utf8, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
            }
            catch (JsonException)
            {
                // Malformed JSON and duplicate keys both land here; neither is a bundle.
            }
            catch (InvalidOperationException)
            {
                // Utf8JsonReader.GetString documents this for an escape that unescapes to an invalid UTF-16 surrogate.
                failure = NotText;
                return false;
            }

            failure = bundle is null ? NotObject : null;
            return bundle is not null;
        }
    }
}
