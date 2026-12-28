using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The coverage rule of a unit's placement geneses (#164, Addendum 13 Part 1): the placement members a unit commits must be
/// exactly the ones its creates derive, so a rebuild restores nothing the claims do not account for and misses nothing
/// they reserved.
/// </summary>
internal static class PlacementCoverage
{
    /// <summary>
    /// Matches a unit's placement geneses against the pairs its claims derive (<see cref="CreateEvidence.PairsOfClaim"/>).
    /// </summary>
    /// <remarks>
    /// Each pair derives its target's and its sentinel's <c>Reserved</c> change (<see cref="CreateEvidence.Reserved"/>).
    /// An <c>Assigned</c> genesis is accounted for only by a key some pair places by: every pair under that key must be on
    /// one shard and at placement epoch 1, since a create that pins a later epoch placed under an assignment that already
    /// existed, and the genesis must be that key's fresh assignment to that shard (<see cref="CreateEvidence.Assigned"/>).
    /// The geneses must then be exactly the derived changes, each once, in any order; any pair whose chain repeats
    /// another's fails.
    /// </remarks>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="pairs">The pairs the unit's claims derive.</param>
    /// <param name="geneses">The unit's placement geneses, in manifest order.</param>
    /// <returns>The assignments the unit created, in the order of their geneses; or <see langword="null"/> when the geneses do not match.</returns>
    public static IReadOnlyList<Assignment>? Match(IPlacementKeyProtector keys, IReadOnlyList<ReservedCreate> pairs, IReadOnlyList<GenesisChange> geneses)
    {
        var expected = new Dictionary<string, GenesisChange>(StringComparer.Ordinal);
        foreach (ReservedCreate pair in pairs)
        {
            (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(keys, pair);
            if (!expected.TryAdd(target.RecordKey, target) || !expected.TryAdd(sentinel.RecordKey, sentinel))
            {
                return null;
            }
        }

        // The keys the pairs place by, each under its assignment chain's record key.
        Dictionary<string, PlacementKey> placed = pairs
            .Select(pair => pair.Target.PlacementKey)
            .Distinct()
            .ToDictionary(key => keys.ProtectRecordKey(CreateEvidence.AssignmentChain(key)), StringComparer.Ordinal);

        var assignments = new List<Assignment>();
        foreach (GenesisChange genesis in geneses.Where(change => change.Transition == EvidenceTransitions.Assigned))
        {
            if (!placed.TryGetValue(genesis.RecordKey, out PlacementKey? key))
            {
                return null;
            }

            ReservedCreate[] under = [.. pairs.Where(pair => pair.Target.PlacementKey == key)];
            ShardAlias alias = under[0].Target.Identity.ShardAlias;
            if (under.Any(pair => pair.Target.Identity.ShardAlias != alias || pair.Target.PlacementEpoch != 1))
            {
                return null;
            }

            GenesisChange assigned = CreateEvidence.Assigned(keys, key, alias);
            if (!expected.TryAdd(assigned.RecordKey, assigned))
            {
                return null;
            }

            assignments.Add(new Assignment(key, alias, 1, 1));
        }

        return geneses.Count == expected.Count
            && geneses.Select(change => change.RecordKey).Distinct(StringComparer.Ordinal).Count() == geneses.Count
            && geneses.All(change => expected.TryGetValue(change.RecordKey, out GenesisChange? derived) && derived == change)
            ? assignments
            : null;
    }
}
