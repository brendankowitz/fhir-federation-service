using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>The view the stock prototype catalog admits over a deployment.</summary>
internal enum OracleAdmission
{
    /// <summary>Nothing: the catalog admits no view and the host never becomes ready.</summary>
    Cold,

    /// <summary>Patient <c>_id</c>, <c>given</c> and <c>name</c> only: no complete reference witness set.</summary>
    PatientOnly,

    /// <summary>The reference view: forward chains and <c>_revinclude</c>, single-value Observation search; no token OR lists.</summary>
    Reference,

    /// <summary>The full view: also token OR lists of up to three, the typed <c>_include</c> and the distributed <c>_has</c>.</summary>
    TokenCertified,
}

/// <param name="Reason">The first rule the data fails, or <c>certified</c>; for diagnostics.</param>
/// <param name="WitnessId">The shared Patient id the reference witnesses use, once the reference view is reached.</param>
internal sealed record AdmissionVerdict(OracleAdmission State, string Reason, string? WitnessId);

/// <summary>
/// Derives, from two owners' seeds alone, the view the stock catalog admits when both backends answer its live probes
/// correctly. The rules restate, over plain data, what the catalog's witness discovery requires (reference witnesses: a
/// shared Patient id stored relative, own-absolute and foreign-absolute on every owner, three such ids per owner, a
/// discriminating name; token witnesses: four exclusive arms and a control per parameter on every owner, an include
/// subject and a reverse-chain terminal). It is written here and shares no code with the catalog, so a container run that
/// admits something else is a finding, not a tautology.
/// </summary>
internal static partial class ExpectedAdmission
{
    /// <summary>The rows the catalog inventories per type per owner; beyond it, absence is never proven.</summary>
    public const int InventoryBound = 64;

    // MaxTokenAlternatives (three) plus the arm the dropped-arm probe adds.
    private const int TokenArms = 4;
    private const int MaxValuesPerRow = 16;
    private const int MaxValuesPerParameter = 16_384;

    // Exhaustive arm selection is exact but combinatorial; the committed corpora are far below this.
    private const int MaxArmCandidates = 48;

    /// <summary>
    /// The view a deployment of these seeds admits: <see cref="Derive"/>, except that token certification also needs every
    /// owner's include declaration to qualify (<see cref="PinnedImageCapabilities"/>); without that the reference view stays.
    /// </summary>
    public static AdmissionVerdict ForDeployment(OracleSeedSet seeds, bool includeDeclarationsQualify)
    {
        AdmissionVerdict verdict = Derive(seeds);
        return verdict.State == OracleAdmission.TokenCertified && !includeDeclarationsQualify
            ? verdict with { State = OracleAdmission.Reference, Reason = "include-declaration" }
            : verdict;
    }

    public static AdmissionVerdict Derive(OracleSeedSet seeds)
    {
        Owner[] owners = [.. OracleSeedGrammar.Placeholders.Keys.Select(name => new Owner(name, seeds.Owners.GetValueOrDefault(name) ?? []))];
        if (owners.Any(owner => owner.Patients.Count > InventoryBound || owner.Observations.Count > InventoryBound))
        {
            throw new NotSupportedException($"An owner holds more than {InventoryBound} rows of a type; truncated inventories are not modelled.");
        }

        // The sorted-replay probe redeems the cursor its first one-row page carries; an owner with one Patient has none to give.
        if (owners.Any(owner => owner.Patients.Count < 2))
        {
            return new AdmissionVerdict(OracleAdmission.Cold, "patient-replay", null);
        }

        if (Reference(owners) is not { } witness)
        {
            return ReferenceFailure(owners);
        }

        string? tokenFailure = TokenFailure(owners, witness);
        return tokenFailure is null
            ? new AdmissionVerdict(OracleAdmission.TokenCertified, "certified", witness)
            : new AdmissionVerdict(OracleAdmission.Reference, tokenFailure, witness);
    }

    // The reference witness id, or null when the reference view is not reached.
    private static string? Reference(Owner[] owners) => ReferenceFailure(owners).State == OracleAdmission.Reference ? Chosen(owners) : null;

