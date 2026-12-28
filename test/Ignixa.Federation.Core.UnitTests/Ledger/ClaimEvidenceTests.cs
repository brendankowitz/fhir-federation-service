using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// The claim's derivations the ledger and the zero-SQL rebuild share (<see cref="ClaimEvidence"/>): the ledger frame,
/// both chains' record keys and the locks a claim writes under.
/// </summary>
public sealed class ClaimEvidenceTests
{
    [Fact]
    public void LedgerFrame_IsTheFrameTheLedgerKeyIsDerivedFrom()
    {
        var fixture = new LedgerFixture();

        PlacementFrame frame = ClaimEvidence.LedgerFrame(LedgerFixture.Federation, fixture.Facts());

        frame.ShouldBe(PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, fixture.Interaction, fixture.Token));
        LedgerFixture.Keys.ProtectLedgerLookup(frame).ShouldBe(fixture.LedgerKey);
    }

    [Fact]
    public void RecordKeys_AreTheTwoChainsOverTheLedgerFrame_AndDiffer()
    {
        var fixture = new LedgerFixture();
        PlacementFrame frame = ClaimEvidence.LedgerFrame(LedgerFixture.Federation, fixture.Facts());

        string ledger = ClaimEvidence.LedgerRecordKey(LedgerFixture.Keys, frame);
        string claimFacts = ClaimEvidence.ClaimFactsRecordKey(LedgerFixture.Keys, frame);

        ledger.ShouldBe(LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Ledger, frame)));
        claimFacts.ShouldBe(LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame)));
        claimFacts.ShouldNotBe(ledger);
    }

    [Fact]
    public void ClaimLocks_AreTheLedgerLock_EveryIdentityLock_AndBothHeadLocks()
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity second = new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("second"));
        LedgerReplayFacts facts = fixture.Facts(identities: [.. fixture.Identities, second]);
        PlacementFrame frame = ClaimEvidence.LedgerFrame(LedgerFixture.Federation, facts);
        HmacPlacementKeyProtector keys = LedgerFixture.Keys;

        PlacementLockKey[] locks = ClaimEvidence.ClaimLocks(LedgerFixture.Federation, keys, facts);

        locks.ShouldBe(
            [
                keys.ProtectLock(PlacementLockClass.Ledger, frame),
                keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(fixture.Identities[0])),
                keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(second)),
                keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Ledger, frame)),
                keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame)),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void ClaimedFactNames_AreTheStoredNames()
    {
        ClaimedFactNames.AdmissionId.ShouldBe("admissionId");
        ClaimedFactNames.Fingerprint.ShouldBe("fingerprint");
        ClaimedFactNames.CallerScopeHash.ShouldBe("callerScopeHash");
        ClaimedFactNames.GrantDigest.ShouldBe("grantDigest");
        ClaimedFactNames.InteractionKind.ShouldBe("interactionKind");
        ClaimedFactNames.ClaimFactsHash.ShouldBe("claimFactsHash");
    }
}
