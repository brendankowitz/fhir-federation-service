using System.Collections.Frozen;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The fixed vocabulary of the <c>Observation.subject:Patient</c> reference certification: the types, revinclude declaration
/// and shape it certifies, and how its probes spell a value and plan a query.
/// </summary>
internal static class ReferencePathTerms
{
    public const string Shape = "Observation?@Observation.subject:Patient";
    public const string RevInclude = "Observation:subject";
    public const string IncludeTyped = "Observation:subject:Patient";
    public const string IncludeUntyped = "Observation:subject";

    /// <summary>
    /// The longest reference OR list the certification proves on every source, arm by arm, and so the bound it certifies:
    /// a served revinclude page or forward chain that would send a longer list is refused as too costly.
    /// </summary>
    public const int MaxReferenceAlternatives = 3;

    /// <summary>
    /// The longest token OR list the certification proves on every owner, arm by arm, for every token parameter it publishes,
    /// and so the token bound it certifies: a longer client list, <c>_has</c> terminal or generated reverse-chain id list is
    /// refused as too costly, and a longer include fetch is split.
    /// </summary>
    public const int MaxTokenAlternatives = 3;

    public static readonly ResourceType PatientType = ResourceType.Parse("Patient");
    public static readonly ResourceType ObservationType = ResourceType.Parse("Observation");
    public static readonly FrozenSet<ResourceType> Readable = FrozenSet.Create(PatientType, ObservationType);

    /// <summary>
    /// Whether one shard's Observation <c>searchInclude</c> value qualifies it for the include the full view publishes (design
    /// spec §9.1): <see cref="IncludeTyped"/> itself, or the explicit <see cref="IncludeUntyped"/>, which does not name the
    /// Patient target but covers every subject target and so the certified Patient one. The comparison is ordinal; wildcards,
    /// which the reader never keeps, another path or target, and another case do not qualify. Only the typed value is ever
    /// published, and a client's untyped include stays refused, because subject is polymorphic and Patient is the only target
    /// the full view certifies.
    /// </summary>
    public static bool QualifiesForTypedInclude(string declaration) => declaration is IncludeTyped or IncludeUntyped;

    // FHIR-escapes one search value, so its own , | $ \ are not read as search syntax.
    public static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal);

    public static ResourceKey Key(ShardDescriptor shard, ResourceType type, ResourceId id) => new(shard.Id, type, id);

    /// <summary>
    /// The owners in ordinal shard-id order: the one order a certification run reads, pairs, probes and names owners in, so the
    /// run's own choices (which owner it probes next, which pair and probe a diagnostic names) do not depend on how the registry
    /// lists them. Outcomes and logs are not promised to be identical under a reordered registry: the requests the gateway
    /// serves keep their served order (OR alternatives in registry order, and the Core forward-chain resolver's own witness
    /// reads), so a backend whose answers depend on arm or request order may certify or fail differently.
    /// </summary>
    public static IReadOnlyList<ShardDescriptor> InShardIdOrder(IEnumerable<ShardDescriptor> shards) =>
        [.. shards.OrderBy(shard => shard.Id.Value, StringComparer.Ordinal)];

    // The plan the gateway would make for query, or null when it does not parse or plan.
    public static QueryPlan? TryPlan(SearchPlanner planner, ResourceType type, string query) =>
        SearchQuery.Parse(query).Query is { } parsed ? planner.Plan(type, parsed).Plan : null;
}
