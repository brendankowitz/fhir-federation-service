using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Integration.Oracle;

internal enum OracleCaseKind
{
    /// <summary>Sent through the gateway; every page is compared with the expectation.</summary>
    Compared,

    /// <summary>Sent through the gateway; must be refused with <see cref="OracleCase.IssueCode"/> and no shard search.</summary>
    Refused,

    /// <summary>Each shard runs the search natively and the merged result must meet the expectation exactly.</summary>
    PassthroughEquivalence,

    /// <summary>The merged native result must fail the expectation with exactly <see cref="OracleCase.ExpectedFailures"/>.</summary>
    NegativeControl,

    /// <summary>
    /// Sent through the gateway and compared like <see cref="Compared"/>, for a value no seed holds: the expectation is
    /// empty by design, so the case guards against false positives and is not counted as positive coverage.
    /// </summary>
    AbsentValue,
}

/// <param name="PassthroughHost">Sent to the host that lists <c>Observation.subject:Patient</c> as a Passthrough path.</param>
/// <param name="IssueCode">The OperationOutcome issue code a refusal carries.</param>
/// <param name="Status">The HTTP status the gateway answers: 400 or 503 for a refusal, 200 otherwise.</param>
/// <param name="Bound">The expectation the pages are compared with; null for a refusal.</param>
/// <param name="ExpectedFailures">For a negative control, exactly the comparator failures it must produce.</param>
internal sealed record OracleCase(
    string Id,
    string Query,
    OracleCaseKind Kind,
    bool PassthroughHost,
    string? IssueCode,
    int Status,
    BoundCase? Bound,
    IReadOnlyList<string> ExpectedFailures);

/// <summary>
/// Expands a container scenario into its cases. Whether a case is compared or refused follows from the admission
/// derived from the seeds, never from what the gateway reports. Expectations come from the manifest for its placements
/// and from <see cref="SeedResolver"/> for the native scenario, which the manifest does not cover.
/// </summary>
internal static class OracleCasePlan
{
    public const string NotSupported = "not-supported";
    public const string TooCostly = "too-costly";
    public const string Transient = "transient";

    // The certified token arity, and the witness bound a distributed chain, a reverse include page and a distributed _has
    // keep to; beyond it they are refused only after sending, so no case is planned beyond it.
    private const int MaxAlternatives = 3;

    public static IReadOnlyList<OracleCase> For(OracleScenario scenario, OracleSeedSet seeds, AdmissionVerdict verdict, OracleBases bases)
    {
        var context = new Context(seeds, verdict.State, bases);
        return scenario.ManifestPlacement is { } placement ? ManifestCases(context, scenario, placement) : NativeCases(context);
    }

    private static List<OracleCase> ManifestCases(Context context, OracleScenario scenario, (OracleCorpus Corpus, string Placement) placement)
    {
        JsonNode manifest = JsonNode.Parse(File.ReadAllText(OracleFixtures.LocateManifest()))!;
        BoundCase[] bound =
        [
            .. manifest["cases"]!.AsArray().Select(node => node!.AsObject())
                .Where(c => (c["placements"] as JsonArray)?.Any(p => (string?)p == placement.Placement) ?? (string?)c["placement"] == placement.Placement)
                .Select(c => OracleFixtures.Bind(c["id"]!.GetValue<string>(), placement.Placement, context.Bases))
                .Where(c => c.Corpus == placement.Corpus),
        ];

        var cases = new List<OracleCase>();
        foreach (BoundCase c in bound)
        {
            bool passthrough = c.ChainMode == "Passthrough";
            cases.Add(context.Gateway(c.Id, c.Query, passthrough, c));
            if (!passthrough)
            {
                continue;
            }

            // The gateway refuses Passthrough on this catalog, so the shards run the chain themselves and the merged
            // result stands in for a Passthrough federation.
            cases.Add(new OracleCase($"{c.Id}.emulated", c.Query, OracleCaseKind.PassthroughEquivalence, false, null, 200, c, []));
            if (c.IsNegativeControl)
            {
                BoundCase distributed = bound.Single(other => other.Query == c.Query && other.ChainMode == "Distributed");
                cases.Add(new OracleCase(
                    $"{c.Id}.vs-distributed",
                    c.Query,
                    OracleCaseKind.NegativeControl,
                    false,
                    null,
                    200,
                    distributed,
                    [.. c.MissedVsOracle.Select(missed => $"[{distributed.Id}] federation: missing match {missed} (returned 0, expected 1)")]));
            }
        }

        if (scenario.LoadOracleSeeds() is { } oracleSeeds)
        {
            // The Patient view's own searches, compared with the oracle server: a name prefix, a given prefix and an id.
            foreach ((string id, string query) in new[]
            {
                ("uid.patient.name", "Patient?name=Orchid&_count=1"),
                ("uid.patient.given", "Patient?given=Ada"),
                ("uid.patient.id", "Patient?_id=p-willow"),
            })
            {
                cases.Add(context.Gateway(id, query, false, context.UniqueId(id, query, oracleSeeds)));
            }
        }

        return cases;
    }

