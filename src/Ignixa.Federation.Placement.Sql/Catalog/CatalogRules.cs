using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Placement.Sql.Catalog;

/// <summary>
/// The pure rules of the SQL placement catalog: which stored rows it trusts, which rows a read must check for
/// pending membership, and what a reservation or transition decides from its locked read before anything is written.
/// </summary>
/// <remarks>
/// Every refusal of stored data is a payload-free <see cref="PlacementUnavailableException"/>: no stored value, keyed id or
/// parse message reaches the caller.
/// </remarks>
internal static class CatalogRules
{
    /// <summary>Trusts a stored assignment only when its keyed id re-derives from its stored key under <paramref name="keys"/>.</summary>
    /// <param name="keys">The catalog's protector.</param>
    /// <param name="row">The row as read.</param>
    /// <returns>The assignment.</returns>
    /// <exception cref="PlacementUnavailableException">The row is not canonical, or its keyed id is another key's.</exception>
    internal static Assignment TrustAssignment(IPlacementKeyProtector keys, StoredAssignment row)
    {
        try
        {
            PlacementKey key = PlacementKey.Parse(Convert.ToHexStringLower(row.PlacementKey));
            RequireKeyed(keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(key)), row.PlacementKeyId);
            return new Assignment(key, ShardAlias.Parse(row.ShardAlias), row.PlacementEpoch, row.Version);
        }
        catch (ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// Trusts a stored identity row only when its keyed id re-derives from its stored name, its joined assignment is its
    /// own stored key's, its state is defined, and the row is outside the reserved root or a canonical Reserved sentinel.
    /// </summary>
    /// <param name="keys">The catalog's protector.</param>
    /// <param name="row">The row as read.</param>
    /// <returns>The row, with its key taken from its own key's assignment.</returns>
    /// <exception cref="PlacementUnavailableException">Any of those checks fails.</exception>
    internal static CatalogIdentity TrustIdentity(IPlacementKeyProtector keys, StoredIdentity row)
    {
        if (row.KeyAssignment is null || !row.KeyAssignment.PlacementKeyId.AsSpan().SequenceEqual(row.PlacementKeyId))
        {
            throw new PlacementUnavailableException();
        }

        Assignment assignment = TrustAssignment(keys, row.KeyAssignment);
        try
        {
            QualifiedIdentity identity = new(ShardAlias.Parse(row.ShardAlias), ResourceType.Parse(row.ResourceType), ResourceId.Parse(row.ResourceId));
            PlacementLockKey keyed = keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity));
            RequireKeyed(keyed, row.IdentityKeyId);

            // IdentityRecord refuses an undefined state and any reserved-root row but a canonical Reserved sentinel.
            IdentityRecord record = new(
                identity,
                assignment.PlacementKey,
                row.PlacementEpoch,
                (IdentityState)row.State,
                ReservationOwner.Parse(Convert.ToHexStringLower(row.ReservationOwner)));
            CatalogPair? pair = row.Pair is null
                ? null
                : new CatalogPair(Convert.ToHexStringLower(row.Pair.SentinelKeyId), ReservationOwner.Parse(Convert.ToHexStringLower(row.Pair.ExpectedOwner)));
            return new CatalogIdentity(keyed.Keyed, record, assignment, pair);
        }
        catch (ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// Names every key a read decides on for the pending-membership barrier, whether or not the unit's locks cover it:
    /// each input key, present or not (a miss is a decision too, and an unsealed attempt may have written the row the read
    /// did not find), each assignment read, each identity row read, and each identity row's own stored key.
    /// </summary>
    /// <param name="inputs">The keys the read was asked about: placement keys and exact identities, as lock Keyed values.</param>
    /// <param name="assignments">The assignment rows read.</param>
    /// <param name="identities">The identity rows read.</param>
    /// <returns>Each key once.</returns>
    internal static IReadOnlyList<BarrierKey> BarrierKeys(
        IEnumerable<BarrierKey> inputs, IEnumerable<StoredAssignment> assignments, IEnumerable<StoredIdentity> identities)
    {
        IEnumerable<BarrierKey> placements = assignments.Select(a => a.PlacementKeyId)
            .Concat(identities.Select(i => i.PlacementKeyId))
            .Concat(identities.Where(i => i.KeyAssignment is not null).Select(i => i.KeyAssignment!.PlacementKeyId))
            .Select(id => new BarrierKey(PlacementLockClass.Placement, Convert.ToHexStringLower(id)));
        IEnumerable<BarrierKey> rows = identities.Select(i => new BarrierKey(PlacementLockClass.Identity, Convert.ToHexStringLower(i.IdentityKeyId)));
        return [.. inputs.Concat(placements).Concat(rows).Distinct()];
    }

    /// <summary>Whether <paramref name="to"/> may follow <paramref name="from"/>.</summary>
    /// <param name="from">The current state.</param>
    /// <param name="to">The proposed state.</param>
    /// <returns>True for Reserved→Committed, Committed→Retired, Committed→Quarantined, Quarantined→Committed and Quarantined→Retired.</returns>
    internal static bool IsLegalSuccessor(IdentityState from, IdentityState to) => (from, to) switch
    {
        (IdentityState.Reserved, IdentityState.Committed) => true,
        (IdentityState.Committed, IdentityState.Retired or IdentityState.Quarantined) => true,
        (IdentityState.Quarantined, IdentityState.Committed or IdentityState.Retired) => true,
        _ => false,
    };

    /// <summary>
    /// The identity-chain transition a legal step records: either exit from quarantine is
    /// <see cref="EvidenceTransitions.QuarantineCleared"/>. The spec requires that record to carry operator attribution,
    /// an audited attestation reference and facts naming the resulting state before catalog commits are enabled; none of
    /// them is recorded today, since the operator procedure that supplies them does not exist yet.
    /// </summary>
    /// <param name="from">The current state.</param>
    /// <param name="to">The next state.</param>
    /// <returns>The transition name.</returns>
    /// <exception cref="ArgumentException">The step is not legal.</exception>
    internal static string TransitionName(IdentityState from, IdentityState to)
    {
        if (!IsLegalSuccessor(from, to))
        {
            throw new ArgumentException("The state does not follow the current state.", nameof(to));
        }

        return (from, to) switch
        {
            (IdentityState.Quarantined, IdentityState.Committed or IdentityState.Retired) => EvidenceTransitions.QuarantineCleared,
            (_, IdentityState.Committed) => EvidenceTransitions.Committed,
            (_, IdentityState.Retired) => EvidenceTransitions.Retired,
            _ => EvidenceTransitions.Quarantined,
        };
    }

    /// <summary>Decides a reservation from its locked read, before anything is written.</summary>
    /// <param name="target">The create target.</param>
    /// <param name="keyAssignment">The input key's assignment, or null when it has none.</param>
    /// <param name="targetRow">The row held at <paramref name="target"/>, with its create pair, or null.</param>
    /// <param name="sentinelRow">The row held at the target's sentinel, or null.</param>
    /// <param name="sentinelKeyId">The keyed id of the target's sentinel.</param>
    /// <param name="owner">The reserving admission.</param>
    /// <param name="pinnedEpoch">The placement epoch the create's claim pinned.</param>
    /// <param name="registry">The pinned registry.</param>
    /// <returns>The epoch both new rows take: the key's assignment's.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// No key assignment; an unregistered shard; a target row that disagrees with its own key's assignment; a half pair;
    /// a quarantined target row; or, after those, a key assignment whose epoch is not <paramref name="pinnedEpoch"/>. Each
    /// takes precedence over every conflict.
    /// </exception>
    /// <exception cref="PlacementConflictException">
    /// <see cref="PlacementRejectReason.ShardMismatch"/> when the key is assigned to another shard; otherwise
    /// <see cref="PlacementRejectReason.Retired"/> or <see cref="PlacementRejectReason.Occupied"/> when a row is held at the target.
    /// </exception>
    internal static long DecideReserve(
        QualifiedIdentity target,
        Assignment? keyAssignment,
        CatalogIdentity? targetRow,
        CatalogIdentity? sentinelRow,
        string sentinelKeyId,
        ReservationOwner owner,
        long pinnedEpoch,
        ShardRegistry registry)
    {
        if (keyAssignment is null || !registry.TryGetByAlias(target.ShardAlias, out _) || !registry.TryGetByAlias(keyAssignment.ShardAlias, out _))
        {
            throw new PlacementUnavailableException();
        }

        if (targetRow is not null)
        {
            RequireConsistent(targetRow, registry);
        }

        if (sentinelRow is not null)
        {
            // A sentinel completes a pair only with a target row carrying its key, owner and epoch, and the pair row
            // binding the two under that owner.
            IdentityRecord? t = targetRow?.Record;
            IdentityRecord s = sentinelRow.Record;
            if (t is null
                || s.State != IdentityState.Reserved
                || s.PlacementKey != t.PlacementKey
                || s.ReservationOwner != t.ReservationOwner
                || s.PlacementEpoch != t.PlacementEpoch
                || targetRow!.Pair != new CatalogPair(sentinelKeyId, t.ReservationOwner))
            {
                throw new PlacementUnavailableException();
            }
        }
        else if (targetRow is not null && targetRow.Record.ReservationOwner == owner)
        {
            // This admission's own target without its sentinel: a half pair, never repaired.
            throw new PlacementUnavailableException();
        }

        if (targetRow?.Record.State == IdentityState.Quarantined)
        {
            throw new PlacementUnavailableException();
        }

        // The key was reassigned since the claim pinned it: a stale admission, never a reservation under the new epoch. Ahead
        // of ShardMismatch, so a key that moved shards does not answer a stale admission with a 409.
        if (keyAssignment.PlacementEpoch != pinnedEpoch)
        {
            throw new PlacementUnavailableException();
        }

        if (keyAssignment.ShardAlias != target.ShardAlias)
        {
            throw new PlacementConflictException(PlacementRejectReason.ShardMismatch);
        }

        if (targetRow is not null)
        {
            throw new PlacementConflictException(
                targetRow.Record.State == IdentityState.Retired ? PlacementRejectReason.Retired : PlacementRejectReason.Occupied);
        }

        return keyAssignment.PlacementEpoch;
    }

    /// <summary>Decides a transition from its locked read, before anything is written.</summary>
    /// <param name="expected">The full row the caller read.</param>
    /// <param name="current">The row held now, or null.</param>
    /// <param name="headSequence">The sequence of the row's identity-chain head, or null when it has none.</param>
    /// <param name="registry">The pinned registry.</param>
    /// <returns>The head sequence the transition's record follows.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// No row or no chain head; a row that disagrees with its own key's assignment or names an unregistered shard; or a
    /// row that has become quarantined.
    /// </exception>
    /// <exception cref="PlacementConflictException">
    /// The row differs from <paramref name="expected"/>: <see cref="PlacementRejectReason.Retired"/> when it is retired,
    /// otherwise <see cref="PlacementRejectReason.Occupied"/>.
    /// </exception>
    internal static long DecideTransition(IdentityRecord expected, CatalogIdentity? current, long? headSequence, ShardRegistry registry)
    {
        if (current is null || headSequence is not long head)
        {
            throw new PlacementUnavailableException();
        }

        RequireConsistent(current, registry);
        if (current.Record != expected)
        {
            throw current.Record.State switch
            {
                IdentityState.Quarantined => new PlacementUnavailableException(),
                IdentityState.Retired => new PlacementConflictException(PlacementRejectReason.Retired),
                _ => new PlacementConflictException(PlacementRejectReason.Occupied),
            };
        }

        return head;
    }

    // A row agrees with its own stored key's assignment: the same registered shard and the same epoch.
    internal static void RequireConsistent(CatalogIdentity row, ShardRegistry registry)
    {
        Assignment assignment = row.KeyAssignment;
        if (assignment.ShardAlias != row.Record.Identity.ShardAlias
            || assignment.PlacementEpoch != row.Record.PlacementEpoch
            || !registry.TryGetByAlias(assignment.ShardAlias, out _))
        {
            throw new PlacementUnavailableException();
        }
    }

    private static void RequireKeyed(PlacementLockKey derived, byte[] stored)
    {
        if (!string.Equals(derived.Keyed, Convert.ToHexStringLower(stored), StringComparison.Ordinal))
        {
            throw new PlacementUnavailableException();
        }
    }
}
