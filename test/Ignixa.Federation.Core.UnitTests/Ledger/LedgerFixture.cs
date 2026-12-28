using System.Text;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// One admission's raw inputs and the ledger values derived from them, for the ledger tests. The raw values (the
/// Idempotency-Key header, the caller, the resource id and the body) are distinctive so a scan can prove none of them
/// is persisted.
/// </summary>
internal sealed class LedgerFixture
{
    public const string Federation = "federation-test";
    public const string KeyId = "federation-identity.1";
    // An update by default; "create" binds a standalone create with this fixture's sentinel and placement key.
    public const string InteractionKind = "update";
    public const string Alias = "k7q2";

    // The identity's shard is the fixture's alias unless another is given, for a create placed on another shard. The
    // admission, the resource and the sentinel are fresh (the resource by the suffix) unless given, for two claims of one
    // unit that share one. A create's placement key is its resource's unless given, for two creates under one key, which must
    // then be a partition key: a resource key places only the resource it names.
    public LedgerFixture(
        string suffix = "1", string interactionKind = InteractionKind, string alias = Alias, Guid? admissionId = null, string? resource = null, SentinelId? sentinel = null,
        PlacementKey? key = null)
    {
        Interaction = interactionKind;
        RawIdempotencyKey = $"raw-idempotency-key-5d0c-{suffix}";
        StableCaller = $"caller-oid-8b14-{suffix}";
        ResourceIdText = $"resource-id-3e71-{resource ?? suffix}";
        Body = $$"""{"resourceType":"Patient","id":"{{ResourceIdText}}","name":[{"family":"Body-Marker-{{suffix}}"}]}""";
        Identities = [new QualifiedIdentity(ShardAlias.Parse(alias), ResourceType.Parse("Patient"), ResourceId.Parse(ResourceIdText))];
        Token = Keys.ProtectIdempotencyKey(Encoding.UTF8.GetBytes(RawIdempotencyKey));
        LedgerKey = Keys.ProtectLedgerLookup(PlacementFrame.Ledger(Federation, StableCaller, Interaction, Token));
        Fingerprint = Keys.ProtectFingerprint(Encoding.UTF8.GetBytes(Body));
        AdmissionId = admissionId ?? Guid.NewGuid();
        Target = new Target(ShardAlias.Parse(Alias), 3, 7);
        Sentinel = sentinel ?? SentinelId.New();
        Key = key ?? PlacementKey.CreateResource(PlacementScope.Parse("fixture"), Identities[0].Type, Identities[0].Id);
    }

    public static HmacPlacementKeyProtector Keys { get; } = new(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(), KeyId);

    public static string CallerScopeHash { get; } = new('c', 64);

    public static string GrantDigest { get; } = new('d', 64);

    public string Interaction { get; }

    public string RawIdempotencyKey { get; }

    public string StableCaller { get; }

    public string ResourceIdText { get; }

    public string Body { get; }

    public QualifiedIdentity[] Identities { get; }

    public string Token { get; }

    public string LedgerKey { get; }

    public string Fingerprint { get; }

    public Guid AdmissionId { get; }

    public Target Target { get; }

    // The sentinel and placement key a create binds and its claim facts carry; unused by any other kind.
    public SentinelId Sentinel { get; }

    public PlacementKey Key { get; }

    public AdmissionBinding Binding() =>
        new(LedgerKey, AdmissionId, Fingerprint, Target, BoundInteraction(), Identities, IsCreate ? new Dictionary<QualifiedIdentity, SentinelId> { [Identities[0]] = Sentinel } : null);

    private bool IsCreate => Interaction == "create";

    // The fixture binds one identity, so its kind is a standalone update, delete or create.
    private DispatchInteraction BoundInteraction() => Interaction switch
    {
        "update" => DispatchInteraction.Update,
        "delete" => DispatchInteraction.Delete,
        "create" => DispatchInteraction.Create,
        _ => throw new InvalidOperationException("The fixture binds only an update, a delete or a create."),
    };

    // The replay facts an admission builds carry no claim-facts hash; the store adds it when it seals the claim facts.
    public LedgerReplayFacts Facts(
        Guid? admissionId = null, string? fingerprint = null, IReadOnlyCollection<QualifiedIdentity>? identities = null, string? stableCaller = null,
        string? claimFactsHash = null) =>
        new(stableCaller ?? StableCaller, Interaction, Token, fingerprint ?? Fingerprint, CallerScopeHash, GrantDigest, admissionId ?? AdmissionId, identities ?? Identities, claimFactsHash);

    // A claim-facts hash for facts that are sealed or encoded directly.
    public static string ClaimFactsHash { get; } = new('e', 64);

    public LedgerIntent Intent() => LedgerIntent.Create(Federation, Binding(), Facts(), ClaimFactsFor(), Keys);

    // The claim facts of this fixture's kind over the given identities, one entry each in ordinal order, all on this
    // fixture's target. A create's one entry expects its resource absent and carries the fixture's sentinel and key.
    public ClaimFacts ClaimFactsFor(Guid? admissionId = null, IReadOnlyCollection<QualifiedIdentity>? identities = null, Target? target = null)
    {
        QualifiedIdentity[] entries = [.. (identities ?? Identities).OrderBy(id => id.ToString(), StringComparer.Ordinal)];
        return new ClaimFacts(
            admissionId ?? AdmissionId,
            Interaction,
            [.. entries.Select((identity, i) => new IdentityMapEntry(i, 0, identity))],
            [.. entries.Select((_, i) => new ClaimTarget(i, target ?? Target))],
            [.. entries.Select((_, i) => IsCreate ? ClaimExpectation.Absent(i) : ClaimExpectation.None(i))],
            IsCreate ? [new CreateFact(0, Sentinel, Key)] : []);
    }
}
