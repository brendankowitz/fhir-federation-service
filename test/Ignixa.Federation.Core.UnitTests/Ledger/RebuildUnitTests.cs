using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// Rebuilding a whole unit from its sealed evidence alone, with no SQL (<see cref="ClaimEvidence.RebuildUnit"/>): every
/// claim the ledger wrote, the assignments and reserved pairs the catalog wrote for its creates and the versions the
/// committed range gave them come back, and every disagreement among the manifest, the seal and the members, and every
/// member no current producer writes, is refused with the payload-free <see cref="PlacementUnavailableException"/>.
/// </summary>
public sealed class RebuildUnitTests
{
    private static readonly ShardAlias OtherAlias = ShardAlias.Parse("m3x9");

    [Fact]
    public void RebuildUnit_ACreateThatAssignsItsKey_RestoresTheClaimTheAssignmentThePairAndTheirVersions()
    {
        UnitClaim create = UnitClaim.Create("1");
        var unit = new SealedUnit(create) { AssignedHere = [create.PlacementKey], CatalogFirst = 41 };
        SealedInputs inputs = unit.Commit();

        RebuiltUnit rebuilt = Rebuild(inputs, unit.Protector);

        LedgerRecord claim = rebuilt.Claims.ShouldHaveSingleItem();
        claim.State.Transition.ShouldBe(EvidenceTransitions.Claimed);
        claim.Binding.LedgerKey.ShouldBe(create.Fixture.LedgerKey);
        claim.Binding.Target.ShouldBe(create.Target);
        claim.Binding.Sentinels.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<QualifiedIdentity, SentinelId>(create.Fixture.Identities[0], create.Fixture.Sentinel));
        claim.ClaimFacts.Placements.ShouldBe([new CreateFact(0, create.Fixture.Sentinel, create.PlacementKey)]);
        claim.Version.ShouldBe(0UL);
        rebuilt.Assignments.ShouldBe([new Assignment(create.PlacementKey, UnitClaim.Alias, 1, 1)]);
        rebuilt.Pairs.ShouldBe([create.Pair()]);

