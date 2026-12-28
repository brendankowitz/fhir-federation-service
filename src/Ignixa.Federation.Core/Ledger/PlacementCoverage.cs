using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The coverage rule of a unit's placement geneses (#164, Addendum 13 Part 1): the placement members a unit commits must be
/// exactly the ones its creates derive, so a rebuild restores nothing the claims do not account for and misses nothing
/// they reserved. It is used by <see cref="ClaimEvidence"/>'s unit rebuild and, at freeze before any evidence append, by a
/// store's unit of work, so a unit can commit only what a rebuild restores.
/// </summary>
public static class PlacementCoverage
{
    /// <summary>
    /// Matches a unit's placement geneses against the pairs its claims derive (<see cref="CreateEvidence.PairsOfClaim"/>).
    /// </summary>
    /// <remarks>
    /// Each pair derives its target's and its sentinel's <c>Reserved</c> change (<see cref="CreateEvidence.Reserved"/>).
    /// Every pair under one placement key must pin one common shard and placement epoch, whether or not the unit created
    /// that key's assignment: the unit holds the one assignment's lock, and reserving under it checks its shard and
    /// returns its epoch (<c>CatalogRules.DecideReserve</c>), so no single assignment explains two. An <c>Assigned</c>
    /// genesis is accounted for only by a key some pair places by, whose common epoch must then be 1, since a create that
    /// pins a later epoch placed under an assignment that already existed; the genesis must be that key's fresh assignment
    /// to its common shard (<see cref="CreateEvidence.Assigned"/>). The geneses must then be exactly the derived changes,
    /// each once, in any order; any pair whose chain repeats another's fails.
    /// </remarks>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="pairs">The pairs the unit's claims derive.</param>
    /// <param name="geneses">The unit's placement geneses, in manifest order.</param>
    /// <returns>The assignments the unit created, in the order of their geneses; or <see langword="null"/> when the geneses do not match.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static IReadOnlyList<Assignment>? Match(IPlacementKeyProtector keys, IReadOnlyList<ReservedCreate> pairs, IReadOnlyList<GenesisChange> geneses)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(geneses);
        var expected = new Dictionary<string, GenesisChange>(StringComparer.Ordinal);
        foreach (ReservedCreate pair in pairs)
        {
            (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(keys, pair);
            if (!expected.TryAdd(target.RecordKey, target) || !expected.TryAdd(sentinel.RecordKey, sentinel))
            {
                return null;
            }
        }

        // The one shard and epoch the pairs under each key pin, by the key's assignment chain's record key.
        var placed = new Dictionary<string, (PlacementKey Key, ShardAlias Alias, long Epoch)>(StringComparer.Ordinal);
        foreach (IGrouping<PlacementKey, ReservedCreate> under in pairs.GroupBy(pair => pair.Target.PlacementKey))
        {
            IdentityRecord first = under.First().Target;
            if (under.Any(pair => pair.Target.Identity.ShardAlias != first.Identity.ShardAlias || pair.Target.PlacementEpoch != first.PlacementEpoch))
            {
                return null;
            }

            placed.Add(keys.ProtectRecordKey(CreateEvidence.AssignmentChain(under.Key)), (under.Key, first.Identity.ShardAlias, first.PlacementEpoch));
        }

        var assignments = new List<Assignment>();
        foreach (GenesisChange genesis in geneses.Where(change => change.Transition == EvidenceTransitions.Assigned))
        {
            if (!placed.TryGetValue(genesis.RecordKey, out (PlacementKey Key, ShardAlias Alias, long Epoch) common) || common.Epoch != 1)
            {
                return null;
            }

            (PlacementKey key, ShardAlias alias, _) = common;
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
