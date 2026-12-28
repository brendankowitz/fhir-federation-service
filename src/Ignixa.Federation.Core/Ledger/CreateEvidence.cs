using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The one derivation of what a create writes to the placement catalog and its evidence (#164): the chains, the keyed ids
/// its rows are stored under, the locks it takes, the genesis changes it records and the reserved pair it must hold. The
/// SQL catalog writes through these members, and a rebuild from evidence recomputes through the same ones, so the two
/// cannot drift.
/// </summary>
/// <remarks>
/// Every member is a pure function of its arguments and the key protector. A keyed id is exactly the
/// <see cref="PlacementLockKey.Keyed"/> value of the lock on the same frame, so a row's id and its lock never diverge.
/// </remarks>
public static class CreateEvidence
{
    /// <summary>Gets the chain frame of the assignment of <paramref name="key"/>.</summary>
    /// <param name="key">The placement key.</param>
    /// <returns>The assignment chain's frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static PlacementFrame AssignmentChain(PlacementKey key) => PlacementFrame.Chain(EvidenceChainKind.Assignment, PlacementFrame.Placement(key));

    /// <summary>Gets the chain frame of the exact identity <paramref name="identity"/>.</summary>
    /// <param name="identity">The exact identity.</param>
    /// <returns>The identity chain's frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> is <see langword="null"/>.</exception>
    public static PlacementFrame IdentityChain(QualifiedIdentity identity) => PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity));

    /// <summary>Gets the keyed id an assignment of <paramref name="key"/> is stored and locked under.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="key">The placement key.</param>
    /// <returns>The keyed id: the placement-class lock's <see cref="PlacementLockKey.Keyed"/> value.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static string PlacementKeyId(IPlacementKeyProtector keys, PlacementKey key) => PlacementLock(keys, key).Keyed;

    /// <summary>Gets the keyed id the exact identity <paramref name="identity"/> is stored and locked under.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="identity">The exact identity.</param>
    /// <returns>The keyed id: the identity-class lock's <see cref="PlacementLockKey.Keyed"/> value.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static string IdentityKeyId(IPlacementKeyProtector keys, QualifiedIdentity identity) => IdentityLock(keys, identity).Keyed;

    /// <summary>Gets the keyed ids a reserved pair's rows are stored under.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="pair">The reserved pair.</param>
    /// <returns>The pair's placement key's, target's and sentinel's keyed ids.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static CreateKeyIds KeyIds(IPlacementKeyProtector keys, ReservedCreate pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return new CreateKeyIds(
            PlacementKeyId(keys, pair.Target.PlacementKey), IdentityKeyId(keys, pair.Target.Identity), IdentityKeyId(keys, pair.Sentinel.Identity));
    }

    /// <summary>Gets the locks an assignment of <paramref name="key"/> requires, in the order a unit requires them.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="key">The placement key.</param>
    /// <returns>The placement-class lock, then the assignment chain's evidence-head lock.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static (PlacementLockKey Placement, PlacementLockKey Head) AssignmentLocks(IPlacementKeyProtector keys, PlacementKey key) =>
        (PlacementLock(keys, key), keys.ProtectLock(PlacementLockClass.EvidenceHead, AssignmentChain(key)));

    /// <summary>Gets the locks a reservation of <paramref name="target"/> and its sentinel requires.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="target">The create target.</param>
    /// <param name="sentinel">The sentinel's exact identity beside the target.</param>
    /// <returns>Both identity-class locks and both identity chains' evidence-head locks.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static ReserveLocks ReserveLocks(IPlacementKeyProtector keys, QualifiedIdentity target, QualifiedIdentity sentinel) =>
        new(
            IdentityLock(keys, target),
            IdentityLock(keys, sentinel),
            keys.ProtectLock(PlacementLockClass.EvidenceHead, IdentityChain(target)),
            keys.ProtectLock(PlacementLockClass.EvidenceHead, IdentityChain(sentinel)));

    /// <summary>Gets the genesis change of a fresh assignment of <paramref name="key"/> to <paramref name="alias"/>.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="key">The placement key.</param>
    /// <param name="alias">The shard the key is assigned to.</param>
    /// <returns>The <see cref="EvidenceTransitions.Assigned"/> change, at generation 1 and placement epoch 1.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static GenesisChange Assigned(IPlacementKeyProtector keys, PlacementKey key, ShardAlias alias)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return new GenesisChange(keys.ProtectRecordKey(AssignmentChain(key)), EvidenceTransitions.Assigned, new Target(alias, 1, 1));
    }

    /// <summary>Gets the genesis changes of a reserved pair's rows.</summary>
    /// <param name="keys">The placement key protector.</param>
    /// <param name="pair">The reserved pair.</param>
    /// <returns>
    /// Both <see cref="EvidenceTransitions.Reserved"/> changes, the target's then the sentinel's, each on the target's shard
    /// at generation 1 and the pair's placement epoch.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static (GenesisChange Target, GenesisChange Sentinel) Reserved(IPlacementKeyProtector keys, ReservedCreate pair)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(pair);
        var reserved = new Target(pair.Target.Identity.ShardAlias, 1, pair.Target.PlacementEpoch);
        return (
            new GenesisChange(keys.ProtectRecordKey(IdentityChain(pair.Target.Identity)), EvidenceTransitions.Reserved, reserved),
            new GenesisChange(keys.ProtectRecordKey(IdentityChain(pair.Sentinel.Identity)), EvidenceTransitions.Reserved, reserved));
    }

    /// <summary>Builds the pair a create of <paramref name="target"/> reserves.</summary>
    /// <param name="target">The create target.</param>
    /// <param name="sentinel">The sentinel frozen for the target.</param>
    /// <param name="key">The placement key both rows are reserved under.</param>
    /// <param name="epoch">The placement epoch of the key's assignment.</param>
    /// <param name="owner">The reservation owner of both rows.</param>
    /// <returns>The <see cref="IdentityState.Reserved"/> target and its sentinel beside it.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The rows break the pairing rule (see <see cref="ReservedCreate"/>), for example a key that does not place the target.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="epoch"/> is not positive.</exception>
    public static ReservedCreate Pair(QualifiedIdentity target, SentinelId sentinel, PlacementKey key, long epoch, ReservationOwner owner)
    {
        ArgumentNullException.ThrowIfNull(sentinel);
        return new ReservedCreate(
            new IdentityRecord(target, key, epoch, IdentityState.Reserved, owner),
            new IdentityRecord(sentinel.For(target), key, epoch, IdentityState.Reserved, owner));
    }

    /// <summary>
    /// Gets the pairs a winning claim must have reserved: one per <c>CreatePair</c> placement of its claim facts, for the
    /// entry's own identity, with the placement's sentinel and key, the entry's pinned placement epoch, and the owner
    /// derived from the claim's ledger key (<see cref="ReservationOwners.OfLedgerEntry"/>).
    /// </summary>
    /// <param name="intent">The winning claim.</param>
    /// <returns>The pairs in entry order; none for a claim that creates nothing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="intent"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<ReservedCreate> PairsOf(LedgerIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return PairsOfClaim(intent.ClaimFacts, intent.Binding.LedgerKey);
    }

    // The pairs of a claim's facts under its ledger key: the winning claim's, or a claim rebuilt from evidence
    // (ClaimEvidence.RebuildUnit), so both derive the same pairs.
    internal static IReadOnlyList<ReservedCreate> PairsOfClaim(ClaimFacts facts, string ledgerKey)
    {
        if (facts.Placements.Count == 0)
        {
            return [];
        }

        ReservationOwner owner = ReservationOwners.OfLedgerEntry(ledgerKey);
        return [.. facts.Placements.Select(create =>
            Pair(facts.EntryIdentity(create.Entry), create.Sentinel, create.Key, facts.TargetOf(create.Entry).PlacementEpoch, owner))];
    }

    private static PlacementLockKey PlacementLock(IPlacementKeyProtector keys, PlacementKey key)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(key));
    }

    private static PlacementLockKey IdentityLock(IPlacementKeyProtector keys, QualifiedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity));
    }
}

