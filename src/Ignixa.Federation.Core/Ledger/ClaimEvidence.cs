using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The evidence a ledger claim writes, derived once for both the ledger that writes it and the recovery that rebuilds the
/// claim from it without SQL: the claim's ledger frame, the record keys of its two chains and the locks it writes under.
/// </summary>
/// <remarks>
/// Every derivation takes the federation and the key protector from trusted configuration, never from the intent or a
/// stored record, so a claim cannot name locks or keys of its own. The claim-facts chain is over the same ledger frame
/// the ledger key L is derived from, so its record key fixes L (#118).
/// </remarks>
public static class ClaimEvidence
{
    /// <summary>Gets the claim's ledger frame: the frame L, the ledger lock and both chains are derived from.</summary>
    /// <param name="federation">The federation, from trusted configuration.</param>
    /// <param name="facts">The claim's replay facts.</param>
    /// <returns>The ledger frame.</returns>
    public static PlacementFrame LedgerFrame(string federation, LedgerReplayFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return PlacementFrame.Ledger(federation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken);
    }

    /// <summary>Gets the record key of the claim's ledger chain, which its <c>Claimed</c> record heads.</summary>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="ledgerFrame">The claim's ledger frame (<see cref="LedgerFrame"/>).</param>
    /// <returns>The keyed record key.</returns>
    public static string LedgerRecordKey(IPlacementKeyProtector keys, PlacementFrame ledgerFrame)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectRecordKey(LedgerChain(ledgerFrame));
    }

    /// <summary>Gets the record key of the claim's claim-facts chain, which its <c>ClaimFacts</c> record heads.</summary>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="ledgerFrame">The claim's ledger frame (<see cref="LedgerFrame"/>).</param>
    /// <returns>The keyed record key.</returns>
    public static string ClaimFactsRecordKey(IPlacementKeyProtector keys, PlacementFrame ledgerFrame)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectRecordKey(ClaimFactsChain(ledgerFrame));
    }

    /// <summary>Gets the frame of the claim's ledger chain: its record key names the chain, its head lock serializes it.</summary>
    /// <param name="ledgerFrame">The claim's ledger frame (<see cref="LedgerFrame"/>).</param>
    /// <returns>The chain frame.</returns>
    public static PlacementFrame LedgerChain(PlacementFrame ledgerFrame) => PlacementFrame.Chain(EvidenceChainKind.Ledger, ledgerFrame);

    /// <summary>Gets the frame of the claim's claim-facts chain, over the same ledger frame L derives from.</summary>
    /// <param name="ledgerFrame">The claim's ledger frame (<see cref="LedgerFrame"/>).</param>
    /// <returns>The chain frame.</returns>
    public static PlacementFrame ClaimFactsChain(PlacementFrame ledgerFrame) => PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, ledgerFrame);

    /// <summary>
    /// Gets the locks a claim writes under: the ledger lock for L, the identity lock of every exact identity and the
    /// evidence head locks of its ledger chain and its claim-facts chain. The head locks put both chains' heads in the
    /// manifest's affected keys.
    /// </summary>
    /// <param name="federation">The federation, from trusted configuration.</param>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="facts">The claim's replay facts; their identities, never an intent's own lock list.</param>
    /// <returns>The locks, ledger lock first, then the identities, then the two head locks.</returns>
    public static PlacementLockKey[] ClaimLocks(string federation, IPlacementKeyProtector keys, LedgerReplayFacts facts)
    {
        ArgumentNullException.ThrowIfNull(keys);
        PlacementFrame frame = LedgerFrame(federation, facts);
        return
        [
            keys.ProtectLock(PlacementLockClass.Ledger, frame),
            .. facts.Identities.Select(identity => keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
            keys.ProtectLock(PlacementLockClass.EvidenceHead, LedgerChain(frame)),
            keys.ProtectLock(PlacementLockClass.EvidenceHead, ClaimFactsChain(frame)),
        ];
    }
}
