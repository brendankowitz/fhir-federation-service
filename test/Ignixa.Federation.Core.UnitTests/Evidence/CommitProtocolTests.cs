using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class CommitProtocolTests
{
    private static readonly Guid Activation = Guid.NewGuid();
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);
    private static readonly ManifestReceipt Receipt = new(Attempt, Hash);
    private static readonly RecoveryCut Complete = new(true, true, true, true, true);
    private static readonly EvidenceManifest Unit = Manifest(new ManifestMember(Member("ledger", 1), null));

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
        recovery.GetMethod(nameof(IEvidenceRecovery.SettleAsync))!.ReturnType.ShouldBe(typeof(Task));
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
    public void Exclusion_NeedsEveryCutConditionAndIsNotRollback()
    {
        RecoveryCut?[] incomplete =
        [
            null,
            new(false, true, true, true, true),
            new(true, false, true, true, true),
            new(true, true, false, true, true),
            new(true, true, true, false, true),
            new(true, true, true, true, false),
        ];
        foreach (RecoveryCut? cut in incomplete)
        {
            AttemptSettlement.Classify(Attempt, Unit, SqlAttempt.MissingAfterRestore, SealStatus.Absent, cut)
                .ShouldBe(AttemptOutcome.Uncertain);
        }
    }

    [Fact]
    public void Watermark_RejectsGapsAndOverlapEvenWhenTheLaterRangeSealedFirst()
    {
        var ten = new ActivationVersion(Activation, 10);
        var twelve = new VersionRange(Activation, 12, 1);
        Should.Throw<InvalidOperationException>(() => ten.Advance(twelve));
        Should.Throw<InvalidOperationException>(() => ten.Advance(new VersionRange(Activation, 10, 2)));
        ten.Advance(VersionRange.Empty(Activation)).ShouldBe(ten);
        ten.Advance(new VersionRange(Activation, 11, 1)).Advance(twelve).Version.ShouldBe(12);
        ten.Advance(new VersionRange(Activation, 11, 3)).Version.ShouldBe(13);
    }

    [Fact]
    public void Restore_RejectsOldTokensAndComparisonsAndStartsAtHPlusOne()
    {
        var old = new ActivationVersion(Activation, 10);
        var restored = new ActivationVersion(Guid.NewGuid(), 10);
        restored.AcceptsToken(old).ShouldBeFalse();
        restored.AcceptsToken(restored).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => restored.CompareWithinActivation(old));
        Should.Throw<InvalidOperationException>(() => restored.Advance(new VersionRange(Activation, 11, 1)));
        Should.Throw<InvalidOperationException>(() => restored.Advance(VersionRange.Empty(Activation)));
        ActivationVersion next = restored.Advance(new VersionRange(restored.ActivationId, 11, 1));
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
        var seal = new CommitSeal(manifest, Receipt, new VersionRange(Activation, 11, 2));
        seal.Manifest.BlobName.ShouldBe($"attempts/{Attempt:D}/manifest.json");
        seal.Manifest.ContentHash.ShouldBe(Hash);
        seal.Mutations.ToArray().ShouldBe(new[] { first, second });
        seal.Range.First.ShouldBe(11);
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, new ManifestReceipt(Guid.NewGuid(), Hash), seal.Range));
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, Receipt, new VersionRange(Guid.NewGuid(), 11, 2)));
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, Receipt, new VersionRange(Activation, 11, 1)));
    }

    [Fact]
    public void LedgerOnly_RequiresAnExplicitEmptyRange()
    {
        EvidenceManifest manifest = Manifest(new ManifestMember(Member("ledger", 1), null));
        var seal = new CommitSeal(manifest, Receipt, VersionRange.Empty(Activation));
        seal.Range.First.ShouldBeNull();
        seal.Mutations.ShouldBeEmpty();
        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, Receipt, new VersionRange(Activation, 1, 1)));
    }

    [Fact]
    public void Manifest_RequiresExternalPredecessorDependencyAcrossAttempts()
    {
        Guid previous = Guid.NewGuid();
        var member = new ManifestMember(Member("ledger", 2), Member("ledger", 1, previous));
        Should.Throw<ArgumentException>(() => Manifest(member));
        ManifestReceipt[] dependencies = [new(previous, Hash)];
        var manifest = new EvidenceManifest(Attempt, Activation, Hash, [member], [Hash], dependencies);
        dependencies[0] = Receipt;
        manifest.Dependencies.Single().AttemptId.ShouldBe(previous);
        var seal = new CommitSeal(manifest, Receipt, VersionRange.Empty(Activation));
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

    private static EvidenceManifest Manifest(params ManifestMember[] members) =>
        new(Attempt, Activation, Hash, members, [Hash], []);

    private static EvidenceReceipt Member(string stream, int sequence, Guid? attempt = null) =>
        new(FormattableString.Invariant($"attempts/{attempt ?? Attempt:D}/{stream}/{Hash}/{sequence:D10}.json"), Hash);
}
