using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PermitCommitmentTests
{
    private const string FrozenDigest = "606162636465666768696a6b6c6d6e6f707172737475767778797a7b7c7d7e7f";

    // Computed independently from the frame documented in docs/vnext/write-placement.md ("Permit commitment").
    private const string CanonicalV2 = "d6f493dfd2329f10933c22aab94560fdb1bbbf38ebafc1c703f9da7b3d939888";

    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");
    private static readonly DispatchScope Scope = new(
        Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"),
        Guid.Parse("10111213-1415-1617-1819-1a1b1c1d1e1f"),
        Guid.Parse("20212223-2425-2627-2829-2a2b2c2d2e2f"),
        Guid.Parse("30313233-3435-3637-3839-3a3b3c3d3e3f"));

    private static readonly DispatchEpoch Epoch = new(East, 4);
    private static readonly ProcessIncarnation Incarnation = new(Guid.Parse("40414243-4445-4647-4849-4a4b4c4d4e4f"));
    private static readonly BackendLineage Lineage = new(East, Guid.Parse("50515253-5455-5657-5859-5a5b5c5d5e5f"), 2);
    private static readonly PermitBinding Binding = new(Scope, Epoch, Incarnation, Lineage, FrozenDigest);
    private static readonly byte[] Nonce = Enumerable.Range(0x80, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Create_MatchesTheCanonicalV2Vector()
    {
        PermitCommitment commitment = PermitCommitment.Create(Nonce, Binding);

        commitment.Version.ShouldBe(PermitCommitmentVersion.V2);
        commitment.Digest.ShouldBe(CanonicalV2);
        PermitCommitment.Parse(2, CanonicalV2).Verify(Nonce, Binding).ShouldBeTrue();
    }

    [Fact]
    public void Verify_AcceptsTheExactNonceAndBinding()
    {
        PermitCommitment commitment = PermitCommitment.Create(Nonce, Binding);
        var sameBinding = new PermitBinding(
            new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Scope.PermitId, Scope.DispatchId), new DispatchEpoch(East, 4), new ProcessIncarnation(Incarnation.Value),
            new BackendLineage(East, Lineage.LineageToken, 2), FrozenDigest);

        commitment.Verify((byte[])Nonce.Clone(), sameBinding).ShouldBeTrue();
    }

    [Theory]
    [InlineData("activation")]
    [InlineData("admission")]
    [InlineData("permit")]
    [InlineData("dispatch")]
    [InlineData("shard")]
    [InlineData("epoch")]
    [InlineData("incarnation")]
    [InlineData("lineage-token")]
    [InlineData("lineage-generation")]
    [InlineData("frozen-digest")]
    [InlineData("nonce")]
    public void Verify_FailsWhenExactlyOneBoundFieldChanges(string field)
    {
        PermitCommitment commitment = PermitCommitment.Create(Nonce, Binding);
        byte[] nonce = (byte[])Nonce.Clone();
        PermitBinding binding = field switch
        {
            "activation" => With(new DispatchScope(Guid.NewGuid(), Scope.AdmissionId, Scope.PermitId, Scope.DispatchId)),
            "admission" => With(new DispatchScope(Scope.ActivationId, Guid.NewGuid(), Scope.PermitId, Scope.DispatchId)),
            "permit" => With(new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Guid.NewGuid(), Scope.DispatchId)),
            "dispatch" => With(new DispatchScope(Scope.ActivationId, Scope.AdmissionId, Scope.PermitId, Guid.NewGuid())),
            "shard" => new PermitBinding(
                Scope, new DispatchEpoch(West, 4), Incarnation, new BackendLineage(West, Lineage.LineageToken, 2), FrozenDigest),
            "epoch" => new PermitBinding(Scope, Epoch.Next(), Incarnation, Lineage, FrozenDigest),
            "incarnation" => new PermitBinding(Scope, Epoch, ProcessIncarnation.New(), Lineage, FrozenDigest),
            "lineage-token" => new PermitBinding(Scope, Epoch, Incarnation, new BackendLineage(East, Guid.NewGuid(), 2), FrozenDigest),
            "lineage-generation" => new PermitBinding(Scope, Epoch, Incarnation, new BackendLineage(East, Lineage.LineageToken, 3), FrozenDigest),
            "frozen-digest" => new PermitBinding(Scope, Epoch, Incarnation, Lineage, new string('e', 64)),
            _ => Binding,
        };
        if (field == "nonce")
        {
            nonce[^1] ^= 1;
        }

        binding.Equals(Binding).ShouldBe(field == "nonce");
        commitment.Verify(nonce, binding).ShouldBeFalse();
        PermitCommitment.Create(nonce, binding).ShouldNotBe(commitment);
    }

    [Fact]
    public void Verify_NeverAcceptsANonceOfTheWrongLength()
    {
        PermitCommitment commitment = PermitCommitment.Create(Nonce, Binding);

        commitment.Verify([], Binding).ShouldBeFalse();
        commitment.Verify(Nonce.AsSpan(1), Binding).ShouldBeFalse();
        commitment.Verify([.. Nonce, 0], Binding).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => PermitCommitment.Create(Nonce[1..], Binding));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(255)]
    public void Parse_RefusesEveryVersionButTwo(byte version)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => PermitCommitment.Parse(version, CanonicalV2));
    }

    [Theory]
    [InlineData("nonhex")]
    [InlineData("upper")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("empty")]
    public void Parse_RefusesADigestThatIsNot64LowercaseHex(string defect)
    {
        string digest = defect switch
        {
            "nonhex" => new string('g', 64),
            "upper" => CanonicalV2.ToUpperInvariant(),
            "short" => CanonicalV2[1..],
            "long" => CanonicalV2 + "0",
            _ => string.Empty,
        };

        Should.Throw<ArgumentException>(() => PermitCommitment.Parse(2, digest));
    }

    [Fact]
    public void Parse_RefusesANullDigest()
    {
        Should.Throw<ArgumentNullException>(() => PermitCommitment.Parse(2, null!));
    }

    [Fact]
    public void Parse_RoundTripsAnIssuedCommitmentByValue()
    {
        PermitCommitment issued = PermitCommitment.Create(Nonce, Binding);

        PermitCommitment parsed = PermitCommitment.Parse((byte)issued.Version, issued.Digest);

        parsed.ShouldBe(issued);
        parsed.GetHashCode().ShouldBe(issued.GetHashCode());
        parsed.Equals((object?)null).ShouldBeFalse();
        Enum.GetValues<PermitCommitmentVersion>().ShouldBe([PermitCommitmentVersion.V2]);
        ((byte)PermitCommitmentVersion.V2).ShouldBe((byte)2);
    }

    [Fact]
    public void Binding_RefusesAnEpochAndLineageOfDifferentShards()
    {
        Should.Throw<ArgumentException>(() =>
            new PermitBinding(Scope, Epoch, Incarnation, new BackendLineage(West, Lineage.LineageToken, 2), FrozenDigest));
    }

    [Fact]
    public void Binding_RefusesAMissingFieldOrAMalformedFrozenDigest()
    {
        Should.Throw<ArgumentNullException>(() => new PermitBinding(null!, Epoch, Incarnation, Lineage, FrozenDigest));
        Should.Throw<ArgumentNullException>(() => new PermitBinding(Scope, null!, Incarnation, Lineage, FrozenDigest));
        Should.Throw<ArgumentNullException>(() => new PermitBinding(Scope, Epoch, null!, Lineage, FrozenDigest));
        Should.Throw<ArgumentNullException>(() => new PermitBinding(Scope, Epoch, Incarnation, null!, FrozenDigest));
        Should.Throw<ArgumentNullException>(() => new PermitBinding(Scope, Epoch, Incarnation, Lineage, null!));
        Should.Throw<ArgumentException>(() => new PermitBinding(Scope, Epoch, Incarnation, Lineage, FrozenDigest.ToUpperInvariant()));
        Should.Throw<ArgumentException>(() => new PermitBinding(Scope, Epoch, Incarnation, Lineage, FrozenDigest[1..]));
        Binding.Shard.ShouldBe(East);
    }

    private static PermitBinding With(DispatchScope scope) => new(scope, Epoch, Incarnation, Lineage, FrozenDigest);
}
