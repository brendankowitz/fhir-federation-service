using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ShardRouterTests
{
    private static readonly ShardRegistry Registry = PlacementSeedTests.ThreeShards();
    private static readonly ActivationVersion CatalogBase = new(Guid.NewGuid(), 7);
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly ShardAlias Unknown = ShardAlias.Parse("zzzz");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Organization = ResourceType.Parse("Organization");
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");
    private static readonly ResourceId A1 = ResourceId.Parse("A1");
    private static readonly ResourceId O1 = ResourceId.Parse("O1");
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));

    // Patient is placed by its own id; Organization shares one placement per scope; Observation is not allowlisted.
    private static readonly PlacementPolicy Policy = new(
        1,
        PlacementPolicyTests.Rules((Patient, PlacementRule.IdHash), (Organization, PlacementRule.Partition)));

    private static readonly PlacementKey PatientKey = PlacementKeyTests.Resource("east", "Patient", "A1");
    private static readonly PlacementKey OtherPatientKey = PlacementKeyTests.Resource("west", "Patient", "A1");
    private static readonly PlacementKey EastPartition = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly PlacementKey WestPartition = PlacementKey.CreatePartition(PlacementScope.Parse("west"));
    private static readonly PlacementKey NorthPartition = PlacementKey.CreatePartition(PlacementScope.Parse("north"));

    private static readonly QualifiedIdentity PatientOnEast = new(East, Patient, A1);
    private static readonly QualifiedIdentity PatientOnWest = new(West, Patient, A1);
    private static readonly QualifiedIdentity OrganizationOnEast = new(East, Organization, O1);
    private static readonly QualifiedIdentity OrganizationOnWest = new(West, Organization, O1);

    private readonly ShardRouter _router = new(Registry, Policy);

    // ---- Allowlist (ruling R1) ----

    public static TheoryData<PlacementInput> UnsupportedInputs => new()
    {
        new CreatePlacement(Observation, A1, EastPartition, RequestedShard: null),
        new ReplacePlacement(new QualifiedIdentity(East, Observation, A1), EastPartition),
        new DeletePlacement(new QualifiedIdentity(East, Observation, A1)),
    };

    [Theory]
    [MemberData(nameof(UnsupportedInputs))]
    public void TypeOutsideThePolicy_IsUnsupported_BeforeAnyOtherCheck(PlacementInput input)
    {
        // The snapshot is stale and unrelated: the allowlist check comes first.
        RoutingSnapshot snapshot = Snapshot(new DeletePlacement(PatientOnEast), registryVersion: new string('f', 64), generation: 9);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.UnsupportedType));
    }

    public static TheoryData<PlacementInput> MismatchedKindInputs => new()
    {
        new CreatePlacement(Patient, A1, EastPartition, RequestedShard: null),
        new CreatePlacement(Organization, O1, PlacementKeyTests.Resource("east", "Organization", "O1"), RequestedShard: null),
        new ReplacePlacement(PatientOnEast, EastPartition),
        new ReplacePlacement(OrganizationOnEast, PlacementKeyTests.Resource("east", "Organization", "O1")),
    };

    [Theory]
    [MemberData(nameof(MismatchedKindInputs))]
    public void KeyKindThatDoesNotMatchTheTypesRule_IsRejected(PlacementInput input)
    {
        Resolve(input, Snapshot(input)).ShouldBe(new Reject(PlacementRejectReason.KeyKindMismatch));
    }

    // ---- Snapshot pinning ----

    [Fact]
    public void SnapshotForAnotherQuery_IsAMismatch()
    {
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot snapshot = Snapshot(new DeletePlacement(PatientOnWest), [Assigned(PatientKey, East)], [Committed(PatientOnEast, PatientKey)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.SnapshotMismatch));
    }

    [Fact]
    public void SnapshotForAnEqualQuery_IsAccepted()
    {
        RoutingSnapshot snapshot = Snapshot(
            new DeletePlacement(new QualifiedIdentity(East, Patient, ResourceId.Parse("A1"))),
            [Assigned(PatientKey, East)],
            [Committed(PatientOnEast, PatientKey)]);

        Resolve(new DeletePlacement(PatientOnEast), snapshot).ShouldBeOfType<Target>();
    }

    [Theory]
    [InlineData("registry version")]
    [InlineData("generation")]
    [InlineData("policy version")]
    public void SnapshotPinnedToOtherRoutingState_IsAMismatch(string drift)
    {
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(PatientKey, East)],
            [Committed(PatientOnEast, PatientKey)],
            registryVersion: drift == "registry version" ? new string('f', 64) : null,
            generation: drift == "generation" ? 2 : 1,
            policyVersion: drift == "policy version" ? 2 : 1);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.SnapshotMismatch));
    }

    [Fact]
    public void PolicyVersion_IsTheRoutersPolicyVersion()
    {
        var router = new ShardRouter(Registry, new PlacementPolicy(2, PlacementPolicyTests.Rules((Patient, PlacementRule.IdHash))));
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(PatientKey, East)], [Committed(PatientOnEast, PatientKey)], policyVersion: 2);

        router.Resolve(input, snapshot).ShouldBe(new Target(East, 1, 1));
        _router.Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.SnapshotMismatch));
    }

    // ---- Replace and delete ----

    [Fact]
    public void Delete_OfACommittedIdentity_TargetsItsAssignedShard()
    {
        var input = new DeletePlacement(PatientOnEast);

        Resolve(input, Snapshot(input, [Assigned(PatientKey, East)], [Committed(PatientOnEast, PatientKey)]))
            .ShouldBe(new Target(East, 1, 1));
    }

    [Fact]
    public void Replace_WithTheStoredKey_TargetsItsAssignedShardAndEpoch()
    {
        var input = new ReplacePlacement(OrganizationOnEast, EastPartition);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(EastPartition, East, epoch: 3)], [Committed(OrganizationOnEast, EastPartition, epoch: 3)]);

        Resolve(input, snapshot).ShouldBe(new Target(East, 1, 3));
    }

    [Fact]
    public void Delete_WithoutAnIdentity_IsMissingIdentity()
    {
        var input = new DeletePlacement(PatientOnEast);

        Resolve(input, Snapshot(input, [Assigned(PatientKey, East)])).ShouldBe(new Reject(PlacementRejectReason.MissingIdentity));
    }

    [Fact]
    public void SameTypeAndIdOnAnotherShard_IsADifferentIdentity()
    {
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot onlyWest = Snapshot(input, [Assigned(OtherPatientKey, West)], [Committed(PatientOnWest, OtherPatientKey)]);

        Resolve(input, onlyWest).ShouldBe(new Reject(PlacementRejectReason.MissingIdentity));
    }

    [Fact]
    public void SameTypeAndIdOnTwoShards_EachResolvesToItsOwnPlacement()
    {
        Assignment[] assignments = [Assigned(PatientKey, East), Assigned(OtherPatientKey, West, epoch: 2)];
        IdentityRecord[] identities = [Committed(PatientOnEast, PatientKey), Committed(PatientOnWest, OtherPatientKey, epoch: 2)];
        var east = new DeletePlacement(PatientOnEast);
        var west = new DeletePlacement(PatientOnWest);

        Resolve(east, Snapshot(east, assignments, identities)).ShouldBe(new Target(East, 1, 1));
        Resolve(west, Snapshot(west, assignments, identities)).ShouldBe(new Target(West, 1, 2));
    }

    [Fact]
    public void DuplicateIdentityRows_AreAmbiguous_NeverTheFirst()
    {
        var input = new DeletePlacement(PatientOnEast);
        IdentityRecord row = Committed(PatientOnEast, PatientKey);

        Resolve(input, Snapshot(input, [Assigned(PatientKey, East)], [row, row]))
            .ShouldBe(new Reject(PlacementRejectReason.AmbiguousIdentity));
    }

    [Theory]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    [InlineData(IdentityState.Quarantined, PlacementRejectReason.Quarantined)]
    public void ReplaceOrDelete_OfAnIdentityThatIsNotCommitted_IsRejected(IdentityState state, PlacementRejectReason reason)
    {
        IdentityRecord row = new(PatientOnEast, PatientKey, 1, state, Owner);
        var delete = new DeletePlacement(PatientOnEast);
        var replace = new ReplacePlacement(PatientOnEast, PatientKey);

        Resolve(delete, Snapshot(delete, [Assigned(PatientKey, East)], [row])).ShouldBe(new Reject(reason));
        Resolve(replace, Snapshot(replace, [Assigned(PatientKey, East)], [row])).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Replace_WithAKeyOtherThanTheStoredKey_IsKeyChanged()
    {
        var input = new ReplacePlacement(OrganizationOnEast, WestPartition);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, East), Assigned(WestPartition, East)],
            [Committed(OrganizationOnEast, EastPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.KeyChanged));
    }

    [Fact]
    public void ExistingIdentityWithoutAnAssignment_IsMissingAssignment_NotUnassigned()
    {
        var input = new DeletePlacement(PatientOnEast);

        Resolve(input, Snapshot(input, identities: [Committed(PatientOnEast, PatientKey)]))
            .ShouldBe(new Reject(PlacementRejectReason.MissingAssignment));
    }

    [Fact]
    public void ExistingIdentityWithTwoAssignments_IsAmbiguousAssignment()
    {
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(PatientKey, East), Assigned(PatientKey, West)], [Committed(PatientOnEast, PatientKey)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.AmbiguousAssignment));
    }

    [Fact]
    public void QualifiedReplaceOrDeleteOnAnUnregisteredAlias_IsUnknownRequestedShard()
    {
        var identity = new QualifiedIdentity(Unknown, Patient, A1);
        PlacementInput[] inputs = [new DeletePlacement(identity), new ReplacePlacement(identity, PatientKey)];

        foreach (PlacementInput input in inputs)
        {
            // Whether or not the snapshot holds a row for the identity, the alias came from the caller (404).
            Resolve(input, Snapshot(input, [Assigned(PatientKey, Unknown)], [Committed(identity, PatientKey)]))
                .ShouldBe(new Reject(PlacementRejectReason.UnknownRequestedShard));
            Resolve(input, Snapshot(input)).ShouldBe(new Reject(PlacementRejectReason.UnknownRequestedShard));
        }
    }

    [Fact]
    public void AssignmentToAShardOutsideTheRegistry_IsUnknownShard()
    {
        var input = new DeletePlacement(PatientOnEast);

        Resolve(input, Snapshot(input, [Assigned(PatientKey, Unknown)], [Committed(PatientOnEast, PatientKey)]))
            .ShouldBe(new Reject(PlacementRejectReason.UnknownShard));
    }

    [Fact]
    public void IdentityOnAShardOtherThanItsAssignment_IsAssignmentShardDrift_NotShardMismatch()
    {
        var delete = new DeletePlacement(PatientOnEast);
        var replace = new ReplacePlacement(PatientOnEast, PatientKey);
        Assignment[] assignedElsewhere = [Assigned(PatientKey, West)];
        IdentityRecord[] identities = [Committed(PatientOnEast, PatientKey)];

        Resolve(delete, Snapshot(delete, assignedElsewhere, identities)).ShouldBe(new Reject(PlacementRejectReason.AssignmentShardDrift));
        Resolve(replace, Snapshot(replace, assignedElsewhere, identities)).ShouldBe(new Reject(PlacementRejectReason.AssignmentShardDrift));
    }

    public static TheoryData<IdentityState, Assignment[], PlacementRejectReason> UntrustedRowsBehindARequestConflict => new()
    {
        // Without the row check first, a reserved row would be Occupied (409) and a retired one Retired (410).
        { IdentityState.Reserved, [Assigned(PatientKey, West)], PlacementRejectReason.AssignmentShardDrift },
        { IdentityState.Reserved, [], PlacementRejectReason.MissingAssignment },
        { IdentityState.Reserved, [Assigned(PatientKey, East), Assigned(PatientKey, West)], PlacementRejectReason.AmbiguousAssignment },
        { IdentityState.Reserved, [Assigned(PatientKey, East, epoch: 2)], PlacementRejectReason.EpochMismatch },
        { IdentityState.Retired, [Assigned(PatientKey, West)], PlacementRejectReason.AssignmentShardDrift },
        { IdentityState.Quarantined, [Assigned(PatientKey, West)], PlacementRejectReason.AssignmentShardDrift },
        { IdentityState.Quarantined, [], PlacementRejectReason.MissingAssignment },
    };

    [Theory]
    [MemberData(nameof(UntrustedRowsBehindARequestConflict))]
    public void ReplaceOrDelete_OfARowThatDisagreesWithItsAssignment_FailsClosedBeforeItsState(
        IdentityState state,
        Assignment[] assignments,
        PlacementRejectReason reason)
    {
        IdentityRecord row = new(PatientOnEast, PatientKey, 1, state, Owner);
        var delete = new DeletePlacement(PatientOnEast);
        var replace = new ReplacePlacement(PatientOnEast, PatientKey);

        Resolve(delete, Snapshot(delete, assignments, [row])).ShouldBe(new Reject(reason));
        Resolve(replace, Snapshot(replace, assignments, [row])).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Replace_WithAChangedKeyOnADriftedRow_IsAssignmentShardDrift_NotKeyChanged()
    {
        var input = new ReplacePlacement(PatientOnEast, OtherPatientKey);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(PatientKey, West), Assigned(OtherPatientKey, East)],
            [Committed(PatientOnEast, PatientKey)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.AssignmentShardDrift));
    }

    [Fact]
    public void IdentityEpochOtherThanItsAssignment_IsEpochMismatch()
    {
        var input = new DeletePlacement(PatientOnEast);

        Resolve(input, Snapshot(input, [Assigned(PatientKey, East, epoch: 2)], [Committed(PatientOnEast, PatientKey, epoch: 1)]))
            .ShouldBe(new Reject(PlacementRejectReason.EpochMismatch));
    }

    // ---- Create ----

    [Fact]
    public void Create_OfANewKeyWithoutAnAssignment_IsUnassigned_NeverATarget()
    {
        // The seed would propose a shard, but only a persisted assignment can produce a Target.
        var input = new CreatePlacement(Patient, A1, PatientKey, RequestedShard: null);

        Resolve(input, Snapshot(input)).ShouldBe(new Reject(PlacementRejectReason.Unassigned));
    }

    [Fact]
    public void Create_RequestedOnAFreeShardWithoutAnAssignment_IsUnassigned()
    {
        var input = new CreatePlacement(Patient, A1, PatientKey, East);

        Resolve(input, Snapshot(input, identities: [Committed(PatientOnWest, OtherPatientKey)]))
            .ShouldBe(new Reject(PlacementRejectReason.Unassigned));
    }

    [Theory]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Committed, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    [InlineData(IdentityState.Quarantined, PlacementRejectReason.Quarantined)]
    public void Create_RequestedOnAnOccupiedShardWithoutAnAssignment_IsRejected(IdentityState state, PlacementRejectReason reason)
    {
        // The held row's own key is assigned to its shard, so the row is trusted and the conflict is the request's.
        var input = new CreatePlacement(Patient, A1, PatientKey, East);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(OtherPatientKey, East)],
            [new IdentityRecord(PatientOnEast, OtherPatientKey, 1, state, Owner)]);

        Resolve(input, snapshot).ShouldBe(new Reject(reason));
    }

    public static TheoryData<Assignment[], PlacementRejectReason> UntrustedRequestedRows => new()
    {
        { [Assigned(OtherPatientKey, West)], PlacementRejectReason.AssignmentShardDrift },
        { [], PlacementRejectReason.MissingAssignment },
    };

    [Theory]
    [MemberData(nameof(UntrustedRequestedRows))]
    public void Create_RequestedOntoARowThatDisagreesWithItsAssignment_FailsClosed_NotOccupied(
        Assignment[] assignments,
        PlacementRejectReason reason)
    {
        var input = new CreatePlacement(Patient, A1, PatientKey, East);
        RoutingSnapshot snapshot = Snapshot(input, assignments, [new IdentityRecord(PatientOnEast, OtherPatientKey, 1, IdentityState.Reserved, Owner)]);

        Resolve(input, snapshot).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Create_ForAnAssignedKey_TargetsTheAssignedShard()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(EastPartition, West, epoch: 4), Assigned(WestPartition, East)]);

        Resolve(input, snapshot).ShouldBe(new Target(West, 1, 4));
    }

    [Fact]
    public void Create_RequestedOnTheAssignedShard_TargetsIt()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, West);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, West)])).ShouldBe(new Target(West, 1, 1));
    }

    [Fact]
    public void Create_RequestedOnAShardThatDoesNotOwnTheKey_IsShardMismatch()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, East);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, West)])).ShouldBe(new Reject(PlacementRejectReason.ShardMismatch));
    }

    [Fact]
    public void Create_RequestedOntoAConsistentRowOnANonOwner_IsShardMismatch()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, West), Assigned(WestPartition, East)],
            [Committed(OrganizationOnEast, WestPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.ShardMismatch));
    }

    [Fact]
    public void Create_RequestedOntoADriftedRowOnANonOwner_IsAssignmentShardDrift_NotShardMismatch()
    {
        // The requested row's own key is assigned to West, not East: the persisted rows disagree before the request does.
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, West), Assigned(WestPartition, West)],
            [Committed(OrganizationOnEast, WestPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.AssignmentShardDrift));
    }

    [Theory]
    [InlineData("drift")]
    [InlineData("missing")]
    [InlineData("epoch")]
    public void Create_RequestedOnANonOwner_WithAFreeRequestAndAnUntrustedOwnerRow_FailsClosed_NotShardMismatch(string fault)
    {
        // East is free, but the owner's exact row on West disagrees with its own key's assignment. That inconsistency
        // is in the snapshot and must not be masked by the request's wrong shard.
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        (Assignment[] ownerRowKey, IdentityRecord ownerRow, PlacementRejectReason reason) = fault switch
        {
            "drift" => ([Assigned(WestPartition, East)], Committed(OrganizationOnWest, WestPartition), PlacementRejectReason.AssignmentShardDrift),
            "missing" => (Array.Empty<Assignment>(), Committed(OrganizationOnWest, WestPartition), PlacementRejectReason.MissingAssignment),
            _ => ([Assigned(WestPartition, West, epoch: 2)], Committed(OrganizationOnWest, WestPartition), PlacementRejectReason.EpochMismatch),
        };
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(EastPartition, West), .. ownerRowKey], [ownerRow]);

        Resolve(input, snapshot).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Create_RequestedOnANonOwner_WithAFreeRequestAndAConsistentOwnerRow_IsShardMismatch()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, West), Assigned(WestPartition, West)],
            [Committed(OrganizationOnWest, WestPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.ShardMismatch));
    }

    [Fact]
    public void Create_RequestedOntoAQuarantinedRowOnANonOwner_WithAFreeOwner_IsQuarantined_NotShardMismatch()
    {
        // East is requested but West owns the key; East's exact row is trusted (WestPartition is assigned East) and
        // quarantined. The quarantine is reported ahead of the wrong shard, so no 409 answers for a quarantined row.
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, West), Assigned(WestPartition, East)],
            [QuarantinedRow(OrganizationOnEast, WestPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.Quarantined));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Create_RequestedOnANonOwner_WithAQuarantinedOwnerRow_IsQuarantined_NotShardMismatch(bool requestedHeld)
    {
        // West owns the key and its exact row is trusted and quarantined; East is requested and is either free or
        // held by a trusted committed row (stored under NorthPartition, which is assigned East). Either way the
        // quarantine is reported ahead of the wrong shard.
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        IdentityRecord[] rows = requestedHeld
            ? [QuarantinedRow(OrganizationOnWest, WestPartition), Committed(OrganizationOnEast, NorthPartition)]
            : [QuarantinedRow(OrganizationOnWest, WestPartition)];
        RoutingSnapshot snapshot = Snapshot(
            input,
            [Assigned(EastPartition, West), Assigned(WestPartition, West), Assigned(NorthPartition, East)],
            rows);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.Quarantined));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Create_OnANonOwner_WithOneQuarantinedAndOneUntrustedDestination_FailsClosed_NotQuarantined(bool requestedQuarantined)
    {
        // Trust is judged for both destinations before any state: an untrusted row is a 503 for persisted
        // inconsistency, never masked by a quarantine on the other destination.
        var input = new CreatePlacement(Organization, O1, EastPartition, East);
        // Either the requested row is quarantined and the owner's row drifted, or the other way round.
        RoutingSnapshot snapshot = requestedQuarantined
            ? Snapshot(
                input,
                [Assigned(EastPartition, West), Assigned(WestPartition, East)],
                [QuarantinedRow(OrganizationOnEast, WestPartition), Committed(OrganizationOnWest, WestPartition)])
            : Snapshot(
                input,
                [Assigned(EastPartition, West), Assigned(WestPartition, West)],
                [Committed(OrganizationOnEast, WestPartition), QuarantinedRow(OrganizationOnWest, WestPartition)]);

        Resolve(input, snapshot).ShouldBe(new Reject(PlacementRejectReason.AssignmentShardDrift));
    }

    [Fact]
    public void Create_RequestedOnAShardOutsideTheRegistry_IsUnknownRequestedShard()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, Unknown);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, West)])).ShouldBe(new Reject(PlacementRejectReason.UnknownRequestedShard));
        Resolve(input, Snapshot(input)).ShouldBe(new Reject(PlacementRejectReason.UnknownRequestedShard));

        // The caller's alias is judged first, even when the key's own persisted assignment is also on an unknown shard.
        Resolve(input, Snapshot(input, [Assigned(EastPartition, Unknown)])).ShouldBe(new Reject(PlacementRejectReason.UnknownRequestedShard));
    }

    [Fact]
    public void Create_ForAKeyAssignedOutsideTheRegistry_IsUnknownShard()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, Unknown)])).ShouldBe(new Reject(PlacementRejectReason.UnknownShard));
    }

    [Fact]
    public void Create_ForAKeyWithTwoAssignments_IsAmbiguousAssignment()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, West), Assigned(EastPartition, East)]))
            .ShouldBe(new Reject(PlacementRejectReason.AmbiguousAssignment));
    }

    [Theory]
    [InlineData(IdentityState.Reserved, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Committed, PlacementRejectReason.Occupied)]
    [InlineData(IdentityState.Retired, PlacementRejectReason.Retired)]
    [InlineData(IdentityState.Quarantined, PlacementRejectReason.Quarantined)]
    public void Create_OntoAnOccupiedDestination_IsRejected(IdentityState state, PlacementRejectReason reason)
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(EastPartition, East)], [new IdentityRecord(OrganizationOnEast, EastPartition, 1, state, Owner)]);

        Resolve(input, snapshot).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Quarantined_IsAStableRouterReason_NeverACatalogConflict()
    {
        // Mapped to 503 by the host, so it must never be confused with Occupied (409) or Retired (410).
        ((int)PlacementRejectReason.Quarantined).ShouldBe(16);
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementConflictException(PlacementRejectReason.Quarantined));
    }

    public static TheoryData<Assignment[], PlacementRejectReason> UntrustedOwnerDestinationRows => new()
    {
        // The owner's destination row is stored under WestPartition, whose assignment does not put it on East.
        { [Assigned(EastPartition, East), Assigned(WestPartition, West)], PlacementRejectReason.AssignmentShardDrift },
        { [Assigned(EastPartition, East)], PlacementRejectReason.MissingAssignment },
        { [Assigned(EastPartition, East), Assigned(WestPartition, East, epoch: 2)], PlacementRejectReason.EpochMismatch },
    };

    [Theory]
    [MemberData(nameof(UntrustedOwnerDestinationRows))]
    public void Create_OntoAnOwnerDestinationRowThatDisagreesWithItsAssignment_FailsClosed_NotOccupied(
        Assignment[] assignments,
        PlacementRejectReason reason)
    {
        var routed = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);
        var qualified = new CreatePlacement(Organization, O1, EastPartition, East);
        IdentityRecord[] identities = [Committed(OrganizationOnEast, WestPartition)];

        Resolve(routed, Snapshot(routed, assignments, identities)).ShouldBe(new Reject(reason));
        Resolve(qualified, Snapshot(qualified, assignments, identities)).ShouldBe(new Reject(reason));
    }

    [Fact]
    public void Create_OntoADestinationWithDuplicateRows_IsAmbiguousIdentity()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);
        IdentityRecord row = Committed(OrganizationOnEast, EastPartition);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, East)], [row, row]))
            .ShouldBe(new Reject(PlacementRejectReason.AmbiguousIdentity));
    }

    [Fact]
    public void Create_IgnoresTheSameTypeAndIdOnAnotherShard()
    {
        var input = new CreatePlacement(Organization, O1, EastPartition, RequestedShard: null);
        IdentityRecord elsewhere = Committed(new QualifiedIdentity(West, Organization, O1), WestPartition);

        Resolve(input, Snapshot(input, [Assigned(EastPartition, East)], [elsewhere])).ShouldBe(new Target(East, 1, 1));
    }

    // ---- Purity ----

    [Fact]
    public void Resolve_IsPure_AndLeavesTheSnapshotUnchanged()
    {
        var input = new DeletePlacement(PatientOnEast);
        RoutingSnapshot snapshot = Snapshot(input, [Assigned(PatientKey, East)], [Committed(PatientOnEast, PatientKey)]);
        Assignment[] assignmentsBefore = [.. snapshot.Assignments];
        IdentityRecord[] identitiesBefore = [.. snapshot.Identities];

        PlacementDecision first = Resolve(input, snapshot);
        PlacementDecision second = Resolve(input, snapshot);

        second.ShouldBe(first);
        new ShardRouter(Registry, Policy).Resolve(input, snapshot).ShouldBe(first);
        snapshot.Assignments.ShouldBe(assignmentsBefore);
        snapshot.Identities.ShouldBe(identitiesBefore);
    }

    [Fact]
    public void Resolve_RejectsNullArguments()
    {
        var input = new DeletePlacement(PatientOnEast);

        Should.Throw<ArgumentNullException>(() => _router.Resolve(null!, Snapshot(input)));
        Should.Throw<ArgumentNullException>(() => _router.Resolve(input, null!));
        Should.Throw<ArgumentNullException>(() => new ShardRouter(null!, Policy));
        Should.Throw<ArgumentNullException>(() => new ShardRouter(Registry, null!));
    }

    private PlacementDecision Resolve(PlacementInput input, RoutingSnapshot snapshot) => _router.Resolve(input, snapshot);

    private static RoutingSnapshot Snapshot(
        PlacementInput query,
        IEnumerable<Assignment>? assignments = null,
        IEnumerable<IdentityRecord>? identities = null,
        string? registryVersion = null,
        long generation = 1,
        int policyVersion = 1) =>
        new(registryVersion ?? Registry.Version, generation, policyVersion, CatalogBase, query, [.. assignments ?? []], [.. identities ?? []]);

    private static Assignment Assigned(PlacementKey key, ShardAlias alias, long epoch = 1) => new(key, alias, epoch, Version: 1);

    private static IdentityRecord Committed(QualifiedIdentity identity, PlacementKey key, long epoch = 1) =>
        new(identity, key, epoch, IdentityState.Committed, Owner);

    private static IdentityRecord QuarantinedRow(QualifiedIdentity identity, PlacementKey key) =>
        new(identity, key, 1, IdentityState.Quarantined, Owner);
}
