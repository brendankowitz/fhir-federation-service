using System.Collections.Frozen;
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
    private readonly Dictionary<string, IReadOnlySet<ResourceKey>> _unrelated = new(StringComparer.Ordinal);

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

    /// <summary>
    /// What <paramref name="source"/> stores references to, by spelling class (<see cref="StoredSpellings"/>): only an exact
    /// unversioned relative reference or canonical absolute URL counts as that spelling; a versioned or otherwise equivalent
    /// spelling names the Patient but is no positive.
    /// </summary>
    public StoredSpellings Spellings(ShardDescriptor source)
    {
        var relative = new HashSet<ResourceKey>();
        var absolute = new HashSet<ResourceKey>();
        foreach (ReferenceRow row in Observations[source.Id].Rows)
        {
            if (Meaning(source, row) is not { Ambiguous: false, Key: { } key })
            {
                continue;
            }

            if (row.Subject == registry.FullUrl(key))
            {
                absolute.Add(key);
            }
            else if (key.Shard == source.Id && row.Subject == $"Patient/{key.Id.Value}")
            {
                relative.Add(key);
            }
        }

        return new StoredSpellings(source.Id, relative, absolute);
    }
    /// <summary>Exactly the Observations inventoried on <paramref name="queried"/> whose stored reference names one of <paramref name="targets"/>.</summary>
    public List<ReferenceRow> Expected(ShardDescriptor queried, IReadOnlyCollection<ResourceKey> targets) =>
        [.. Observations[queried.Id].Rows.Where(r => Meaning(queried, r).Key is { } meant && targets.Contains(meant))];

    /// <summary>Gets how many names this run has classified and kept.</summary>
    internal int ClassifiedNames => _unrelated.Count;

    /// <summary>The inventoried Patient at <paramref name="key"/>.</summary>
    public ReferenceRow PatientRow(ResourceKey key) => Patients[key.Shard].Rows.Single(r => r.Id == key.Id.Value);

    /// <summary>
    /// The keys of every inventoried Patient, on every owner, that a search for <paramref name="name"/> must leave out: each
    /// clearly unrelated to it (<see cref="ReferenceRow.ClearlyUnrelatedTo(string)"/>). Empty when the inventory holds none, so a
    /// correct search for that name could return every Patient and prove nothing about its filter. Each name is classified once
    /// per run, the Patient inventories being complete by then. The token is observed first, before the cache, and before every
    /// row; a name past <see cref="ReferenceRow.MaxNameLength"/> discriminates nothing, so it gets the one empty answer without
    /// being hashed or kept.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; nothing is kept.</exception>
    public IReadOnlySet<ResourceKey> Unrelated(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (name.Length > ReferenceRow.MaxNameLength)
        {
            return FrozenSet<ResourceKey>.Empty;
        }

        if (_unrelated.TryGetValue(name, out IReadOnlySet<ResourceKey>? known))
        {
            return known;
        }

        var keys = new HashSet<ResourceKey>();
        foreach (ReferenceRow row in Patients.Values.SelectMany(inventory => inventory.Rows))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.ClearlyUnrelatedTo(name))
            {
                keys.Add(row.Entry.Key);
            }
        }

        _unrelated[name] = keys;
        return keys;
    }
}
