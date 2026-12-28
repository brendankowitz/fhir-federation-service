using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The unit's pure commit rules: drafts match the registered changes one to one and get their derived facts, and each
/// record on a chain advances the head from exactly the previous position (genesis at 1).
/// </summary>
public sealed class UnitChangesTests
{
    private static readonly Guid Activation = Guid.Parse("2b6e9f10-3c4d-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 3, 7);
    private static readonly string KeyA = new('a', 64);
    private static readonly string KeyB = new('b', 64);
    private static readonly DateTimeOffset Utc = DateTimeOffset.UnixEpoch;

    private static readonly IReadOnlyDictionary<string, string> ClaimFacts = new Dictionary<string, string>
    {
        ["admissionId"] = "5d2c1b0a-9f8e-4d7c-8b6a-5f4e3d2c1b0a",
        ["fingerprint"] = new string('f', 64),
    };

    [Fact]
    public void Bind_FillsTheProvidersFacts_AndTheUnitBinding()
    {
        UnitChange change = Change(KeyA, 1, EvidenceTransitions.Claimed);

        EvidenceDraft[] bound = UnitChanges.Bind([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed)], Activation);

        string binding = EvidenceManifest.ComputeUnitBinding([Draft(KeyA, 1, EvidenceTransitions.Claimed)]);
        bound.ShouldHaveSingleItem().Facts.ShouldBe(
            new Dictionary<string, string>(ClaimFacts) { [UnitChanges.UnitBindingFact] = binding }, ignoreOrder: true);
    }