/// <summary>
/// The genesis change of a placement chain (#164): sequence 1 of the chain the record key names, its transition and the
/// target it records. A placement genesis record carries no facts.
/// </summary>
/// <param name="RecordKey">The keyed record key of the chain.</param>
/// <param name="Transition">The transition, <see cref="EvidenceTransitions.Assigned"/> or <see cref="EvidenceTransitions.Reserved"/>.</param>
/// <param name="Target">The target the record names.</param>
public sealed record GenesisChange(string RecordKey, string Transition, Target Target)
{
    /// <summary>Gets the keyed record key of the chain.</summary>
    public string RecordKey { get; } = RecordKey ?? throw new ArgumentNullException(nameof(RecordKey));

    /// <summary>Gets the transition.</summary>
    public string Transition { get; } = Transition ?? throw new ArgumentNullException(nameof(Transition));

    /// <summary>Gets the target the record names.</summary>
    public Target Target { get; } = Target ?? throw new ArgumentNullException(nameof(Target));
}

/// <summary>The keyed ids a reserved pair's rows are stored under (#164), each a lock's <see cref="PlacementLockKey.Keyed"/> value.</summary>
/// <param name="PlacementKeyId">The placement key's keyed id (<see cref="CreateEvidence.PlacementKeyId"/>).</param>
/// <param name="TargetKeyId">The target's keyed id (<see cref="CreateEvidence.IdentityKeyId"/>).</param>
/// <param name="SentinelKeyId">The sentinel's keyed id (<see cref="CreateEvidence.IdentityKeyId"/>).</param>
public sealed record CreateKeyIds(string PlacementKeyId, string TargetKeyId, string SentinelKeyId)
{
    /// <summary>Gets the placement key's keyed id.</summary>
    public string PlacementKeyId { get; } = PlacementKeyId ?? throw new ArgumentNullException(nameof(PlacementKeyId));

