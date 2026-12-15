using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// The small search grammar the container oracle sends, parsed independently of the gateway's parser. Every search the
/// harness sends is parsed here first, so a case can only be expected from a search the resolver understands.
/// </summary>
/// <param name="ResourceType"><c>Patient</c> or <c>Observation</c>.</param>
/// <param name="Name">A <c>name</c> (or, when <paramref name="NameIsGiven"/>, <c>given</c>) prefix on a Patient search, or on the chained Patient of an Observation search.</param>
/// <param name="Ids"><c>_id</c> alternatives.</param>
/// <param name="Codes">Observation <c>code</c> alternatives.</param>
/// <param name="HasCode">A Patient <c>_has:Observation:subject:code</c> value.</param>
/// <param name="Inclusion"><c>_include</c> or <c>_revinclude</c> of <c>Observation:subject:Patient</c>.</param>
internal sealed record SeedQuery(
    string ResourceType,
    string? Name,
    bool NameIsGiven,
    bool Chained,
    IReadOnlyList<string>? Ids,
    IReadOnlyList<string>? Codes,
    string? HasCode,
    SeedInclusion Inclusion,
    int? Count)
{
    private const string SubjectPath = "Observation:subject:Patient";

    /// <summary>Gets the most alternatives any one token parameter lists, or 0 when there is none.</summary>
    public int Arity => Math.Max(Ids?.Count ?? 0, Codes?.Count ?? 0);

    /// <exception cref="ArgumentException">The search is outside the grammar.</exception>
    public static SeedQuery Parse(string query)
    {
        string[] parts = query.Split('?', 2);
        string type = parts[0];
        if (type is not ("Patient" or "Observation") || parts.Length != 2 || parts[1].Length == 0)
        {
            throw new ArgumentException($"'{query}' is not a Patient or Observation search with parameters.", nameof(query));
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string parameter in parts[1].Split('&'))
        {
            string[] pair = parameter.Split('=', 2);
            if (pair.Length != 2 || pair[1].Length == 0 || !values.TryAdd(pair[0], pair[1]))
            {
                throw new ArgumentException($"'{parameter}' in '{query}' is empty or repeated.", nameof(query));
            }
        }

        bool patient = type == "Patient";
        string? Take(string key) => values.Remove(key, out string? value) ? value : null;

        string? name = Take(patient ? "name" : "subject:Patient.name");
        string? given = Take(patient ? "given" : "subject:Patient.given");
        string? ids = Take("_id");
        string? codes = patient ? null : Take("code");
        string? hasCode = patient ? Take("_has:Observation:subject:code") : null;
        string? include = patient ? null : Take("_include");
        string? revInclude = patient ? Take("_revinclude") : null;
        string? count = Take("_count");
        if (values.Count > 0 || (name is not null && given is not null)
            || (include ?? revInclude) is { } path && path != SubjectPath
            || new[] { name, given, hasCode }.Any(single => single?.Contains(',', StringComparison.Ordinal) == true))
        {
            throw new ArgumentException($"'{query}' is outside the resolver's grammar.", nameof(query));
        }

        return new SeedQuery(
            type,
            name ?? given,
            given is not null,
            Chained: !patient && (name ?? given) is not null,
            ids?.Split(','),
            codes?.Split(','),
            hasCode,
            include is not null ? SeedInclusion.Forward : revInclude is not null ? SeedInclusion.Reverse : SeedInclusion.None,
            count is null ? null : int.Parse(count, System.Globalization.CultureInfo.InvariantCulture));
    }
}

internal enum SeedInclusion
{
    None,
    Forward,
    Reverse,
}

/// <summary>A search's expected answer: matches and, per match, the resources it includes; all identities are owning fullUrls.</summary>
internal sealed record SeedAnswer(IReadOnlyList<string> Matches, IReadOnlyDictionary<string, IReadOnlyList<string>> IncludeRelations);

