using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <content>The rebuild of a whole committed unit (#164 PR2).</content>
public static partial class ClaimEvidence
{
    /// <summary>
    /// Rebuilds everything one committed unit wrote from its sealed evidence alone, with no SQL: every claim the ledger
    /// wrote, and for its creates the assignments and reserved pairs the catalog wrote, with the catalog version the
    /// committed range gave each catalog member. It opens each claim's facts once and seals nothing.
    /// </summary>
    /// <remarks>
    /// <para>The evidence must agree, in this order:</para>
    /// <list type="number">
    /// <item>the manifest's bytes hash to its receipt and decode (<see cref="EvidenceManifest.Decode"/>); the seal's bytes
    /// are the canonical seal of that manifest (<see cref="CommitSeal.Decode"/>); and the seal is the one the manifest's
    /// committed range allows (<see cref="CommitSeal.FromCommitted"/>), so it maps every catalog member to a version;</item>
    /// <item>the stored members are exactly the manifest's members, each once, and each decodes against its receipt (its
    /// hash, path and position) under the manifest's activation, carrying the manifest's unit binding
    /// (<see cref="EvidenceRecord.UnitBindingFact"/>); and that binding is the one the members compute, in manifest order
    /// (<see cref="EvidenceManifest.ComputeUnitBinding"/>), as the writer computed it over the same changes in the same
    /// order. A manifest rewritten to leave out members or reorder them, rehashed and resealed, so disagrees with the
    /// binding every record still names;</item>
    /// <item>no member is of the census chain, as no census code writes a unit yet: no member is <c>Registered</c>, and no
    /// ledger member is <c>Administered</c> or of interaction kind <see cref="AdministeredClaims.CensusKind"/>;</item>
    /// <item>every ledger member is the genesis of its chain, <c>Claimed</c> or <c>ClaimFacts</c>;</item>
    /// <item>every placement member is the genesis of its chain (a later <c>Assigned</c>, which a rebalance would write, is
    /// refused here), <c>Assigned</c> or <c>Reserved</c>, and carries no fact but the unit binding;</item>
    /// <item>each <c>ClaimFacts</c> record pairs with exactly one <c>Claimed</c> record, the one whose
    /// <c>claimFactsHash</c> is the SHA-256 of its payload, and no record is left unpaired;</item>
    /// <item>each pair rebuilds as <see cref="Rebuild"/> rebuilds a claim (steps 2 to 8), creates included;</item>
    /// <item>no two claims share an admission id, which the ledger holds once (<c>[ledger].[Intent]</c>'s
    /// <c>UQ_Intent_AdmissionId</c>), so such a unit could not be restored. Two claims cannot share a ledger key: their
    /// records would be two geneses of the same chains, which the manifest refuses;</item>
    /// <item>the placement members are exactly the changes the claims' creates derive (<see cref="CreateEvidence.Reserved"/>,
    /// <see cref="CreateEvidence.Assigned"/>), each once: the target's and the sentinel's <c>Reserved</c> of every pair, and
    /// an <c>Assigned</c> only for a key that a pair places by. So no two pairs reserve one identity or one sentinel (the
    /// catalog holds each once), and no key is assigned twice. Every pair under one placement key pins one common shard
    /// and placement epoch, whether or not the unit created that key's assignment; only when it did must that epoch be
    /// 1;</item>
    /// <item>the manifest's affected keys cover the locks each pair is reserved under (<see cref="CreateEvidence.ReserveLocks"/>)
    /// and each created assignment is claimed under (<see cref="CreateEvidence.AssignmentLocks"/>).</item>
    /// </list>
    /// <para>
    /// A placement change after genesis (a commit, a retire, a quarantine, a rebalance's later <c>Assigned</c>) has no
    /// rebuild yet, so a unit holding one is refused, as is a transaction or batch claim, which
    /// <see cref="LedgerRecord.Restore"/> does not accept.
    /// </para>
    /// </remarks>
    /// <param name="federation">The federation, from trusted configuration.</param>
    /// <param name="keys">The store's key protector.</param>
    /// <param name="opener">
    /// The replay fact protector to open with; pass <see cref="ReplayFactSealing.Opener"/>, which refuses to seal.
    /// </param>
    /// <param name="manifest">The manifest's stored bytes.</param>
    /// <param name="manifestReceipt">The manifest's receipt.</param>
    /// <param name="seal">The seal's stored bytes.</param>
    /// <param name="members">Every member of the unit as stored, in any order.</param>
    /// <returns>The unit's claims at version 0, its assignments and pairs, and its catalog versions; nothing is persisted.</returns>
    /// <exception cref="ArgumentNullException">An argument or a member is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="federation"/> is empty.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The evidence disagrees in any way, or does not open, a protector that cancels its own work included: RebuildUnit
    /// takes no token, so no cancellation is the caller's. It carries no detail and no inner exception, so nothing about
    /// the evidence or the protector leaks.
    /// </exception>
    public static RebuiltUnit RebuildUnit(
        string federation,
        IPlacementKeyProtector keys,
        IReplayFactProtector opener,
        ReadOnlySpan<byte> manifest,
        ManifestReceipt manifestReceipt,
        ReadOnlySpan<byte> seal,
        IReadOnlyList<StoredMember> members)
    {
        ArgumentException.ThrowIfNullOrEmpty(federation);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(opener);
        ArgumentNullException.ThrowIfNull(manifestReceipt);
        ArgumentNullException.ThrowIfNull(members);
        foreach (StoredMember member in members)
        {
            ArgumentNullException.ThrowIfNull(member, nameof(members));
        }

        try
        {
            EvidenceManifest unit = EvidenceManifest.Decode(manifest, manifestReceipt);
            CommitSeal committed = CommitSeal.Decode(seal, unit, manifestReceipt);
            if (CommitSeal.FromCommitted(unit, manifestReceipt, committed.Range.Count, committed.Range.First) is not { } allowed
                || !allowed.Equals(committed))
            {
                throw new PlacementUnavailableException();
            }

            EvidenceRecord[] records = Records(unit, members);

            // No census code writes a unit yet (#164 part 2), so its claim, its Administered terminal and any Registered
            // genesis are refused here, ahead of the rules below that would also refuse them, which census code will change.
            // Only the census clause is pinned by outcome (the census claim is refused here before any claim facts are
            // opened; LedgerRecord.Restore refuses the kind only after the open). The Registered and Administered clauses
            // are not distinguishable by outcome: the PlacementGenesis whitelist and coverage refuse Registered, and the
            // sequence-1 rule below refuses Administered (EvidenceDraft admits it only at sequence 2), also before any open.
            if (records.Any(record => record.Transition == EvidenceTransitions.Registered
                || (record.Stream == EvidenceStream.Ledger
                    && (record.Transition == EvidenceTransitions.Administered
                        || Names(record, ClaimedFactNames.InteractionKind, AdministeredClaims.CensusKind)))))
            {
                throw new PlacementUnavailableException();
            }

            var envelopes = new List<EvidenceRecord>();
            var claimedByHash = new Dictionary<string, EvidenceRecord>(StringComparer.Ordinal);
            var geneses = new List<GenesisChange>();
            foreach (EvidenceRecord record in records)
            {
                if (record.Stream == EvidenceStream.Ledger)
                {
                    if (record.Sequence != 1)
                    {
                        throw new PlacementUnavailableException();
                    }

                    if (record.Transition == EvidenceTransitions.ClaimFacts)
                    {
                        envelopes.Add(record);
                    }
                    else if (record.Transition != EvidenceTransitions.Claimed
                        || !record.Facts.TryGetValue(ClaimedFactNames.ClaimFactsHash, out string? hash)
                        || !claimedByHash.TryAdd(hash, record))
                    {
                        throw new PlacementUnavailableException();
                    }
                }
                else
                {
                    geneses.Add(PlacementGenesis(record));
                }
            }

            var claims = new List<LedgerRecord>();
            foreach (EvidenceRecord envelope in envelopes)
            {
                if (envelope.Payload is not { } payload || !claimedByHash.Remove(payload.ComputePayloadHash(), out EvidenceRecord? claimed))
                {
                    throw new PlacementUnavailableException();
                }

                claims.Add(Claim(federation, keys, opener, unit, claimed, envelope));
            }

            if (claimedByHash.Count != 0 || claims.DistinctBy(claim => claim.Binding.AdmissionId).Count() != claims.Count)
            {
                throw new PlacementUnavailableException();
            }

            ReservedCreate[] pairs = [.. claims.SelectMany(claim => CreateEvidence.PairsOfClaim(claim.ClaimFacts, claim.Binding.LedgerKey))];
            IReadOnlyList<Assignment> assignments = PlacementCoverage.Match(keys, pairs, geneses) ?? throw new PlacementUnavailableException();
            if (!pairs.All(pair => CoversReserve(unit, CreateEvidence.ReserveLocks(keys, pair.Target.Identity, pair.Sentinel.Identity)))
                || !assignments.All(assignment => CoversAssignment(unit, CreateEvidence.AssignmentLocks(keys, assignment.PlacementKey))))
            {
                throw new PlacementUnavailableException();
            }

            IReadOnlyList<(EvidenceReceipt Member, long Version)> versions = committed.Range.First is { } first
                ? [.. committed.Mutations.Select((member, i) => (member, first + i))]
                : [];
            return new RebuiltUnit(claims, assignments, pairs, versions, committed.Range.Last ?? 0);
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException or OperationCanceledException)
        {
            // As in Rebuild: no token is taken, so a cancellation is the opener's or the key protector's own.
            throw new PlacementUnavailableException();
        }
    }

    // Each manifest member's record, in manifest order, decoded from its stored bytes against its receipt under the unit's
    // activation and binding: the stored members are exactly the manifest's, each once, and the binding is the one their
    // changes compute in that order. The writer (UnitChanges) computes it over its drafts in the order it lists them as
    // members; each record's draft is that draft, and the binding reads only its stream, record key, sequence and
    // transition. The seal is unkeyed and derives from the manifest, so without the recomputation a rewritten manifest,
    // rehashed and resealed, could drop a claim's records or reorder the catalog members (and so their versions).
    private static EvidenceRecord[] Records(EvidenceManifest unit, IReadOnlyList<StoredMember> members)
    {
        var stored = new Dictionary<EvidenceReceipt, ReadOnlyMemory<byte>>();
        if (members.Any(member => !stored.TryAdd(member.Receipt, member.Bytes)) || stored.Count != unit.Members.Count)
        {
            throw new PlacementUnavailableException();
        }

        EvidenceRecord[] records = [.. unit.Members.Select(member =>
        {
            EvidenceRecord record = stored.TryGetValue(member.Receipt, out ReadOnlyMemory<byte> bytes)
                ? EvidenceRecord.Decode(bytes.Span, member.Receipt)
                : throw new PlacementUnavailableException();
            return record.ActivationId == unit.ActivationId && Names(record, EvidenceRecord.UnitBindingFact, unit.UnitBinding)
                ? record
                : throw new PlacementUnavailableException();
        })];
        return EvidenceManifest.ComputeUnitBinding([.. records.Select(record => record.Draft)]) == unit.UnitBinding
            ? records
            : throw new PlacementUnavailableException();
    }

    // A placement member a create unit writes: the genesis of its chain, Assigned or Reserved, with no fact but the unit
    // binding. The sequence is refused explicitly, ahead of coverage, which compares no sequence: PR1b decodes a later
    // Assigned for rebalancing, which has no rebuild yet.
    private static GenesisChange PlacementGenesis(EvidenceRecord record)
    {
        if (record.Sequence != 1)
        {
            throw new PlacementUnavailableException();
        }

        return record.Transition is EvidenceTransitions.Assigned or EvidenceTransitions.Reserved && record.Facts.Count == 1
            ? new GenesisChange(record.RecordKey, record.Transition, record.Target)
            : throw new PlacementUnavailableException();
    }

    private static bool CoversReserve(EvidenceManifest unit, ReserveLocks locks) =>
        unit.AffectedKeys.Covers(locks.Target)
        && unit.AffectedKeys.Covers(locks.Sentinel)
        && unit.AffectedKeys.Covers(locks.TargetHead)
        && unit.AffectedKeys.Covers(locks.SentinelHead);

    private static bool CoversAssignment(EvidenceManifest unit, (PlacementLockKey Placement, PlacementLockKey Head) locks) =>
        unit.AffectedKeys.Covers(locks.Placement) && unit.AffectedKeys.Covers(locks.Head);
}
