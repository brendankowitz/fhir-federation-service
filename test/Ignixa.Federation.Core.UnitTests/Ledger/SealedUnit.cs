using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// One claim a <see cref="SealedUnit"/> commits: its fixture (identity, admission, ledger key, sentinel) and the target its
/// claim facts pin. A create's placement key is the fixture's own unless another is given, for example a partition key
/// several creates share.
/// </summary>
internal sealed record UnitClaim(LedgerFixture Fixture, Target Target, PlacementKey? Key = null)
{
    public static ShardAlias Alias { get; } = ShardAlias.Parse(LedgerFixture.Alias);

    // A fresh assignment's epoch: a create that claims its key's assignment in its own unit pins epoch 1.
    public static Target Fresh { get; } = new(Alias, 1, 1);

    // A create's identity is on the shard its target places it on.
    public static UnitClaim Create(string suffix, Target? target = null, PlacementKey? key = null) =>
        new(new LedgerFixture(suffix, "create", (target ?? Fresh).ShardAlias.Value), target ?? Fresh, key);

    public static UnitClaim Of(string suffix, string interactionKind) => new(new LedgerFixture(suffix, interactionKind), new LedgerFixture().Target);

    public bool IsCreate => Fixture.Interaction == "create";

    public PlacementKey PlacementKey => Key ?? Fixture.Key;

    // The claim facts the admission froze: one entry on the claim's target, a create's with its sentinel and key.
    public ClaimFacts Facts() => new(
        Fixture.AdmissionId,
        Fixture.Interaction,
        [new IdentityMapEntry(0, 0, Fixture.Identities[0])],
        [new ClaimTarget(0, Target)],
        [IsCreate ? ClaimExpectation.Absent(0) : ClaimExpectation.None(0)],
        IsCreate ? [new CreateFact(0, Fixture.Sentinel, PlacementKey)] : []);

    // The pair the catalog reserved for a create: owned by the claim's ledger entry, at its pinned epoch.
    public ReservedCreate Pair() =>
        CreateEvidence.Pair(Fixture.Identities[0], Fixture.Sentinel, PlacementKey, Target.PlacementEpoch, ReservationOwners.OfLedgerEntry(Fixture.LedgerKey));
}

/// <summary>A placement-stream member of a <see cref="SealedUnit"/>: genesis unless its sequence says otherwise.</summary>
internal sealed record PlacementChange(string RecordKey, string Transition, Target Target, long Sequence = 1)
{
    public static PlacementChange Of(GenesisChange change) => new(change.RecordKey, change.Transition, change.Target);
}

/// <summary>What a unit rebuild is handed: the stored manifest and seal, the manifest's receipt and every member as stored.</summary>
internal sealed record SealedInputs(byte[] Manifest, ManifestReceipt ManifestReceipt, byte[] Seal, IReadOnlyList<StoredMember> Members)
{
    public string Federation { get; init; } = LedgerFixture.Federation;

    public EvidenceManifest DecodedManifest => EvidenceManifest.Decode(Manifest, ManifestReceipt);
}

/// <summary>
/// One unit as the ledger and the SQL catalog commit it (SqlMutationLedger, SqlPlacementCatalog): for each claim its
/// ClaimFacts then its Claimed record, then the catalog's placement geneses in the order ReserveInAsync and ClaimInAsync
/// record them (an Assigned for each key this unit assigns, once, ahead of the first pair under it; then each create's
/// target and sentinel Reserved), all written by one attempt under one activation with the unit binding, the locks of
/// every claim, reservation and assignment as the affected keys, and the seal of the committed range. Each optional
/// property makes the evidence disagree in one way.
/// </summary>
internal sealed record SealedUnit(IReadOnlyList<UnitClaim> Claims)
{
    private static readonly DateTimeOffset Utc = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public SealedUnit(params UnitClaim[] claims)
        : this((IReadOnlyList<UnitClaim>)claims)
    {
    }

    public TestReplayFactProtector Protector { get; init; } = new();

    public Guid Attempt { get; init; } = Guid.NewGuid();

    public Guid Activation { get; init; } = Guid.NewGuid();

    // The first catalog version the committed range allocated, for a unit with catalog members.
    public long CatalogFirst { get; init; } = 41;

    // The keys whose assignment this unit created.
    public IReadOnlyCollection<PlacementKey> AssignedHere { get; init; } = [];

    // Replaces the derived placement members.
    public Func<IReadOnlyList<PlacementChange>, IEnumerable<PlacementChange>>? Placements { get; init; }

    // Changes the facts of the placement member at an index, the unit binding included.
    public Action<int, Dictionary<string, string>>? PlacementFacts { get; init; }

    // The activation the placement members are written under, when not the unit's.
    public Guid? PlacementActivation { get; init; }

