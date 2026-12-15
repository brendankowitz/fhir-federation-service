using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>One committed seed resource on one owner, exactly as committed (placeholder bases kept).</summary>
internal sealed record SeedResource(string Owner, string Type, string Id, JsonObject Body)
{
    public string Key => $"{Type}/{Id}";

    /// <summary>Gets the subject reference when it is a string.</summary>
    public string? Subject => Body["subject"] is JsonObject subject && subject["reference"] is JsonValue value && value.TryGetValue(out string? text)
        ? text
        : null;
}

/// <summary>
/// The seed grammar of deploy/prototype/shards/start.py (<c>validate_seed</c>, <c>names_reserved_host</c>), so a seed the
/// native launcher refuses is refused here too and the container oracle loads exactly what the native runs load.
/// </summary>
[SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase", Justification = "Mirrors start.py, which lowercases hosts; RFC 2606 names are matched in lowercase.")]
internal static partial class OracleSeedGrammar
{
    public const string OracleCodeSystem = "https://example.org/fhir/CodeSystem/oracle";

    /// <summary>Gets each owner's reserved placeholder base, the only text the loader rewrites.</summary>
    public static IReadOnlyDictionary<string, string> Placeholders { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["east"] = "https://fhir-east.example.org/",
        ["west"] = "https://fhir-west.example.org/",
    };

    // Every IDNA (UTS #46) label separator: ideographic, fullwidth and halfwidth ideographic full stops.
    private static readonly char[] LabelSeparators = ['\u3002', '\uff0e', '\uff61'];

    /// <summary>Refuses the resource unless every reference is in the seed grammar and no other string names a reserved host.</summary>
    /// <exception cref="InvalidDataException">The resource is outside the grammar; the message names the owner and the resource.</exception>
    public static void Validate(string owner, string key, JsonObject resource)
    {
        foreach ((string path, JsonNode? value) in References(resource, string.Empty))
        {
            if (value is not JsonValue text || !text.TryGetValue(out string? reference) || !SeedReference().IsMatch(reference))
            {
                throw new InvalidDataException($"{owner} {key} has a reference outside the seed grammar at {path}.");
            }
        }

        foreach ((IReadOnlyList<object> path, string value) in Strings(resource, []))
        {
            bool allowed = (IsCodingSystem(path) && value == OracleCodeSystem)
                || (path is ["subject", "reference"] && SeedReference().IsMatch(value));
            if (!allowed && NamesReservedHost(value))
            {
                throw new InvalidDataException($"The committed corpus has an unexpected placeholder in {owner} {key}.");
            }
        }
    }

    /// <summary>
    /// Whether the text names a reserved host, or might hide one: a URL authority that is not plain canonical ASCII, an
    /// unparsable authority, or any URL host or bare dotted token that is, after canonicalization, an RFC 2606 name.
    /// </summary>
    public static bool NamesReservedHost(string value)
    {
        string lowered = value.ToLowerInvariant();
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (string text in new[] { lowered, Canonical(lowered) })
        {
            hosts.UnionWith(DottedToken().Matches(text).Select(match => match.Value));
        }

        foreach (Match url in Url().Matches(lowered))
        {
            string afterScheme = url.Value[(url.Value.IndexOf("://", StringComparison.Ordinal) + 3)..];
            string authority = afterScheme[..IndexOfAnyOrLength(afterScheme, ['/', '?', '#'])];
            if (authority.Contains('%', StringComparison.Ordinal) || authority.Contains('\\', StringComparison.Ordinal)
                || !Ascii.IsValid(authority) || authority.Contains("xn--", StringComparison.Ordinal))
            {
                return true;
            }

            if (HostName(authority) is not { } host)
            {
                return true;
            }

            hosts.Add(host);
            hosts.Add(Canonical(host));
        }

        return hosts.Where(host => host.Length > 0).Any(host => ReservedHost().IsMatch(host.TrimEnd('.')));
    }

    // urllib's hostname: after the last '@', bracketed or up to the first ':', lowercased; mismatched brackets are invalid.
    private static string? HostName(string authority)
    {
        if (authority.Contains('[', StringComparison.Ordinal) != authority.Contains(']', StringComparison.Ordinal))
        {
            return null;
        }

        string hostInfo = authority[(authority.LastIndexOf('@', StringComparison.Ordinal) + 1)..];
        if (hostInfo.StartsWith('[', StringComparison.Ordinal))
        {
            int close = hostInfo.IndexOf(']', StringComparison.Ordinal);
            return close < 0 ? null : hostInfo[1..close];
        }

        int colon = hostInfo.IndexOf(':', StringComparison.Ordinal);
        return (colon < 0 ? hostInfo : hostInfo[..colon]).ToLowerInvariant();
    }

    // Percent-decoded, every label separator mapped to '.', compatibility-normalized and lowercased; separators are mapped
    // before and after normalization because NFKC maps the halfwidth one to the ideographic one, not to '.'.
    private static string Canonical(string text)
    {
        static string Dots(string value) => string.Concat(value.Select(ch => LabelSeparators.Contains(ch) ? '.' : ch));
        return Dots(Dots(Uri.UnescapeDataString(text)).Normalize(NormalizationForm.FormKC)).ToLower(CultureInfo.InvariantCulture);
    }

    private static int IndexOfAnyOrLength(string text, char[] any) => text.IndexOfAny(any) is var at and >= 0 ? at : text.Length;

    private static bool IsCodingSystem(IReadOnlyList<object> path) =>
        path is ["code", "coding", int, "system"];

    private static IEnumerable<(string Path, JsonNode? Value)> References(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach ((string key, JsonNode? value) in obj)
                {
                    string at = path.Length == 0 ? key : $"{path}.{key}";
                    if (key == "reference")
                    {
                        yield return (at, value);
                    }

                    foreach ((string, JsonNode?) nested in References(value, at))
                    {
                        yield return nested;
                    }
                }

                break;
            case JsonArray array:
                for (int index = 0; index < array.Count; index++)
                {
                    foreach ((string, JsonNode?) nested in References(array[index], $"{path}.{index}"))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }

    private static IEnumerable<(IReadOnlyList<object> Path, string Value)> Strings(JsonNode? node, IReadOnlyList<object> path)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue(out string? text):
                yield return (path, text);
                break;
            case JsonObject obj:
                foreach ((string key, JsonNode? child) in obj)
                {
                    foreach ((IReadOnlyList<object>, string) nested in Strings(child, [.. path, key]))
                    {
                        yield return nested;
                    }
                }

                break;
            case JsonArray array:
                for (int index = 0; index < array.Count; index++)
                {
                    foreach ((IReadOnlyList<object>, string) nested in Strings(array[index], [.. path, index]))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }

    // A relative Patient reference, or one placeholder base followed by one, exactly; the id is a FHIR id other than "." or "..".
    [GeneratedRegex(@"^(?:https://fhir-(?:east|west)\.example\.org/)?Patient/(?!\.{1,2}\z)[A-Za-z0-9\-.]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SeedReference();

    // RFC 2606 reserved names, matched against a lowercased host or token without its trailing dot.
    [GeneratedRegex(@"(?:^|\.)(?:example\.(?:com|net|org)|[a-z0-9-]+\.(?:example|test|invalid))\.?$", RegexOptions.CultureInvariant)]
    private static partial Regex ReservedHost();

    [GeneratedRegex("[a-z0-9.-]+", RegexOptions.CultureInvariant)]
    private static partial Regex DottedToken();

    [GeneratedRegex(@"[a-z][a-z0-9+.-]*://\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Url();
}

/// <summary>
/// Every owner's committed seeds, loaded in file order and validated as a whole before anything can be planned, as
/// start.py's <c>seed_corpus</c> does: a resource defined twice for one owner, or any seed outside the grammar, fails the
/// load and nothing is returned.
/// </summary>
internal sealed class OracleSeedSet
{
    private OracleSeedSet(IReadOnlyDictionary<string, IReadOnlyList<SeedResource>> owners) => Owners = owners;

    /// <summary>Gets each owner's resources in load order, as committed.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<SeedResource>> Owners { get; }

    /// <summary>Loads committed seed files, given relative to the fixture directory, per owner in order.</summary>
    public static OracleSeedSet Load(IReadOnlyDictionary<string, IReadOnlyList<string>> filesByOwner) =>
        FromJson(filesByOwner.ToDictionary(
            owner => owner.Key,
            owner => (IReadOnlyList<string>)[.. owner.Value.Select(file => File.ReadAllText(Path.Combine(OracleFixtures.FixtureDirectory, file)))],
            StringComparer.Ordinal));

    /// <summary>Loads JSON array documents per owner in order.</summary>
    /// <exception cref="InvalidDataException">A document is not an array of resources, or a seed is refused.</exception>
    public static OracleSeedSet FromJson(IReadOnlyDictionary<string, IReadOnlyList<string>> documentsByOwner)
    {
        var owners = new Dictionary<string, IReadOnlyList<SeedResource>>(StringComparer.Ordinal);
        foreach ((string owner, IReadOnlyList<string> documents) in documentsByOwner)
        {
            var resources = new List<SeedResource>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string document in documents)
            {
                JsonArray array = JsonNode.Parse(document) as JsonArray ?? throw new InvalidDataException($"An {owner} seed document is not a JSON array.");
                foreach (JsonNode? node in array)
                {
                    if (node is not JsonObject body || Text(body, "resourceType") is not { } type || Text(body, "id") is not { } id)
                    {
                        throw new InvalidDataException($"An {owner} seed is not a resource with a string resourceType and id.");
                    }

                    var resource = new SeedResource(owner, type, id, body);
                    if (!seen.Add(resource.Key))
                    {
                        throw new InvalidDataException($"The committed corpora define {resource.Key} twice for {owner}.");
                    }

                    OracleSeedGrammar.Validate(owner, resource.Key, body);
                    resources.Add(resource);
                }
            }

            owners[owner] = resources;
        }

        return new OracleSeedSet(owners);
    }

    /// <summary>
    /// The writes that load these seeds: every Patient on every owner before any Observation (a subject may name a Patient
    /// on another owner), each a copy whose placeholder subject is rewritten to that owner's real base.
    /// </summary>
    /// <param name="realBases">Each owner's real base, with or without a trailing slash.</param>
    public IReadOnlyList<(string Owner, JsonObject Resource)> PutOrder(IReadOnlyDictionary<string, string> realBases)
    {
        var plan = new List<(string Owner, JsonObject Resource)>();
        foreach (bool patients in new[] { true, false })
        {
            foreach ((string owner, IReadOnlyList<SeedResource> resources) in Owners)
            {
                plan.AddRange(resources
                    .Where(resource => (resource.Type == "Patient") == patients)
                    .Select(resource => (owner, Rewritten(resource, realBases))));
            }
        }

        return plan;
    }

    private static JsonObject Rewritten(SeedResource resource, IReadOnlyDictionary<string, string> realBases)
    {
        var copy = (JsonObject)resource.Body.DeepClone();
        if (resource.Subject is { } reference)
        {
            foreach ((string owner, string placeholder) in OracleSeedGrammar.Placeholders)
            {
                if (reference.StartsWith(placeholder, StringComparison.Ordinal))
                {
                    copy["subject"]!["reference"] = realBases[owner].TrimEnd('/') + "/" + reference[placeholder.Length..];
                }
            }
        }

        return copy;
    }

    private static string? Text(JsonObject body, string name) =>
        body[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}

/// <summary>
/// One independently seeded run of the container oracle: which committed files each shard owner loads, and the unique-id
/// oracle server's file when the corpus has one.
/// </summary>
/// <param name="ManifestPlacement">The manifest corpus and placement whose cases run here; null for the native scenario.</param>
internal sealed record OracleScenario(
    string Name,
    (OracleCorpus Corpus, string Placement)? ManifestPlacement,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ShardFiles,
    string? OracleFile)
{
    /// <summary>Gets the corpora deploy/prototype/shards/start.py loads for every native run, in its order (CORPORA).</summary>
    public static IReadOnlyList<string> NativeCorpora { get; } = ["collision", "reference"];

    public static OracleScenario UniqueIdColocated { get; } = FromManifest("unique-id-colocated", OracleCorpus.UniqueId, "unique-id", "colocated");

    public static OracleScenario UniqueIdCrossShard { get; } = FromManifest("unique-id-cross-shard", OracleCorpus.UniqueId, "unique-id", "cross-shard");

    public static OracleScenario Collision { get; } = FromManifest("collision", OracleCorpus.Collision, "collision", "per-shard");

    /// <summary>Gets the native scenario: the corpora start.py loads, collision then the reference supplement, and no oracle server.</summary>
    public static OracleScenario Reference { get; } = new(
        "reference",
        null,
        new[] { "east", "west" }.ToDictionary(
            owner => owner,
            owner => (IReadOnlyList<string>)[.. NativeCorpora.Select(corpus => $"seeds/{corpus}/{owner}.json")],
            StringComparer.Ordinal),
        null);

    public static IReadOnlyList<OracleScenario> All { get; } = [UniqueIdColocated, UniqueIdCrossShard, Collision, Reference];

    public OracleSeedSet LoadSeeds() => OracleSeedSet.Load(ShardFiles);

    /// <summary>Loads the oracle server's seeds under the owner <c>oracle</c>, or null when the corpus has no oracle.</summary>
    public OracleSeedSet? LoadOracleSeeds() =>
        OracleFile is null ? null : OracleSeedSet.Load(new Dictionary<string, IReadOnlyList<string>> { ["oracle"] = [OracleFile] });

    private static OracleScenario FromManifest(string name, OracleCorpus corpus, string corpusName, string placement)
    {
        JsonNode manifest = JsonNode.Parse(File.ReadAllText(OracleFixtures.LocateManifest()))!;
        JsonNode corpusNode = manifest["corpora"]![corpusName]!;
        JsonObject files = corpusNode["placements"]![placement]!.AsObject();
        return new OracleScenario(
            name,
            (corpus, placement),
            files.ToDictionary(file => file.Key, file => (IReadOnlyList<string>)[file.Value!.GetValue<string>()], StringComparer.Ordinal),
            (string?)corpusNode["oracle"]);
    }
}