        // Version First + i is the i-th catalog member's: the Assigned, then the target's and the sentinel's Reserved.
        EvidenceReceipt[] catalog = [.. inputs.Members.Select(m => m.Receipt).Where(r => r.Chain.StartsWith("placement/", StringComparison.Ordinal))];
        catalog.Length.ShouldBe(3);
        rebuilt.CatalogVersions.ShouldBe([(catalog[0], 41L), (catalog[1], 42L), (catalog[2], 43L)]);
        rebuilt.MinimumCatalogCounter.ShouldBe(43);
    }

    [Fact]
    public void RebuildUnit_ACreateUnderAnExistingAssignment_ReservesAtTheKeysPinnedEpochAndAssignsNothing()
    {
        UnitClaim create = UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7));
        var unit = new SealedUnit(create) { CatalogFirst = 900 };
        SealedInputs inputs = unit.Commit();

        RebuiltUnit rebuilt = Rebuild(inputs, unit.Protector);

        rebuilt.Claims.ShouldHaveSingleItem().Binding.Target.ShouldBe(create.Target);
        rebuilt.Assignments.ShouldBeEmpty();
        ReservedCreate pair = rebuilt.Pairs.ShouldHaveSingleItem();
        pair.ShouldBe(create.Pair());
        pair.Target.PlacementEpoch.ShouldBe(7);
        pair.Target.ReservationOwner.ShouldBe(ReservationOwners.OfLedgerEntry(create.Fixture.LedgerKey));
        rebuilt.CatalogVersions.Select(v => v.Version).ShouldBe([900L, 901L]);
        rebuilt.MinimumCatalogCounter.ShouldBe(901);
    }

    [Fact]
    public void RebuildUnit_ALedgerOnlyUnit_RestoresEveryClaimInManifestOrder_WithNoCatalogFloor()
    {
        UnitClaim update = UnitClaim.Of("1", "update");
        UnitClaim delete = UnitClaim.Of("2", "delete");
        var unit = new SealedUnit(update, delete);

        RebuiltUnit rebuilt = Rebuild(unit.Commit(), unit.Protector);

        rebuilt.Claims.Select(claim => claim.Binding.LedgerKey).ShouldBe([update.Fixture.LedgerKey, delete.Fixture.LedgerKey]);
        rebuilt.Claims[0].Facts.Encode().ShouldBe(update.Fixture.Facts(claimFactsHash: rebuilt.Claims[0].Facts.ClaimFactsHash).Encode());
        rebuilt.Assignments.ShouldBeEmpty();
        rebuilt.Pairs.ShouldBeEmpty();
        rebuilt.CatalogVersions.ShouldBeEmpty();
        rebuilt.MinimumCatalogCounter.ShouldBe(0);
    }

    [Fact]
    public void RebuildUnit_InterleavedLedgerRecords_RestoreClaimsAndPairsInTheOrderOfTheirClaimFactsRecords()
    {
        // Facts(A), Facts(B), Claimed(B), Claimed(A): the order of the ClaimFacts records wins, not of the Claimed ones.
        UnitClaim a = UnitClaim.Create("1", new Target(UnitClaim.Alias, 3, 7));
        UnitClaim b = UnitClaim.Create("2", new Target(UnitClaim.Alias, 3, 7));
        var unit = new SealedUnit(a, b)
        {
            LedgerOrder = [(0, EvidenceTransitions.ClaimFacts), (1, EvidenceTransitions.ClaimFacts), (1, EvidenceTransitions.Claimed), (0, EvidenceTransitions.Claimed)],
        };

        RebuiltUnit rebuilt = Rebuild(unit.Commit(), unit.Protector);

        rebuilt.Claims.Select(claim => claim.Binding.LedgerKey).ShouldBe([a.Fixture.LedgerKey, b.Fixture.LedgerKey]);
        rebuilt.Pairs.ShouldBe([a.Pair(), b.Pair()]);
    }

    [Fact]
    public void RebuildUnit_ThroughTheOpenOnlyProtector_MakesNoEncryption()
    {
        UnitClaim create = UnitClaim.Create("1");
        var unit = new SealedUnit(create, UnitClaim.Of("2", "update")) { AssignedHere = [create.PlacementKey] };
        SealedInputs inputs = unit.Commit();
        var counter = new FakeEncryptionCounter();

        RebuiltUnit rebuilt = Rebuild(inputs, new ReplayFactSealing(unit.Protector, counter).Opener);

        rebuilt.Claims.Count.ShouldBe(2);
        counter.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(EvidenceTransitions.Committed)]
    [InlineData(EvidenceTransitions.Retired)]
    [InlineData(EvidenceTransitions.Quarantined)]
    [InlineData(EvidenceTransitions.QuarantineCleared)]
    public void RebuildUnit_APlacementMemberAfterGenesis_IsRefused(string transition)
    {
        // The target's chain moves on in the same unit; no post-genesis placement transition is rebuildable yet.
        UnitClaim create = UnitClaim.Create("1");
        var unit = new SealedUnit(create)
        {
            AssignedHere = [create.PlacementKey],
            Placements = changes => [.. changes, changes[1] with { Transition = transition, Sequence = 2 }],
        };

        ShouldBeRefused(unit);
    }

    [Fact]
    public void RebuildUnit_AnAssignedMemberAfterGenesis_IsRefused()
    {
        // Every other check passes: the Assigned record names the created key's chain and the fresh target, and coverage
        // compares no sequence. Only the sequence-1 rule refuses it (PR1b left a later Assigned decodable for rebalancing).
        UnitClaim create = UnitClaim.Create("1");
        var unit = new SealedUnit(create)
        {
            AssignedHere = [create.PlacementKey],
            Placements = changes => [changes[0] with { Sequence = 2 }, .. changes.Skip(1)],
        };

        ShouldBeRefused(unit);
    }

    [Fact]
    public void RebuildUnit_ARegisteredMember_IsRefusedUntilPart2()
    {
        // A Registered genesis on the create target's own chain, in place of its Reserved: refused whatever the unit holds,
        // since no census code writes one before Part 2.
        UnitClaim create = UnitClaim.Create("1");
        var unit = new SealedUnit(create)
        {
            AssignedHere = [create.PlacementKey],
            Placements = changes => [changes[0], changes[1] with { Transition = EvidenceTransitions.Registered }, changes[2]],
        };

        ShouldBeRefused(unit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RebuildUnit_TheCensusChain_IsRefusedUntilTheCensusCodeExists(bool administered)
    {
        // A census claim (Claimed of kind census) and, when administered, its Administered terminal in the same unit. It is
        // refused before any claim facts are opened: the later rule that also refuses the census kind (LedgerRecord.Restore)
        // runs after the open, and census code will change it.
        var unit = new SealedUnit(UnitClaim.Of("1", AdministeredClaims.CensusKind)) { Administer = administered };
        SealedInputs inputs = unit.Commit();
        var opener = new CountingOpener(unit.Protector);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, opener));

        failure.InnerException.ShouldBeNull();
        opener.Opens.ShouldBe(0);
    }

    [Fact]
    public void RebuildUnit_AnAdministeredRecordAfterAnUpdateClaim_IsRefused()
    {
        var unit = new SealedUnit(UnitClaim.Of("1", "update")) { Administer = true };

        ShouldBeRefused(unit);
    }

    [Fact]
    public void RebuildUnit_TwoClaimsSharingAnAdmissionId_AreRefused()
    {
        // Each claim alone is valid (its own ledger key, its facts sealed under the shared id), but the ledger holds an
        // admission once ([ledger].[Intent] UQ_Intent_AdmissionId), so the unit could not be restored.
        UnitClaim first = UnitClaim.Of("1", "update");
        var second = new UnitClaim(new LedgerFixture("2", admissionId: first.Fixture.AdmissionId), first.Target);
        var alone = new SealedUnit(second);
        Rebuild(alone.Commit(), alone.Protector).Claims.ShouldHaveSingleItem();

        ShouldBeRefused(new SealedUnit(first, second));
    }

    [Theory]
    [InlineData("transaction")]
    [InlineData("batch")]
    public void RebuildUnit_ATransactionOrBatchClaim_IsRefused(string interactionKind)
    {
        ShouldBeRefused(new SealedUnit(UnitClaim.Of("1", interactionKind)));
    }

    [Theory]
    [InlineData("assigned-for-no-entry")]
    [InlineData("reserved-missing:target")]
    [InlineData("reserved-missing:sentinel")]
    [InlineData("reserved-extra")]
    [InlineData("reserved-for-another-sentinel")]
    [InlineData("reserved-for-another-identity")]
    [InlineData("reserved-target:alias")]
    [InlineData("reserved-target:generation")]
    [InlineData("reserved-target:epoch")]
    [InlineData("reserved-as-assigned")]
    [InlineData("assigned-target:alias")]
    [InlineData("assigned-target:generation")]
    [InlineData("assigned-target:epoch")]
    [InlineData("assigned-as-reserved")]
    [InlineData("created-assignment-at-a-pinned-epoch")]
    [InlineData("placement-under-another-activation")]
    [InlineData("placement-fact:tampered-binding")]
    [InlineData("placement-fact:missing-binding")]
    [InlineData("placement-fact:extra")]
    [InlineData("lock-missing:reserve-target")]
    [InlineData("lock-missing:reserve-sentinel")]
    [InlineData("lock-missing:reserve-target-head")]
    [InlineData("lock-missing:reserve-sentinel-head")]
    [InlineData("lock-missing:assignment")]
    [InlineData("lock-missing:assignment-head")]
    [InlineData("lock-missing:ledger")]
    [InlineData("claimed-without-claim-facts")]
    [InlineData("claim-facts-without-claimed")]
    [InlineData("claimed-tampered:fingerprint")]
    [InlineData("claimed-tampered:claimFactsHash")]
    [InlineData("ledger-after-claimed:Dispatched")]
    [InlineData("claimed-after-genesis:create")]
    [InlineData("claimed-after-genesis:update")]
    [InlineData("claimed-after-genesis:update-at-3")]
    [InlineData("manifest-tampered")]
    [InlineData("manifest-receipt-of-another-unit")]
    [InlineData("seal-of-another-unit")]
    [InlineData("seal-tampered:first")]
    [InlineData("seal-tampered:count")]
    [InlineData("member-missing")]
    [InlineData("member-extra")]
    [InlineData("member-duplicated")]
    [InlineData("member-bytes-of-another-member")]
    [InlineData("member-bytes-tampered")]
    [InlineData("manifest-rehashed:claim-dropped")]
    [InlineData("manifest-rehashed:catalog-reordered")]
    [InlineData("another-federation")]
    public void RebuildUnit_EvidenceThatDisagrees_IsRefusedWithoutDetail(string refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        UnitClaim create = UnitClaim.Create("1");
        UnitClaim update = UnitClaim.Of("2", "update");
        var unit = new SealedUnit(create, update) { AssignedHere = [create.PlacementKey] };
        SealedInputs inputs = Disagreeing(refusal, unit, create);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, unit.Protector));

        failure.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuildUnit_AnOpenerThatCancelsItsOwnWork_IsRefusedWithoutDetail(bool taskCanceled)
    {
        var unit = new SealedUnit(UnitClaim.Of("1", "update"));
        SealedInputs inputs = unit.Commit();
        const string Detail = "protector timed out on key version 1";
        Exception cancellation = taskCanceled ? new TaskCanceledException(Detail) : new OperationCanceledException(Detail);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(
            () => Rebuild(inputs, new CancellingOpener(unit.Protector, cancellation)));

        failure.InnerException.ShouldBeNull();
        failure.Message.ShouldNotContain(Detail);
    }

    [Fact]
    public void RebuildUnit_NullArguments_AreCallerErrors_NotUnavailability()
    {
        var unit = new SealedUnit(UnitClaim.Of("1", "update"));
        SealedInputs inputs = unit.Commit();

        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Federation = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs, null!));
        Should.Throw<ArgumentNullException>(() => ClaimEvidence.RebuildUnit(
            LedgerFixture.Federation, null!, unit.Protector, inputs.Manifest, inputs.ManifestReceipt, inputs.Seal, inputs.Members));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { ManifestReceipt = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Members = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Members = [.. inputs.Members, null!] }, unit.Protector));
    }

    internal static RebuiltUnit Rebuild(SealedInputs inputs, IReplayFactProtector opener) =>
        ClaimEvidence.RebuildUnit(inputs.Federation, LedgerFixture.Keys, opener, inputs.Manifest, inputs.ManifestReceipt, inputs.Seal, inputs.Members);

    internal static void ShouldBeRefused(SealedUnit unit)
    {
        SealedInputs inputs = unit.Commit();

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, unit.Protector));

        failure.InnerException.ShouldBeNull();
    }

    // One way the evidence handed to a unit rebuild can disagree, against a unit that otherwise commits an assigning
    // create (members: Assigned, target Reserved, sentinel Reserved) and an update.
    private static SealedInputs Disagreeing(string refusal, SealedUnit unit, UnitClaim create)
    {
        string[] parts = refusal.Split(':');
        SealedInputs own = unit.Commit();
        ReservedCreate pair = create.Pair();
        ReserveLocks reserve = CreateEvidence.ReserveLocks(LedgerFixture.Keys, pair.Target.Identity, pair.Sentinel.Identity);
        (PlacementLockKey assignment, PlacementLockKey assignmentHead) = CreateEvidence.AssignmentLocks(LedgerFixture.Keys, create.PlacementKey);
        UnitClaim stranger = UnitClaim.Create("9");
        return parts[0] switch
        {
            "assigned-for-no-entry" => (unit with
            {
                Placements = changes => [.. changes, PlacementChange.Of(CreateEvidence.Assigned(LedgerFixture.Keys, stranger.PlacementKey, UnitClaim.Alias))],
            }).Commit(),
            "reserved-missing" => (unit with { Placements = changes => changes.Where((_, i) => i != (parts[1] == "target" ? 1 : 2)) }).Commit(),
            "reserved-extra" => (unit with
            {
                Placements = changes => [.. changes, PlacementChange.Of(CreateEvidence.Reserved(LedgerFixture.Keys, stranger.Pair()).Target)],
            }).Commit(),
            "reserved-for-another-sentinel" => (unit with
            {
                Placements = changes =>
                [
                    changes[0], changes[1],
                    PlacementChange.Of(CreateEvidence.Reserved(LedgerFixture.Keys, (create with { Fixture = WithSentinel(create.Fixture) }).Pair()).Sentinel),
                ],
            }).Commit(),
            "reserved-for-another-identity" => (unit with
            {
                Placements = changes => [changes[0], PlacementChange.Of(CreateEvidence.Reserved(LedgerFixture.Keys, stranger.Pair()).Target), changes[2]],
            }).Commit(),
            "reserved-target" => (unit with { Placements = changes => [changes[0], .. changes.Skip(1).Select(c => c with { Target = Moved(c.Target, parts[1]) })] }).Commit(),
            "reserved-as-assigned" => (unit with { Placements = changes => [changes[0], changes[1] with { Transition = EvidenceTransitions.Assigned }, changes[2]] }).Commit(),
            "assigned-target" => (unit with { Placements = changes => [changes[0] with { Target = Moved(changes[0].Target, parts[1]) }, .. changes.Skip(1)] }).Commit(),
            "assigned-as-reserved" => (unit with { Placements = changes => [changes[0] with { Transition = EvidenceTransitions.Reserved }, .. changes.Skip(1)] }).Commit(),

            // The claim pins epoch 7, as under an existing assignment, yet its unit created the key's assignment at epoch 1.
            "created-assignment-at-a-pinned-epoch" => (unit with
            {
                Claims = [create with { Target = new Target(UnitClaim.Alias, 1, 7) }, unit.Claims[1]],
            }).Commit(),
            "placement-under-another-activation" => (unit with { PlacementActivation = Guid.NewGuid() }).Commit(),
            "placement-fact" => (unit with { PlacementFacts = (i, facts) => EditFact(i, facts, parts[1]) }).Commit(),
            "lock-missing" => (unit with
            {
                Locks = locks => locks.Where(l => l != parts[1] switch
                {
                    "reserve-target" => reserve.Target,
                    "reserve-sentinel" => reserve.Sentinel,
                    "reserve-target-head" => reserve.TargetHead,
                    "reserve-sentinel-head" => reserve.SentinelHead,
                    "assignment" => assignment,
                    "assignment-head" => assignmentHead,
                    _ => ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, create.Fixture.Facts())[0],
                }),
            }).Commit(),
            "claimed-without-claim-facts" => (unit with { OmitLedger = (1, EvidenceTransitions.ClaimFacts) }).Commit(),
            "claim-facts-without-claimed" => (unit with { OmitLedger = (1, EvidenceTransitions.Claimed) }).Commit(),
            "claimed-tampered" => (unit with { ClaimedFacts = (i, facts) => facts[parts[1]] = i == 0 ? new string('0', 64) : facts[parts[1]] }).Commit(),
            "ledger-after-claimed" => (unit with { AfterClaimed = parts[1] }).Commit(),

            // The claim's Claimed record follows a head another attempt wrote: create (index 0) or update (index 1) at
            // sequence 2, or the update at sequence 3, as after an Administered another attempt wrote at sequence 2.
            "claimed-after-genesis" => (unit with
            {
                ClaimedSequence = parts[1] switch { "create" => (0, 2), "update" => (1, 2), _ => (1, 3) },
            }).Commit(),
            "manifest-tampered" => own with { Manifest = Flipped(own.Manifest) },
            "manifest-receipt-of-another-unit" => own with { ManifestReceipt = (unit with { Activation = Guid.NewGuid() }).Commit().ManifestReceipt },
            "seal-of-another-unit" => own with { Seal = (unit with { Activation = Guid.NewGuid() }).Commit().Seal },
            "seal-tampered" => own with { Seal = Replaced(own.Seal, parts[1] == "first" ? ("\"first\":41", "\"first\":0") : ("\"count\":3", "\"count\":2")) },
            "member-missing" => own with { Members = [.. own.Members.Skip(1)] },
            "member-extra" => own with { Members = [.. own.Members, (unit with { Attempt = own.ManifestReceipt.AttemptId }).Commit().Members[0]] },
            "member-duplicated" => own with { Members = [.. own.Members.Take(own.Members.Count - 1), own.Members[0]] },
            "member-bytes-of-another-member" => own with { Members = [new StoredMember(own.Members[0].Receipt, own.Members[1].Bytes), .. own.Members.Skip(1)] },
            "member-bytes-tampered" => own with
            {
                Members = [.. own.Members.Take(own.Members.Count - 1), new StoredMember(own.Members[^1].Receipt, Flipped(own.Members[^1].Bytes.ToArray()))],
            },

            // A manifest rewritten from the stored members, rehashed, with the seal its committed range then allows: the
            // update's ClaimFacts and Claimed records left out (the stored members with them), or the target's and the
            // sentinel's Reserved swapped, which swaps their catalog versions. Every record still names the stored binding,
            // which the remaining members, in their new order, no longer compute.
            "manifest-rehashed" => Rehashed(own, parts[1] == "claim-dropped"
                ? members => members.Where((_, i) => i is not (2 or 3))
                : members => [.. members.Take(5), members[6], members[5]]),
            "another-federation" => own with { Federation = "federation-other" },
            _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Unknown refusal."),
        };
    }

    private static SealedInputs Rehashed(SealedInputs own, Func<IReadOnlyList<ManifestMember>, IEnumerable<ManifestMember>> members)
    {
        EvidenceManifest original = own.DecodedManifest;
        ManifestMember[] kept = [.. members(original.Members)];
        var manifest = new EvidenceManifest(
            original.AttemptId, original.ActivationId, original.UnitBinding, kept, original.AffectedKeys.Keys, original.Dependencies);
        byte[] bytes = manifest.Encode();
        var receipt = new ManifestReceipt(manifest.AttemptId, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        int n = manifest.CatalogMutations.Count;
        long? first = CommitSeal.Decode(own.Seal, original, own.ManifestReceipt).Range.First;
        CommitSeal seal = CommitSeal.FromCommitted(manifest, receipt, n, n == 0 ? null : first).ShouldNotBeNull();
        return own with
        {
            Manifest = bytes,
            ManifestReceipt = receipt,
            Seal = seal.Encode(),
            Members = [.. own.Members.Where(member => kept.Any(k => k.Receipt == member.Receipt))],
        };
    }

    private static LedgerFixture WithSentinel(LedgerFixture fixture)
    {
        // The same admission under a fresh sentinel: only the sentinel differs, so only its chain's record key does.
        var other = new LedgerFixture("1", "create");
        other.Sentinel.ShouldNotBe(fixture.Sentinel);
        return other;
    }

    private static Target Moved(Target target, string field) => field switch
    {
        "alias" => new Target(OtherAlias, target.Generation, target.PlacementEpoch),
        "generation" => new Target(target.ShardAlias, target.Generation + 1, target.PlacementEpoch),
        _ => new Target(target.ShardAlias, target.Generation, target.PlacementEpoch + 1),
    };

    private static void EditFact(int index, Dictionary<string, string> facts, string edit)
    {
        if (index != 1)
        {
            return;
        }

        switch (edit)
        {
            case "tampered-binding":
                facts[EvidenceRecord.UnitBindingFact] = new string('0', 64);
                break;
            case "missing-binding":
                facts.Remove(EvidenceRecord.UnitBindingFact);
                break;
            default:
                facts["note"] = "extra";
                break;
        }
    }

    private static byte[] Flipped(byte[] bytes)
    {
        byte[] copy = [.. bytes];
        copy[copy.Length / 2] ^= 0x01;
        return copy;
    }

    private static byte[] Replaced(byte[] bytes, (string From, string To) edit)
    {
        string text = System.Text.Encoding.ASCII.GetString(bytes);
        text.ShouldContain(edit.From);
        return System.Text.Encoding.ASCII.GetBytes(text.Replace(edit.From, edit.To, StringComparison.Ordinal));
    }

    // An opener that cancels its own work on every open, as a protector that times out does; it seals through the inner one.
    private sealed class CancellingOpener(IReplayFactProtector inner, Exception cancellation) : IReplayFactProtector
    {
        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) =>
            inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw cancellation;
    }

    // An opener that counts its opens and opens through the inner one.
    private sealed class CountingOpener(IReplayFactProtector inner) : IReplayFactProtector
    {
        public int Opens { get; private set; }

        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) =>
            inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            Opens++;
            return inner.Open(keyVersion, sealedFacts, associatedData);
        }
    }
}
