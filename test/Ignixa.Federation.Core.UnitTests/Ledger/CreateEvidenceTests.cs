using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// #164: <see cref="CreateEvidence"/> derives exactly what the SQL catalog derived inline before it moved to Core. The
/// oracle holds verbatim copies of the inline expressions as they stood (SqlPlacementCatalog ClaimInAsync, ReserveInAsync,
/// PlacementKeyed and IdentityKeyed), so the proof survives their deletion.
/// </summary>
public sealed class CreateEvidenceTests
{
    private static readonly ShardAlias Shard = ShardAlias.Parse("k7q2");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly PlacementScope Scope = PlacementScope.Parse("east");
    private static readonly QualifiedIdentity Target = new(Shard, Patient, ResourceId.Parse("create-a"));
    private static readonly SentinelId Sentinel = SentinelId.New();
    private static readonly ReservationOwner Owner = ReservationOwners.OfLedgerEntry(new string('1', 64));

    // A fixed key, so the oracle and CreateEvidence derive under the same keyed values on every run.
    private static readonly HmacPlacementKeyProtector Keys = new(Enumerable.Range(7, 32).Select(i => (byte)i).ToArray(), "oracle.1");

    public static TheoryData<string> PlacementKeys => ["resource", "partition"];

    [Theory]
    [MemberData(nameof(PlacementKeys))]
    public void AnAssignment_DerivesTheInlineChainLocksAndGenesis(string kind)
    {
        PlacementKey key = KeyOf(kind);
        InlineClaim inline = new InlineSql(Keys).Claim(key, Shard);

        (PlacementLockKey placement, PlacementLockKey head) = CreateEvidence.AssignmentLocks(Keys, key);
        GenesisChange assigned = CreateEvidence.Assigned(Keys, key, Shard);

        CreateEvidence.AssignmentChain(key).ShouldBe(inline.Chain);
        placement.ShouldBe(inline.PlacementLock);
        head.ShouldBe(inline.HeadLock);
        assigned.ShouldBe(new GenesisChange(inline.RecordKey, inline.Transition, inline.Target));
        CreateEvidence.PlacementKeyId(Keys, key).ShouldBe(new InlineSql(Keys).PlacementKeyed(key));
        CreateEvidence.PlacementKeyId(Keys, key).ShouldBe(placement.Keyed, "a row's keyed id is its lock's keyed value");
    }

