using System.Text;
using System.Text.Json;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Specification.ValueSets.Normative;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The collision corpus (two shards that both hold <c>Patient/dup</c>) and the configuration of a host that federates
/// it. East can take <c>POST _search</c>; west cannot.
/// </summary>
internal static class SearchWorld
{
    public const string PublicBase = "https://fhir.example.test/federation";
    public const string ReaderRole = "Federation.Reader";
    public const string ObservationRole = "Observation.Reader";
    public const string CallerObjectId = "caller-oid";
    public const string EastDupUrl = "https://fhir-east.example.org/Patient/dup";
    public const string WestDupUrl = "https://fhir-west.example.org/Patient/dup";

    public static readonly BackendProfile PostCapable = new("post-capable", SupportsPostSearch: true, 100, NextLinkRedemption.FollowGet, null);

    public static readonly BackendProfile GetOnly = new("get-only", SupportsPostSearch: false, 100, NextLinkRedemption.FollowGet, null);

    private static readonly LastUpdatedOrder StableOrder = new(TimeSpan.FromMilliseconds(1), StableTies: true);

    private static readonly Lazy<Corpus> Seeds = new(LoadCorpus);

    public static ShardRegistry Registry { get; } = ShardRegistry.Create(ShardOptions(), [PostCapable, GetOnly]);

    /// <summary>
    /// The same two shards, each with a certified stable <c>_lastUpdated</c> order, so the planner admits
    /// <c>_sort=_lastUpdated</c> and only the host's own admission decides what happens next.
    /// </summary>
    public static ShardRegistry SortableRegistry { get; } = SortableRegistryWith();

    /// <summary>
    /// The sortable shards with the <c>post-capable</c> (east) profile changed in place under the same name, as a
    /// redeploy that lowers its <c>_count</c> ceiling or changes how its POST-started next links are redeemed would.
    /// The registry version covers profile names only, so tokens issued before the change still decode.
    /// </summary>
    public static ShardRegistry SortableRegistryWith(int eastMaxCount = 100, NextLinkRedemption eastRedemption = NextLinkRedemption.FollowGet) =>
        ShardRegistry.Create(
            ShardOptions(),
            [
                new BackendProfile(PostCapable.Name, PostCapable.SupportsPostSearch, eastMaxCount, eastRedemption, StableOrder),
                new BackendProfile(GetOnly.Name, GetOnly.SupportsPostSearch, GetOnly.MaxCount, GetOnly.NextLinkRedemption, StableOrder),
            ]);

    /// <summary>Gets each shard's seed resources in file order, as exact raw UTF-8 slices.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<SeedResource>> Resources => Seeds.Value.Resources;

    public static byte[] Slice(string shard, string type, string id) =>
        Resources[shard].Single(r => r.Type == type && r.Id == id).Json;

    public static IReadOnlyDictionary<string, string> ExpectedGiven => Seeds.Value.ExpectedGiven;

    /// <summary>A fresh, mutable copy of a valid configured host's settings.</summary>
    public static Dictionary<string, string> Settings(bool extraWitnessShard = false)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Federation:Host:PublicBaseUrl"] = PublicBase,
            ["Federation:Host:Authority"] = SyntheticIdentityProvider.Authority.OriginalString,
            ["Federation:Host:Issuer"] = SyntheticIdentityProvider.TrustedIssuer,
            ["Federation:Host:Audience"] = SyntheticIdentityProvider.TrustedAudience,
            [$"Federation:Host:Roles:{ReaderRole}:0"] = "Patient",
            [$"Federation:Host:Roles:{ReaderRole}:1"] = "Observation",
            [$"Federation:Host:Roles:{ObservationRole}:0"] = "Observation",