    private static AdmissionVerdict ReferenceFailure(Owner[] owners)
    {
        string[] shared = [.. owners.Select(owner => owner.Patients.Select(patient => patient.Id)).Aggregate((a, b) => a.Intersect(b, StringComparer.Ordinal)).Order(StringComparer.Ordinal)];
        if (shared.Length == 0)
        {
            return PatientOnly("shared-patient");
        }

        if (owners.Any(owner => owner.Patients.Count < 2) || !shared.Any(id => Structural(owners, id)))
        {
            return PatientOnly("witness-set");
        }

        // Reference lists of up to three arms are drawn from ids stored in all three spellings, three of them per owner.
        if (owners.Any(owner => owner.Observations.Select(o => o.Subject).OfType<string>().Select(PatientIdOf).OfType<string>()
            .Distinct(StringComparer.Ordinal).Count(owner.Complete) < 3))
        {
            return PatientOnly("reference-lists");
        }

        if (Chosen(owners) is not { } witness)
        {
            return PatientOnly("discriminating-name");
        }

        // A correct name search for the witness's family returns only Patients whose ids are fully stored on every owner.
        string family = owners[0].Patient(witness)!.Families[0];
        bool selective = owners.SelectMany(owner => owner.Patients)
            .Where(patient => patient.NameParts.Any(part => part.StartsWith(family, StringComparison.OrdinalIgnoreCase)))
            .All(patient => owners.All(owner => owner.Complete(patient.Id)));
        return selective ? new AdmissionVerdict(OracleAdmission.Reference, "reference", witness) : PatientOnly("same-id-control");
    }