    /// <summary>Gets the target's keyed id.</summary>
    public string TargetKeyId { get; } = TargetKeyId ?? throw new ArgumentNullException(nameof(TargetKeyId));

    /// <summary>Gets the sentinel's keyed id.</summary>
    public string SentinelKeyId { get; } = SentinelKeyId ?? throw new ArgumentNullException(nameof(SentinelKeyId));
}

/// <summary>The locks a reservation requires (#164), in the order a unit requires them.</summary>
/// <param name="Target">The target's identity-class lock.</param>
/// <param name="Sentinel">The sentinel's identity-class lock.</param>
/// <param name="TargetHead">The target's identity chain's evidence-head lock.</param>
/// <param name="SentinelHead">The sentinel's identity chain's evidence-head lock.</param>
public sealed record ReserveLocks(PlacementLockKey Target, PlacementLockKey Sentinel, PlacementLockKey TargetHead, PlacementLockKey SentinelHead)
{
    /// <summary>Gets the target's identity-class lock.</summary>
    public PlacementLockKey Target { get; } = Target ?? throw new ArgumentNullException(nameof(Target));

    /// <summary>Gets the sentinel's identity-class lock.</summary>
    public PlacementLockKey Sentinel { get; } = Sentinel ?? throw new ArgumentNullException(nameof(Sentinel));

    /// <summary>Gets the target's identity chain's evidence-head lock.</summary>
    public PlacementLockKey TargetHead { get; } = TargetHead ?? throw new ArgumentNullException(nameof(TargetHead));

    /// <summary>Gets the sentinel's identity chain's evidence-head lock.</summary>
    public PlacementLockKey SentinelHead { get; } = SentinelHead ?? throw new ArgumentNullException(nameof(SentinelHead));
}
