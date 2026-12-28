using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// One effective change a provider made through a unit and registered with it: its chain position, transition, target
/// and the facts the provider derived. The unit matches the caller's drafts against these, never trusting a draft alone.
/// </summary>
/// <param name="Stream">The change's stream.</param>
/// <param name="RecordKey">The chain's keyed record key, 64 lowercase hex characters.</param>
/// <param name="Sequence">The position the change takes in its chain.</param>
/// <param name="Transition">The transition.</param>
/// <param name="Target">The pinned target.</param>
/// <param name="Facts">The facts the provider derived; copied by the record's owner, never changed.</param>
/// <param name="HeadLock">
/// The provider-derived <see cref="PlacementLockClass.EvidenceHead"/> lock over the change's chain frame. The unit must hold
/// it before the change is registered, so every manifest's affected keys include the head of every chain it writes.
/// </param>
/// <param name="Payload">
/// The sealed claim facts the provider registered for a ledger <see cref="EvidenceTransitions.ClaimFacts"/> change, null
/// for every other change. The draft's payload must equal it byte for byte: key version and ciphertext, never decrypted.
/// </param>
internal sealed record UnitChange(
    EvidenceStream Stream,
    string RecordKey,
    long Sequence,
    string Transition,
    Target Target,
    IReadOnlyDictionary<string, string> Facts,
    PlacementLockKey HeadLock,
    ProtectedPayload? Payload = null);

/// <summary>How one record moves its chain head: from <see cref="PreviousSequence"/>, or from nothing at genesis (0).</summary>
/// <param name="PreviousSequence">The head's sequence the compare-and-set expects; 0 means insert the genesis head.</param>
internal sealed record HeadStep(long PreviousSequence)
{
    /// <summary>Gets the step that inserts a new chain's head at sequence 1.</summary>
    public static HeadStep Genesis { get; } = new(0);

    /// <summary>Gets the step that advances a head from <paramref name="previousSequence"/>.</summary>
    public static HeadStep Advance(long previousSequence) => new(previousSequence);

    /// <summary>Gets a value indicating whether this step inserts the genesis head.</summary>
    public bool IsGenesis => PreviousSequence == 0;
}

/// <summary>The unit's pure commit rules, kept apart from SQL so they are tested on their own.</summary>
internal static class UnitChanges
{
    /// <summary>
    /// Checks, at freeze and before any append, that the unit's placement geneses (its <see cref="EvidenceStream.Placement"/>
    /// changes at sequence 1) are exactly the ones the pairs its winning claims owe derive, by the rule a rebuild applies
    /// (<see cref="PlacementCoverage.Match"/>). A standalone <c>Assigned</c>, an <c>Assigned</c> for a key no owed pair
    /// places by or at an epoch other than 1, and creates under one key that disagree on its shard or epoch, all fail.
    /// A genesis carrying any provider fact fails too: a rebuild accepts no fact on it but the unit binding, which binding
    /// the drafts adds. Placement changes after sequence 1 are not geneses and are left to the catalog commit refusal.
    /// </summary>
    /// <remarks>
    /// Each call derives record keys with <paramref name="keys"/>: two per owed pair, one per placement key the pairs
    /// place by, and one per <c>Assigned</c> genesis whose key some pair places by at epoch 1. None for a unit that owes no
    /// pair.
    /// </remarks>
    /// <param name="keys">The unit's key protector.</param>
    /// <param name="owed">The pairs the unit's winning claims owe (<see cref="CreateEvidence.PairsOf"/>).</param>
    /// <param name="changes">Every change the unit registered; only the placement geneses are compared.</param>
    /// <returns><see langword="true"/> when the geneses match the owed pairs.</returns>
    public static bool PlacementCovered(IPlacementKeyProtector keys, IReadOnlyList<ReservedCreate> owed, IReadOnlyList<UnitChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        UnitChange[] placementGeneses = [.. changes.Where(change => change.Stream == EvidenceStream.Placement && change.Sequence == 1)];

        // A rebuild accepts a placement genesis with no fact but the unit binding, which binding the drafts adds; so a
        // genesis registered with any provider fact is refused here, as RebuildUnit.PlacementGenesis would refuse it.
        if (placementGeneses.Any(change => change.Facts.Count != 0))
        {
            return false;
        }

        GenesisChange[] geneses = [.. placementGeneses.Select(change => new GenesisChange(change.RecordKey, change.Transition, change.Target))];
        return PlacementCoverage.Match(keys, owed, geneses) is not null;
    }

