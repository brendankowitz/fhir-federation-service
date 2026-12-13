using System.Collections.Immutable;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One base composition a generated reference list can have on the source it is sent to: how many arms name the source's
/// own Patients, and how the rest are partitioned among distinct other owners. <c>own,F1,F1</c> is one own Patient and two of
/// one other owner's; <c>F1,F2,F3</c> is one each of three other owners'.
/// </summary>
/// <remarks>
/// A backend may treat lists of different compositions differently, so certifying lists of up to
/// <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> arms means verifying every composition a source can be served,
/// not one list per length.
/// </remarks>
internal sealed record ReferenceListPattern
{
    // The most choices one draw explores before giving up; an inventory has at most a few dozen referenced Patients.
    private const int SearchBudget = 100_000;

    private ReferenceListPattern(int own, ImmutableArray<int> foreign)
    {
        Own = own;
        Foreign = foreign;
    }

    /// <summary>Gets how many arms name the source's own Patients.</summary>
    public int Own { get; }

    /// <summary>Gets, for each distinct other owner the list names, how many of its Patients; largest first.</summary>
    public ImmutableArray<int> Foreign { get; }

    /// <summary>Gets the number of arms.</summary>
    public int Length => Own + Foreign.Sum();

    /// <summary>
    /// Every composition of one to <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> arms a source in a registry of
    /// <paramref name="owners"/> owners can be served: each needs at most <paramref name="owners"/> - 1 other owners.
    /// </summary>
    /// <param name="owners">The number of registered owners; at least two.</param>
    /// <returns>The compositions, shorter lists first, then those with more own arms first.</returns>
    public static IReadOnlyList<ReferenceListPattern> Servable(int owners)
    {
        var patterns = new List<ReferenceListPattern>();
        for (int length = 1; length <= ReferencePathTerms.MaxReferenceAlternatives; length++)
        {
            for (int own = length; own >= 0; own--)
            {
                foreach (ImmutableArray<int> foreign in Partitions(length - own, length - own))
                {
                    if (foreign.Length <= owners - 1)
                    {
                        patterns.Add(new ReferenceListPattern(own, foreign));
                    }
                }
            }
        }

        return patterns;
    }

    /// <summary>
    /// Draws one list of this composition from the Patients a source stores references to, or returns <see langword="null"/>
    /// when they cannot supply it. Every arm is a referenced Patient whose id the source also references under another
    /// owner's base, and no two arms share an id, so each arm has a row of its own and an excluded row naming the same id
    /// under another base: a backend that ignores the base, or drops an arm, returns another set.
    /// </summary>
    /// <param name="own">The source's own referenced keys, in canonical order.</param>
    /// <param name="foreign">Other owners' referenced keys, in canonical order.</param>
    public ResourceKey[]? Draw(IReadOnlyList<ResourceKey> own, IReadOnlyList<ResourceKey> foreign)
    {
        // Ids referenced under at least two owners' bases: only their keys have an excluded same-id row to tell apart.
        HashSet<string> twinned =
        [
            .. own.Concat(foreign).GroupBy(key => key.Id.Value, StringComparer.Ordinal)
                .Where(id => id.Select(key => key.Shard).Distinct().Skip(1).Any())
                .Select(id => id.Key),
        ];
        ResourceKey[] ownCandidates = [.. own.Where(key => twinned.Contains(key.Id.Value))];
        IGrouping<ShardId, ResourceKey>[] owners =
        [
            .. foreign.Where(key => twinned.Contains(key.Id.Value)).GroupBy(key => key.Shard).OrderByDescending(owner => owner.Count()),
        ];

        var chosen = new List<ResourceKey>(Length);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var usedOwners = new HashSet<ShardId>();
        int budget = SearchBudget;
        return ChooseOwn(0, 0) ? [.. chosen] : null;

        // Own arms first, from start onwards, then the foreign parts; every arm takes an id no other arm has.
        bool ChooseOwn(int start, int taken)
        {
            if (taken == Own)
            {
                return ChoosePart(0);
            }

            for (int i = start; i < ownCandidates.Length && --budget > 0; i++)
            {
                if (Take(ownCandidates[i]) && (ChooseOwn(i + 1, taken + 1) || Untake()))
                {
                    return true;
                }
            }

            return false;
        }

        bool ChoosePart(int part)
        {
            if (part == Foreign.Length)
            {
                return true;
            }

            foreach (IGrouping<ShardId, ResourceKey> owner in owners)
            {
                if (--budget <= 0)
                {
                    return false;
                }

                if (usedOwners.Add(owner.Key))
                {
                    if (ChooseFrom([.. owner], 0, 0, part))
                    {
                        return true;
                    }

                    usedOwners.Remove(owner.Key);
                }
            }

            return false;
        }

        bool ChooseFrom(ResourceKey[] keys, int start, int taken, int part)
        {
            if (taken == Foreign[part])
            {
                return ChoosePart(part + 1);
            }

            for (int i = start; i < keys.Length && --budget > 0; i++)
            {
                if (Take(keys[i]) && (ChooseFrom(keys, i + 1, taken + 1, part) || Untake()))
                {
                    return true;
                }
            }

            return false;
        }

        bool Take(ResourceKey key)
        {
            if (!ids.Add(key.Id.Value))
            {
                return false;
            }

            chosen.Add(key);
            return true;
        }

        // Undoes the last Take; false, so a failed branch reads as one expression.
        bool Untake()
        {
            ids.Remove(chosen[^1].Id.Value);
            chosen.RemoveAt(chosen.Count - 1);
            return false;
        }
    }

    /// <summary>Returns the fixed label of the composition, such as <c>own,F1,F1</c>; never a value.</summary>
    public override string ToString() =>
        string.Join(',', Enumerable.Repeat("own", Own).Concat(Foreign.SelectMany((count, index) => Enumerable.Repeat($"F{index + 1}", count))));

    /// <summary>Gets whether <paramref name="other"/> is the same composition.</summary>
    public bool Equals(ReferenceListPattern? other) => other is not null && Own == other.Own && Foreign.SequenceEqual(other.Foreign);

    /// <inheritdoc/>
    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);

    // The partitions of total into parts of at most largest, each listed largest first.
    private static IEnumerable<ImmutableArray<int>> Partitions(int total, int largest)
    {
        if (total == 0)
        {
            yield return [];
            yield break;
        }

        for (int first = Math.Min(total, largest); first >= 1; first--)
        {
            foreach (ImmutableArray<int> rest in Partitions(total - first, first))
            {
                yield return [first, .. rest];
            }
        }
    }
}
