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

    [Fact]
    public void Equality_EachComponentParticipates()
    {
        SealReceipt baseline = Build();
        SealReceipt[] variants =
        [
            Build(manifestHash: OtherHash),
            Build(first: 12),
            Build(mutationHash: OtherHash),
            Build(contentHash: OtherHash),
        ];

        foreach (SealReceipt variant in variants)
        {
            variant.ShouldNotBe(baseline);
            baseline.Equals(variant).ShouldBeFalse();
        }

        variants[0].Seal.ShouldNotBe(baseline.Seal);
        variants[1].Seal.ShouldNotBe(baseline.Seal);
        variants[2].Seal.ShouldNotBe(baseline.Seal);
        variants[3].Seal.ShouldBe(baseline.Seal);
        baseline.Seal.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Equality_DifferentMutationListsAreUnequal()
    {
        EvidenceReceipt a = Member(1, Hash);
        EvidenceReceipt b = Member(2, Hash);
        var two = new CommitSeal(Manifest([new(a, null), new(b, a)]), new ManifestReceipt(Attempt, Hash), new VersionRange(Activation, 11, 2));
        EvidenceReceipt otherKey = Member(1, Hash, OtherHash);
        var three = new CommitSeal(
            Manifest([new(otherKey, null), new(a, null), new(b, a)]),
            new ManifestReceipt(Attempt, Hash),
            new VersionRange(Activation, 11, 3));

        two.ShouldNotBe(three);
    }

    private static SealReceipt Build(string? manifestHash = null, long first = 11, string? mutationHash = null, string? contentHash = null)
    {
        EvidenceReceipt one = Member(1, mutationHash ?? Hash);
        EvidenceReceipt two = Member(2, Hash);
        EvidenceManifest manifest = Manifest([new(one, null), new(two, one)]);
        var seal = new CommitSeal(manifest, new ManifestReceipt(Attempt, manifestHash ?? Hash), new VersionRange(Activation, first, 2));
        return new SealReceipt(seal, contentHash ?? Hash);
    }

    private static EvidenceManifest Manifest(ManifestMember[] members) =>
        new(Attempt, Activation, Hash, members, [PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, 'a')], []);

    private static EvidenceReceipt Member(int sequence, string contentHash, string? key = null) =>
        new(FormattableString.Invariant($"attempts/{Attempt:D}/placement/{key ?? Hash}/{sequence:D10}.json"), contentHash);
}
