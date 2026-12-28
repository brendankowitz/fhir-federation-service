using System.Globalization;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// Rebuilding a claim from its sealed evidence alone, with no SQL (<see cref="ClaimEvidence.Rebuild"/>): the claim the
/// ledger wrote comes back byte for byte, a rebuild only opens, and every disagreement among the manifest, the seal and
/// the claim's two records is refused with the payload-free <see cref="PlacementUnavailableException"/>.
/// </summary>
public sealed class ClaimEvidenceRebuildTests
{
    private static readonly DateTimeOffset Utc = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Theory]
    [InlineData(LedgerFixture.InteractionKind)]
    [InlineData("delete")]
    public void Rebuild_AClaimsSealedEvidence_RestoresTheClaimTheLedgerWrote(string interactionKind)
    {
        var unit = new ClaimUnit(new LedgerFixture(interactionKind: interactionKind));
        Inputs inputs = unit.Commit();

        LedgerRecord rebuilt = Rebuild(inputs, unit.Protector);

        // The replay facts are the ILRF plaintext the ledger seals into SQL: the admission's facts and the claim-facts hash.
        rebuilt.Facts.Encode().ShouldBe(unit.Fixture.Facts().WithClaimFactsHash(inputs.ClaimFactsHash).Encode());
        rebuilt.State.Transition.ShouldBe(EvidenceTransitions.Claimed);
        rebuilt.State.Binding.LedgerKey.ShouldBe(unit.Fixture.LedgerKey);
        rebuilt.State.Binding.AdmissionId.ShouldBe(unit.Fixture.AdmissionId);
        rebuilt.State.Binding.Fingerprint.ShouldBe(unit.Fixture.Fingerprint);
        rebuilt.State.Binding.Target.ShouldBe(unit.Fixture.Target);
        rebuilt.ClaimFacts.AdmissionId.ShouldBe(unit.Fixture.AdmissionId);
        rebuilt.ClaimFacts.InteractionKind.ShouldBe(interactionKind);
        rebuilt.IdentityKeys.ShouldBe(
            [.. unit.Fixture.Identities.Select(identity => LedgerIntent.OperationIdentityKey(identity, LedgerFixture.Keys)).Order(StringComparer.Ordinal)]);
        rebuilt.Version.ShouldBe(0UL);
    }

    [Fact]
    public void Rebuild_ThroughTheOpenOnlyProtector_MakesNoEncryption()
    {
        var unit = new ClaimUnit(new LedgerFixture());
        Inputs inputs = unit.Commit();
        var counter = new FakeEncryptionCounter();
        var sealing = new ReplayFactSealing(unit.Protector, counter);

        // The opener refuses to seal with an InvalidOperationException, which Rebuild does not map, so a rebuild that
        // returns sealed nothing; and it reserved nothing.
        LedgerRecord rebuilt = Rebuild(inputs, sealing.Opener);

        rebuilt.Facts.Encode().ShouldBe(unit.Fixture.Facts().WithClaimFactsHash(inputs.ClaimFactsHash).Encode());
        counter.Calls.ShouldBe(0);
    }

    // A create claim's evidence is complete only with the reserved pair its catalog records hold, which a rebuild from the
    // ledger records alone does not have: that is ClaimEvidence.RebuildUnit. LedgerRecord.Restore admits a create, so the
    // refusal is ClaimEvidence's own: an otherwise valid, sealed create claim is unavailable, without detail.
    [Fact]
    public void Rebuild_ACreateClaimsSealedEvidence_IsRefusedWithoutDetail()
    {
        var unit = new ClaimUnit(new LedgerFixture(interactionKind: "create"));
        Inputs inputs = unit.Commit();

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, unit.Protector));

        failure.InnerException.ShouldBeNull();
    }

    // An update claim whose unit also wrote a catalog member, sealed with the version its range gave it: the claim alone
    // would rebuild, but the unit's catalog state would be silently lost, so the single-claim rebuild refuses the unit.
    [Fact]
    public void Rebuild_AManifestWithCatalogMembers_IsRefusedWithoutDetail()
    {
        var unit = new ClaimUnit(new LedgerFixture()) { WithCatalogMember = true };
        Inputs inputs = unit.Commit();
        inputs.Manifest.CatalogMutations.ShouldHaveSingleItem();
        inputs.Seal.Range.First.ShouldBe(41);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, unit.Protector));

        failure.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData("records-under-another-activation")]
    [InlineData("payload-sealed-for-another-activation")]
    [InlineData("seal-of-another-manifest")]
    [InlineData("manifest-receipt-of-another-manifest")]
    [InlineData("records-of-another-unit")]
    [InlineData("claimed-not-a-member")]
    [InlineData("claim-facts-not-a-member")]
    [InlineData("claimed-of-another-attempt")]
    [InlineData("claimed-bytes-of-another-attempt")]
    [InlineData("claimed-not-genesis")]
    [InlineData("records-swapped")]
    [InlineData("claimed-on-another-target")]
    [InlineData("claim-facts-on-another-target")]
    [InlineData("record-keys-of-another-claim")]
    [InlineData("claimed-key-of-another-claim")]
    [InlineData("another-federation")]
    [InlineData("lock-missing:0")]
    [InlineData("lock-missing:1")]
    [InlineData("lock-missing:2")]
    [InlineData("lock-missing:3")]
    [InlineData("tampered:claimFactsHash")]
    [InlineData("tampered:admissionId")]
    [InlineData("tampered:fingerprint")]
    [InlineData("tampered:callerScopeHash")]
    [InlineData("tampered:grantDigest")]
    [InlineData("tampered:interactionKind")]
    [InlineData("missing:claimFactsHash")]
    [InlineData("missing:admissionId")]
    [InlineData("missing:fingerprint")]
    [InlineData("missing:callerScopeHash")]
    [InlineData("missing:grantDigest")]
    [InlineData("missing:interactionKind")]
    [InlineData("tampered:unitBinding")]
    [InlineData("missing:unitBinding")]
    [InlineData("empty:unitBinding")]
    [InlineData("claim-facts-tampered:unitBinding")]
    [InlineData("claim-facts-missing:unitBinding")]
    [InlineData("claim-facts-empty:unitBinding")]
    [InlineData("claim-facts-tampered:fingerprint")]
    [InlineData("claim-facts-tampered:callerScopeHash")]
    [InlineData("claim-facts-tampered:grantDigest")]
    [InlineData("claim-facts-tampered:interactionKind")]
    [InlineData("claim-facts-missing:fingerprint")]
    [InlineData("claim-facts-missing:callerScopeHash")]
    [InlineData("claim-facts-missing:grantDigest")]
    [InlineData("claim-facts-missing:interactionKind")]
    [InlineData("admission-uppercase")]
    [InlineData("admission-without-hyphens")]
    public void Rebuild_EvidenceThatDisagrees_IsRefusedWithoutDetail(string refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        var unit = new ClaimUnit(new LedgerFixture());
        Inputs inputs = Disagreeing(refusal, unit);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(() => Rebuild(inputs, unit.Protector));

        failure.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rebuild_AnOpenerThatCancelsItsOwnWork_IsRefusedWithoutDetail(bool taskCanceled)
    {
        // Rebuild takes no token, so a cancellation while opening is the opener's own (a protector timeout, say): it is
        // unavailable like any open that fails, and neither its message nor the exception itself leaves.
        var unit = new ClaimUnit(new LedgerFixture());
        Inputs inputs = unit.Commit();
        const string Detail = "protector timed out on key version 1";
        Exception cancellation = taskCanceled ? new TaskCanceledException(Detail) : new OperationCanceledException(Detail);

        PlacementUnavailableException failure = Should.Throw<PlacementUnavailableException>(
            () => Rebuild(inputs, new CancellingOpener(unit.Protector, cancellation)));

        failure.InnerException.ShouldBeNull();
        failure.Message.ShouldNotContain(Detail);
    }

    [Fact]
    public void Rebuild_NullArguments_AreCallerErrors_NotUnavailability()
    {
        var unit = new ClaimUnit(new LedgerFixture());
        Inputs inputs = unit.Commit();

        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Federation = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs, null!));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Manifest = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { Seal = null! }, unit.Protector));
        Should.Throw<ArgumentNullException>(() => Rebuild(inputs with { ClaimedReceipt = null! }, unit.Protector));
    }

    private static LedgerRecord Rebuild(Inputs inputs, IReplayFactProtector opener) =>
        ClaimEvidence.Rebuild(
            inputs.Federation, LedgerFixture.Keys, opener, inputs.Manifest, inputs.ManifestReceipt, inputs.Seal,
            inputs.Claimed, inputs.ClaimedReceipt, inputs.ClaimFacts, inputs.ClaimFactsReceipt);

    // One way the evidence handed to a rebuild can disagree, against a unit that otherwise commits the claim.
    private static Inputs Disagreeing(string refusal, ClaimUnit unit)
    {
        string[] parts = refusal.Split(':');
        Inputs own = unit.Commit();
        ClaimUnit otherAttempt = unit with { Attempt = Guid.NewGuid() };
        LedgerReplayFacts otherClaim = new LedgerFixture("2").Facts();
        return parts[0] switch
        {
            "records-under-another-activation" => (unit with { RecordActivation = Guid.NewGuid() }).Commit(),
            "payload-sealed-for-another-activation" => (unit with { PayloadActivation = Guid.NewGuid() }).Commit(),
            "seal-of-another-manifest" => own with { Seal = (otherAttempt with { Activation = Guid.NewGuid() }).Commit().Seal },
            "manifest-receipt-of-another-manifest" => own with { ManifestReceipt = (unit with { Activation = Guid.NewGuid() }).Commit().ManifestReceipt },
            "records-of-another-unit" => WithRecordsOf(own, otherAttempt.Commit()),
            "claimed-not-a-member" => (unit with { OmitMember = EvidenceTransitions.Claimed }).Commit(),
            "claim-facts-not-a-member" => (unit with { OmitMember = EvidenceTransitions.ClaimFacts }).Commit(),
            "claimed-of-another-attempt" => WithClaimedOf(own, otherAttempt.Commit()),
            "claimed-bytes-of-another-attempt" => own with { Claimed = otherAttempt.Commit().Claimed },
            "claimed-not-genesis" => (unit with { ClaimedSequence = 2 }).Commit(),
            "records-swapped" =>
                own with { Claimed = own.ClaimFacts, ClaimedReceipt = own.ClaimFactsReceipt, ClaimFacts = own.Claimed, ClaimFactsReceipt = own.ClaimedReceipt },
            "claimed-on-another-target" => (unit with { ClaimedTarget = new Target(ShardAlias.Parse(LedgerFixture.Alias), 3, 8) }).Commit(),
            "claim-facts-on-another-target" => (unit with { ClaimFactsTarget = new Target(ShardAlias.Parse(LedgerFixture.Alias), 3, 8) }).Commit(),
            "record-keys-of-another-claim" => (unit with { KeysFor = otherClaim }).Commit(),
            "claimed-key-of-another-claim" => (unit with { ClaimedKeyFor = otherClaim }).Commit(),
            "another-federation" => own with { Federation = "federation-other" },
            "lock-missing" => (unit with { DroppedLock = int.Parse(parts[1], CultureInfo.InvariantCulture) }).Commit(),
            "tampered" => (unit with { ClaimedFacts = facts => facts[parts[1]] = Tampered(parts[1], unit.Fixture) }).Commit(),
            "missing" => (unit with { ClaimedFacts = facts => facts.Remove(parts[1]) }).Commit(),
            "empty" => (unit with { ClaimedFacts = facts => facts[parts[1]] = string.Empty }).Commit(),
            "claim-facts-tampered" => (unit with { ClaimFactsFacts = facts => facts[parts[1]] = Tampered(parts[1], unit.Fixture) }).Commit(),
            "claim-facts-missing" => (unit with { ClaimFactsFacts = facts => facts.Remove(parts[1]) }).Commit(),
            "claim-facts-empty" => (unit with { ClaimFactsFacts = facts => facts[parts[1]] = string.Empty }).Commit(),
            "admission-uppercase" =>
                (unit with { ClaimedFacts = facts => facts[ClaimedFactNames.AdmissionId] = unit.Fixture.AdmissionId.ToString("D").ToUpperInvariant() }).Commit(),
            "admission-without-hyphens" =>
                (unit with { ClaimedFacts = facts => facts[ClaimedFactNames.AdmissionId] = unit.Fixture.AdmissionId.ToString("N") }).Commit(),
            _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Unknown refusal."),
        };
    }

    // A well-formed value for the fact that is not the claim's.
    private static string Tampered(string fact, LedgerFixture fixture) => fact switch
    {
        ClaimedFactNames.AdmissionId => Guid.NewGuid().ToString("D"),
        ClaimedFactNames.InteractionKind => fixture.Interaction == "update" ? "delete" : "update",
        _ => new string('0', 64),
    };

    private static Inputs WithRecordsOf(Inputs unit, Inputs other) => WithClaimFactsOf(WithClaimedOf(unit, other), other);

    private static Inputs WithClaimedOf(Inputs unit, Inputs other) => unit with { Claimed = other.Claimed, ClaimedReceipt = other.ClaimedReceipt };

    private static Inputs WithClaimFactsOf(Inputs unit, Inputs other) => unit with { ClaimFacts = other.ClaimFacts, ClaimFactsReceipt = other.ClaimFactsReceipt };

    // What a rebuild is handed: the unit's verified manifest and seal, and the claim's two records with their receipts.
    private sealed record Inputs(
        EvidenceManifest Manifest,
        ManifestReceipt ManifestReceipt,
        CommitSeal Seal,
        byte[] Claimed,
        EvidenceReceipt ClaimedReceipt,
        byte[] ClaimFacts,
        EvidenceReceipt ClaimFactsReceipt,
        string ClaimFactsHash)
    {
        public string Federation { get; init; } = LedgerFixture.Federation;
    }

    // One claim's unit as the ledger commits it (SqlMutationLedger): the ClaimFacts record, then the Claimed record, each
    // genesis of its chain, written by one attempt under one activation with the common ledger facts and the unit
    // binding, and the claim's locks as the manifest's affected keys. A ledger-only unit seals an empty range. Each
    // optional property makes the evidence disagree in one way.
    private sealed record ClaimUnit(LedgerFixture Fixture, TestReplayFactProtector Protector)
    {
        public ClaimUnit(LedgerFixture fixture)
            : this(fixture, new TestReplayFactProtector())
        {
        }

        public Guid Attempt { get; init; } = Guid.NewGuid();

        public Guid Activation { get; init; } = Guid.NewGuid();

        // The activation both records are written under, when not the unit's.
        public Guid? RecordActivation { get; init; }

        // The activation the payload is sealed for, when not the ClaimFacts record's.
        public Guid? PayloadActivation { get; init; }

        // The replay facts whose ledger frame names both record keys and the locks, when not this claim's.
        public LedgerReplayFacts? KeysFor { get; init; }

        // The replay facts whose ledger frame names the Claimed record key only, when not this claim's.
        public LedgerReplayFacts? ClaimedKeyFor { get; init; }

        public Target? ClaimedTarget { get; init; }

        public Target? ClaimFactsTarget { get; init; }

        public long ClaimedSequence { get; init; } = 1;

        // Changes the Claimed record's facts, unit binding included.
        public Action<Dictionary<string, string>>? ClaimedFacts { get; init; }

        // Changes the ClaimFacts record's facts, unit binding included.
        public Action<Dictionary<string, string>>? ClaimFactsFacts { get; init; }

        // The transition of the record the manifest leaves out.
        public string? OmitMember { get; init; }

        // The index into the claim's locks (ClaimEvidence.ClaimLocks) of the one the manifest leaves out.
        public int? DroppedLock { get; init; }

        // Adds a catalog member (another create's target Reserved genesis) to the unit, sealed at version 41.
        public bool WithCatalogMember { get; init; }

        public Inputs Commit()
        {
            LedgerReplayFacts replay = Fixture.Facts();
            PlacementFrame frame = ClaimEvidence.LedgerFrame(LedgerFixture.Federation, KeysFor ?? replay);
            string claimFactsKey = ClaimEvidence.ClaimFactsRecordKey(LedgerFixture.Keys, frame);
            string ledgerKey = ClaimEvidence.LedgerRecordKey(
                LedgerFixture.Keys, ClaimedKeyFor is { } other ? ClaimEvidence.LedgerFrame(LedgerFixture.Federation, other) : frame);
            Guid recordActivation = RecordActivation ?? Activation;
            ProtectedPayload payload = Fixture.ClaimFactsFor().Seal(Protector, claimFactsKey, PayloadActivation ?? recordActivation, replay);
            string hash = payload.ComputePayloadHash();

            var common = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ClaimedFactNames.Fingerprint] = Fixture.Fingerprint,
                [ClaimedFactNames.CallerScopeHash] = LedgerFixture.CallerScopeHash,
                [ClaimedFactNames.GrantDigest] = LedgerFixture.GrantDigest,
                [ClaimedFactNames.InteractionKind] = Fixture.Interaction,
            };
            var claimed = new Dictionary<string, string>(common, StringComparer.Ordinal)
            {
                [ClaimedFactNames.AdmissionId] = Fixture.AdmissionId.ToString("D"),
                [ClaimedFactNames.ClaimFactsHash] = hash,
            };

            // The unit binding covers each change's stream, record key, sequence and transition, never its facts, so a
            // record's facts change after it without touching the receipts, the manifest or the seal.
            EvidenceDraft ClaimFactsDraft(IReadOnlyDictionary<string, string> facts) =>
                new(EvidenceStream.Ledger, claimFactsKey, EvidenceTransitions.ClaimFacts, ClaimFactsTarget ?? Fixture.Target, recordActivation, 1, Utc, facts, payload);
            EvidenceDraft ClaimedDraft(IReadOnlyDictionary<string, string> facts) =>
                new(EvidenceStream.Ledger, ledgerKey, EvidenceTransitions.Claimed, ClaimedTarget ?? Fixture.Target, recordActivation, ClaimedSequence, Utc, facts);
            var stranger = new LedgerFixture("9", "create");
            GenesisChange catalog = CreateEvidence.Reserved(
                LedgerFixture.Keys, CreateEvidence.Pair(stranger.Identities[0], stranger.Sentinel, stranger.Key, 7, ReservationOwners.OfLedgerEntry(stranger.LedgerKey))).Target;
            EvidenceDraft CatalogDraft(IReadOnlyDictionary<string, string> facts) =>
                new(EvidenceStream.Placement, catalog.RecordKey, catalog.Transition, catalog.Target, recordActivation, 1, Utc, facts);
            string unitBinding = EvidenceManifest.ComputeUnitBinding(
                WithCatalogMember ? [ClaimFactsDraft(common), ClaimedDraft(claimed), CatalogDraft(new Dictionary<string, string>())] : [ClaimFactsDraft(common), ClaimedDraft(claimed)]);
            Dictionary<string, string> envelopeFacts = WithBinding(common, unitBinding);
            ClaimFactsFacts?.Invoke(envelopeFacts);
            claimed = WithBinding(claimed, unitBinding);
            ClaimedFacts?.Invoke(claimed);

            // A Claimed record past genesis follows a head another attempt wrote, which the manifest depends on.
            Guid priorAttempt = Guid.NewGuid();
            EvidenceReceipt? predecessor = ClaimedSequence == 1
                ? null
                : EvidenceReceipt.ForRecord(priorAttempt, EvidenceStream.Ledger, Convert.FromHexString(ledgerKey), ClaimedSequence - 1, new string('a', 64));

            (byte[] envelopeBytes, EvidenceReceipt envelopeReceipt) = Write(ClaimFactsDraft(envelopeFacts), null);
            (byte[] claimedBytes, EvidenceReceipt claimedReceipt) = Write(ClaimedDraft(claimed), predecessor);

            var members = new List<ManifestMember>();
            if (OmitMember != EvidenceTransitions.ClaimFacts)
            {
                members.Add(new ManifestMember(envelopeReceipt, null));
            }

            if (OmitMember != EvidenceTransitions.Claimed)
            {
                members.Add(new ManifestMember(claimedReceipt, predecessor));
            }

            if (WithCatalogMember)
            {
                byte[] catalogBytes = CatalogDraft(WithBinding(new Dictionary<string, string>(), unitBinding)).Bind(Attempt, null).Encode();
                members.Add(new ManifestMember(
                    EvidenceReceipt.ForRecord(
                        Attempt, EvidenceStream.Placement, Convert.FromHexString(catalog.RecordKey), 1, Convert.ToHexStringLower(SHA256.HashData(catalogBytes))),
                    null));
            }

            PlacementLockKey[] locks = ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, KeysFor ?? replay);
            if (DroppedLock is int dropped)
            {
                locks = [.. locks.Where((_, i) => i != dropped)];
            }

            ManifestReceipt[] dependencies = predecessor is null ? [] : [new ManifestReceipt(priorAttempt, new string('b', 64))];
            var manifest = new EvidenceManifest(Attempt, Activation, unitBinding, members, PlacementLockSet.Create(locks).Keys, dependencies);
            var manifestReceipt = new ManifestReceipt(Attempt, Convert.ToHexStringLower(SHA256.HashData(manifest.Encode())));
            CommitSeal seal = CommitSeal.FromCommitted(manifest, manifestReceipt, manifest.CatalogMutations.Count, WithCatalogMember ? 41 : null)
                ?? throw new InvalidOperationException("The fixture's range must cover the catalog members.");
            return new Inputs(manifest, manifestReceipt, seal, claimedBytes, claimedReceipt, envelopeBytes, envelopeReceipt, hash);
        }

        private static Dictionary<string, string> WithBinding(IReadOnlyDictionary<string, string> facts, string unitBinding) =>
            new(facts, StringComparer.Ordinal) { [EvidenceRecord.UnitBindingFact] = unitBinding };

        private (byte[] Bytes, EvidenceReceipt Receipt) Write(EvidenceDraft draft, EvidenceReceipt? predecessor)
        {
            byte[] bytes = draft.Bind(Attempt, predecessor).Encode();
            return (bytes, EvidenceReceipt.ForRecord(
                Attempt, EvidenceStream.Ledger, Convert.FromHexString(draft.RecordKey), draft.Sequence, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
    }

    // An opener that cancels its own work on every open, as a protector that times out does; it seals through the inner one.
    private sealed class CancellingOpener(IReplayFactProtector inner, Exception cancellation) : IReplayFactProtector
    {
        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) =>
            inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw cancellation;
    }
}
