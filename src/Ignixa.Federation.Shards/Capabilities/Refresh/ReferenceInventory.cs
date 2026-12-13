using Ignixa.Federation.Core.Execution.References;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// What a reference certification run inventoried on every owner, and what each stored reference means: the expectations
/// every lookup is checked against are derived from here, never from a subject search.
/// </summary>
/// <remarks>Filled by <see cref="ReferenceWitnessDiscovery"/>, then only read. One per run; not thread-safe.</remarks>
internal sealed class ReferenceInventory(ShardRegistry registry)
{
    private readonly ReferenceClassifier _classifier = new(registry);

    /// <summary>Gets each read owner's Patient inventory.</summary>
    public Dictionary<ShardId, ShardInventory> Patients { get; } = [];

    /// <summary>Gets each read owner's Observation inventory.</summary>
    public Dictionary<ShardId, ShardInventory> Observations { get; } = [];

    // Which Patient a stored reference names when it is stored on owner, read exactly as the gateway's classifier reads it.
    // A malformed literal, or a spelling the classifier cannot read, is ambiguous: it is never counted as naming nothing.
    public (ResourceKey? Key, bool Ambiguous) Meaning(ShardDescriptor owner, ReferenceRow row)
    {
        if (row.SubjectMalformed)
        {
            return (null, true);
        }

        ReferenceClassification classified = _classifier.Classify(owner.Id, row.Subject);
        return classified.Kind switch
        {
            ReferenceKind.Invalid => (null, true),
            ReferenceKind.Relative or ReferenceKind.KnownAbsolute when classified.Target is { } target && target.Type == ReferencePathTerms.PatientType => (target, false),
            _ => (null, false),
        };
    }

    /// <summary>Every Patient a stored reference inventoried on <paramref name="source"/> names, as the classifier reads it.</summary>
    public IReadOnlySet<ResourceKey> Referenced(ShardDescriptor source) =>
        Observations[source.Id].Rows.Select(row => Meaning(source, row)).Where(meant => meant is { Ambiguous: false, Key: not null }).Select(meant => meant.Key!).ToHashSet();

    /// <summary>
    /// Every Patient a row on <paramref name="source"/> names in a spelling a served lookup for it emits or certifiably
    /// matches: another owner's Patient in its exact unversioned canonical absolute URL, the source's own Patient in its
    /// exact unversioned relative reference or its own canonical absolute URL (the local spellings the own-absolute lookup
    /// is proven to return). A versioned or otherwise equivalent spelling names the Patient but is not such a positive.
    /// </summary>
    public IReadOnlySet<ResourceKey> ExactlyReferenced(ShardDescriptor source) =>
        Observations[source.Id].Rows
            .Where(row => Meaning(source, row) is { Ambiguous: false, Key: { } key }
                && (row.Subject == registry.FullUrl(key) || (key.Shard == source.Id && row.Subject == $"Patient/{key.Id.Value}")))
            .Select(row => Meaning(source, row).Key!)
            .ToHashSet();

    /// <summary>Exactly the Observations inventoried on <paramref name="queried"/> whose stored reference names one of <paramref name="targets"/>.</summary>
    public List<ReferenceRow> Expected(ShardDescriptor queried, IReadOnlyCollection<ResourceKey> targets) =>
        [.. Observations[queried.Id].Rows.Where(r => Meaning(queried, r).Key is { } meant && targets.Contains(meant))];

    /// <summary>The inventoried Patient at <paramref name="key"/>.</summary>
    public ReferenceRow PatientRow(ResourceKey key) => Patients[key.Shard].Rows.Single(r => r.Id == key.Id.Value);
}
