using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The evidence a ledger claim writes, derived once for both the ledger that writes it and the recovery that rebuilds the
/// claim from it without SQL (<see cref="Rebuild"/>, and <see cref="RebuildUnit"/> for a whole unit): the claim's ledger
/// frame, the record keys of its two chains and the locks it writes under.
/// </summary>
/// <remarks>
/// Every derivation takes the federation and the key protector from trusted configuration, never from the intent or a
/// stored record, so a claim cannot name locks or keys of its own. The claim-facts chain is over the same ledger frame
/// the ledger key L is derived from, so its record key fixes L (#118).
/// </remarks>
public static partial class ClaimEvidence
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

    /// <summary>
    /// Rebuilds a <c>Claimed</c> claim from its sealed evidence alone, with no SQL: the unit that committed it and the
    /// claim's <c>Claimed</c> and <c>ClaimFacts</c> records. It opens the claim facts once and seals nothing, and returns
    /// the claim the ledger wrote, restored at version 0 (not yet persisted).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller verifies the manifest's bytes and the seal (<see cref="IEvidenceWriter.GetManifestAsync"/>,
    /// <see cref="IEvidenceWriter.VerifySealAsync"/>) and passes what they decode to. The evidence must then agree, in
    /// this order:
    /// </para>
    /// <list type="number">
    /// <item>the seal is the one the manifest, its receipt and the seal's range derive, so the receipt is the manifest's
    /// attempt and the hash of its canonical bytes; the unit has no catalog member, as a unit that wrote placement records
    /// rebuilds whole through <see cref="RebuildUnit"/>; and both record receipts are members of the manifest, so of its
    /// attempt;</item>
    /// <item>each record decodes against its receipt (its hash, path and position) as genesis of its ledger chain with its
    /// transition, under the manifest's activation, and carries the manifest's unit binding
    /// (<see cref="EvidenceRecord.UnitBindingFact"/>); both name the same target; and the ClaimFacts record carries a
    /// payload;</item>
    /// <item>the SHA-256 of that payload's canonical bytes is the Claimed record's <c>claimFactsHash</c>;</item>
    /// <item>the payload opens for the ClaimFacts record's record key and activation and the Claimed record's canonical
    /// <c>admissionId</c>, and the claim facts and their replay-fact image decode strictly and agree;</item>
    /// <item>the ledger frame rebuilt from the image, under <paramref name="federation"/>, derives both record keys, so it
    /// is the claim's frame and gives its ledger key L;</item>
    /// <item>both records' fingerprint, caller scope hash, grant digest and interaction kind are the image's;</item>
    /// <item>the manifest's affected keys cover every lock the claim writes under (<see cref="ClaimLocks"/>);</item>
    /// <item><see cref="LedgerRecord.Restore"/> accepts the result, which rechecks L, the admission, the identity keys
    /// and that the claim facts belong to the admission and the target; and the claim creates nothing, as a create's pair
    /// is in the catalog records of its unit.</item>
    /// </list>
    /// <para>
    /// The replay facts are the image with the claim-facts hash, so they encode to the same bytes the ledger sealed into
    /// SQL. Format v1 rebuilds <c>Claimed</c> only: no later ledger transition has a producer yet.
    /// </para>
    /// </remarks>
    /// <param name="federation">The federation, from trusted configuration.</param>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="opener">
    /// The replay fact protector to open with; pass <see cref="ReplayFactSealing.Opener"/>, which refuses to seal.
    /// </param>
    /// <param name="manifest">The verified manifest of the unit that committed the claim.</param>
    /// <param name="manifestReceipt">The manifest's receipt.</param>
    /// <param name="seal">The unit's verified seal.</param>
    /// <param name="claimedBytes">The Claimed record's stored bytes.</param>
    /// <param name="claimedReceipt">The Claimed record's receipt.</param>
    /// <param name="claimFactsBytes">The ClaimFacts record's stored bytes.</param>
    /// <param name="claimFactsReceipt">The ClaimFacts record's receipt.</param>
    /// <returns>The claim, at version 0.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="federation"/> is empty.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The evidence disagrees in any way, or does not open, a protector that cancels its own work included: Rebuild takes no
    /// token, so no cancellation is the caller's. It carries no detail and no inner exception, so nothing about the
    /// evidence or the protector leaks.
    /// </exception>
    public static LedgerRecord Rebuild(
        string federation,
        IPlacementKeyProtector keys,
        IReplayFactProtector opener,
        EvidenceManifest manifest,
        ManifestReceipt manifestReceipt,
        CommitSeal seal,
        ReadOnlySpan<byte> claimedBytes,
        EvidenceReceipt claimedReceipt,
        ReadOnlySpan<byte> claimFactsBytes,
        EvidenceReceipt claimFactsReceipt)
    {
        ArgumentException.ThrowIfNullOrEmpty(federation);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(opener);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(manifestReceipt);
        ArgumentNullException.ThrowIfNull(seal);
        ArgumentNullException.ThrowIfNull(claimedReceipt);
        ArgumentNullException.ThrowIfNull(claimFactsReceipt);
        try
        {
            // The seal derived again from the manifest equals the one given only if the receipt is the manifest's and the
            // seal names it. A member receipt is of the manifest's attempt (EvidenceManifest). A unit with catalog
            // members also wrote placement records this rebuild does not restore; RebuildUnit rebuilds such a unit whole.
            if (!new CommitSeal(manifest, manifestReceipt, seal.Range).Equals(seal)
                || manifest.CatalogMutations.Count != 0
                || !IsMember(manifest, claimedReceipt) || !IsMember(manifest, claimFactsReceipt))
            {
                throw new PlacementUnavailableException();
            }

            EvidenceRecord claimed = Genesis(claimedBytes, claimedReceipt, EvidenceTransitions.Claimed, manifest);
            EvidenceRecord envelope = Genesis(claimFactsBytes, claimFactsReceipt, EvidenceTransitions.ClaimFacts, manifest);
            LedgerRecord claim = Claim(federation, keys, opener, manifest, claimed, envelope);

            // A create claim's evidence is rebuilt only with the reserved pair its catalog records hold (RebuildUnit), so a
            // create claim does not rebuild from its ledger records alone.
            return claim.ClaimFacts.Placements.Count == 0 ? claim : throw new PlacementUnavailableException();
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException or OperationCanceledException)
        {
            // Rebuild takes no token, so a cancellation here is never the caller's: it is the opener or the key protector
            // cancelling its own work (a timeout, say), and fails like any other open.
            throw new PlacementUnavailableException();
        }
    }

    // The claim a Claimed record and its ClaimFacts record hold, both already genesis of their chains in the unit (Genesis):
    // steps 2 to 8 of Rebuild, shared with RebuildUnit. Throws PlacementUnavailableException, or an exception the caller
    // turns into one, when they disagree.
    private static LedgerRecord Claim(
        string federation, IPlacementKeyProtector keys, IReplayFactProtector opener, EvidenceManifest manifest, EvidenceRecord claimed, EvidenceRecord envelope)
    {
        if (claimed.Target != envelope.Target
            || envelope.Payload is not { } payload
            || !Names(claimed, ClaimedFactNames.ClaimFactsHash, payload.ComputePayloadHash())
            || !claimed.Facts.TryGetValue(ClaimedFactNames.AdmissionId, out string? admission)
            || !Guid.TryParseExact(admission, "D", out Guid admissionId)
            || !string.Equals(admissionId.ToString("D"), admission, StringComparison.Ordinal))
        {
            throw new PlacementUnavailableException();
        }

        (ClaimFacts claim, LedgerReplayFacts image) = ClaimFacts.Open(opener, payload, envelope.RecordKey, envelope.ActivationId, admissionId);
        PlacementFrame frame = LedgerFrame(federation, image);
        if (!string.Equals(LedgerRecordKey(keys, frame), claimed.RecordKey, StringComparison.Ordinal)
            || !string.Equals(ClaimFactsRecordKey(keys, frame), envelope.RecordKey, StringComparison.Ordinal)
            || !NamesImageFacts(claimed, image)
            || !NamesImageFacts(envelope, image)
            || !ClaimLocks(federation, keys, image).All(manifest.AffectedKeys.Covers))
        {
            throw new PlacementUnavailableException();
        }

        LedgerReplayFacts facts = image.WithClaimFactsHash(payload.ComputePayloadHash());
        return LedgerRecord.Restore(
            federation,
            keys.ProtectLedgerLookup(frame),
            EvidenceTransitions.Claimed,
            claimed.Target,
            admissionId,
            facts,
            claim,
            LedgerIntent.IdentityKeysOf(facts, keys),
            version: 0,
            keys);
    }

    private static bool IsMember(EvidenceManifest manifest, EvidenceReceipt receipt) =>
        manifest.Members.Any(member => member.Receipt == receipt);

    // One of the claim's records: decoded against its receipt, and genesis of its ledger chain (whose PrevHash is the zero
    // hash) with the expected transition, under the unit's activation and carrying the unit's binding.
    private static EvidenceRecord Genesis(ReadOnlySpan<byte> bytes, EvidenceReceipt receipt, string transition, EvidenceManifest manifest)
    {
        EvidenceRecord record = EvidenceRecord.Decode(bytes, receipt);
        return record.Stream == EvidenceStream.Ledger
            && string.Equals(record.Transition, transition, StringComparison.Ordinal)
            && record.Sequence == 1
            && record.ActivationId == manifest.ActivationId
            && Names(record, EvidenceRecord.UnitBindingFact, manifest.UnitBinding)
            ? record
            : throw new PlacementUnavailableException();
    }

    // The common ledger facts every ledger record of the claim carries, each the image's.
    private static bool NamesImageFacts(EvidenceRecord record, LedgerReplayFacts image) =>
        Names(record, ClaimedFactNames.Fingerprint, image.Fingerprint)
        && Names(record, ClaimedFactNames.CallerScopeHash, image.CallerScopeHash)
        && Names(record, ClaimedFactNames.GrantDigest, image.GrantDigest)
        && Names(record, ClaimedFactNames.InteractionKind, image.InteractionKind);

    // A missing fact never agrees.
    private static bool Names(EvidenceRecord record, string name, string expected) =>
        record.Facts.TryGetValue(name, out string? value) && string.Equals(value, expected, StringComparison.Ordinal);
}
