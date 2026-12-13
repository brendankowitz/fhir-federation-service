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
    /// when they cannot supply it: the first own keys, then for each foreign part, largest first, the first keys of a distinct
    /// other owner holding enough, choosing among owners with the most keys first.
    /// </summary>
    /// <param name="own">The source's own referenced keys, in canonical order.</param>
    /// <param name="foreign">Other owners' referenced keys, in canonical order.</param>
    public ResourceKey[]? Draw(IReadOnlyList<ResourceKey> own, IReadOnlyList<ResourceKey> foreign)
    {
        if (own.Count < Own)
        {
            return null;
        }

        List<IGrouping<ShardId, ResourceKey>> owners = [.. foreign.GroupBy(key => key.Shard).OrderByDescending(owner => owner.Count())];
        if (owners.Count < Foreign.Length)
        {
            return null;
        }

        var keys = new List<ResourceKey>(own.Take(Own));
        for (int part = 0; part < Foreign.Length; part++)
        {
            // Largest parts against owners with the most keys: if this pairing fails, no other assignment succeeds.
            if (owners[part].Count() < Foreign[part])
            {
                return null;
            }

            keys.AddRange(owners[part].Take(Foreign[part]));
        }

        return [.. keys];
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
