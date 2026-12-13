using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// What one source stores references to, by spelling class: what a list sent to it may take as arms and as excluded
/// controls.
/// </summary>
/// <param name="Source">The source owner.</param>
/// <param name="Relative">The source's own Patients stored as an exact unversioned relative reference.</param>
/// <param name="Absolute">Patients stored as an exact unversioned canonical absolute URL, the source's own and other owners'.</param>
/// <param name="Any">Patients stored in any spelling the classifier reads as naming them, versioned ones included.</param>
/// <remarks>
/// A served lookup for one of the source's own Patients emits its own absolute URL and must return both local spellings,
/// relative and own absolute; a lookup for another owner's Patient emits that owner's absolute URL and must return that
/// spelling. So an arm is a positive only where every spelling class its lookup must match is stored as a row of its own:
/// an own arm in both own spellings, a foreign arm in its absolute spelling. Every position of every list drawn from such
/// arms then carries a row of each class that position must match.
/// </remarks>
internal sealed record StoredSpellings(
    ShardId Source, IReadOnlySet<ResourceKey> Relative, IReadOnlySet<ResourceKey> Absolute, IReadOnlySet<ResourceKey> Any)
{
    /// <summary>Whether <paramref name="arm"/> has a stored row in every spelling class a lookup for it must match.</summary>
    public bool IsPositive(ResourceKey arm) =>
        arm.Shard == Source ? Relative.Contains(arm) && Absolute.Contains(arm) : Absolute.Contains(arm);

    /// <summary>Every positive, the source's own first, each group in canonical order: shard id, then id.</summary>
    public (ResourceKey[] Own, ResourceKey[] Foreign) Positives()
    {
        ResourceKey[] positives =
        [
            .. Relative.Concat(Absolute).Distinct().Where(IsPositive)
                .OrderBy(key => key.Shard.Value, StringComparer.Ordinal)
                .ThenBy(key => key.Id.Value, StringComparer.Ordinal),
        ];
        return ([.. positives.Where(key => key.Shard == Source)], [.. positives.Where(key => key.Shard != Source)]);
    }
}