using System.Collections.Frozen;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The fixed vocabulary of the <c>Observation.subject:Patient</c> reference certification: the types, include declarations
/// and shape it certifies, and how its probes spell a value and plan a query.
/// </summary>
internal static class ReferencePathTerms
{
    public const string Shape = "Observation?@Observation.subject:Patient";
    public const string IncludeTyped = "Observation:subject:Patient";
    public const string IncludeUntyped = "Observation:subject";
    public const string RevInclude = "Observation:subject";

    public static readonly ResourceType PatientType = ResourceType.Parse("Patient");
    public static readonly ResourceType ObservationType = ResourceType.Parse("Observation");
    public static readonly FrozenSet<ResourceType> Readable = FrozenSet.Create(PatientType, ObservationType);

    // FHIR-escapes one search value, so its own , | $ \ are not read as search syntax.
    public static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal);

    public static ResourceKey Key(ShardDescriptor shard, ResourceType type, ResourceId id) => new(shard.Id, type, id);

    // The plan the gateway would make for query, or null when it does not parse or plan.
    public static QueryPlan? TryPlan(SearchPlanner planner, ResourceType type, string query) =>
        SearchQuery.Parse(query).Query is { } parsed ? planner.Plan(type, parsed).Plan : null;
}