    [Fact]
    public void Bind_AcceptsSuppliedFactsThatAgree()
    {
        UnitChange change = Change(KeyA, 1, EvidenceTransitions.Claimed);
        string binding = EvidenceManifest.ComputeUnitBinding([Draft(KeyA, 1, EvidenceTransitions.Claimed)]);
        var supplied = new Dictionary<string, string>(ClaimFacts) { [UnitChanges.UnitBindingFact] = binding };

        UnitChanges.Bind([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed, supplied)], Activation)
            .ShouldHaveSingleItem().Facts.Count.ShouldBe(supplied.Count);
    }

    public static TheoryData<string> Mismatches =>
    [
        "missing draft", "extra draft", "another stream", "another key", "another sequence", "another transition",
        "another target", "another activation", "a conflicting fact", "an extra fact", "a wrong unit binding", "no change",
    ];

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void Bind_RefusesAnyMismatch(string mismatch)
    {
        UnitChange change = Change(KeyA, 1, EvidenceTransitions.Claimed);
        EvidenceDraft draft = Draft(KeyA, 1, EvidenceTransitions.Claimed);
        (UnitChange[] changes, EvidenceDraft[] drafts, Guid activation) = mismatch switch
        {
            "missing draft" => (new[] { change }, Array.Empty<EvidenceDraft>(), Activation),
            "extra draft" => ([change], [draft, Draft(KeyB, 1, EvidenceTransitions.Claimed)], Activation),
            "another stream" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Reserved, stream: EvidenceStream.Placement)], Activation),
            "another key" => ([change], [Draft(KeyB, 1, EvidenceTransitions.Claimed)], Activation),
            "another sequence" => ([change], [Draft(KeyA, 2, EvidenceTransitions.Claimed)], Activation),
            "another transition" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Dispatched)], Activation),
            "another target" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed, target: new Target(ShardAlias.Parse("k7q2"), 3, 8))], Activation),
            "another activation" => ([change], [draft], Guid.NewGuid()),
            "a conflicting fact" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed, new Dictionary<string, string> { ["fingerprint"] = new string('e', 64) })], Activation),
            "an extra fact" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed, new Dictionary<string, string> { ["note"] = "x" })], Activation),
            "a wrong unit binding" => ([change], [Draft(KeyA, 1, EvidenceTransitions.Claimed, new Dictionary<string, string> { [UnitChanges.UnitBindingFact] = new string('0', 64) })], Activation),
            _ => ([], [draft], Activation),
        };

        Should.Throw<ArgumentException>(() => UnitChanges.Bind(changes, drafts, activation));
    }

    // The member cap holds where the unit freezes: more changes than a manifest has members are refused before any append.
    [Fact]
    public void Bind_RefusesMoreChangesThanTheMemberCap()
    {
        UnitChange[] changes = [.. Enumerable.Range(1, EvidenceManifest.MaxMembers + 1).Select(s => Change(KeyA, s, EvidenceTransitions.Dispatched))];
        EvidenceDraft[] drafts = [.. Enumerable.Range(1, EvidenceManifest.MaxMembers + 1).Select(s => Draft(KeyA, s, EvidenceTransitions.Dispatched))];

        UnitChanges.Bind(changes[..EvidenceManifest.MaxMembers], drafts[..EvidenceManifest.MaxMembers], Activation).Length
            .ShouldBe(EvidenceManifest.MaxMembers);
        Should.Throw<ArgumentException>(() => UnitChanges.Bind(changes, drafts, Activation));
    }

    // The sealed claim facts reach the appended record: Bind used to rebuild the draft without them.
    [Fact]
    public void Bind_CarriesTheRegisteredPayload()
    {
        ProtectedPayload payload = TestPayloads.Sealed(1, 1, 2, 3);
        UnitChange change = Change(KeyA, 1, EvidenceTransitions.ClaimFacts, payload);

        EvidenceDraft bound = UnitChanges.Bind(
            [change], [Draft(KeyA, 1, EvidenceTransitions.ClaimFacts, payload: TestPayloads.Sealed(1, 1, 2, 3))], Activation).ShouldHaveSingleItem();

        bound.Payload.ShouldBe(payload);
    }

    // A ledger ClaimFacts draft without a payload cannot be built (EvidenceDraft refuses it), so the absent side is the change.
    public static TheoryData<string> PayloadMismatches =>
        ["another ciphertext", "another key version", "no payload on the change"];

    [Theory]
    [MemberData(nameof(PayloadMismatches))]
    public void Bind_RefusesAPayloadThatDiffersFromTheChanges(string mismatch)
    {
        ProtectedPayload payload = TestPayloads.Sealed(1, 1, 2, 3);
        ProtectedPayload drafted = mismatch switch
        {
            "another ciphertext" => TestPayloads.Sealed(1, 1, 2, 4),
            "another key version" => TestPayloads.Sealed(2, 1, 2, 3),
            _ => payload,
        };
        EvidenceDraft draft = Draft(KeyA, 1, EvidenceTransitions.ClaimFacts, payload: drafted);
        UnitChange change = Change(KeyA, 1, EvidenceTransitions.ClaimFacts, mismatch == "no payload on the change" ? null : payload);

        Should.Throw<ArgumentException>(() => UnitChanges.Bind([change], [draft], Activation));
    }

    [Fact]
    public void PlanHeads_StartsANewChainAtGenesis_AndAdvancesAnExistingOneFromItsHead()
    {
        EvidenceDraft[] drafts = [Draft(KeyA, 1, EvidenceTransitions.Claimed), Draft(KeyB, 4, EvidenceTransitions.Claimed)];

        UnitChanges.PlanHeads(drafts, new Dictionary<(EvidenceStream, string), long> { [(EvidenceStream.Ledger, KeyB)] = 3 })
            .ShouldBe([HeadStep.Genesis, HeadStep.Advance(3)]);
    }

    // One compare-and-set per record: the second record on a chain advances from the first, written in the same unit.
    [Fact]
    public void PlanHeads_AdvancesTwiceForTwoRecordsOnOneChain()
    {
        EvidenceDraft[] drafts = [Draft(KeyA, 1, EvidenceTransitions.Claimed), Draft(KeyA, 2, EvidenceTransitions.Dispatched)];

        UnitChanges.PlanHeads(drafts, new Dictionary<(EvidenceStream, string), long>()).ShouldBe([HeadStep.Genesis, HeadStep.Advance(1)]);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(5, 3)]
    [InlineData(3, 3)]
    public void PlanHeads_RefusesAPositionThatDoesNotFollowTheHead(long sequence, long head)
    {
        var heads = new Dictionary<(EvidenceStream, string), long>();
        if (head > 0)
        {
            heads[(EvidenceStream.Ledger, KeyA)] = head;
        }

        Should.Throw<ArgumentException>(() => UnitChanges.PlanHeads([Draft(KeyA, sequence, EvidenceTransitions.Claimed)], heads));
    }

    // #118: before the first append, each Claimed record's claimFactsHash must be the hash of the ClaimFacts payload that
    // precedes it, the k-th ClaimFacts pairing with the k-th Claimed.
    [Fact]
    public void ClaimFactsAgree_WhenEachClaimedNamesThePrecedingClaimFactsPayloadHash()
    {
        ProtectedPayload payload = TestPayloads.Sealed(1, 1, 2, 3);

        UnitChanges.ClaimFactsAgree([ClaimFactsDraft(payload), ClaimedDraft(payload.ComputePayloadHash())]).ShouldBeTrue();
        UnitChanges.ClaimFactsAgree([Draft(KeyA, 1, EvidenceTransitions.Dispatched)]).ShouldBeTrue("no claim, nothing to pair");
    }

    public static TheoryData<string> ClaimFactsDisagreements =>
        ["another hash", "Claimed first", "ClaimFacts alone", "Claimed alone", "Claimed without its hash"];

    [Theory]
    [MemberData(nameof(ClaimFactsDisagreements))]
    public void ClaimFactsAgree_RefusesAnyOtherPairing(string disagreement)
    {
        ProtectedPayload payload = TestPayloads.Sealed(1, 1, 2, 3);
        string hash = payload.ComputePayloadHash();
        EvidenceDraft[] drafts = disagreement switch
        {
            "another hash" => [ClaimFactsDraft(payload), ClaimedDraft(TestPayloads.Sealed(1, 9).ComputePayloadHash())],
            "Claimed first" => [ClaimedDraft(hash), ClaimFactsDraft(payload)],
            "ClaimFacts alone" => [ClaimFactsDraft(payload)],
            "Claimed alone" => [ClaimedDraft(hash)],
            _ => [ClaimFactsDraft(payload), Draft(KeyB, 1, EvidenceTransitions.Claimed)],
        };

        UnitChanges.ClaimFactsAgree(drafts).ShouldBeFalse();
    }

    // Juniper on #197: RebuildUnit indexes each Claimed by its claimFactsHash and refuses a repeated one, so a unit whose two
    // winning claims name the same ClaimFacts payload hash would commit and never rebuild. Under a conforming AEAD it cannot
    // happen (each claim's associated data binds its own ledger key and admission ID), but the hash is of the protector's
    // output, and IReplayFactProtector is a seam with no production implementation that may return any bytes: a protector
    // that returns the same ciphertext twice gives two claims one payload hash. Pairing first in, first out, both pairs
    // agree, so freeze refuses the repeat itself.
    [Fact]
    public void ClaimFactsAgree_RefusesTwoClaimsNamingTheSamePayloadHash()
    {
        ProtectedPayload payload = TestPayloads.Sealed(1, 1, 2, 3);
        string hash = payload.ComputePayloadHash();

        UnitChanges.ClaimFactsAgree([ClaimFactsDraft(payload), ClaimedDraft(hash), ClaimFactsDraft(payload), ClaimedDraft(hash)])
            .ShouldBeFalse();
        UnitChanges.ClaimFactsAgree(
            [ClaimFactsDraft(payload), ClaimedDraft(hash), ClaimFactsDraft(TestPayloads.Sealed(1, 9)), ClaimedDraft(TestPayloads.Sealed(1, 9).ComputePayloadHash())])
            .ShouldBeTrue("two claims with distinct payloads agree");
    }

    // A3.3c-2c-2, the per-kind rule: a standalone create, its claim's two ledger geneses and the catalog's Assigned and two
    // Reserved geneses, each placement draft matched by the effective change that named its record key.
    private static readonly string KeyC = new('c', 64);
    private static readonly string KeyD = new('d', 64);
    private static readonly string KeyE = new('e', 64);

    private static EvidenceDraft[] CreateDrafts(IReadOnlyDictionary<string, string>? claimedFacts = null) =>
    [
        ClaimFactsDraft(TestPayloads.Sealed(1, 1, 2, 3)),
        Draft(KeyB, 1, EvidenceTransitions.Claimed, claimedFacts),
        Draft(KeyC, 1, EvidenceTransitions.Assigned, stream: EvidenceStream.Placement),
        Draft(KeyD, 1, EvidenceTransitions.Reserved, stream: EvidenceStream.Placement),
        Draft(KeyE, 1, EvidenceTransitions.Reserved, stream: EvidenceStream.Placement),
    ];

    [Fact]
    public void CatalogCommitAllowed_AValidCreate_AndAnyLedgerOnlyUnit()
    {
        UnitChanges.CatalogCommitAllowed(CreateDrafts(), [KeyC, KeyD, KeyE]).ShouldBeTrue();
        UnitChanges.CatalogCommitAllowed(CreateDrafts(), [KeyE, KeyC, KeyD]).ShouldBeTrue("matched by key, in any order");
        UnitChanges.CatalogCommitAllowed([.. CreateDrafts().Where(draft => draft.RecordKey != KeyC)], [KeyD, KeyE])
            .ShouldBeTrue("a create under an existing assignment writes no Assigned");
        UnitChanges.CatalogCommitAllowed(
                [Draft(KeyA, 1, EvidenceTransitions.Dispatched), Draft(KeyA, 2, EvidenceTransitions.Administered), Draft(KeyB, 3, EvidenceTransitions.Completed)], [])
            .ShouldBeTrue("the rule does not apply to a ledger-only unit with no effective change");
    }

    public static TheoryData<string> CatalogKindRefusals =>
    [
        "a placement transition after genesis", "an Assigned after genesis", "a Registered genesis", "a ledger record after genesis",
        "a ledger genesis that is not a claim", "an Administered", "a census claim", "an effective change no draft matches",
        "a keyless effective change", "a placement draft no effective change matches", "a repeated effective change",
        "an effective change in a ledger-only unit",
    ];

    [Theory]
    [MemberData(nameof(CatalogKindRefusals))]
    public void CatalogCommitAllowed_RefusesWhatRebuildUnitCannotRestore(string refusal)
    {
        (EvidenceDraft[] Drafts, string?[] Effective) refused = refusal switch
        {
            "a placement transition after genesis" => ([Draft(KeyC, 2, EvidenceTransitions.Committed, stream: EvidenceStream.Placement)], [KeyC]),
            "an Assigned after genesis" => ([.. CreateDrafts(), Draft(KeyC, 2, EvidenceTransitions.Assigned, stream: EvidenceStream.Placement)], [KeyC, KeyD, KeyE, KeyC]),
            "a Registered genesis" => ([.. CreateDrafts(), Draft(KeyB, 1, EvidenceTransitions.Registered, stream: EvidenceStream.Placement)], [KeyC, KeyD, KeyE, KeyB]),
            "a ledger record after genesis" => ([.. CreateDrafts(), Draft(KeyB, 2, EvidenceTransitions.Dispatched)], [KeyC, KeyD, KeyE]),
            "a ledger genesis that is not a claim" => ([.. CreateDrafts(), Draft(KeyC, 1, EvidenceTransitions.Dispatched)], [KeyC, KeyD, KeyE]),
            "an Administered" => ([.. CreateDrafts(), Draft(KeyC, 1, EvidenceTransitions.Administered)], [KeyC, KeyD, KeyE]),
            "a census claim" => (CreateDrafts(new Dictionary<string, string> { [ClaimedFactNames.InteractionKind] = AdministeredClaims.CensusKind }), [KeyC, KeyD, KeyE]),
            "an effective change no draft matches" => (CreateDrafts(), [KeyC, KeyD, KeyE, KeyA]),
            "a keyless effective change" => (CreateDrafts(), [KeyC, KeyD, KeyE, null]),
            "a placement draft no effective change matches" => (CreateDrafts(), [KeyC, KeyD]),
            "a repeated effective change" => (CreateDrafts(), [KeyC, KeyD, KeyE, KeyE]),
            _ => ([ClaimFactsDraft(TestPayloads.Sealed(1, 1, 2, 3)), Draft(KeyB, 1, EvidenceTransitions.Claimed)], [null]),
        };

        UnitChanges.CatalogCommitAllowed(refused.Drafts, refused.Effective).ShouldBeFalse();
    }

    // #169: the order of CommitAsync's freeze rules, held as pure calls. An Administered with no census Claimed on its chain
    // binds and has no claim to pair, so the census binding is the first rule to refuse it (the AdministeredAgreement
    // stage); the container test drives this unit through the real freeze.
    [Fact]
    public void AnAdministeredWithoutACensusClaim_PassesBindAndClaimFacts_AndOnlyTheCensusBindingRefusesIt()
    {
        UnitChange[] changes = [Change(KeyA, 1, EvidenceTransitions.Dispatched), Change(KeyA, 2, EvidenceTransitions.Administered)];
        EvidenceDraft[] drafts = [Draft(KeyA, 1, EvidenceTransitions.Dispatched), Draft(KeyA, 2, EvidenceTransitions.Administered)];

        EvidenceDraft[] bound = UnitChanges.Bind(changes, drafts, Activation);

        UnitChanges.ClaimFactsAgree(bound).ShouldBeTrue();
        AdministeredClaims.AgreeAtFreeze(bound).ShouldBeFalse();
    }

    private static EvidenceDraft ClaimFactsDraft(ProtectedPayload payload) => Draft(KeyA, 1, EvidenceTransitions.ClaimFacts, payload: payload);

    private static EvidenceDraft ClaimedDraft(string claimFactsHash) =>
        Draft(KeyB, 1, EvidenceTransitions.Claimed, new Dictionary<string, string> { [UnitChanges.ClaimFactsHashFact] = claimFactsHash });

    private static UnitChange Change(string key, long sequence, string transition, ProtectedPayload? payload = null) =>
        new(EvidenceStream.Ledger, key, sequence, transition, Target, ClaimFacts, HeadLock(key), payload);

    // A well-formed evidence head lock; the pure rules never read it.
    private static PlacementLockKey HeadLock(string key) =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.EvidenceHead, key, "federation-key-1");

    private static EvidenceDraft Draft(
        string key,
        long sequence,
        string transition,
        IReadOnlyDictionary<string, string>? facts = null,
        EvidenceStream stream = EvidenceStream.Ledger,
        Target? target = null,
        ProtectedPayload? payload = null) =>
        new(stream, key, transition, target ?? Target, Activation, sequence, Utc, facts ?? new Dictionary<string, string>(), payload);
}