    private static List<OracleCase> NativeCases(Context context)
    {
        // The token lists use the seeded tok- codes, so a token supplement turns them into positive cases unchanged. The
        // single-value case uses oracle-code, which 18 of the 26 native Observations hold (all but the tok- rows), so it always has matches to compare.
        string[] tokens =
        [
            .. context.Seeds.Owners.Values.SelectMany(resources => resources)
                .SelectMany(resource => (resource.Body["code"]?["coding"] as JsonArray ?? []).OfType<JsonObject>())
                .Select(coding => (string?)coding["code"])
                .OfType<string>()
                .Where(code => code.StartsWith("tok-", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Concat(Enumerable.Range(1, 4).Select(i => $"tok-unseeded-{i}"))
                .Take(4),
        ];
        string Codes(int arity) => string.Join(',', tokens.Take(arity));

        (string Id, string Query, bool Passthrough)[] searches =
        [
            ("ref.patient.name", "Patient?name=Orchid&_count=1", false),
            ("ref.chain.given", "Observation?subject:Patient.given=Eli", false),
            ("ref.chain.name", "Observation?subject:Patient.name=Orchid", false),
            ("ref.chain.name.paged", "Observation?subject:Patient.name=Birch&_count=2", false),
            ("ref.revinclude", "Patient?name=Orchid&_revinclude=Observation:subject:Patient&_count=1", false),
            ("ref.revinclude.paged", "Patient?name=Maple&_revinclude=Observation:subject:Patient&_count=2", false),
            ("ref.include", "Observation?_include=Observation:subject:Patient&_count=3", false),
            ("ref.token.1", "Observation?code=oracle-code&_count=5", false),
            ("ref.token.2", $"Observation?code={Codes(2)}", false),
            ("ref.token.3", $"Observation?code={Codes(3)}", false),
            ("ref.token.4", $"Observation?code={Codes(4)}", false),
            ("ref.patient.ids.3", "Patient?_id=dup,ref-a,ref-b", false),
            ("ref.has", $"Patient?_has:Observation:subject:code={tokens[0]}", false),
            ("ref.chain.passthrough", "Observation?subject:Patient.name=Orchid", true),
        ];

        return
        [
            .. searches.Select(search => context.Gateway(search.Id, search.Query, search.Passthrough, context.Derived(search.Id, search.Query))),

            // A code no seed holds: guards against false matches, and is labelled so it is never counted as coverage.
            context.Gateway("ref.token.absent", "Observation?code=tok-absent", false, context.Derived("ref.token.absent", "Observation?code=tok-absent"), absent: true),
        ];
    }

    // The refusal a search gets on the stock catalog in the given admission, or null when it is admitted.
    private static string? Refusal(SeedQuery query, OracleAdmission state, bool passthroughHost)
    {
        // A host that admitted nothing answers every search 503 before planning.
        if (state == OracleAdmission.Cold)
        {
            return Transient;
        }

        if (passthroughHost && query.Chained)
        {
            return NotSupported;
        }

        bool patientView = query.ResourceType == "Patient" && query.Inclusion == SeedInclusion.None && query.HasCode is null;
        if (state == OracleAdmission.PatientOnly && !patientView)
        {
            return NotSupported;
        }

        if (query.Arity > 1)
        {
            if (state != OracleAdmission.TokenCertified)
            {
                return NotSupported;
            }

            if (query.Arity > MaxAlternatives)
            {
                return TooCostly;
            }
        }

        return (query.Inclusion == SeedInclusion.Forward || query.HasCode is not null) && state != OracleAdmission.TokenCertified
            ? NotSupported
            : null;
    }

    private sealed class Context(OracleSeedSet seeds, OracleAdmission state, OracleBases bases)
    {
        private readonly SeedResolver _resolver = new(seeds, bases.Shards, shardLocal: false);

        public OracleSeedSet Seeds => seeds;

        public OracleBases Bases => bases;

        private IReadOnlyList<SeededBase> ShardBases =>
            [.. seeds.Owners.Select(owner => new SeededBase(owner.Key, bases.Shards[owner.Key], owner.Value.Select(r => r.Key).ToHashSet(StringComparer.Ordinal)))];

        /// <param name="absent">The case searches for a value no seed holds; its expectation must then be empty.</param>
        /// <exception cref="InvalidOperationException">
        /// An admitted case expects nothing without being labelled absent, or an absent case expects something: a comparison
        /// that expects nothing passes against a gateway that returns nothing, so it is never counted as coverage.
        /// </exception>
        public OracleCase Gateway(string id, string query, bool passthroughHost, BoundCase bound, bool absent = false)
        {
            SeedQuery parsed = SeedQuery.Parse(query);
            if (Refusal(parsed, state, passthroughHost) is { } code)
            {
                return new OracleCase(id, query, OracleCaseKind.Refused, passthroughHost, code, code == Transient ? 503 : 400, null, []);
            }

            KeepWithinWitnessBound(id, parsed);
            if ((bound.ExpectedFederationMatches.Count == 0) != absent)
            {
                throw new InvalidOperationException(absent
                    ? $"Case '{id}' is labelled absent but expects {bound.ExpectedFederationMatches.Count} match(es)."
                    : $"Case '{id}' is compared but expects no match; search a present value, or label it absent.");
            }

            return new OracleCase(id, query, absent ? OracleCaseKind.AbsentValue : OracleCaseKind.Compared, passthroughHost, null, 200, bound, []);
        }

        /// <summary>An expectation over owning fullUrls, worked out by the resolver from the seeds.</summary>
        public BoundCase Derived(string id, string query)
        {
            SeedQuery parsed = SeedQuery.Parse(query);
            SeedAnswer answer = _resolver.Resolve(parsed);
            return new BoundCase(
                id, query, parsed.Chained ? "Distributed" : null, OracleCorpus.Collision, IsNegativeControl: false, parsed.Count,
                answer.Matches, ExpectedOracleMatches: null, MissedVsOracle: [], answer.IncludeRelations, CoEmitted: [], WitnessIncludes: [],
                _resolver.GivenNames, ShardBases, OracleBase: null);
        }

        /// <summary>A unique-id expectation in <c>Type/id</c> identities, for the federation and the oracle server alike.</summary>
        public BoundCase UniqueId(string id, string query, OracleSeedSet oracleSeeds)
        {
            SeedQuery parsed = SeedQuery.Parse(query);
            var oracle = new SeedResolver(oracleSeeds, new Dictionary<string, string> { ["oracle"] = bases.Oracle! }, shardLocal: false);
            SeedAnswer federation = _resolver.Resolve(parsed);
            return new BoundCase(
                id, query, null, OracleCorpus.UniqueId, IsNegativeControl: false, parsed.Count,
                [.. federation.Matches.Select(TypeId)], [.. oracle.Resolve(parsed).Matches.Select(TypeId)], MissedVsOracle: [],
                federation.IncludeRelations.ToDictionary(pair => TypeId(pair.Key), pair => (IReadOnlyList<string>)[.. pair.Value.Select(TypeId)], StringComparer.Ordinal),
                CoEmitted: [], WitnessIncludes: [], ExpectedGiven: new Dictionary<string, IReadOnlyList<string>>(), ShardBases,
                new SeededBase("oracle", bases.Oracle!, oracleSeeds.Owners["oracle"].Select(r => r.Key).ToHashSet(StringComparer.Ordinal)));
        }

        // An admitted search beyond the witness bound is refused only after shard sends, which no case may depend on.
        private void KeepWithinWitnessBound(string id, SeedQuery query)
        {
            int witnesses = query switch
            {
                { Chained: true, Name: { } name } => _resolver.Resolve(SeedQuery.Parse($"Patient?{(query.NameIsGiven ? "given" : "name")}={name}")).Matches.Count,
                { Inclusion: SeedInclusion.Reverse } => query.Count ?? int.MaxValue,
                { HasCode: not null } => _resolver.Resolve(query).Matches.CountBy(OwnerOf).Select(owner => owner.Value).DefaultIfEmpty(0).Max(),
                _ => 0,
            };
            if (witnesses > MaxAlternatives)
            {
                throw new InvalidOperationException($"Case '{id}' needs {witnesses} witnesses, above the bound of {MaxAlternatives}; it would be refused only after shard sends.");
            }
        }

        private string OwnerOf(string fullUrl) => bases.Shards.Single(pair => fullUrl.StartsWith(pair.Value, StringComparison.Ordinal)).Key;

        private static string TypeId(string fullUrl) => string.Join('/', fullUrl.Split('/')[^2..]);
    }
}
