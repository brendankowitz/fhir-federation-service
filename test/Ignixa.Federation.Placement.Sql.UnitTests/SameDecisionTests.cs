using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The read-back check after each record append: the durable record must be the decision appended, and for a ledger
/// ClaimFacts record that includes the sealed payload, compared byte for byte and never opened.
/// </summary>
public sealed class SameDecisionTests
{
    private static readonly Guid Attempt = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
    private static readonly Guid Activation = Guid.Parse("2b6e9f10-3c4d-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 3, 7);
    private static readonly string Key = new('a', 64);

    [Fact]
    public void SameDecision_AcceptsTheSamePayloadBytes()
    {
        EvidenceRecord appended = Record(TestPayloads.Sealed(1, 1, 2, 3));

        SqlPlacementUnitOfWork.SameDecision(Record(TestPayloads.Sealed(1, 1, 2, 3)), appended).ShouldBeTrue();
    }

    [Theory]
    [InlineData(1, new byte[] { 1, 2, 4 })]
    [InlineData(2, new byte[] { 1, 2, 3 })]
    public void SameDecision_RefusesAnotherPayload(int keyVersion, byte[] ciphertext)
    {
        EvidenceRecord appended = Record(TestPayloads.Sealed(1, 1, 2, 3));

        SqlPlacementUnitOfWork.SameDecision(Record(TestPayloads.Sealed(keyVersion, ciphertext)), appended).ShouldBeFalse();
    }

    private static EvidenceRecord Record(ProtectedPayload payload) =>
        new EvidenceDraft(
            EvidenceStream.Ledger, Key, EvidenceTransitions.ClaimFacts, Target, Activation, 1, DateTimeOffset.UnixEpoch,
            new Dictionary<string, string>(), payload)
        .Bind(Attempt, predecessor: null);
}
