using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The freeze-time binding of the census interaction kind to its ledger terminal, <see cref="EvidenceTransitions.Administered"/>
/// (#169, Astra Addendum 12), in both directions, before any evidence is appended.
/// </summary>
/// <remarks>
/// A census claim is administered, never dispatched. The kind is the one a ledger <see cref="EvidenceTransitions.Claimed"/>
/// record carries (<see cref="ClaimedFactNames.InteractionKind"/>), so the check reads only the unit's bound drafts:
/// the facts it reads are the ones sealed into the evidence, and a rebuild can apply the same function to the records
/// it verified. <see cref="EvidenceDraft"/> places an Administered at sequence 2 only and binding puts it directly after
/// its chain's record at sequence 1, but neither checks that record's transition: decode accepts a Dispatched at 1
/// followed by an Administered at 2. This check supplies the predecessor: an Administered must follow its chain's census
/// Claimed in the same unit, which at sequence 2 is the record directly before it. The unit rebuild reads records other
/// units wrote, so it cannot rely on this check: <see cref="ClaimEvidence.RebuildUnit"/> refuses every Administered member
/// and every census claim, and accepts no ledger record past genesis, so it never accepts an Administered whatever its
/// predecessor, nor any record after one, until census rebuilds (Part 2).
/// </remarks>
public static class AdministeredClaims
{
    /// <summary>
    /// The interaction kind of a census onboarding claim: a bounded, deterministic system ledger chunk that registers
    /// existing identities. Stored text, matched ordinally. No dispatch interaction exists for it, so
    /// <see cref="LedgerIntent"/> refuses it.
    /// </summary>
    public const string CensusKind = "census";

    /// <summary>
    /// Returns whether the unit's ledger drafts bind census to Administered both ways. Census to Administered: every
    /// in-unit census Claimed is followed, on its own chain, by exactly one Administered and nothing else. Administered
    /// to census: every Administered follows an in-unit census Claimed on its chain. A Claimed whose interaction kind is
    /// missing or empty cannot be classified and fails the unit. Placement drafts are not claims; a unit with no census
    /// claim and no Administered agrees.
    /// </summary>
    /// <param name="drafts">The unit's bound drafts, in manifest order.</param>
    /// <returns><see langword="true"/> when they agree; <see langword="false"/> otherwise, and the unit must abort.</returns>
    public static bool AgreeAtFreeze(IReadOnlyList<EvidenceDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);

        // Census chains claimed so far: false while owed its Administered, true once administered.
        var census = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (EvidenceDraft draft in drafts)
        {
            if (draft.Stream != EvidenceStream.Ledger)
            {
                continue;
            }

            if (census.TryGetValue(draft.RecordKey, out bool administered))
            {
                // A census chain takes its one Administered and nothing more: no second terminal, no dispatch.
                if (administered || draft.Transition != EvidenceTransitions.Administered)
                {
                    return false;
                }

                census[draft.RecordKey] = true;
            }
            else if (draft.Transition == EvidenceTransitions.Administered)
            {
                return false;
            }
            else if (draft.Transition == EvidenceTransitions.Claimed)
            {
                if (!draft.Facts.TryGetValue(ClaimedFactNames.InteractionKind, out string? kind) || kind.Length == 0)
                {
                    return false;
                }

                if (string.Equals(kind, CensusKind, StringComparison.Ordinal))
                {
                    census.Add(draft.RecordKey, false);
                }
            }
        }

        return census.Values.All(administered => administered);
    }
}