    // The first shared id, ordinally, that meets the structural rules and whose family every owner has a clearly unrelated Patient for.
    private static string? Chosen(Owner[] owners) =>
        owners.Select(owner => owner.Patients.Select(patient => patient.Id)).Aggregate((a, b) => a.Intersect(b, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault(id => Structural(owners, id)
                && owners[0].Patient(id)!.Families is [var family, ..]
                && owners.All(owner => owner.Patients.Any(patient => ClearlyUnrelated(family, patient))));

    // Every owner stores the id in all three spellings, holds another Patient and an Observation naming one, and a family for it.
    private static bool Structural(Owner[] owners, string id) =>
        owners.All(owner => owner.Complete(id)
            && owner.Patients.Any(patient => patient.Id != id)
            && owner.Observations.Any(observation => observation.Subject is { } subject && PatientIdOf(subject) is { } named && named != id)
            && owner.Patient(id)?.Families is [{ Length: > 0 }, ..]);

    // No token of either name is a prefix of a token of the other, ignoring case; ASCII only.
    private static bool ClearlyUnrelated(string family, PatientRow patient)
    {
        string[] witness = Tokens(family);
        string[] other = [.. patient.NameParts.SelectMany(Tokens)];
        return patient.NameParts.Count is > 0 and <= 16
            && patient.NameParts.All(part => part.Length <= 128 && System.Text.Ascii.IsValid(part))
            && witness.All(a => other.All(b => !a.StartsWith(b, StringComparison.OrdinalIgnoreCase) && !b.StartsWith(a, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? TokenFailure(Owner[] owners, string witness)
    {
        foreach (Owner owner in owners)
        {
            (string Name, IReadOnlyList<IReadOnlyList<string>> Rows)[] parameters =
            [
                ("Patient._id", [.. owner.Patients.Select(patient => (IReadOnlyList<string>)[patient.Id])]),
                ("Observation._id", [.. owner.Observations.Select(observation => (IReadOnlyList<string>)[observation.Id])]),
                ("Observation.code", [.. owner.Observations.Select(observation => observation.Codes)]),
            ];
            foreach ((string name, IReadOnlyList<IReadOnlyList<string>> rows) in parameters)
            {
                if (!HasTokenWitness(rows))
                {
                    return $"token-list {name} on {owner.Name}";
                }
            }
        }

        if (!Plain(witness) || owners.Any(owner => CaseVariant(witness, owner.Patients.Select(patient => patient.Id))))
        {
            return "include-subject";
        }

        foreach (Owner owner in owners)
        {
            Owner other = owners.Single(candidate => candidate != owner);
            string foreign = OracleSeedGrammar.Placeholders[other.Name] + "Patient/" + witness;
            if (!owner.Observations.Any(observation => observation.Subject == foreign && TerminalNamesFewPlainPatients(owners, observation.Id)))
            {
                return $"reverse-chain-terminal on {owner.Name}";
            }
        }

        return null;
    }

    // Four distinct plain values, none a case variant of another on this owner, each with a row matching it and no other
    // arm (holding at most sixteen values), and a row matching none of them.
    private static bool HasTokenWitness(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        string[] values = [.. rows.SelectMany(row => row).Distinct(StringComparer.Ordinal)];
        if (values.Length > MaxValuesPerParameter)
        {
            return false;
        }

        string[] candidates = [.. values.Where(value => Plain(value) && !CaseVariant(value, values))];
        if (candidates.Length > MaxArmCandidates)
        {
            throw new NotSupportedException($"{candidates.Length} token values exceed the exhaustive selection this derivation models.");
        }

        return Combinations(candidates, TokenArms).Any(arms =>
            arms.All(arm => rows.Any(row => row.Count <= MaxValuesPerRow && row.Contains(arm, StringComparer.Ordinal) && row.Count(arms.Contains) == 1))
            && rows.Any(row => !row.Any(arms.Contains)));
    }

    // The terminal id is plain with no case variant among any owner's Observation ids, and every Observation with that id
    // names at most three Patients per owner, each with a plain id that has no case variant there.
    private static bool TerminalNamesFewPlainPatients(Owner[] owners, string terminal)
    {
        if (!Plain(terminal) || owners.Any(owner => CaseVariant(terminal, owner.Observations.Select(observation => observation.Id))))
        {
            return false;
        }

        var named = owners.SelectMany(owner => owner.Observations.Where(observation => observation.Id == terminal).Select(observation => owner.Target(observation)))
            .OfType<(string Owner, string Id)>()
            .GroupBy(target => target.Owner, StringComparer.Ordinal);
        return named.All(group => group.Distinct().Count() <= 3
            && group.All(target => Plain(target.Id) && !CaseVariant(target.Id, owners.Single(owner => owner.Name == group.Key).Patients.Select(patient => patient.Id))));
    }

    private static IEnumerable<string[]> Combinations(string[] items, int size, int start = 0)
    {
        if (size == 0)
        {
            yield return [];
            yield break;
        }

        for (int i = start; i <= items.Length - size; i++)
        {
            foreach (string[] rest in Combinations(items, size - 1, i + 1))
            {
                yield return [items[i], .. rest];
            }
        }
    }

    private static bool CaseVariant(string value, IEnumerable<string> others) =>
        others.Any(other => other != value && string.Equals(other, value, StringComparison.OrdinalIgnoreCase));

    private static bool Plain(string value) => PlainValue().IsMatch(value);

    private static string[] Tokens(string name) => NonAlphanumeric().Split(name).Where(token => token.Length > 0).ToArray();

    // The Patient id a seed subject names, whichever spelling it uses.
    private static string? PatientIdOf(string subject)
    {
        int at = subject.LastIndexOf("Patient/", StringComparison.Ordinal);
        return at < 0 ? null : subject[(at + "Patient/".Length)..];
    }

    private static AdmissionVerdict PatientOnly(string reason) => new(OracleAdmission.PatientOnly, reason, null);

    [GeneratedRegex(@"^[A-Za-z0-9.-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainValue();

    [GeneratedRegex("[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphanumeric();

    private sealed record PatientRow(string Id, IReadOnlyList<string> Families, IReadOnlyList<string> NameParts);

    private sealed record ObservationRow(string Id, string? Subject, IReadOnlyList<string> Codes);

    private sealed class Owner
    {
        public Owner(string name, IReadOnlyList<SeedResource> resources)
        {
            Name = name;
            Patients = [.. resources.Where(r => r.Type == "Patient").Select(r => new PatientRow(
                r.Id,
                [.. Names(r.Body).SelectMany(n => Strings(n["family"]))],
                [.. Names(r.Body).SelectMany(n => Strings(n["family"]).Concat(Strings(n["given"])))]))];
            Observations = [.. resources.Where(r => r.Type == "Observation").Select(r => new ObservationRow(
                r.Id,
                r.Subject,
                [.. (r.Body["code"]?["coding"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(coding => Strings(coding["code"]))]))];
        }

        public string Name { get; }

        public IReadOnlyList<PatientRow> Patients { get; }

        public IReadOnlyList<ObservationRow> Observations { get; }

        public PatientRow? Patient(string id) => Patients.FirstOrDefault(patient => patient.Id == id);

        // Stored on this owner relative, under its own base and under the other owner's base.
        public bool Complete(string id) =>
            OracleSeedGrammar.Placeholders.Values.Select(placeholder => placeholder + "Patient/" + id).Append("Patient/" + id)
                .All(spelling => Observations.Any(observation => observation.Subject == spelling));

        // The owner and Patient id an Observation's subject names.
        public (string Owner, string Id)? Target(ObservationRow observation)
        {
            if (observation.Subject is not { } subject || PatientIdOf(subject) is not { } id)
            {
                return null;
            }

            string owner = OracleSeedGrammar.Placeholders.FirstOrDefault(pair => subject.StartsWith(pair.Value, StringComparison.Ordinal)).Key ?? Name;
            return (owner, id);
        }

        private static IEnumerable<JsonObject> Names(JsonObject patient) => (patient["name"] as JsonArray ?? []).OfType<JsonObject>();

        private static IEnumerable<string> Strings(JsonNode? node) => node switch
        {
            JsonValue value when value.TryGetValue(out string? text) => [text],
            JsonArray array => array.SelectMany(Strings),
            _ => [],
        };
    }
}