            // Tests share one caller and issue many requests; CallerAdmissionTests covers the shipped defaults.
            ["Federation:Limits:Callers:MaxConcurrentRequests"] = "1000",
            ["Federation:Limits:Callers:RequestsPerMinute"] = "600000",
            ["Federation:Limits:Callers:Burst"] = "100000",
            ["Federation:Limits:Callers:MaxConcurrentRequestsTotal"] = "1000",
        };

        List<ShardOptions> shards = ShardOptions(extraWitnessShard);
        for (int i = 0; i < shards.Count; i++)
        {
            string prefix = $"Federation:Shards:{i}";
            settings[$"{prefix}:Id"] = shards[i].Id!;
            settings[$"{prefix}:Alias"] = shards[i].Alias!;
            settings[$"{prefix}:BaseUrl"] = shards[i].BaseUrl!;
            settings[$"{prefix}:Profile"] = shards[i].Profile!;
            settings[$"{prefix}:Auth:Type"] = shards[i].Auth!.Type!;
            settings[$"{prefix}:Auth:Resource"] = shards[i].Auth!.Resource!;
        }

        return settings;
    }

    /// <summary>Both shards search <c>Patient</c> by <c>name</c>, <c>family</c> and <c>_id</c>, and <c>Observation</c> by <c>code</c>.</summary>
    /// <param name="patientName">Whether <c>Patient.name</c> is searchable.</param>
    /// <param name="exactCountShapes">The shapes every shard counts exactly; by default only the bare <c>Patient?</c>.</param>
    /// <param name="organizationMissing">
    /// Whether <c>Patient.organization:missing</c> is searchable. The planner admits it, but the published
    /// <see cref="SearchCapabilities.Resources"/> projection never lists a reference parameter.
    /// </param>
    /// <param name="patient">Whether <c>Patient</c> is searchable at all.</param>
    /// <param name="withoutExactCountProof">The shard with no exact-count proof, if any.</param>
    /// <param name="reverseChain">Whether to certify the fixture's Observation subject path.</param>
    /// <param name="registry">The test registry or the default two-shard registry.</param>
    /// <param name="forwardChain">Whether to certify <c>Observation.subject:Patient</c> for native (Passthrough) forward chains.</param>
    /// <param name="distributedForward">
    /// Whether to certify <c>Observation.subject:Patient</c> for distributed forward chains too, with the reference alternatives
    /// that make the planner admit such a chain.
    /// </param>
    /// <param name="organizationForward">
    /// Whether <c>Organization</c> is searchable by <c>name</c> and <c>Patient.organization:Organization</c> is certified for native
    /// forward chains.
    /// </param>
    /// <param name="revInclude">
    /// Whether to certify <c>Observation.subject:Patient</c> for <c>_revinclude</c> source searches under the registry's version and
    /// advertise <c>Patient</c>'s <c>searchRevInclude</c> <c>Observation:subject</c>.
    /// </param>
    /// <param name="organizationInclude">
    /// Whether <c>Patient.organization:Organization</c> is certified for <c>_include</c> extraction and advertised, and
    /// <c>Organization</c> is searchable by <c>_id</c>, so the include is served.
    /// </param>
    /// <param name="conditionRevInclude">
    /// Whether <c>Condition.subject:Patient</c> is a second <c>_revinclude</c> source, advertised on <c>Patient</c>, so a request can
    /// mix an authorized and a denied include type. Used together with <paramref name="revInclude"/>.
    /// </param>
    /// <param name="selfRevInclude">
    /// Whether <c>Patient.link:Patient</c> is a <c>_revinclude</c> source, advertised on <c>Patient</c>, so the source type is the
    /// primary type and a resolver can return a resource that is also a match.
    /// </param>
    /// <param name="patientLinkInclude">
    /// Whether <c>Patient.link:Patient</c> is also certified for <c>_include</c> extraction and advertised. With
    /// <paramref name="selfRevInclude"/>, one resource can be both a reverse and a forward include of the same page.
    /// </param>
    /// <param name="patientGiven">Whether <c>Patient.given</c> is searchable, which tells the two collision patients apart.</param>
    /// <param name="observation">
    /// Whether <c>Observation</c> is searchable at all. Leave it on with <paramref name="reverseChain"/>, <paramref name="forwardChain"/>,
    /// <paramref name="distributedForward"/> and <paramref name="revInclude"/>, which certify paths from <c>Observation</c>.
    /// </param>
    /// <param name="organizationParameter">
    /// Whether <c>Patient.organization</c> is an advertised search parameter when <paramref name="organizationInclude"/> alone asks
    /// for it; the planner admits the include on the packaged definition without it.
    /// </param>
    /// <param name="practitionerInclude">
    /// Whether <c>Practitioner</c> is searchable by <c>_id</c> and <c>Patient.organization:Practitioner</c> is certified for
    /// <c>_include</c> extraction, for a view whose <paramref name="specification"/> retargets that reference.
    /// </param>
    /// <param name="specification">The release semantics of the view; the packaged R4 definitions by default.</param>
    /// <param name="withoutNativeReverse">
    /// The shard whose <c>Observation.subject:Patient</c> certification omits <see cref="ReferencePathOperations.NativeReverse"/>,
    /// if any, so one owner lacks the native proof a Passthrough <c>_has</c> needs.
    /// </param>
    /// <param name="tokenModifier">A token modifier every shard certifies, such as <c>text</c>, if any.</param>
    /// <param name="conditionReverseChain">
    /// Whether <c>Condition</c> is searchable by <c>_id</c> and <c>Condition.subject:Patient</c> is certified for distributed
    /// reverse chains, a second <c>_has</c> path beside <c>Observation.subject:Patient</c>.
    /// </param>
    /// <param name="maxTokenAlternatives">Every shard's token alternatives bound, if any; unbounded by default.</param>
    /// <param name="referenceRepetition">
    /// The shards that prove AND repetition of a reference parameter (<c>a=1&amp;a=2</c>), such as a repeated native <c>_has</c>;
    /// none by default.
    /// </param>
    public static SearchCapabilities Capabilities(
        bool patientName = true,
        IEnumerable<string>? exactCountShapes = null,
        bool organizationMissing = false,
        bool patient = true,
        string? withoutExactCountProof = null,
        bool reverseChain = false,
        ShardRegistry? registry = null,
        bool forwardChain = false,
        bool distributedForward = false,
        bool organizationForward = false,
        bool revInclude = false,
        bool organizationInclude = false,
        bool conditionRevInclude = false,
        bool selfRevInclude = false,
        bool patientLinkInclude = false,
        bool patientGiven = false,
        bool observation = true,
        bool organizationParameter = true,
        bool practitionerInclude = false,
        IFederationSearchSpecification? specification = null,
        string? withoutNativeReverse = null,
        string? tokenModifier = null,
        bool conditionReverseChain = false,
        IReadOnlyCollection<string>? referenceRepetition = null,
        int? maxTokenAlternatives = null)
    {
        registry ??= Registry;
        List<SearchParameterSupport> patientParameters =
        [
            new("_id", SearchParamType.Token, null),
            new("family", SearchParamType.String, null),
        ];
        if (patientGiven)
        {
            patientParameters.Add(new("given", SearchParamType.String, null));
        }

        if (patientName)
        {
            patientParameters.Add(new("name", SearchParamType.String, null));
        }

        if (selfRevInclude || patientLinkInclude)
        {
            patientParameters.Add(new("link", SearchParamType.Reference, null));
        }

        if (organizationMissing || organizationForward || (organizationInclude && organizationParameter))
        {
            patientParameters.Add(new("organization", SearchParamType.Reference, null));
        }

        List<SearchParameterSupport> observationParameters = [new("_id", SearchParamType.Token, null), new("code", SearchParamType.Token, null)];
        List<ReferencePathCertification> paths = [];
        ReferencePathOperations subject = ReferencePathOperations.None;
        if (reverseChain)
        {
            subject |= ReferencePathOperations.DistributedReverse | ReferencePathOperations.NativeReverse;
        }

        if (forwardChain)
        {
            subject |= ReferencePathOperations.NativeForward;
        }

        if (distributedForward)
        {
            subject |= ReferencePathOperations.DistributedForward;
        }

        if (revInclude)
        {
            subject |= ReferencePathOperations.RevIncludeSearch;
        }

        if (subject != ReferencePathOperations.None)
        {
            observationParameters.Add(new("subject", SearchParamType.Reference, null));
        }

        // The subject path is certified first, ahead of every other path; one shard may lack only its native reverse proof.
        IReadOnlyList<ReferencePathCertification> PathsWithSubject(ReferencePathOperations operations) =>
            operations == ReferencePathOperations.None ? paths : [SubjectPath(operations), .. paths];

        ReferencePathCertification SubjectPath(ReferencePathOperations operations)
        {
            ReferencePath subjectPath = new(ResourceType.Parse("Observation"), "subject", ResourceType.Parse("Patient"));
            return distributedForward || revInclude
                ? new(subjectPath, operations, ReferenceSearchForms.Relative, ReferenceSearchForms.CanonicalAbsolute, registry.Version,
                    distributedForward ? ["Observation?@Observation.subject:Patient", "Observation?code=oracle-code&@Observation.subject:Patient"] : null,
                    revInclude ? "Observation?@Observation.subject:Patient" : null)
                : new(subjectPath, operations, ReferenceSearchForms.None, ReferenceSearchForms.None);
        }

        List<ResourceSearchSupport> resources = [];
        if (observation)
        {
            resources.Add(new(ResourceType.Parse("Observation"), observationParameters, [], []));
        }

        if (patient)
        {
            List<string> revIncludes = [];
            if (revInclude)
            {
                revIncludes.Add("Observation:subject");
            }

            if (conditionRevInclude)
            {
                revIncludes.Add("Condition:subject");
            }

            if (selfRevInclude)
            {
                revIncludes.Add("Patient:link");
            }

            List<string> includes = [];
            if (organizationInclude)
            {
                includes.Add("Patient:organization");
            }

            if (patientLinkInclude)
            {
                includes.Add("Patient:link");
            }

            resources.Insert(0, new(ResourceType.Parse("Patient"), patientParameters, includes, revIncludes));
        }

        if (conditionRevInclude || conditionReverseChain)
        {
            resources.Add(new(ResourceType.Parse("Condition"),
                [new("_id", SearchParamType.Token, null), new("subject", SearchParamType.Reference, null)], [], []));
            ReferencePath conditionSubject = new(ResourceType.Parse("Condition"), "subject", ResourceType.Parse("Patient"));
            ReferencePathOperations condition = (conditionRevInclude ? ReferencePathOperations.RevIncludeSearch : ReferencePathOperations.None)
                | (conditionReverseChain ? ReferencePathOperations.DistributedReverse : ReferencePathOperations.None);
            paths.Add(conditionRevInclude
                ? new(conditionSubject, condition, ReferenceSearchForms.Relative, ReferenceSearchForms.CanonicalAbsolute,
                    registry.Version, null, "Condition?@Condition.subject:Patient")
                : new(conditionSubject, condition, ReferenceSearchForms.None, ReferenceSearchForms.None));
        }

        if (selfRevInclude)
        {
            paths.Add(new(new ReferencePath(ResourceType.Parse("Patient"), "link", ResourceType.Parse("Patient")),
                ReferencePathOperations.RevIncludeSearch | (patientLinkInclude ? ReferencePathOperations.IncludeExtraction : ReferencePathOperations.None),
                ReferenceSearchForms.Relative, ReferenceSearchForms.CanonicalAbsolute, registry.Version, null, "Patient?@Patient.link:Patient"));
        }
        else if (patientLinkInclude)
        {
            paths.Add(new(new ReferencePath(ResourceType.Parse("Patient"), "link", ResourceType.Parse("Patient")),
                ReferencePathOperations.IncludeExtraction, ReferenceSearchForms.None, ReferenceSearchForms.None));
        }

        if (organizationForward || organizationInclude)
        {
            List<SearchParameterSupport> organizationParameters = [new("name", SearchParamType.String, null)];
            if (organizationInclude)
            {
                organizationParameters.Add(new("_id", SearchParamType.Token, null));
            }

            resources.Add(new(ResourceType.Parse("Organization"), organizationParameters, [], []));
            ReferencePathOperations organization = (organizationForward ? ReferencePathOperations.NativeForward : ReferencePathOperations.None)
                | (organizationInclude ? ReferencePathOperations.IncludeExtraction : ReferencePathOperations.None);
            paths.Add(new(new ReferencePath(ResourceType.Parse("Patient"), "organization", ResourceType.Parse("Organization")),
                organization, ReferenceSearchForms.None, ReferenceSearchForms.None));
        }

        if (practitionerInclude)
        {
            resources.Add(new(ResourceType.Parse("Practitioner"), [new("_id", SearchParamType.Token, null)], [], []));
            paths.Add(new(new ReferencePath(ResourceType.Parse("Patient"), "organization", ResourceType.Parse("Practitioner")),
                ReferencePathOperations.IncludeExtraction, ReferenceSearchForms.None, ReferenceSearchForms.None));
        }

        var modifiers = new Dictionary<SearchParamType, IReadOnlyCollection<string>> { [SearchParamType.String] = ["exact"], [SearchParamType.Reference] = ["missing"] };
        if (tokenModifier is not null)
        {
            modifiers[SearchParamType.Token] = [tokenModifier];
        }

        IReadOnlyList<ReferencePathCertification> allPaths = PathsWithSubject(subject);
        IReadOnlyList<ReferencePathCertification> pathsWithoutNativeReverse = PathsWithSubject(subject & ~ReferencePathOperations.NativeReverse);
        SearchCertification Certify(string shard, IEnumerable<string> countShapes) => new(
            modifiers,
            referenceRepetition?.Contains(shard) == true
                ? [SearchParamType.String, SearchParamType.Token, SearchParamType.Reference]
                : [SearchParamType.String, SearchParamType.Token],
            distributedForward || revInclude || conditionRevInclude || selfRevInclude ? [SearchParamType.String, SearchParamType.Token, SearchParamType.Reference] : [SearchParamType.String, SearchParamType.Token],
            countShapes,
            shard == withoutNativeReverse ? pathsWithoutNativeReverse : allPaths,
            maxTokenAlternatives);

        return new SearchCapabilities(
            registry,
            registry.Shards.Select(s => new ShardSearchCapability(s.Id, resources,
                Certify(s.Id.Value, s.Id.Value == withoutExactCountProof ? [] : exactCountShapes ?? ["Patient?"]), "4.0.1")),
            specification ?? TestSpecifications.R4);
    }

    /// <summary>
    /// The shards, optionally with a third witness, and with the <c>post-capable</c> (east) or <c>get-only</c> (west and the
    /// witness) profile replaced; a replacement that keeps the profile's name is a change in place the registry version does not see.
    /// </summary>
    public static ShardRegistry ReverseRegistry(bool extraWitnessShard, BackendProfile? east = null, BackendProfile? west = null) =>
        ShardRegistry.Create(ShardOptions(extraWitnessShard), [east ?? PostCapable, west ?? GetOnly]);

    /// <summary>
    /// The default topology with east (configured shard 0) reading as <paramref name="eastAuth"/>. The registry version
    /// leaves <c>Auth</c> out, so it equals <see cref="Registry"/>'s.
    /// </summary>
    public static ShardRegistry RegistryWithEastAuth(AuthOptions eastAuth)
    {
        List<ShardOptions> shards = ShardOptions();
        shards[0].Auth = eastAuth;
        return ShardRegistry.Create(shards, [PostCapable, GetOnly]);
    }

    private static List<ShardOptions> ShardOptions(bool extraWitnessShard = false)
    {
        List<ShardOptions> shards =
        [
            Shard("east", "k7q2", "https://fhir-east.example.org/", PostCapable),
            Shard("west", "p9xm", "https://fhir-west.example.org/", GetOnly),
        ];
        if (extraWitnessShard)
        {
            shards.Add(Shard("north", "n5w2", "https://fhir-north.example.org/", GetOnly));
        }

        return shards;
    }

    private static ShardOptions Shard(string id, string alias, string baseUrl, BackendProfile profile) => new()
    {
        Id = id,
        Alias = alias,
        BaseUrl = baseUrl,
        Profile = profile.Name,
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
    };

    private static Corpus LoadCorpus()
    {
        string root = LocateOracleRoot();
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));
        JsonElement collision = manifest.RootElement.GetProperty("corpora").GetProperty("collision");

        var resources = new Dictionary<string, IReadOnlyList<SeedResource>>(StringComparer.Ordinal);
        foreach (JsonProperty placement in collision.GetProperty("placements").GetProperty("per-shard").EnumerateObject())
        {
            byte[] file = File.ReadAllBytes(Path.Combine(root, placement.Value.GetString()!));
            using JsonDocument seed = JsonDocument.Parse(file);
            resources[placement.Name] =
            [
                .. seed.RootElement.EnumerateArray().Select(r => new SeedResource(
                    r.GetProperty("resourceType").GetString()!,
                    r.GetProperty("id").GetString()!,
                    Encoding.UTF8.GetBytes(r.GetRawText()))),
            ];
        }

        Dictionary<string, string> expectedGiven = collision.GetProperty("expectedGiven")
            .EnumerateObject().ToDictionary(p => p.Name, p => p.Value[0].GetString()!, StringComparer.Ordinal);
        return new Corpus(resources, expectedGiven);
    }

    private static string LocateOracleRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "test", "fixtures", "federation-oracle");
            if (File.Exists(Path.Combine(candidate, "manifest.json")))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"test/fixtures/federation-oracle/manifest.json was not found above {AppContext.BaseDirectory}.");
    }

    internal sealed record SeedResource(string Type, string Id, byte[] Json);

    private sealed record Corpus(
        IReadOnlyDictionary<string, IReadOnlyList<SeedResource>> Resources,
        IReadOnlyDictionary<string, string> ExpectedGiven);
}