    // Appends an Administered record (sequence 2) after each claim's Claimed record, as the census chain does.
    public bool Administer { get; init; }

    // Appends this ledger transition at sequence 2 after each claim's Claimed record.
    public string? AfterClaimed { get; init; }

    // The sequence of the Claimed record of the claim at an index, when not genesis. Below it on the chain is a head
    // another attempt wrote: a receipt names no transition, so that head stands for any, an Administered included.
    public (int Claim, long Sequence)? ClaimedSequence { get; init; }

    // Changes the Claimed record's facts of the claim at an index, the unit binding included.
    public Action<int, Dictionary<string, string>>? ClaimedFacts { get; init; }

    // The transitions of the ledger records the manifest leaves out, for the claim at an index.
    public (int Claim, string Transition)? OmitLedger { get; init; }

    // Replaces the affected keys.
    public Func<IReadOnlyList<PlacementLockKey>, IEnumerable<PlacementLockKey>>? Locks { get; init; }

    // The manifest order of the ledger records, each by its claim's index and transition, when not each claim's records
    // in turn. It must name every ledger record once.
    public IReadOnlyList<(int Claim, string Transition)>? LedgerOrder { get; init; }

    public IReadOnlyList<GenesisChange> Geneses()
    {
        var geneses = new List<GenesisChange>();
        var assigned = new HashSet<PlacementKey>();
        foreach (UnitClaim claim in Claims.Where(claim => claim.IsCreate))
        {
            ReservedCreate pair = claim.Pair();
            if (AssignedHere.Contains(claim.PlacementKey) && assigned.Add(claim.PlacementKey))
            {
                geneses.Add(CreateEvidence.Assigned(LedgerFixture.Keys, claim.PlacementKey, pair.Target.Identity.ShardAlias));
            }

            (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(LedgerFixture.Keys, pair);
            geneses.Add(target);
            geneses.Add(sentinel);
        }

        return geneses;
    }

    public IReadOnlyList<PlacementLockKey> AffectedKeys()
    {
        var locks = new List<PlacementLockKey>();
        foreach (UnitClaim claim in Claims)
        {
            locks.AddRange(ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, claim.Fixture.Facts()));
            if (claim.IsCreate)
            {
                ReservedCreate pair = claim.Pair();
                ReserveLocks reserve = CreateEvidence.ReserveLocks(LedgerFixture.Keys, pair.Target.Identity, pair.Sentinel.Identity);
                locks.AddRange([reserve.Target, reserve.Sentinel, reserve.TargetHead, reserve.SentinelHead]);
                if (AssignedHere.Contains(claim.PlacementKey))
                {
                    (PlacementLockKey placement, PlacementLockKey head) = CreateEvidence.AssignmentLocks(LedgerFixture.Keys, claim.PlacementKey);
                    locks.AddRange([placement, head]);
                }
            }
        }

        return [.. locks.Distinct()];
    }

    public SealedInputs Commit()
    {
        var ledger = new List<(int Claim, string Transition, Spec Spec)>();
        foreach ((UnitClaim claim, int index) in Claims.Select((claim, index) => (claim, index)))
        {
            LedgerReplayFacts replay = claim.Fixture.Facts();
            PlacementFrame frame = ClaimEvidence.LedgerFrame(LedgerFixture.Federation, replay);
            string claimFactsKey = ClaimEvidence.ClaimFactsRecordKey(LedgerFixture.Keys, frame);
            string ledgerKey = ClaimEvidence.LedgerRecordKey(LedgerFixture.Keys, frame);
            ProtectedPayload payload = claim.Facts().Seal(Protector, claimFactsKey, Activation, replay);
            var common = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ClaimedFactNames.Fingerprint] = claim.Fixture.Fingerprint,
                [ClaimedFactNames.CallerScopeHash] = LedgerFixture.CallerScopeHash,
                [ClaimedFactNames.GrantDigest] = LedgerFixture.GrantDigest,
                [ClaimedFactNames.InteractionKind] = claim.Fixture.Interaction,
            };
            var claimed = new Dictionary<string, string>(common, StringComparer.Ordinal)
            {
                [ClaimedFactNames.AdmissionId] = claim.Fixture.AdmissionId.ToString("D"),
                [ClaimedFactNames.ClaimFactsHash] = payload.ComputePayloadHash(),
            };

            if (OmitLedger != (index, EvidenceTransitions.ClaimFacts))
            {
                ledger.Add((index, EvidenceTransitions.ClaimFacts, new Spec(EvidenceStream.Ledger, claimFactsKey, EvidenceTransitions.ClaimFacts, claim.Target, 1, Activation, common, null, payload)));
            }