/// <summary>
/// Works out what a correct federation answers from the loaded seeds alone, owner-aware: a relative reference names the
/// referencing owner's Patient, an absolute one the owner whose base it carries. It shares nothing with the gateway and
/// nothing with <see cref="OraclePageComparator"/>, which stays query-blind.
/// </summary>
/// <param name="realBases">Each owner's registered base; identities are that base plus <c>Type/id</c>.</param>
/// <param name="shardLocal">
/// Resolve as a shard does on its own (Passthrough): an absolute reference to another owner names nothing.
/// </param>
internal sealed class SeedResolver(OracleSeedSet seeds, IReadOnlyDictionary<string, string> realBases, bool shardLocal)
{
    private readonly IReadOnlyList<Row> _rows = [.. seeds.Owners.SelectMany(owner => owner.Value.Select(resource => new Row(resource, realBases[resource.Owner].TrimEnd('/') + "/" + resource.Key)))];

    /// <summary>Gets each stored Patient's first name's given names, by fullUrl.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GivenNames =>
        _rows.Where(row => row.Resource.Type == "Patient" && FirstGiven(row.Resource.Body) is not null)
            .ToDictionary(row => row.FullUrl, row => FirstGiven(row.Resource.Body)!, StringComparer.Ordinal);

    public SeedAnswer Resolve(SeedQuery query)
    {
        List<Row> matches = [.. _rows.Where(row => row.Resource.Type == query.ResourceType && Matches(row, query))];
        var relations = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (Row match in matches)
        {
            IReadOnlyList<string> targets = query.Inclusion switch
            {
                SeedInclusion.Forward => Subject(match) is { } patient ? [patient.FullUrl] : [],
                SeedInclusion.Reverse => [.. Observations.Where(observation => Subject(observation) == match).Select(observation => observation.FullUrl)],
                _ => [],
            };
            if (targets.Count > 0)
            {
                relations[match.FullUrl] = targets;
            }
        }

        return new SeedAnswer([.. matches.Select(match => match.FullUrl)], relations);
    }

    private IEnumerable<Row> Observations => _rows.Where(row => row.Resource.Type == "Observation");

    private bool Matches(Row row, SeedQuery query)
    {
        if (query.Ids is { } ids && !ids.Contains(row.Resource.Id, StringComparer.Ordinal))
        {
            return false;
        }

        if (query.Codes is { } codes && !Codes(row.Resource.Body).Any(code => codes.Contains(code, StringComparer.Ordinal)))
        {
            return false;
        }

        if (query.Name is { } prefix)
        {
            Row? patient = query.Chained ? Subject(row) : row;
            if (patient is null || !NameMatches(patient.Resource.Body, prefix, query.NameIsGiven))
            {
                return false;
            }
        }

        return query.HasCode is not { } hasCode
            || Observations.Any(observation => Subject(observation) == row && Codes(observation.Resource.Body).Contains(hasCode, StringComparer.Ordinal));
    }

    // The stored Patient a row's subject names, or null when it names none.
    private Row? Subject(Row row)
    {
        if (row.Resource.Subject is not { } reference)
        {
            return null;
        }

        string owner = row.Resource.Owner;
        string? target = null;
        if (reference.StartsWith("Patient/", StringComparison.Ordinal))
        {
            target = reference;
        }
        else
        {
            foreach ((string placeholderOwner, string placeholder) in OracleSeedGrammar.Placeholders)
            {
                if (reference.StartsWith(placeholder, StringComparison.Ordinal) && (!shardLocal || placeholderOwner == owner))
                {
                    (owner, target) = (placeholderOwner, reference[placeholder.Length..]);
                }
            }
        }

        return target is null
            ? null
            : _rows.FirstOrDefault(candidate => candidate.Resource.Owner == owner && candidate.Resource.Key == target);
    }

    // FHIR string search on the seeds' only name parts: a case-insensitive prefix of a family or given name (given only for `given`).
    private static bool NameMatches(JsonObject patient, string prefix, bool givenOnly) =>
        (patient["name"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(name => (givenOnly ? [] : Strings(name["family"])).Concat(Strings(name["given"])))
            .Any(part => part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Codes(JsonObject observation) =>
        (observation["code"]?["coding"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(coding => Strings(coding["code"]));

    private static IReadOnlyList<string>? FirstGiven(JsonObject patient) =>
        patient["name"] is JsonArray { Count: > 0 } names && names[0]?["given"] is JsonArray given ? [.. Strings(given)] : null;

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue(out string? text) => [text],
        JsonArray array => array.SelectMany(Strings),
        _ => [],
    };

    private sealed record Row(SeedResource Resource, string FullUrl);
}