    [Theory]
    [InlineData("resource", 1L)]
    [InlineData("resource", 5L)]
    [InlineData("partition", 1L)]
    [InlineData("partition", 5L)]
    public void AReservation_DerivesTheInlineLocksPairGenesisAndKeyedIds(string kind, long epoch)
    {
        PlacementKey key = KeyOf(kind);
        var sql = new InlineSql(Keys);
        InlineReserve inline = sql.Reserve(Target, Sentinel.For(Target), key, Owner, epoch);

        ReservedCreate pair = CreateEvidence.Pair(Target, Sentinel, key, epoch, Owner);
        (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(Keys, pair);

        CreateEvidence.ReserveLocks(Keys, Target, Sentinel.For(Target))
            .ShouldBe(new ReserveLocks(inline.TargetLock, inline.SentinelLock, inline.TargetHead, inline.SentinelHead));
        CreateEvidence.IdentityChain(Target).ShouldBe(inline.TargetChain);
        CreateEvidence.IdentityChain(Sentinel.For(Target)).ShouldBe(inline.SentinelChain);
        pair.ShouldBe(inline.Reserved);
        target.ShouldBe(new GenesisChange(inline.TargetRecordKey, inline.Transition, inline.ReservedTarget));
        sentinel.ShouldBe(new GenesisChange(inline.SentinelRecordKey, inline.Transition, inline.ReservedTarget));
        CreateEvidence.KeyIds(Keys, pair).ShouldBe(new CreateKeyIds(sql.PlacementKeyed(key), inline.TargetLock.Keyed, inline.SentinelLock.Keyed));
        CreateEvidence.IdentityKeyId(Keys, Target).ShouldBe(sql.IdentityKeyed(Target));
    }

    [Fact]
    public void APair_WhoseKeyDoesNotPlaceItsTarget_IsRefused()
    {
        PlacementKey another = PlacementKey.CreateResource(Scope, Patient, ResourceId.Parse("create-b"));

        Should.Throw<ArgumentException>(() => CreateEvidence.Pair(Target, Sentinel, another, 1, Owner));
        Should.Throw<ArgumentOutOfRangeException>(() => CreateEvidence.Pair(Target, Sentinel, KeyOf("resource"), 0, Owner));
    }

    [Fact]
    public void ACreateClaim_MustHaveReservedItsPlacementsPair_UnderItsPinnedEpochAndLedgerOwner()
    {
        var fixture = new LedgerFixture(interactionKind: "create");
        LedgerIntent intent = fixture.Intent();

        // As ReserveInAsync built it, for the claim's own target, sentinel and key, at the claim's pinned epoch and
        // with the owner its ledger key derives.
        ReservedCreate expected = new InlineSql(LedgerFixture.Keys).Reserve(
            fixture.Identities[0], fixture.Sentinel.For(fixture.Identities[0]), fixture.Key, ReservationOwners.OfLedgerEntry(fixture.LedgerKey), fixture.Target.PlacementEpoch).Reserved;

        CreateEvidence.PairsOf(intent).ShouldBe([expected]);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void AClaimThatCreatesNothing_HasNoPairs(string kind) =>
        CreateEvidence.PairsOf(new LedgerFixture(interactionKind: kind).Intent()).ShouldBeEmpty();

    private static PlacementKey KeyOf(string kind) =>
        kind == "resource" ? PlacementKey.CreateResource(Scope, Patient, Target.Id) : PlacementKey.CreatePartition(Scope);

    private sealed record InlineClaim(
        PlacementFrame Chain, PlacementLockKey PlacementLock, PlacementLockKey HeadLock, string RecordKey, string Transition, Target Target);

    private sealed record InlineReserve(
        PlacementFrame TargetChain,
        PlacementFrame SentinelChain,
        PlacementLockKey TargetLock,
        PlacementLockKey SentinelLock,
        PlacementLockKey TargetHead,
        PlacementLockKey SentinelHead,
        ReservedCreate Reserved,
        Target ReservedTarget,
        string TargetRecordKey,
        string SentinelRecordKey,
        string Transition);

    /// <summary>
    /// The SQL catalog's inline derivations as they stood before #164 moved them to Core (SqlPlacementCatalog.cs at
    /// 030a4b3b: ClaimInAsync 432-436 and 454-455, ReserveInAsync 474-480 and 510-518, PlacementKeyed 861 and
    /// IdentityKeyed 864). The expressions are copied verbatim; only the statements around them that read or write SQL
    /// are left out. Do not edit them to follow CreateEvidence: they are the oracle.
    /// </summary>
    private sealed class InlineSql(IPlacementKeyProtector keys)
    {
        private readonly IPlacementKeyProtector _keys = keys;

        public InlineClaim Claim(PlacementKey key, ShardAlias proposedShard)
        {
            PlacementFrame frame = PlacementFrame.Placement(key);
            PlacementFrame chain = PlacementFrame.Chain(EvidenceChainKind.Assignment, frame);
            PlacementLockKey placementLock = _keys.ProtectLock(PlacementLockClass.Placement, frame);
            PlacementLockKey headLock = _keys.ProtectLock(PlacementLockClass.EvidenceHead, chain);
            return new InlineClaim(chain, placementLock, headLock, _keys.ProtectRecordKey(chain), EvidenceTransitions.Assigned, new Target(proposedShard, 1, 1));
        }

        public InlineReserve Reserve(QualifiedIdentity target, QualifiedIdentity sentinel, PlacementKey key, ReservationOwner owner, long epoch)
        {
            PlacementLockKey targetLock = _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(target));
            PlacementLockKey sentinelLock = _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(sentinel));
            PlacementFrame targetChain = PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(target));
            PlacementFrame sentinelChain = PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(sentinel));
            PlacementLockKey targetHead = _keys.ProtectLock(PlacementLockClass.EvidenceHead, targetChain);
            PlacementLockKey sentinelHead = _keys.ProtectLock(PlacementLockClass.EvidenceHead, sentinelChain);
            var reserved = new ReservedCreate(
                new IdentityRecord(target, key, epoch, IdentityState.Reserved, owner),
                new IdentityRecord(sentinel, key, epoch, IdentityState.Reserved, owner));
            var reservedTarget = new Target(target.ShardAlias, 1, epoch);
            return new InlineReserve(
                targetChain,
                sentinelChain,
                targetLock,
                sentinelLock,
                targetHead,
                sentinelHead,
                reserved,
                reservedTarget,
                _keys.ProtectRecordKey(targetChain),
                _keys.ProtectRecordKey(sentinelChain),
                EvidenceTransitions.Reserved);
        }

        public string PlacementKeyed(PlacementKey key) => _keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(key)).Keyed;

        public string IdentityKeyed(QualifiedIdentity identity) => _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).Keyed;
    }
}