            if (OmitLedger != (index, EvidenceTransitions.Claimed))
            {
                long claimedAt = ClaimedSequence is (int at, long sequence) && at == index ? sequence : 1;
                ledger.Add((index, EvidenceTransitions.Claimed, new Spec(
                    EvidenceStream.Ledger, ledgerKey, EvidenceTransitions.Claimed, claim.Target, claimedAt, Activation, claimed, facts => ClaimedFacts?.Invoke(index, facts), null)));
            }

            if ((Administer ? EvidenceTransitions.Administered : AfterClaimed) is { } after)
            {
                ledger.Add((index, after, new Spec(EvidenceStream.Ledger, ledgerKey, after, claim.Target, 2, Activation, common, null, null)));
            }
        }

        var specs = new List<Spec>(LedgerOrder is null
            ? ledger.Select(record => record.Spec)
            : LedgerOrder.Select(at => ledger.Single(record => (record.Claim, record.Transition) == at).Spec));
        if (specs.Count != ledger.Count)
        {
            throw new InvalidOperationException("The ledger order must name every ledger record once.");
        }

        IReadOnlyList<PlacementChange> derived = [.. Geneses().Select(PlacementChange.Of)];
        int position = 0;
        foreach (PlacementChange change in Placements?.Invoke(derived) ?? derived)
        {
            int at = position++;
            specs.Add(new Spec(
                EvidenceStream.Placement,
                change.RecordKey,
                change.Transition,
                change.Target,
                change.Sequence,
                PlacementActivation ?? Activation,
                new Dictionary<string, string>(StringComparer.Ordinal),
                facts => PlacementFacts?.Invoke(at, facts),
                null));
        }

        // The unit binding covers each change's stream, record key, sequence and transition, never its facts.
        string unitBinding = EvidenceManifest.ComputeUnitBinding([.. specs.Select(spec => spec.Draft(spec.Facts))]);

        // A member past genesis follows the in-unit head of its chain, or a head another attempt wrote, which the manifest
        // depends on.
        Guid priorAttempt = Guid.NewGuid();
        bool external = false;
        var heads = new Dictionary<(EvidenceStream, string), EvidenceReceipt>();
        var members = new List<ManifestMember>();
        var stored = new List<StoredMember>();
        foreach (Spec spec in specs)
        {
            var facts = new Dictionary<string, string>(spec.Facts, StringComparer.Ordinal) { [EvidenceRecord.UnitBindingFact] = unitBinding };
            spec.Edit?.Invoke(facts);
            EvidenceReceipt? predecessor = null;
            if (spec.Sequence > 1 && !heads.TryGetValue((spec.Stream, spec.RecordKey), out predecessor))
            {
                predecessor = EvidenceReceipt.ForRecord(priorAttempt, spec.Stream, Convert.FromHexString(spec.RecordKey), spec.Sequence - 1, new string('a', 64));
                external = true;
            }

            byte[] bytes = spec.Draft(facts).Bind(Attempt, predecessor).Encode();
            EvidenceReceipt receipt = EvidenceReceipt.ForRecord(
                Attempt, spec.Stream, Convert.FromHexString(spec.RecordKey), spec.Sequence, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            heads[(spec.Stream, spec.RecordKey)] = receipt;
            members.Add(new ManifestMember(receipt, predecessor));
            stored.Add(new StoredMember(receipt, bytes));
        }

        IReadOnlyList<PlacementLockKey> affected = AffectedKeys();
        PlacementLockKey[] locks = [.. Locks?.Invoke(affected) ?? affected];
        ManifestReceipt[] dependencies = external ? [new ManifestReceipt(priorAttempt, new string('b', 64))] : [];
        var manifest = new EvidenceManifest(Attempt, Activation, unitBinding, members, PlacementLockSet.Create(locks).Keys, dependencies);
        byte[] manifestBytes = manifest.Encode();
        var manifestReceipt = new ManifestReceipt(Attempt, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)));
        int n = manifest.CatalogMutations.Count;
        CommitSeal seal = CommitSeal.FromCommitted(manifest, manifestReceipt, n, n == 0 ? null : CatalogFirst)
            ?? throw new InvalidOperationException("The fixture's range must cover the catalog members.");
        return new SealedInputs(manifestBytes, manifestReceipt, seal.Encode(), stored);
    }

    private sealed record Spec(
        EvidenceStream Stream,
        string RecordKey,
        string Transition,
        Target Target,
        long Sequence,
        Guid Activation,
        IReadOnlyDictionary<string, string> Facts,
        Action<Dictionary<string, string>>? Edit,
        ProtectedPayload? Payload)
    {
        public EvidenceDraft Draft(IReadOnlyDictionary<string, string> facts) =>
            new(Stream, RecordKey, Transition, Target, Activation, Sequence, Utc, facts, Payload);
    }
}
