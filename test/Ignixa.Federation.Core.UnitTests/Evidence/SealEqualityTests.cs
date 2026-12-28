using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>Seal adoption compares decoded seals, so equal content must compare equal however it was built.</summary>
public sealed class SealEqualityTests
{
    private static readonly Guid Activation = Guid.NewGuid();
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);
    private static readonly string OtherHash = new('c', 64);

    [Fact]
    public void Equality_SeparatelyBuiltEquivalentSealsAreEqualWithEqualHashCodes()
    {
        SealReceipt first = Build();
        SealReceipt second = Build();

        first.ShouldNotBeSameAs(second);
        first.Seal.ShouldBe(second.Seal);
        first.Seal.GetHashCode().ShouldBe(second.Seal.GetHashCode());
        first.ShouldBe(second);
        first.GetHashCode().ShouldBe(second.GetHashCode());
        first.Seal.Range.ShouldBe(second.Seal.Range);
        first.Seal.Range.GetHashCode().ShouldBe(second.Seal.Range.GetHashCode());
    }

    // The unit-binding and mutation variants change the manifest, so its content hash, which the seal binds; they show that
    // seals of different manifest content are unequal, not that each manifest field takes part on its own. The range
    // variant keeps the manifest and changes only the sealed range.
    [Fact]
    public void Equality_SealsOfDifferentManifestContentOrRange_AreUnequal()
    {
        SealReceipt baseline = Build();
        SealReceipt[] variants =
        [
            Build(unitBinding: OtherHash),
            Build(first: 12),
            Build(mutationHash: OtherHash),
        ];

        foreach (SealReceipt variant in variants)
        {
            variant.Seal.ShouldNotBe(baseline.Seal);
            variant.ShouldNotBe(baseline);
            baseline.Equals(variant).ShouldBeFalse();
        }

        baseline.Seal.Equals(null).ShouldBeFalse();
    }

    // Both receipts hold the same seal, which encodes to identical bytes; only the content hash each receipt reports differs.
    // That reported hash is not part of the seal, so it alone makes the receipts unequal.
    [Fact]
    public void Equality_SealReceiptsReportingDifferentHashesOfIdenticallyEncodedSeals_AreUnequal_WhileSealsAreEqual()
    {
        SealReceipt baseline = Build();
        SealReceipt misreported = Build(contentHash: OtherHash);

        misreported.Seal.ShouldBe(baseline.Seal);
        misreported.ShouldNotBe(baseline);
        baseline.Equals(misreported).ShouldBeFalse();
    }

    [Fact]
    public void Equality_DifferentMutationListsAreUnequal()
    {
        EvidenceReceipt a = Member(1, Hash);
        EvidenceReceipt b = Member(2, Hash);
        EvidenceManifest twoMembers = Manifest([new(a, null), new(b, a)]);
        var two = new CommitSeal(twoMembers, ReceiptOf(twoMembers), new VersionRange(Activation, 11, 2));
        EvidenceReceipt otherKey = Member(1, Hash, OtherHash);
        EvidenceManifest threeMembers = Manifest([new(otherKey, null), new(a, null), new(b, a)]);
        var three = new CommitSeal(threeMembers, ReceiptOf(threeMembers), new VersionRange(Activation, 11, 3));

        two.ShouldNotBe(three);
    }

    // A manifest receipt differs only with the manifest; every manifest variant here changes its content hash too.
    private static SealReceipt Build(string? unitBinding = null, long first = 11, string? mutationHash = null, string? contentHash = null)
    {
        EvidenceReceipt one = Member(1, mutationHash ?? Hash);
        EvidenceReceipt two = Member(2, Hash);
        EvidenceManifest manifest = Manifest([new(one, null), new(two, one)], unitBinding);
        var seal = new CommitSeal(manifest, ReceiptOf(manifest), new VersionRange(Activation, first, 2));
        return new SealReceipt(seal, contentHash ?? Hash);
    }

    private static ManifestReceipt ReceiptOf(EvidenceManifest manifest) =>
        new(manifest.AttemptId, EvidenceRecordCodecTests.Hash(manifest.Encode()));

    private static EvidenceManifest Manifest(ManifestMember[] members, string? unitBinding = null) =>
        new(Attempt, Activation, unitBinding ?? Hash, members, [PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, 'a')], []);

    private static EvidenceReceipt Member(int sequence, string contentHash, string? key = null) =>
        new(FormattableString.Invariant($"attempts/{Attempt:D}/placement/{key ?? Hash}/{sequence:D10}.json"), contentHash);
}
