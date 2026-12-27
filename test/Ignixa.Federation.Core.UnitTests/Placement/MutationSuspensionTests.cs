using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class MutationSuspensionTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly string Hash = new('a', 64);
    private static readonly DateTimeOffset At = new(2026, 12, 28, 9, 30, 0, TimeSpan.FromHours(5));

    [Fact]
    public void Suspension_KeepsItsShardReasonAndEvidence_AndStoresTheTimeAsUtc()
    {
        var suspension = new MutationSuspension(East, SuspensionReason.ExternalDelete, Hash, At);

        suspension.Shard.ShouldBe(East);
        suspension.Reason.ShouldBe(SuspensionReason.ExternalDelete);
        suspension.EvidenceHash.ShouldBe(Hash);
        suspension.SuspendedAt.Offset.ShouldBe(TimeSpan.Zero);
        suspension.SuspendedAt.UtcDateTime.ShouldBe(At.UtcDateTime);
    }

    [Fact]
    public void Suspensions_AreEqualOnlyWhenEveryFieldIs()
    {
        var suspension = new MutationSuspension(East, SuspensionReason.LineageMismatch, Hash, At);

        new MutationSuspension(East, SuspensionReason.LineageMismatch, Hash, At.ToUniversalTime()).ShouldBe(suspension);
        new MutationSuspension(East, SuspensionReason.LineageUnavailable, Hash, At).ShouldNotBe(suspension);
        new MutationSuspension(ShardAlias.Parse("p9xm"), SuspensionReason.LineageMismatch, Hash, At).ShouldNotBe(suspension);
        new MutationSuspension(East, SuspensionReason.LineageMismatch, new string('b', 64), At).ShouldNotBe(suspension);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(-1)]
    public void Suspension_RefusesAnUndefinedReason(int reason)
    {
        Should.Throw<ArgumentException>(() => new MutationSuspension(East, (SuspensionReason)reason, Hash, At))
            .ParamName.ShouldBe("reason");
    }

    public static TheoryData<string> MalformedHashes => new()
    {
        string.Empty,
        new string('A', 64),
        new string('a', 63),
        new string('a', 65),
        new string('g', 64),
    };

    [Theory]
    [MemberData(nameof(MalformedHashes))]
    public void Suspension_RefusesAnEvidenceHashThatIsNotLowercaseSha256Hex(string hash)
    {
        Should.Throw<ArgumentException>(() => new MutationSuspension(East, SuspensionReason.ExternalDelete, hash, At))
            .ParamName.ShouldBe("evidenceHash");
    }

    [Fact]
    public void Suspension_RefusesNulls()
    {
        Should.Throw<ArgumentNullException>(() => new MutationSuspension(null!, SuspensionReason.ExternalDelete, Hash, At))
            .ParamName.ShouldBe("shard");
        Should.Throw<ArgumentNullException>(() => new MutationSuspension(East, SuspensionReason.ExternalDelete, null!, At))
            .ParamName.ShouldBe("evidenceHash");
    }

    [Fact]
    public void Reasons_ArePinned_BecauseTheyArePersisted()
    {
        Enum.GetValues<SuspensionReason>().ShouldBe(
            [SuspensionReason.ExternalDelete, SuspensionReason.LineageMismatch, SuspensionReason.LineageUnavailable]);
        ((int)SuspensionReason.ExternalDelete).ShouldBe(1);
        ((int)SuspensionReason.LineageMismatch).ShouldBe(2);
        ((int)SuspensionReason.LineageUnavailable).ShouldBe(3);
    }
}
