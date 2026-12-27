using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// A ledger intent is built only from facts that agree with the admission binding and rebuild its ledger key; a record
/// read back is restored only when its decrypted facts recompute the same ledger key and operation identities.
/// </summary>
public sealed class LedgerIntentTests
{
    [Fact]
    public void Create_DerivesTheOperationIdentityKeys_FromTheExactIdentities()
    {
        var fixture = new LedgerFixture();

        LedgerIntent intent = fixture.Intent();

        intent.Binding.LedgerKey.ShouldBe(fixture.LedgerKey);
        intent.IdentityKeys.ShouldBe([LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(fixture.Identities[0])))]);
        intent.IdentityKeys[0].ShouldNotContain(fixture.ResourceIdText);
    }

    [Fact]
    public void Create_RefusesFactsThatDoNotRebuildTheLedgerKey()
    {
        var fixture = new LedgerFixture();

        Should.Throw<ArgumentException>(() => LedgerIntent.Create("another-federation", fixture.Binding(), fixture.Facts(), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(stableCaller: "another-caller"), LedgerFixture.Keys));
    }

    [Fact]
    public void Create_RefusesFactsForAnotherAdmission()
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity other = new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("other"));

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(admissionId: Guid.NewGuid()), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(fingerprint: new string('e', 64)), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(identities: [other]), LedgerFixture.Keys));
    }

    [Fact]
    public void Restore_RebuildsTheClaimedState_FromVerifiedFacts()
    {
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();

        LedgerRecord record = LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), intent.IdentityKeys, 42, LedgerFixture.Keys);

        record.State.Transition.ShouldBe(EvidenceTransitions.Claimed);
        record.Binding.LedgerKey.ShouldBe(fixture.LedgerKey);
        record.Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
        record.Binding.Fingerprint.ShouldBe(fixture.Fingerprint);
        record.Binding.Target.ShouldBe(fixture.Target);
        record.Binding.Identities.ShouldBe(fixture.Identities, ignoreOrder: true);
        record.IdentityKeys.ShouldBe(intent.IdentityKeys);
        record.Version.ShouldBe(42UL);
    }

    [Fact]
    public void Restore_RefusesAnyDisagreementWithTheStoredRow()
    {
        var fixture = new LedgerFixture();
        var other = new LedgerFixture("2");
        IReadOnlyList<string> keys = fixture.Intent().IdentityKeys;

        // Facts that rebuild another ledger key, another admission, other identity keys, or a state this format cannot restore.
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, other.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore("another-federation", fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, Guid.NewGuid(), fixture.Facts(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), [new string('f', 64)], 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Dispatched, fixture.Target, fixture.AdmissionId, fixture.Facts(), keys, 1, LedgerFixture.Keys));
    }
}