    /// <summary>The fact every record of a unit carries: the unit binding (<see cref="EvidenceManifest.ComputeUnitBinding"/>).</summary>
    internal const string UnitBindingFact = EvidenceRecord.UnitBindingFact;

    /// <summary>
    /// The fact a ledger <see cref="EvidenceTransitions.Claimed"/> record carries: the SHA-256 (lowercase hex) of the
    /// canonical payload of the claim's <see cref="EvidenceTransitions.ClaimFacts"/> record.
    /// </summary>
    internal const string ClaimFactsHashFact = ClaimedFactNames.ClaimFactsHash;

    /// <summary>
    /// Checks, before the first append, that the bound drafts pair every ledger <see cref="EvidenceTransitions.ClaimFacts"/>
    /// record with the <see cref="EvidenceTransitions.Claimed"/> record that follows it, the k-th with the k-th, and that
    /// each <c>Claimed</c>'s <see cref="ClaimFactsHashFact"/> is its <c>ClaimFacts</c> payload's hash, no two naming the same
    /// hash (a rebuild indexes each claim by it and refuses a repeat; the hash is of the protector's output, which nothing
    /// else keeps distinct). A unit with neither passes. The facts come from the provider, so a disagreement is the unit's fault, not the caller's.
    /// </summary>
    public static bool ClaimFactsAgree(IReadOnlyList<EvidenceDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        var pending = new Queue<string>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (EvidenceDraft draft in drafts)
        {
            if (draft.Stream != EvidenceStream.Ledger)
            {
                continue;
            }

            if (draft.Transition == EvidenceTransitions.ClaimFacts)
            {
                if (draft.Payload is null)
                {
                    return false;
                }

                pending.Enqueue(draft.Payload.ComputePayloadHash());
            }
            else if (draft.Transition == EvidenceTransitions.Claimed)
            {
                if (!pending.TryDequeue(out string? expected)
                    || !draft.Facts.TryGetValue(ClaimFactsHashFact, out string? hash)
                    || !string.Equals(expected, hash, StringComparison.Ordinal)
                    || !named.Add(hash))
                {
                    return false;
                }
            }
        }

        return pending.Count == 0;
    }

    /// <summary>
    /// The per-kind rule (A3.3c-2c-2), in the slot of the catalog commit refusal it replaces (Addendum 9 R2), so the unit
    /// commits only what <see cref="ClaimEvidence.RebuildUnit"/> restores. It applies to a unit with a
    /// <see cref="EvidenceStream.Placement"/> draft or a registered effective change; a ledger-only unit passes. Such a
    /// unit passes only when every placement draft is a genesis (sequence 1) <see cref="EvidenceTransitions.Assigned"/> or
    /// <see cref="EvidenceTransitions.Reserved"/>; every ledger draft is a genesis
    /// <see cref="EvidenceTransitions.ClaimFacts"/> or <see cref="EvidenceTransitions.Claimed"/>, none of census interaction
    /// kind (<see cref="AdministeredClaims.CensusKind"/>); and the effective changes and the placement drafts match one to
    /// one by record key, both ways (a keyless effective change matches nothing).
    /// </summary>
    /// <param name="bound">The unit's bound drafts.</param>
    /// <param name="effectiveChanges">
    /// The record key each registered effective change named, one entry per key, or <see langword="null"/> for a change
    /// registered with none.
    /// </param>
    /// <returns><see langword="true"/> when the unit may commit.</returns>
    public static bool CatalogCommitAllowed(IReadOnlyList<EvidenceDraft> bound, IReadOnlyList<string?> effectiveChanges)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(effectiveChanges);
        if (effectiveChanges.Count == 0 && !bound.Any(draft => draft.Stream == EvidenceStream.Placement))
        {
            return true;
        }

