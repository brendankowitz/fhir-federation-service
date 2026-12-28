using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Catalog;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SQL catalog trusts no stored row it cannot re-derive, decides every reservation and transition outcome from the
/// locked read before it writes, and checks pending membership on every row a read consumes.
/// </summary>
public sealed class CatalogRulesTests
{
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-identity.1");

    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ShardAlias Unregistered = ShardAlias.Parse("z3z3");

    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [Shard("east", East), Shard("west", West)],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    private static readonly PlacementKey Key = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly PlacementKey OtherKey = PlacementKey.CreatePartition(PlacementScope.Parse("west"));
    private static readonly QualifiedIdentity Target = new(East, ResourceType.Parse("Patient"), ResourceId.Parse("p1"));
    private static readonly QualifiedIdentity Sentinel = SentinelId.New().For(Target);
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));
    private static readonly ReservationOwner OtherOwner = ReservationOwner.Parse(new string('b', 64));

    private static readonly string SentinelKeyId = Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(Sentinel)).Keyed;

    [Fact]
    public void AStoredAssignmentIsTrustedOnlyWhenItsKeyIdReHashesFromItsKey()
    {
        CatalogRules.TrustAssignment(Keys, StoredAssignmentOf(Key, East, 2, 3))
            .ShouldBe(new Assignment(Key, East, 2, 3));

        StoredAssignment swapped = StoredAssignmentOf(Key, East) with { PlacementKeyId = Convert.FromHexString(KeyId(OtherKey)) };
        Should.Throw<PlacementUnavailableException>(() => CatalogRules.TrustAssignment(Keys, swapped));
    }

    [Theory]
    [InlineData("not-hex-key")]
    [InlineData("bad alias")]
    [InlineData("zero epoch")]
    public void AStoredAssignmentThatCannotBeParsedIsUnavailable(string defect)
    {
        StoredAssignment row = StoredAssignmentOf(Key, East);
        row = defect switch
        {
            "not-hex-key" => row with { PlacementKey = [0x01, 0x02] },
            "bad alias" => row with { ShardAlias = "K7Q2!" },
            _ => row with { PlacementEpoch = 0 },
        };

        Should.Throw<PlacementUnavailableException>(() => CatalogRules.TrustAssignment(Keys, row));
    }

    [Fact]
    public void AStoredIdentityIsTrustedWithTheKeyOfItsJoinedAssignment()
    {
        CatalogIdentity trusted = CatalogRules.TrustIdentity(Keys, StoredIdentityOf(Record(Target, IdentityState.Committed), StoredAssignmentOf(Key, East)));

        trusted.Record.ShouldBe(Record(Target, IdentityState.Committed));
        trusted.KeyAssignment.ShouldBe(new Assignment(Key, East, 1, 1));
        trusted.KeyId.ShouldBe(IdentityKeyId(Target));
        trusted.Pair.ShouldBeNull();
    }

    [Theory]
    [InlineData("key id of another identity")]
    [InlineData("no joined assignment")]
    [InlineData("joined assignment of another key")]
    [InlineData("undefined state")]
    [InlineData("short owner")]
    [InlineData("committed sentinel")]
    [InlineData("retired sentinel")]
    [InlineData("control marker")]
    [InlineData("case-variant root")]
    public void AStoredIdentityThatCannotBeTrustedIsUnavailable(string defect)
    {
        StoredIdentity row = StoredIdentityOf(Record(Target, IdentityState.Committed), StoredAssignmentOf(Key, East));
        row = defect switch
        {
            "key id of another identity" => row with { IdentityKeyId = Convert.FromHexString(SentinelKeyId) },
            "no joined assignment" => row with { KeyAssignment = null },
            "joined assignment of another key" => row with { KeyAssignment = StoredAssignmentOf(OtherKey, East) },
            "undefined state" => row with { State = 9 },
            "short owner" => row with { ReservationOwner = new byte[31] },
            "committed sentinel" => RootRow(Sentinel.Id.Value, IdentityState.Committed),

            // #190: a stored retired sentinel is inconsistent data, read as unavailable, never as a retired row.
            "retired sentinel" => RootRow(Sentinel.Id.Value, IdentityState.Retired),
            "control marker" => RootRow("ixfed-c-" + new string('0', 32), IdentityState.Reserved),
            _ => RootRow("IXFED-s-" + Sentinel.Id.Value[8..], IdentityState.Reserved),
        };

        Should.Throw<PlacementUnavailableException>(() => CatalogRules.TrustIdentity(Keys, row));
    }

    [Fact]
    public void ACanonicalReservedSentinelRowIsTrustedWithoutItsPair()
    {
        IdentityRecord sentinel = Record(Sentinel, IdentityState.Reserved, ResourceKey());
        CatalogIdentity trusted = CatalogRules.TrustIdentity(Keys, StoredIdentityOf(sentinel, StoredAssignmentOf(ResourceKey(), East)));

        trusted.Record.ShouldBe(sentinel);
    }

    [Fact]
    public void ThePendingMembershipBarrierCoversEveryConsumedRowIncludingStoredKeyAssignmentsOutsideTheLocks()
    {
        StoredAssignment input = StoredAssignmentOf(Key, East);
        StoredAssignment stored = StoredAssignmentOf(OtherKey, East);
        StoredIdentity row = StoredIdentityOf(Record(Target, IdentityState.Committed, OtherKey), stored);

        IReadOnlyList<BarrierKey> keys = CatalogRules.BarrierKeys([], [input], [row]);

        keys.ShouldBe(
            [
                new BarrierKey(PlacementLockClass.Placement, KeyId(Key)),
                new BarrierKey(PlacementLockClass.Placement, KeyId(OtherKey)),
                new BarrierKey(PlacementLockClass.Identity, IdentityKeyId(Target)),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void TheBarrierChecksEveryInputKey_WhenTheReadFindsNoRowForIt()
    {
        BarrierKey key = new(PlacementLockClass.Placement, KeyId(Key));
        BarrierKey identity = new(PlacementLockClass.Identity, IdentityKeyId(Target));

        // A miss is a decision too: an unsealed attempt on the key may have written the row the read did not find.
        CatalogRules.BarrierKeys([key, identity], [], []).ShouldBe([key, identity], ignoreOrder: true);
    }

    [Fact]
    public void TheBarrierCountsEachKeyOnce_WhetherItIsAnInputOrARowRead()
    {
        StoredAssignment input = StoredAssignmentOf(Key, East);
        StoredIdentity row = StoredIdentityOf(Record(Target, IdentityState.Committed), input);
        BarrierKey[] inputs = [new(PlacementLockClass.Placement, KeyId(Key)), new(PlacementLockClass.Identity, IdentityKeyId(Target))];

        CatalogRules.BarrierKeys([.. inputs, .. inputs], [input, input], [row, row]).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(IdentityState.Reserved, IdentityState.Committed, EvidenceTransitions.Committed)]
    [InlineData(IdentityState.Committed, IdentityState.Retired, EvidenceTransitions.Retired)]
    [InlineData(IdentityState.Committed, IdentityState.Quarantined, EvidenceTransitions.Quarantined)]
    [InlineData(IdentityState.Quarantined, IdentityState.Committed, EvidenceTransitions.QuarantineCleared)]
    [InlineData(IdentityState.Quarantined, IdentityState.Retired, EvidenceTransitions.QuarantineCleared)]
    public void EachLegalSuccessorHasItsTransition(IdentityState from, IdentityState to, string transition)
    {
        CatalogRules.IsLegalSuccessor(from, to).ShouldBeTrue();
        CatalogRules.TransitionName(from, to).ShouldBe(transition);
    }

    [Theory]
    [InlineData(IdentityState.Reserved, IdentityState.Reserved)]
    [InlineData(IdentityState.Reserved, IdentityState.Retired)]
    [InlineData(IdentityState.Reserved, IdentityState.Quarantined)]
    [InlineData(IdentityState.Committed, IdentityState.Committed)]
    [InlineData(IdentityState.Committed, IdentityState.Reserved)]
    [InlineData(IdentityState.Retired, IdentityState.Committed)]
    [InlineData(IdentityState.Retired, IdentityState.Retired)]
    [InlineData(IdentityState.Quarantined, IdentityState.Quarantined)]
    [InlineData(IdentityState.Quarantined, IdentityState.Reserved)]
    public void EveryOtherStepIsIllegal(IdentityState from, IdentityState to)
    {
        CatalogRules.IsLegalSuccessor(from, to).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => CatalogRules.TransitionName(from, to));
    }

    [Fact]
    public void AFreshReservationTakesTheKeyAssignmentsEpoch()
    {
        CatalogRules.DecideReserve(Target, new Assignment(Key, East, 4, 1), null, null, SentinelKeyId, Owner, 4, Registry).ShouldBe(4);
    }

    [Fact]
    public void AReservationWithoutAKeyAssignmentIsUnavailable()
    {
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, null, null, null, SentinelKeyId, Owner, 1, Registry));
    }

    [Fact]
    public void AReservationOnAnUnregisteredShardIsUnavailable()
    {
        QualifiedIdentity unregistered = new(Unregistered, Target.Type, Target.Id);
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(unregistered, new Assignment(Key, Unregistered, 1, 1), null, null, SentinelKeyId, Owner, 1, Registry));
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(Key, Unregistered, 1, 1), null, null, SentinelKeyId, Owner, 1, Registry));
    }

    [Fact]
    public void AKeyAssignedToAnotherShardIsAShardMismatch()
    {
        Reject(() => CatalogRules.DecideReserve(Target, new Assignment(Key, West, 1, 1), null, null, SentinelKeyId, Owner, 1, Registry))
            .ShouldBe(PlacementRejectReason.ShardMismatch);
    }

    // A3.3c-2c-1: the reservation compares the epoch the claim pinned with the epoch of the key's assignment read under the
    // unit's locks. A key reassigned since the claim pinned it is a stale admission: a payload-free 503, never a fresh
    // reservation under the new epoch.
    [Fact]
    public void AReservationPinningAnotherEpoch_IsUnavailable()
    {
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(Key, East, 2, 1), null, null, SentinelKeyId, Owner, 1, Registry));
        CatalogRules.DecideReserve(Target, new Assignment(Key, East, 2, 1), null, null, SentinelKeyId, Owner, 2, Registry).ShouldBe(2);
    }

    // The epoch check comes before ShardMismatch: a key that moved shards since the claim pinned it would otherwise answer
    // a stale admission with a 409.
    [Fact]
    public void AStaleEpoch_IsUnavailable_AheadOfAShardMismatch()
    {
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(Key, West, 2, 1), null, null, SentinelKeyId, Owner, 1, Registry));
    }

    // And after the inconsistency checks: a half pair is inconsistent data whatever the epoch, and so 503 for either reason;
    // a quarantined target stays the 503 it was. A target held by another admission at the pinned epoch is the conflict.
    [Fact]
    public void AnotherAdmissionsTarget_AtThePinnedEpoch_IsStillAConflict()
    {
        CatalogIdentity row = Trusted(Record(Target, IdentityState.Committed, owner: OtherOwner, epoch: 2), keyAssignment: new Assignment(Key, East, 2, 1));
        Reject(() => CatalogRules.DecideReserve(Target, new Assignment(Key, East, 2, 1), row, null, SentinelKeyId, Owner, 2, Registry))
            .ShouldBe(PlacementRejectReason.Occupied);
    }

    [Theory]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Committed, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    public void AnotherAdmissionsTargetRowIsAConflict(IdentityState state, PlacementRejectReason reason)
    {
        CatalogIdentity row = Trusted(Record(Target, state, owner: OtherOwner));
        Reject(() => CatalogRules.DecideReserve(Target, new Assignment(Key, East, 1, 1), row, null, SentinelKeyId, Owner, 1, Registry))
            .ShouldBe(reason);
    }

    [Fact]
    public void AQuarantinedTargetRowIsUnavailableEvenWhenTheKeyIsAssignedElsewhere()
    {
        CatalogIdentity row = Trusted(Record(Target, IdentityState.Quarantined, owner: OtherOwner));
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(Key, West, 1, 1), row, null, SentinelKeyId, Owner, 1, Registry));
    }

    [Theory]
    [InlineData("stored key assigned to another shard")]
    [InlineData("stored key at another epoch")]
    [InlineData("stored key's shard unregistered")]
    public void ATargetRowThatDisagreesWithItsStoredKeyIsUnavailableAheadOfEveryConflict(string defect)
    {
        Assignment stored = defect switch
        {
            "stored key assigned to another shard" => new Assignment(Key, West, 1, 1),
            "stored key at another epoch" => new Assignment(Key, East, 2, 1),
            _ => new Assignment(Key, Unregistered, 1, 1),
        };
        CatalogIdentity row = new(IdentityKeyId(Target), Record(Target, IdentityState.Committed, owner: OtherOwner), stored, null);

        // The key's own assignment names another shard: a consistent row would be a ShardMismatch.
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(Key, West, 1, 1), row, null, SentinelKeyId, Owner, 1, Registry));
    }

    [Fact]
    public void ACompletePairIsAConflictNotAHalfPair()
    {
        Assignment assignment = new(ResourceKey(), East, 1, 1);
        CatalogIdentity target = Trusted(Record(Target, IdentityState.Committed, ResourceKey()), new CatalogPair(SentinelKeyId, Owner), assignment);
        CatalogIdentity sentinel = Trusted(Record(Sentinel, IdentityState.Reserved, ResourceKey()), keyAssignment: assignment);

        Reject(() => CatalogRules.DecideReserve(Target, assignment, target, sentinel, SentinelKeyId, Owner, 1, Registry))
            .ShouldBe(PlacementRejectReason.Occupied);
    }

    // #190: a complete pair already held, its sentinel Reserved with the target row's key, owner and epoch and the pair
    // row naming it, takes the target's ordinary outcome and writes nothing: Retired for a retired target, Occupied for a
    // reserved one, never the half-pair 503.
    [Theory]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    public void ACompletePairTakesItsTargetsOutcome(IdentityState state, PlacementRejectReason reason)
    {
        Assignment assignment = new(ResourceKey(), East, 1, 1);
        CatalogIdentity target = Trusted(
            Record(Target, state, ResourceKey(), owner: OtherOwner), new CatalogPair(SentinelKeyId, OtherOwner), assignment);
        CatalogIdentity sentinel = Trusted(Record(Sentinel, IdentityState.Reserved, ResourceKey(), owner: OtherOwner), keyAssignment: assignment);

        Reject(() => CatalogRules.DecideReserve(Target, assignment, target, sentinel, SentinelKeyId, Owner, 1, Registry))
            .ShouldBe(reason);
    }

    [Theory]
    [InlineData("sentinel without target")]
    [InlineData("sentinel with another owner")]
    [InlineData("sentinel at another epoch")]
    [InlineData("sentinel with another key")]
    [InlineData("pair row missing")]
    [InlineData("pair row naming another sentinel")]
    [InlineData("pair row with another owner")]
    [InlineData("own target without sentinel")]
    [InlineData("own retired target without sentinel")]
    public void AHalfPairIsUnavailableAheadOfEveryConflict(string defect)
    {
        PlacementKey key = ResourceKey();
        Assignment assignment = new(key, East, 1, 1);
        CatalogIdentity? target = Trusted(Record(Target, IdentityState.Committed, key), new CatalogPair(SentinelKeyId, Owner), assignment);
        CatalogIdentity? sentinel = Trusted(Record(Sentinel, IdentityState.Reserved, key), keyAssignment: assignment);
        switch (defect)
        {
            case "sentinel without target":
                target = null;
                break;
            case "sentinel with another owner":
                sentinel = sentinel with { Record = Record(Sentinel, IdentityState.Reserved, key, owner: OtherOwner) };
                break;
            case "sentinel at another epoch":
                sentinel = sentinel with { Record = Record(Sentinel, IdentityState.Reserved, key, epoch: 2) };
                break;
            case "sentinel with another key":
                // #190: the sentinel found at sentinel.For(target) carries a resource key other than its target's.
                PlacementKey other = PlacementKey.CreateResource(PlacementScope.Parse("east"), Target.Type, ResourceId.Parse("p2"));
                sentinel = Trusted(Record(Sentinel, IdentityState.Reserved, other), keyAssignment: new Assignment(other, East, 1, 1));
                break;
            case "pair row missing":
                target = target with { Pair = null };
                break;
            case "pair row naming another sentinel":
                target = target with { Pair = new CatalogPair(new string('0', 64), Owner) };
                break;
            case "pair row with another owner":
                target = target with { Pair = new CatalogPair(SentinelKeyId, OtherOwner) };
                break;
            case "own target without sentinel":
                sentinel = null;
                break;
            default:
                target = target with { Record = Record(Target, IdentityState.Retired, key), Pair = null };
                sentinel = null;
                break;
        }

        // The key is assigned elsewhere too, so a consistent read would be a ShardMismatch.
        Should.Throw<PlacementUnavailableException>(
            () => CatalogRules.DecideReserve(Target, new Assignment(key, West, 1, 1), target, sentinel, SentinelKeyId, Owner, 1, Registry));
    }

    [Fact]
    public void ATransitionThatMatchesTheLockedRowSucceedsFromItsHead()
    {
        IdentityRecord expected = Record(Target, IdentityState.Reserved);
        CatalogRules.DecideTransition(expected, Trusted(expected), 1, Registry).ShouldBe(1);
    }

    [Theory]
    [InlineData("row absent")]
    [InlineData("head absent")]
    [InlineData("stored key assigned to another shard")]
    [InlineData("stored key at another epoch")]
    [InlineData("stored key's shard unregistered")]
    [InlineData("row now quarantined")]
    public void ATransitionOnAnInconsistentOrQuarantinedRowIsUnavailable(string defect)
    {
        IdentityRecord expected = Record(Target, IdentityState.Committed);
        CatalogIdentity? current = Trusted(expected);
        long? head = 2;
        switch (defect)
        {
            case "row absent":
                current = null;
                break;
            case "head absent":
                head = null;
                break;
            case "stored key assigned to another shard":
                current = new CatalogIdentity(current.KeyId, expected, new Assignment(Key, West, 1, 1), null);
                break;
            case "stored key at another epoch":
                current = new CatalogIdentity(current.KeyId, expected, new Assignment(Key, East, 2, 1), null);
                break;
            case "stored key's shard unregistered":
                QualifiedIdentity unregistered = new(Unregistered, Target.Type, Target.Id);
                expected = Record(unregistered, IdentityState.Committed);
                current = new CatalogIdentity(IdentityKeyId(unregistered), expected, new Assignment(Key, Unregistered, 1, 1), null);
                break;
            default:
                current = current with { Record = Record(Target, IdentityState.Quarantined) };
                break;
        }

        Should.Throw<PlacementUnavailableException>(() => CatalogRules.DecideTransition(expected, current, head, Registry));
    }

    [Theory]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    public void ATransitionOnAChangedRowIsAConflict(IdentityState now, PlacementRejectReason reason)
    {
        IdentityRecord expected = Record(Target, IdentityState.Committed);
        CatalogIdentity current = Trusted(Record(Target, now));

        Reject(() => CatalogRules.DecideTransition(expected, current, 2, Registry)).ShouldBe(reason);
    }

    [Fact]
    public void ATransitionExpectingAnotherOwnerIsAConflict()
    {
        IdentityRecord expected = Record(Target, IdentityState.Committed, owner: OtherOwner);
        Reject(() => CatalogRules.DecideTransition(expected, Trusted(Record(Target, IdentityState.Committed)), 2, Registry))
            .ShouldBe(PlacementRejectReason.Occupied);
    }

    private static PlacementRejectReason Reject(Action action) => Should.Throw<PlacementConflictException>(action).Reason;

    private static ShardOptions Shard(string id, ShardAlias alias) => new()
    {
        Id = id,
        Alias = alias.Value,
        BaseUrl = $"https://{id}.example/fhir",
        Profile = "MicrosoftFhirServer",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
    };

    private static PlacementKey ResourceKey() => PlacementKey.CreateResource(PlacementScope.Parse("east"), Target.Type, Target.Id);

    private static IdentityRecord Record(
        QualifiedIdentity identity, IdentityState state, PlacementKey? key = null, ReservationOwner? owner = null, long epoch = 1) =>
        new(identity, key ?? Key, epoch, state, owner ?? Owner);

    private static CatalogIdentity Trusted(IdentityRecord record, CatalogPair? pair = null, Assignment? keyAssignment = null) =>
        new(IdentityKeyId(record.Identity), record, keyAssignment ?? new Assignment(record.PlacementKey, record.Identity.ShardAlias, 1, 1), pair);

    private static string KeyId(PlacementKey key) => Keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(key)).Keyed;

    private static string IdentityKeyId(QualifiedIdentity identity) => Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).Keyed;

    private static StoredAssignment StoredAssignmentOf(PlacementKey key, ShardAlias alias, long epoch = 1, long version = 1) =>
        new(Convert.FromHexString(KeyId(key)), Convert.FromHexString(key.Value), alias.Value, epoch, version);

    private static StoredIdentity StoredIdentityOf(IdentityRecord record, StoredAssignment keyAssignment) =>
        new(
            Convert.FromHexString(IdentityKeyId(record.Identity)),
            record.Identity.ShardAlias.Value,
            record.Identity.Type.Value,
            record.Identity.Id.Value,
            Convert.FromHexString(KeyId(record.PlacementKey)),
            record.PlacementEpoch,
            (byte)record.State,
            Convert.FromHexString(record.ReservationOwner.Value),
            keyAssignment,
            null);

    // A stored row in the reserved root, with a key id re-hashed from its own name and a partition key any identity may
    // carry, so only the root rule can refuse it.
    private static StoredIdentity RootRow(string id, IdentityState state)
    {
        QualifiedIdentity identity = new(East, Target.Type, ResourceId.Parse(id));
        StoredAssignment assignment = StoredAssignmentOf(Key, East);
        return new StoredIdentity(
            Convert.FromHexString(Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).Keyed),
            East.Value,
            Target.Type.Value,
            id,
            assignment.PlacementKeyId,
            1,
            (byte)state,
            Convert.FromHexString(Owner.Value),
            assignment,
            null);
    }
}
