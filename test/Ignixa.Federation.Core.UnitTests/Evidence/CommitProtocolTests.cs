using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class CommitProtocolTests
{
    private static readonly Guid Activation = Guid.NewGuid();
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);
    private static readonly PlacementLockKey[] Locks = [PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, 'a')];
    private static readonly ManifestReceipt Receipt = new(Attempt, Hash);
    private static readonly EvidenceManifest Unit = Manifest(new ManifestMember(Member("ledger", 1), null));
    private static readonly ActivationFenceProof Fence = new(Activation, Hash, Hash, Hash, Hash);
    private static readonly PublishedWatermark Prefix = PublishedWatermark.Genesis(Activation);
    private static readonly RecoveryCut Complete = new(Fence, Hash, [Attempt], [], [], Prefix, Prefix.Position);

    [Fact]
    public void Settlement_WithoutTheMatchingManifestCannotInferRollbackOrCommit()
    {
        foreach (SqlAttempt sql in Enum.GetValues<SqlAttempt>())
        {
            AttemptSettlement.Classify(Attempt, null, sql, SealStatus.Absent, Complete).ShouldBe(AttemptOutcome.Uncertain);
            AttemptSettlement.Classify(Guid.NewGuid(), Unit, sql, SealStatus.Absent, Complete).ShouldBe(AttemptOutcome.Uncertain);
        }

        AttemptSettlement.Classify(Attempt, null, SqlAttempt.Committed, SealStatus.Verified).ShouldBe(AttemptOutcome.Uncertain);
    }

    [Fact]
    public void Recovery_CannotReturnACapability()
    {
        Type recovery = typeof(IEvidenceRecovery);
        recovery.GetMethod(nameof(IEvidenceRecovery.SettleAsync))!.ReturnType.ShouldBe(typeof(Task<AttemptOutcome>));
        recovery.GetMethod(nameof(IEvidenceRecovery.ReconcileAsync))!.ReturnType.ShouldBe(typeof(Task));
    }

    [Theory]
    [InlineData(SqlAttempt.Committed, SealStatus.Verified, AttemptOutcome.CommittedSealed)]
    [InlineData(SqlAttempt.Committed, SealStatus.Absent, AttemptOutcome.CommittedPending)]
    [InlineData(SqlAttempt.ProvenAbsent, SealStatus.Absent, AttemptOutcome.ProvenRolledBack)]
    [InlineData(SqlAttempt.Uncertain, SealStatus.Absent, AttemptOutcome.Uncertain)]
    [InlineData(SqlAttempt.ProvenAbsent, SealStatus.Verified, AttemptOutcome.Uncertain)]
    [InlineData(SqlAttempt.Committed, SealStatus.Invalid, AttemptOutcome.Uncertain)]
    [InlineData(SqlAttempt.ProvenAbsent, SealStatus.Unavailable, AttemptOutcome.Uncertain)]
    [InlineData(SqlAttempt.MissingAfterRestore, SealStatus.Verified, AttemptOutcome.CommittedSealed)]
    [InlineData(SqlAttempt.MissingAfterRestore, SealStatus.Absent, AttemptOutcome.ExcludedAfterFence)]
    [InlineData(SqlAttempt.MissingAfterRestore, SealStatus.Invalid, AttemptOutcome.Uncertain)]
    public void Classify_OnlyAuthoritativeEvidenceDeterminesOutcome(SqlAttempt sql, SealStatus seal, AttemptOutcome expected)
    {
        AttemptSettlement.Classify(Attempt, Unit, sql, seal, Complete).ShouldBe(expected);
    }

    [Fact]
    public void Exclusion_CannotBorrowACutFromAnotherActivation()
    {
        var foreign = new EvidenceManifest(Attempt, Guid.NewGuid(), Hash, Unit.Members, Locks, []);
        AttemptSettlement.Classify(Attempt, foreign, SqlAttempt.MissingAfterRestore, SealStatus.Absent, Complete)
            .ShouldBe(AttemptOutcome.Uncertain);
    }

    [Fact]
    public void Exclusion_NeedsEveryCutConditionAndIsNotRollback()
    {
        typeof(ActivationFenceProof).GetConstructors().ShouldBeEmpty();
        typeof(RecoveryCut).GetConstructors().ShouldBeEmpty();
        Should.Throw<ArgumentNullException>(() => new RecoveryCut(null!, Hash, [Attempt], [], [], Prefix, Prefix.Position));
        Should.Throw<ArgumentException>(() => new RecoveryCut(Fence, "", [Attempt], [], [], Prefix, Prefix.Position));
        Guid next = Guid.NewGuid();
        var dependent = new EvidenceManifest(next, Activation, Hash,
            [new ManifestMember(Member("ledger", 2, next), Unit.Members.Single().Receipt)], Locks, [Receipt]);
        var otherFence = new ActivationFenceProof(Guid.NewGuid(), Hash, Hash, Hash, Hash);
        RecoveryCut?[] incomplete =
        [
            null,
            new(otherFence, Hash, [Attempt], [], [], Prefix, Prefix.Position),
            new(Fence, Hash, [next], [], [], Prefix, Prefix.Position),
            new(Fence, Hash, [Attempt], [next], [], Prefix, Prefix.Position),
            new(Fence, Hash, [Attempt], [], [dependent], Prefix, Prefix.Position),
            new(Fence, Hash, [Attempt], [], [Unit], Prefix, Prefix.Position),
            new(Fence, Hash, [Attempt], [], [], Prefix, new ActivationVersion(Activation, 1)),
            new(Fence, Hash, [Attempt], [], [], Prefix, new ActivationVersion(Guid.NewGuid(), 0)),
            new(Fence, Hash, [Attempt], [], [], PublishedWatermark.Genesis(Guid.NewGuid()), Prefix.Position),
        ];
        foreach (RecoveryCut? cut in incomplete)
        {
            AttemptSettlement.Classify(Attempt, Unit, SqlAttempt.MissingAfterRestore, SealStatus.Absent, cut)
                .ShouldBe(AttemptOutcome.Uncertain);
        }
    }

    [Fact]
    public void Exclusion_AfterRepairOfAnIndependentSurvivingObligation_IsNotRollback()
    {
        Guid repaired = Guid.NewGuid();
        string otherKey = new('b', 64);
        var entry = new EvidenceReceipt($"attempts/{repaired:D}/ledger/{otherKey}/0000000001.json", Hash);
        var manifest = new EvidenceManifest(repaired, Activation, Hash,
            [new ManifestMember(entry, null)], [PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, 'b')], []);
        var cut = new RecoveryCut(Fence, Hash, [Attempt], [repaired], [manifest], Prefix, Prefix.Position);
        AttemptSettlement.Classify(Attempt, Unit, SqlAttempt.MissingAfterRestore, SealStatus.Absent, cut)
            .ShouldBe(AttemptOutcome.ExcludedAfterFence);
    }

    [Fact]
    public void PendingSqlBase_CannotAdvanceOrServeAsAPublishedPrefix()
    {
        Type sqlBase = typeof(RoutingSnapshot).GetProperty(nameof(RoutingSnapshot.CatalogVersion))!.PropertyType;
        sqlBase.GetMethod("Advance").ShouldBeNull();
        typeof(PublishedWatermark).IsAssignableFrom(sqlBase).ShouldBeFalse();
        typeof(PublishedWatermark).GetConstructors().ShouldBeEmpty();

        var pending = new ActivationVersion(Activation, 12);
        PublishedWatermark prefix = PublishedWatermark.Genesis(Activation).Advance(SealedRange(Activation, 1, 10));
        pending.CompareWithinActivation(prefix.Position).ShouldBeGreaterThan(0);
        Should.Throw<InvalidOperationException>(() => prefix.Advance(SealedRange(Activation, 13, 1)));
        prefix.Position.Version.ShouldBe(10);
    }

    [Fact]
    public void Watermark_RejectsGapsAndOverlapEvenWhenTheLaterRangeSealedFirst()
    {
        PublishedWatermark ten = PublishedWatermark.Genesis(Activation).Advance(SealedRange(Activation, 1, 10));
        SealReceipt twelve = SealedRange(Activation, 12, 1);
        Should.Throw<InvalidOperationException>(() => ten.Advance(twelve));
        Should.Throw<InvalidOperationException>(() => ten.Advance(SealedRange(Activation, 10, 2)));
        ten.Advance(new SealReceipt(new CommitSeal(Unit, ReceiptOf(Unit), VersionRange.Empty(Activation)), Hash)).ShouldBe(ten);
        ten.Advance(SealedRange(Activation, 11, 1)).Advance(twelve).Position.Version.ShouldBe(12);
        ten.Advance(SealedRange(Activation, 11, 3)).Position.Version.ShouldBe(13);
    }

    [Fact]
    public void Restore_RejectsOldTokensAndComparisonsAndStartsAtHPlusOne()
    {
        PublishedWatermark original = PublishedWatermark.Genesis(Activation).Advance(SealedRange(Activation, 1, 10));
        PublishedWatermark prefix = original.Restore(Guid.NewGuid());
        ActivationVersion old = original.Position;
        ActivationVersion restored = prefix.Position;
        restored.AcceptsToken(old).ShouldBeFalse();
        restored.AcceptsToken(restored).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => restored.CompareWithinActivation(old));
        Should.Throw<InvalidOperationException>(() => original.Restore(Activation));
        Should.Throw<InvalidOperationException>(() => prefix.Advance(SealedRange(Activation, 11, 1)));
        Should.Throw<InvalidOperationException>(() => prefix.Advance(new SealReceipt(new CommitSeal(Unit, ReceiptOf(Unit), VersionRange.Empty(Activation)), Hash)));
        ActivationVersion next = prefix.Advance(SealedRange(restored.ActivationId, 11, 1)).Position;
        next.Version.ShouldBe(11);
        restored.CompareWithinActivation(next).ShouldBeLessThan(0);
        Should.Throw<ArgumentException>(() => new ActivationVersion(Guid.Empty, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => new VersionRange(Activation, 0, 1));
        Should.Throw<OverflowException>(() => new VersionRange(Activation, long.MaxValue, 2));
    }

    [Fact]
    public void Seal_BindsManifestAndMapsOnlyCatalogChangesInManifestOrder()
    {
        EvidenceReceipt first = Member("placement", 1);
        EvidenceReceipt second = Member("placement", 2);
        ManifestMember[] members = [new(first, null), new(Member("ledger", 1), null), new(second, first)];
        EvidenceManifest manifest = Manifest(members);
        members[0] = members[1];
        ManifestReceipt receipt = ReceiptOf(manifest);
        var seal = new CommitSeal(manifest, receipt, new VersionRange(Activation, 11, 2));
        seal.Manifest.BlobName.ShouldBe($"attempts/{Attempt:D}/manifest.json");
        seal.Manifest.ContentHash.ShouldBe(receipt.ContentHash);
        seal.Mutations.ToArray().ShouldBe(new[] { first, second });
        seal.Range.First.ShouldBe(11);
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, new ManifestReceipt(Guid.NewGuid(), Hash), seal.Range));
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, receipt, new VersionRange(Guid.NewGuid(), 11, 2)));
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, receipt, new VersionRange(Activation, 11, 1)));
    }

    [Fact]
    public void LedgerOnly_RequiresAnExplicitEmptyRange()
    {
        EvidenceManifest manifest = Manifest(new ManifestMember(Member("ledger", 1), null));
        var seal = new CommitSeal(manifest, ReceiptOf(manifest), VersionRange.Empty(Activation));
        seal.Range.First.ShouldBeNull();
        seal.Mutations.ShouldBeEmpty();
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, ReceiptOf(manifest), new VersionRange(Activation, 1, 1)));
    }

    [Fact]
    public void Manifest_RequiresExternalPredecessorDependencyAcrossAttempts()
    {
        Guid previous = Guid.NewGuid();
        var member = new ManifestMember(Member("ledger", 2), Member("ledger", 1, previous));
        Should.Throw<ArgumentException>(() => Manifest(member));
        ManifestReceipt[] dependencies = [new(previous, Hash)];
        var manifest = new EvidenceManifest(Attempt, Activation, Hash, [member], Locks, dependencies);
        dependencies[0] = Receipt;
        manifest.Dependencies.Single().AttemptId.ShouldBe(previous);
        var seal = new CommitSeal(manifest, ReceiptOf(manifest), VersionRange.Empty(Activation));
        new SealReceipt(seal, Hash).BlobName.ShouldBe($"attempts/{Attempt:D}/seal.json");
    }

    [Fact]
    public void Manifest_RejectsMissingWrongOrUnadoptedPredecessorsAndForeignMembers()
    {
        EvidenceReceipt first = Member("ledger", 1);
        EvidenceReceipt second = Member("ledger", 2);
        Should.Throw<ArgumentException>(() => Manifest(new ManifestMember(second, null)));
        Should.Throw<ArgumentException>(() => Manifest(new ManifestMember(second, Member("placement", 1))));
        Should.Throw<ArgumentException>(() => Manifest(new ManifestMember(first, null), new ManifestMember(first, null)));
        Should.Throw<ArgumentException>(() => Manifest(new ManifestMember(first, null),
            new ManifestMember(second, new EvidenceReceipt(first.BlobName, new string('b', 64)))));
        Should.Throw<ArgumentException>(() => Manifest(new ManifestMember(Member("ledger", 1, Guid.NewGuid()), null)));
    }

    [Fact]
    public void Manifest_HoldsOnlyTheCanonicalKeyedLockSet()
    {
        PlacementLockKey ledger = PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, 'f');
        PlacementLockKey identity = PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, '0');
        PlacementLockKey head = PlacementKeyProtectorTests.Parse(PlacementLockClass.EvidenceHead, '1');
        ManifestMember[] members = [new(Member("ledger", 1), null)];
        PlacementLockKey[] keys = [ledger, identity, head];

        var manifest = new EvidenceManifest(Attempt, Activation, Hash, members, keys, []);
        keys[0] = head;

        typeof(EvidenceManifest).GetProperty(nameof(EvidenceManifest.AffectedKeys))!.PropertyType.ShouldBe(typeof(PlacementLockSet));
        manifest.AffectedKeys.ShouldBe(PlacementLockSet.Create([head, identity, ledger]));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Hash, members, [], []));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Hash, members, [ledger, ledger], []));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Hash, members, [identity, ledger], []));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Hash, members, [ledger, null!], []));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Hash, members,
            [ledger, PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, '0', "other-lineage")], []));
    }

    private static SealReceipt SealedRange(Guid activation, long first, int count)
    {
        Guid attempt = Guid.NewGuid();
        var members = new List<ManifestMember>();
        EvidenceReceipt? previous = null;
        for (int i = 1; i <= count; i++)
        {
            EvidenceReceipt member = Member("placement", i, attempt);
            members.Add(new ManifestMember(member, previous));
            previous = member;
        }

        var manifest = new EvidenceManifest(attempt, activation, Hash, members, Locks, []);
        var seal = new CommitSeal(manifest, ReceiptOf(manifest), new VersionRange(activation, first, count));
        return new SealReceipt(seal, Hash);
    }

    // The manifest's own receipt: a seal is built only over the manifest its receipt hashes.
    private static ManifestReceipt ReceiptOf(EvidenceManifest manifest) =>
        new(manifest.AttemptId, EvidenceRecordCodecTests.Hash(manifest.Encode()));

    private static EvidenceManifest Manifest(params ManifestMember[] members) =>
        new(Attempt, Activation, Hash, members, Locks, []);

    private static EvidenceReceipt Member(string stream, int sequence, Guid? attempt = null) =>
        new(FormattableString.Invariant($"attempts/{attempt ?? Attempt:D}/{stream}/{Hash}/{sequence:D10}.json"), Hash);
}
