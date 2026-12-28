using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// A restored ledger record carries the claim facts opened from its ClaimFacts evidence (#118), which must belong to the
/// stored admission: its ID, interaction kind, entry identities and target.
/// </summary>
public sealed class LedgerRecordTests
{
    [Fact]
    public void Restore_CarriesTheClaimFacts()
    {
        var fixture = new LedgerFixture();
        ClaimFacts claimFacts = fixture.ClaimFactsFor();

        LedgerRecord record = Restore(fixture, claimFacts);

        record.ClaimFacts.ShouldBeSameAs(claimFacts);
    }

    public static TheoryData<string> ForeignClaimFacts => ["another admission", "another kind", "another identity", "another target"];

    [Theory]
    [MemberData(nameof(ForeignClaimFacts))]
    public void Restore_RefusesClaimFactsOfAnotherAdmission(string foreign)
    {
        var fixture = new LedgerFixture();
        var other = new QualifiedIdentity(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("someone-else"));
        ClaimFacts claimFacts = foreign switch
        {
            "another admission" => fixture.ClaimFactsFor(admissionId: Guid.NewGuid()),
            "another kind" => new LedgerFixture(interactionKind: "delete").ClaimFactsFor(admissionId: fixture.AdmissionId),
            "another identity" => fixture.ClaimFactsFor(identities: [other]),
            _ => fixture.ClaimFactsFor(target: new Target(ShardAlias.Parse(LedgerFixture.Alias), 3, 8)),
        };

        Should.Throw<ArgumentException>(() => Restore(fixture, claimFacts));
    }

    private static LedgerRecord Restore(LedgerFixture fixture, ClaimFacts claimFacts)
    {
        LedgerReplayFacts facts = fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash);
        return LedgerRecord.Restore(
            LedgerFixture.Federation,
            fixture.LedgerKey,
            EvidenceTransitions.Claimed,
            fixture.Target,
            fixture.AdmissionId,
            facts,
            claimFacts,
            LedgerIntent.IdentityKeysOf(facts, LedgerFixture.Keys),
            1,
            LedgerFixture.Keys);
    }
}