        var unmatched = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string? key in effectiveChanges)
        {
            if (key is null)
            {
                return false;
            }

            unmatched[key] = unmatched.GetValueOrDefault(key) + 1;
        }

        foreach (EvidenceDraft draft in bound)
        {
            if (draft.Sequence != 1)
            {
                return false;
            }

            if (draft.Stream == EvidenceStream.Placement)
            {
                if (draft.Transition is not (EvidenceTransitions.Assigned or EvidenceTransitions.Reserved)
                    || !unmatched.TryGetValue(draft.RecordKey, out int count))
                {
                    return false;
                }

                if (count == 1)
                {
                    unmatched.Remove(draft.RecordKey);
                }
                else
                {
                    unmatched[draft.RecordKey] = count - 1;
                }
            }
            else if (draft.Stream != EvidenceStream.Ledger
                || draft.Transition is not (EvidenceTransitions.ClaimFacts or EvidenceTransitions.Claimed)
                || (draft.Facts.TryGetValue(ClaimedFactNames.InteractionKind, out string? kind)
                    && string.Equals(kind, AdministeredClaims.CensusKind, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return unmatched.Count == 0;
    }

    /// <summary>
    /// Matches <paramref name="drafts"/> one to one, in order, to <paramref name="changes"/> and returns them with their
    /// derived facts: the provider's facts and the unit binding. A supplied fact must be one of those and equal to it;
    /// an omitted one is filled. The unit binding is computed from the drafts' logical positions. A draft's payload must
    /// equal its change's byte for byte, and the bound draft carries it.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The lists differ in length, a draft's stream, key, sequence, transition, target, activation or payload differs
    /// from its change, a supplied fact is unknown or conflicts, or there are more than
    /// <see cref="EvidenceManifest.MaxMembers"/> (8,192) changes, the most one manifest holds.
    /// </exception>
    public static EvidenceDraft[] Bind(IReadOnlyList<UnitChange> changes, IReadOnlyList<EvidenceDraft> drafts, Guid activationId)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(drafts);
        if (changes.Count == 0 || changes.Count != drafts.Count)
        {
            throw new ArgumentException("Expected exactly one draft for each effective change.", nameof(drafts));
        }

        string binding = EvidenceManifest.ComputeUnitBinding(drafts);
        var bound = new EvidenceDraft[drafts.Count];
        for (int i = 0; i < drafts.Count; i++)
        {
            UnitChange change = changes[i];
            EvidenceDraft draft = drafts[i] ?? throw new ArgumentException("A draft must not be null.", nameof(drafts));
            if (draft.Stream != change.Stream || draft.RecordKey != change.RecordKey || draft.Sequence != change.Sequence
                || draft.Transition != change.Transition || draft.Target != change.Target || draft.ActivationId != activationId
                || !Equals(draft.Payload, change.Payload))
            {
                throw new ArgumentException("A draft does not match its effective change.", nameof(drafts));
            }

            var facts = new Dictionary<string, string>(change.Facts, StringComparer.Ordinal) { [UnitBindingFact] = binding };
            foreach (KeyValuePair<string, string> supplied in draft.Facts)
            {
                if (!facts.TryGetValue(supplied.Key, out string? derived) || !string.Equals(derived, supplied.Value, StringComparison.Ordinal))
                {
                    throw new ArgumentException("A supplied fact is unknown or conflicts with the derived value.", nameof(drafts));
                }
            }

            // The payload is the change's, equal byte for byte to the draft's; GatePayload refuses one on any other record.
            bound[i] = new EvidenceDraft(
                draft.Stream, draft.RecordKey, draft.Transition, draft.Target, draft.ActivationId, draft.Sequence, draft.Utc, facts, change.Payload);
        }

        return bound;
    }

    /// <summary>
    /// Plans one head step per record, in order: genesis for a chain with no head whose record is at 1, otherwise an
    /// advance from the previous position, the stored head's or the earlier record's in this unit.
    /// </summary>
    /// <param name="drafts">The bound drafts, in dependency order.</param>
    /// <param name="heads">The stored head sequence of each chain that has one, read under the unit's locks.</param>
    /// <exception cref="ArgumentException">A record's sequence does not directly follow its chain's head.</exception>
    public static HeadStep[] PlanHeads(IReadOnlyList<EvidenceDraft> drafts, IReadOnlyDictionary<(EvidenceStream Stream, string RecordKey), long> heads)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        ArgumentNullException.ThrowIfNull(heads);
        var current = new Dictionary<(EvidenceStream, string), long>(heads);
        var steps = new HeadStep[drafts.Count];
        for (int i = 0; i < drafts.Count; i++)
        {
            (EvidenceStream, string) chain = (drafts[i].Stream, drafts[i].RecordKey);
            long previous = current.TryGetValue(chain, out long head) ? head : 0;
            if (drafts[i].Sequence != previous + 1)
            {
                throw new ArgumentException("A record does not directly follow its chain's head.", nameof(drafts));
            }

            steps[i] = previous == 0 ? HeadStep.Genesis : HeadStep.Advance(previous);
            current[chain] = drafts[i].Sequence;
        }

        return steps;
    }
}