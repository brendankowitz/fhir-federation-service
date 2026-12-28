using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The freeze-time catalog read-back's pure rules: the stored rows must be exactly the rows the unit's catalog writes
/// recorded, field for field and row for row, and the recorded writes exactly what the unit's Placement-stream changes say
/// it wrote. The read is planned in batches that stay under SQL Server's 2,100-parameter limit.
/// </summary>
public sealed class CatalogReadBackTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly PlacementKey Key = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly QualifiedIdentity Created = new(East, ResourceType.Parse("Patient"), ResourceId.Parse("p1"));
    private static readonly QualifiedIdentity Sentinel = SentinelId.New().For(Created);
    private static readonly QualifiedIdentity Existing = new(East, ResourceType.Parse("Patient"), ResourceId.Parse("p2"));
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(new string('a', 64));

    private static readonly string PlacementKeyId = new('1', 64);
    private static readonly string CreatedKeyId = new('2', 64);
    private static readonly string SentinelKeyId = new('3', 64);
    private static readonly string ExistingKeyId = new('4', 64);
    private static readonly string Other = new('9', 64);

    private static readonly ReservedCreate Pair = new(
        new IdentityRecord(Created, Key, 1, IdentityState.Reserved, Owner), new IdentityRecord(Sentinel, Key, 1, IdentityState.Reserved, Owner));

    // One write of each kind: a claim, a reservation and a transition of another, existing identity.
    private static readonly CatalogWrite[] Writes =
    [
        CatalogWrite.Claim(new Assignment(Key, East, 1, 1), PlacementKeyId),
        CatalogWrite.Reserve(Pair, new CreateKeyIds(PlacementKeyId, CreatedKeyId, SentinelKeyId)),
        CatalogWrite.Transition(new IdentityRecord(Existing, Key, 1, IdentityState.Retired, Owner), ExistingKeyId, PlacementKeyId),
    ];

    // What the unit registered for those writes, as the catalog does, plus a ledger change the read-back ignores.
    private static readonly UnitChange[] Changes =
    [
        Change(EvidenceStream.Ledger, EvidenceTransitions.Claimed, new Target(West, 4, 9)),
        Change(EvidenceStream.Placement, EvidenceTransitions.Assigned, new Target(East, 1, 1)),
        Change(EvidenceStream.Placement, EvidenceTransitions.Reserved, new Target(East, 1, 1)),
        Change(EvidenceStream.Placement, EvidenceTransitions.Reserved, new Target(East, 1, 1)),
        Change(EvidenceStream.Placement, EvidenceTransitions.Retired, new Target(East, 1, 1)),
    ];

    private static CatalogRowSet Stored => CatalogRowSet.Concat(Writes.Select(w => w.Rows));

    [Fact]
    public void RowsStoredExactlyAsRecorded_Match()
    {
        CatalogReadBack.Matches(Writes, Changes, Stored).ShouldBeTrue();
    }

    [Fact]
    public void TheRecordedRows_AreTheFullRowsEachWriteLeft()
    {
        Stored.ShouldBe(new CatalogRowSet(
            [new AssignmentRow(PlacementKeyId, Key.Value, "k7q2", 1, 1)],
            [
                new IdentityRow(CreatedKeyId, "k7q2", "Patient", "p1", PlacementKeyId, 1, (byte)IdentityState.Reserved, Owner.Value),
                new IdentityRow(SentinelKeyId, "k7q2", "Patient", Sentinel.Id.Value, PlacementKeyId, 1, (byte)IdentityState.Reserved, Owner.Value),
                new IdentityRow(ExistingKeyId, "k7q2", "Patient", "p2", PlacementKeyId, 1, (byte)IdentityState.Retired, Owner.Value),
            ],
            [new PairRow(CreatedKeyId, SentinelKeyId, Owner.Value)]), new RowSetComparer());
    }

    public static TheoryData<string> DifferingFields =>
    [
        "assignment key id", "assignment key", "assignment alias", "assignment epoch", "assignment version",
        "identity key id", "identity alias", "identity type", "identity id", "identity placement key id", "identity epoch",
        "identity state", "identity owner",
        "pair target", "pair sentinel", "pair owner",
    ];

    [Theory]
    [MemberData(nameof(DifferingFields))]
    public void AStoredRowThatDiffersInAnyField_IsRefused(string field)
    {
        CatalogRowSet s = Stored;
        AssignmentRow a = s.Assignments[0];
        IdentityRow i = s.Identities[0];
        PairRow p = s.Pairs[0];
        CatalogRowSet tampered = field switch
        {
            "assignment key id" => s with { Assignments = [a with { PlacementKeyId = Other }] },
            "assignment key" => s with { Assignments = [a with { PlacementKey = a.PlacementKey + "00" }] },
            "assignment alias" => s with { Assignments = [a with { ShardAlias = "p9xm" }] },
            "assignment epoch" => s with { Assignments = [a with { PlacementEpoch = 2 }] },
            "assignment version" => s with { Assignments = [a with { Version = 2 }] },
            "identity key id" => s with { Identities = [i with { IdentityKeyId = Other }, .. s.Identities.Skip(1)] },
            "identity alias" => s with { Identities = [i with { ShardAlias = "p9xm" }, .. s.Identities.Skip(1)] },
            "identity type" => s with { Identities = [i with { ResourceType = "Observation" }, .. s.Identities.Skip(1)] },
            "identity id" => s with { Identities = [i with { ResourceId = "p3" }, .. s.Identities.Skip(1)] },
            "identity placement key id" => s with { Identities = [i with { PlacementKeyId = Other }, .. s.Identities.Skip(1)] },
            "identity epoch" => s with { Identities = [i with { PlacementEpoch = 2 }, .. s.Identities.Skip(1)] },
            "identity state" => s with { Identities = [i with { State = (byte)IdentityState.Committed }, .. s.Identities.Skip(1)] },
            "identity owner" => s with { Identities = [i with { ReservationOwner = new string('b', 64) }, .. s.Identities.Skip(1)] },
            "pair target" => s with { Pairs = [p with { TargetKeyId = Other }] },
            "pair sentinel" => s with { Pairs = [p with { SentinelKeyId = Other }] },
            _ => s with { Pairs = [p with { ExpectedOwner = new string('b', 64) }] },
        };

        CatalogReadBack.Matches(Writes, Changes, tampered).ShouldBeFalse(field);
    }

    public static TheoryData<string> Kinds => ["assignment", "identity", "pair"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AMissingRow_IsRefused(string kind)
    {
        CatalogRowSet s = Stored;
        CatalogRowSet missing = kind switch
        {
            "assignment" => s with { Assignments = [] },
            "identity" => s with { Identities = [.. s.Identities.Skip(1)] },
            _ => s with { Pairs = [] },
        };

        CatalogReadBack.Matches(Writes, Changes, missing).ShouldBeFalse(kind);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnExtraRow_IsRefused(string kind)
    {
        CatalogRowSet s = Stored;
        CatalogRowSet extra = kind switch
        {
            "assignment" => s with { Assignments = [.. s.Assignments, s.Assignments[0] with { PlacementKeyId = Other }] },
            "identity" => s with { Identities = [.. s.Identities, s.Identities[0] with { IdentityKeyId = Other }] },
            _ => s with { Pairs = [.. s.Pairs, s.Pairs[0] with { TargetKeyId = Other }] },
        };

        CatalogReadBack.Matches(Writes, Changes, extra).ShouldBeFalse(kind);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ADuplicateStoredRow_IsRefused(string kind)
    {
        // Two recorded rows of every kind; the store returns one of them twice in place of the other, so the counts agree
        // and only the duplicate can refuse.
        CatalogWrite[] writes =
        [
            .. Writes,
            CatalogWrite.Claim(new Assignment(Key, East, 1, 1), Other),
            CatalogWrite.Reserve(Pair, new CreateKeyIds(PlacementKeyId, new string('7', 64), new string('8', 64))),
        ];
        UnitChange[] changes = [.. Changes, Changes[1], Changes[2], Changes[3]];
        CatalogRowSet s = CatalogRowSet.Concat(writes.Select(w => w.Rows));
        CatalogReadBack.Matches(writes, changes, s).ShouldBeTrue("the baseline must match");

        CatalogRowSet duplicated = kind switch
        {
            "assignment" => s with { Assignments = [s.Assignments[0], s.Assignments[0]] },
            "identity" => s with { Identities = [s.Identities[0], s.Identities[0], .. s.Identities.Skip(2)] },
            _ => s with { Pairs = [s.Pairs[0], s.Pairs[0]] },
        };

        CatalogReadBack.Matches(writes, changes, duplicated).ShouldBeFalse(kind);
    }

    [Fact]
    public void APlacementChangeNoWriteRecorded_IsRefused()
    {
        // A catalog write that registered its change but forgot to record its rows: the change has no recorded write.
        UnitChange unrecorded = Change(EvidenceStream.Placement, EvidenceTransitions.Committed, new Target(East, 1, 1));

        CatalogReadBack.Matches(Writes, [.. Changes, unrecorded], Stored).ShouldBeFalse();
    }

    [Fact]
    public void ARecordedWriteNoChangeSays_IsRefused()
    {
        CatalogReadBack.Matches(Writes, [.. Changes.Where(c => c.Transition != EvidenceTransitions.Assigned)], Stored).ShouldBeFalse();
    }

    public static TheoryData<string> DifferingEvidence => ["kind", "shard", "generation", "epoch"];

    [Theory]
    [MemberData(nameof(DifferingEvidence))]
    public void AChangeThatSaysAnotherWrite_IsRefused(string differs)
    {
        UnitChange assigned = Changes[1];
        UnitChange other = differs switch
        {
            "kind" => assigned with { Transition = EvidenceTransitions.Committed },
            "shard" => assigned with { Target = new Target(West, 1, 1) },
            "generation" => assigned with { Target = new Target(East, 2, 1) },
            _ => assigned with { Target = new Target(East, 1, 2) },
        };

        CatalogReadBack.Matches(Writes, [.. Changes.Where(c => c != assigned), other], Stored).ShouldBeFalse(differs);
    }

    [Fact]
    public void ReserveThenTransitionOfTheSameIdentity_InOneUnit_IsRefused()
    {
        // Q6. The read-back checks each row against the one write that produced it. A row written twice in one unit, here
        // reserved and then transitioned, has two recorded images and only one stored row, so neither write can be
        // verified on its own; the unit is refused rather than composing writes. (The catalog refuses the transition
        // earlier too: the reserved identity's chain has no committed head until the unit commits.)
        var committed = new IdentityRecord(Created, Key, 1, IdentityState.Committed, Owner);
        CatalogWrite[] writes = [.. Writes, CatalogWrite.Transition(committed, CreatedKeyId, PlacementKeyId)];
        UnitChange[] changes = [.. Changes, Change(EvidenceStream.Placement, EvidenceTransitions.Committed, new Target(East, 1, 1))];
        CatalogRowSet s = Stored;
        CatalogRowSet latest = s with { Identities = [s.Identities[0] with { State = (byte)IdentityState.Committed }, .. s.Identities.Skip(1)] };

        CatalogReadBack.Matches(writes, changes, latest).ShouldBeFalse("the target row was written twice in one unit");
        CatalogReadBack.Matches(writes, changes, s).ShouldBeFalse("whichever image is stored, the other write differs from it");
    }

    [Fact]
    public void AUnitWithNoCatalogWrite_Matches()
    {
        CatalogReadBack.Matches([], [Changes[0]], CatalogRowSet.Empty).ShouldBeTrue();
    }

    [Fact]
    public void Plan_SplitsKeysJustPastABatch_IntoTwoBatches_EachKeyOnce_InOrder()
    {
        IdentityRow[] identities = [.. Enumerable.Range(0, CatalogReadBack.MaxKeysPerBatch + 1).Select(n => Stored.Identities[0] with { IdentityKeyId = KeyId(n) })];

        IReadOnlyList<ReadBatch> batches = CatalogReadBack.Plan(new CatalogRowSet([], identities, []));

        batches.Select(b => b.Count).ShouldBe([CatalogReadBack.MaxKeysPerBatch, 1]);
        batches.SelectMany(b => b.IdentityKeys).ShouldBe(identities.Select(r => r.IdentityKeyId));
        batches.ShouldAllBe(b => b.AssignmentKeys.Count == 0 && b.PairKeys.Count == 0);
    }

    [Fact]
    public void Plan_FillsABatchAcrossKinds_AndCarriesTheRestToTheNext()
    {
        int assignments = CatalogReadBack.MaxKeysPerBatch - 1;
        AssignmentRow[] a = [.. Enumerable.Range(0, assignments).Select(n => Stored.Assignments[0] with { PlacementKeyId = KeyId(n) })];
        IdentityRow[] i = [.. Enumerable.Range(0, 2).Select(n => Stored.Identities[0] with { IdentityKeyId = KeyId(n) })];
        PairRow[] p = [Stored.Pairs[0]];

        IReadOnlyList<ReadBatch> batches = CatalogReadBack.Plan(new CatalogRowSet(a, i, p));

        batches.Count.ShouldBe(2);
        batches[0].AssignmentKeys.Count.ShouldBe(assignments);
        batches[0].IdentityKeys.ShouldBe([KeyId(0)]);
        batches[0].PairKeys.ShouldBeEmpty();
        batches[1].AssignmentKeys.ShouldBeEmpty();
        batches[1].IdentityKeys.ShouldBe([KeyId(1)]);
        batches[1].PairKeys.ShouldBe([CreatedKeyId]);
    }

    [Fact]
    public void Plan_ExactlyABatch_IsOneBatch_AndNoRows_IsNone()
    {
        AssignmentRow[] a = [.. Enumerable.Range(0, CatalogReadBack.MaxKeysPerBatch).Select(n => Stored.Assignments[0] with { PlacementKeyId = KeyId(n) })];

        CatalogReadBack.Plan(new CatalogRowSet(a, [], [])).Count.ShouldBe(1);
        CatalogReadBack.Plan(CatalogRowSet.Empty).ShouldBeEmpty();
    }

    [Fact]
    public void ABatchStaysUnderTheParameterLimit()
    {
        // SQL Server allows 2,100 parameters per request; a unit has up to 8,192 members.
        CatalogReadBack.MaxKeysPerBatch.ShouldBeLessThanOrEqualTo(2100);
    }

    [Fact]
    public void ABatchsText_SeeksEachKindItHolds_LatestCommitted_WithoutRowLock()
    {
        string all = CatalogReadBack.Text(new ReadBatch([KeyId(0)], [KeyId(1), KeyId(2)], [KeyId(3)]));

        all.ShouldStartWith("SET ROWCOUNT 0;");
        all.ShouldContain("(VALUES (@a0)) n([k]) JOIN [placement].[Assignment] a WITH (READCOMMITTEDLOCK, FORCESEEK)");
        all.ShouldContain("(VALUES (@i0), (@i1)) n([k]) JOIN [placement].[Identity] i WITH (READCOMMITTEDLOCK, FORCESEEK)");
        all.ShouldContain("(VALUES (@p0)) n([k]) JOIN [placement].[CreatePair] p WITH (READCOMMITTEDLOCK, FORCESEEK)");
        all.ShouldNotContain("ROWLOCK", Case.Insensitive, "READCOMMITTEDLOCK is the only lock hint");
        all.Replace("READCOMMITTEDLOCK", string.Empty, StringComparison.Ordinal).ShouldNotContain("LOCK", Case.Insensitive);

        string identitiesOnly = CatalogReadBack.Text(new ReadBatch([], [KeyId(1)], []));
        identitiesOnly.ShouldNotContain("[placement].[Assignment]");
        identitiesOnly.ShouldNotContain("[placement].[CreatePair]");
    }

    private static string KeyId(int n) => n.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);

    private static UnitChange Change(EvidenceStream stream, string transition, Target target) => new(
        stream,
        new string('c', 64),
        1,
        transition,
        target,
        new Dictionary<string, string>(),
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.EvidenceHead, new string('c', 64), "federation-key-1"));

    // CatalogRowSet holds lists, so compare their contents.
    private sealed class RowSetComparer : IEqualityComparer<CatalogRowSet>
    {
        public bool Equals(CatalogRowSet? x, CatalogRowSet? y) =>
            x is not null && y is not null
            && x.Assignments.SequenceEqual(y.Assignments) && x.Identities.SequenceEqual(y.Identities) && x.Pairs.SequenceEqual(y.Pairs);

        public int GetHashCode(CatalogRowSet obj) => obj.Count;
    }
}
