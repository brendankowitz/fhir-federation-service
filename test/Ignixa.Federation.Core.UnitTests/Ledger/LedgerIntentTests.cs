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
        intent.IdentityKeys.ShouldBe([LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(fixture.Identities[0])).Keyed]);
        intent.IdentityKeys[0].ShouldNotContain(fixture.ResourceIdText);
    }

    // The barrier is indexed by the identity lock's Keyed value: the one persisted index key for an exact identity.
    [Fact]
    public void TheOperationIdentityKey_IsTheIdentityLocksKeyed_NotTheChainRecordKey()
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity identity = fixture.Identities[0];

        string key = LedgerIntent.OperationIdentityKey(identity, LedgerFixture.Keys);

        key.ShouldBe(LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).Keyed);
        key.ShouldNotBe(LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity))));
    }

    // A store checks the intent against its own federation and identity key before writing anything.
    [Fact]
    public void RequireBuiltWith_RefusesAnotherFederationOrIdentityKey()
    {
        LedgerIntent intent = new LedgerFixture().Intent();
        var otherKey = new HmacPlacementKeyProtector([.. Enumerable.Range(101, 32).Select(i => (byte)i)], LedgerFixture.KeyId);

        intent.RequireBuiltWith(LedgerFixture.Federation, LedgerFixture.Keys);
        Should.Throw<ArgumentException>(() => intent.RequireBuiltWith("another-federation", LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => intent.RequireBuiltWith(LedgerFixture.Federation, otherKey));
    }

    // A caller cannot reach the validated keys through the exposed list: it is not the array, and it refuses writes.
    [Fact]
    public void TheExposedIdentityKeys_CannotBeReplaced()
    {
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        LedgerRecord record = LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), intent.IdentityKeys, 1, LedgerFixture.Keys);
        string original = intent.IdentityKeys[0];

        foreach (IReadOnlyList<string> exposed in new[] { intent.IdentityKeys, record.IdentityKeys })
        {
            (exposed as string[]).ShouldBeNull();
            Should.Throw<NotSupportedException>(() => ((IList<string>)exposed)[0] = new string('f', 64));
        }

        intent.IdentityKeys[0].ShouldBe(original);
        record.IdentityKeys[0].ShouldBe(original);
    }

    [Fact]
    public void Create_RefusesFactsThatDoNotRebuildTheLedgerKey()
    {
        var fixture = new LedgerFixture();

        Should.Throw<ArgumentException>(() => LedgerIntent.Create("another-federation", fixture.Binding(), fixture.Facts(), fixture.ClaimFactsFor(), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(stableCaller: "another-caller"), fixture.ClaimFactsFor(), LedgerFixture.Keys));
    }

    [Fact]
    public void Create_RefusesFactsForAnotherAdmission()
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity other = new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("other"));

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(admissionId: Guid.NewGuid()), fixture.ClaimFactsFor(), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(fingerprint: new string('e', 64)), fixture.ClaimFactsFor(), LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(identities: [other]), fixture.ClaimFactsFor(), LedgerFixture.Keys));
    }

    // The claimed kind is what a read restores as the binding's interaction, so a binding that disagrees with it is refused
    // at creation: a one-entry transaction claimed as "update" would otherwise read back as a standalone update.
    [Theory]
    [InlineData("update", DispatchInteraction.Transaction)]
    [InlineData("update", DispatchInteraction.Delete)]
    [InlineData("delete", DispatchInteraction.Update)]
    [InlineData("delete", DispatchInteraction.Transaction)]
    [InlineData("create", DispatchInteraction.Transaction)]
    public void Create_RefusesABindingWhoseInteractionDiffersFromTheClaimedKind(string kind, DispatchInteraction interaction)
    {
        var fixture = new LedgerFixture(interactionKind: kind);
        var binding = new AdmissionBinding(fixture.LedgerKey, fixture.AdmissionId, fixture.Fingerprint, fixture.Target, interaction, fixture.Identities);

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, binding, fixture.Facts(), fixture.ClaimFactsFor(), LedgerFixture.Keys))
            .ParamName.ShouldBe("binding");
    }

    // A claim admits update, delete and a standalone create; a transaction or bundle that may create (#170) is not claimed,
    // so a kind outside the claim's ordinal vocabulary is the caller's bad input, refused before any store sees it,
    // whatever binding comes with it.
    [Theory]
    [InlineData("Create", DispatchInteraction.Create)]
    [InlineData("transaction", DispatchInteraction.Transaction)]
    [InlineData("patch", DispatchInteraction.Update)]
    [InlineData("Update", DispatchInteraction.Update)]
    [InlineData("census", DispatchInteraction.Create)]
    [InlineData("census", DispatchInteraction.Transaction)]
    [InlineData("import", DispatchInteraction.Create)]
    [InlineData("import", DispatchInteraction.Transaction)]
    public void Create_RefusesAKindNoClaimAdmits(string kind, DispatchInteraction interaction)
    {
        var fixture = new LedgerFixture(interactionKind: kind);
        Dictionary<QualifiedIdentity, SentinelId>? sentinels =
            interaction == DispatchInteraction.Create ? new() { [fixture.Identities[0]] = SentinelId.New() } : null;
        var binding = new AdmissionBinding(
            fixture.LedgerKey, fixture.AdmissionId, fixture.Fingerprint, fixture.Target, interaction, fixture.Identities, sentinels);

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, binding, fixture.Facts(), fixture.ClaimFactsFor(), LedgerFixture.Keys))
            .Message.ShouldStartWith("The interaction kind is not one a claim admits.");
    }

    [Fact]
    public void Restore_RebuildsTheClaimedState_FromVerifiedFacts()
    {
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();

        LedgerRecord record = LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), intent.IdentityKeys, 42, LedgerFixture.Keys);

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
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, other.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore("another-federation", fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, Guid.NewGuid(), fixture.Facts(), fixture.ClaimFactsFor(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), [new string('f', 64)], 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Dispatched, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), keys, 1, LedgerFixture.Keys));
        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Administered, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), keys, 2, LedgerFixture.Keys));
    }

    // The stored kind is the binding's frozen top-level interaction, so a restored update stays eligible for the
    // capability certified for a standalone update, and a restored delete never is.
    [Theory]
    [InlineData("update", DispatchInteraction.Update)]
    [InlineData("delete", DispatchInteraction.Delete)]
    [InlineData("create", DispatchInteraction.Create)]
    public void Restore_FreezesTheStoredKindAsTheBindingsInteraction(string kind, DispatchInteraction expected)
    {
        var fixture = new LedgerFixture(interactionKind: kind);

        LedgerRecord record = LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), fixture.Intent().IdentityKeys, 1, LedgerFixture.Keys);

        record.Binding.Interaction.ShouldBe(expected);
    }

    // A kind no claim admits, or an admitted kind spelled otherwise, is inconsistent stored data: the match is ordinal and
    // never guesses an interaction.
    [Theory]
    [InlineData("transaction")]
    [InlineData("patch")]
    [InlineData("Update")]
    [InlineData("DELETE")]
    [InlineData("CREATE")]
    [InlineData(" update")]
    [InlineData("census")]
    [InlineData("import")]
    public void Restore_RefusesAStoredKindNoClaimAdmits(string kind)
    {
        var fixture = new LedgerFixture(interactionKind: kind);
        LedgerReplayFacts facts = fixture.Facts();
        string[] keys = LedgerIntent.IdentityKeysOf(facts, LedgerFixture.Keys);

        Should.Throw<ArgumentException>(() => LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, facts, fixture.ClaimFactsFor(), keys, 1, LedgerFixture.Keys))
            .ParamName.ShouldBe("facts");
    }

    public static TheoryData<string> MismatchedClaimFacts => ["admission", "interaction kind", "identities", "target", "hash already set"];

    // The claim facts belong to the binding: its admission, the facts' interaction kind, exactly its identities and its
    // pinned target. Replay facts that already carry a claim-facts hash are refused: only the store sets it, after sealing.
    [Theory]
    [MemberData(nameof(MismatchedClaimFacts))]
    public void Create_RefusesClaimFactsThatDoNotBelongToTheBinding(string mismatch)
    {
        var fixture = new LedgerFixture();
        QualifiedIdentity other = new(fixture.Identities[0].ShardAlias, fixture.Identities[0].Type, ResourceId.Parse("other-identity"));
        ClaimFacts claimFacts = mismatch switch
        {
            "admission" => fixture.ClaimFactsFor(admissionId: Guid.NewGuid()),
            "interaction kind" => new ClaimFacts(fixture.AdmissionId, "delete", fixture.ClaimFactsFor().IdentityMap, fixture.ClaimFactsFor().Targets, fixture.ClaimFactsFor().Expectations, []),
            "identities" => fixture.ClaimFactsFor(identities: [other]),
            "target" => fixture.ClaimFactsFor(target: new Target(fixture.Target.ShardAlias, fixture.Target.Generation + 1, fixture.Target.PlacementEpoch)),
            _ => fixture.ClaimFactsFor(),
        };
        LedgerReplayFacts facts = mismatch == "hash already set" ? fixture.Facts(claimFactsHash: LedgerFixture.ClaimFactsHash) : fixture.Facts();

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), facts, claimFacts, LedgerFixture.Keys));
    }

    // A create's claim facts carry exactly the binding's frozen sentinel: another sentinel for the same entry is another
    // admission's create, refused before any store sees it.
    [Fact]
    public void Create_RefusesCreateFactsWithAnotherSentinelThanTheBindings()
    {
        var fixture = new LedgerFixture(interactionKind: "create");
        ClaimFacts own = fixture.ClaimFactsFor();
        var other = new ClaimFacts(
            fixture.AdmissionId, "create", own.IdentityMap, own.Targets, own.Expectations, [new CreateFact(0, SentinelId.New(), fixture.Key)]);

        Should.Throw<ArgumentException>(() => LedgerIntent.Create(LedgerFixture.Federation, fixture.Binding(), fixture.Facts(), other, LedgerFixture.Keys))
            .ParamName.ShouldBe("claimFacts");
    }

    // A standalone create is claimed with its one create entry, and a read restores the binding's frozen sentinel map
    // from that entry, so the restored binding is the one claimed.
    [Fact]
    public void ACreate_IsClaimed_AndRestoresItsFrozenSentinel()
    {
        var fixture = new LedgerFixture(interactionKind: "create");
        LedgerIntent intent = fixture.Intent();

        LedgerRecord record = LedgerRecord.Restore(
            LedgerFixture.Federation, fixture.LedgerKey, EvidenceTransitions.Claimed, fixture.Target, fixture.AdmissionId, fixture.Facts(), fixture.ClaimFactsFor(), intent.IdentityKeys, 1, LedgerFixture.Keys);

        intent.Binding.Interaction.ShouldBe(DispatchInteraction.Create);
        intent.ClaimFacts.Placements.ShouldBe([new CreateFact(0, fixture.Sentinel, fixture.Key)]);
        record.Binding.Sentinels.ShouldBe(fixture.Binding().Sentinels);
    }

    [Fact]
    public void Create_KeepsTheClaimFacts()
    {
        var fixture = new LedgerFixture();

        fixture.Intent().ClaimFacts.EntryIdentities.ShouldBe(fixture.Identities, ignoreOrder: true);
    }
}
