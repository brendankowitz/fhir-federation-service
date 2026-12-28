using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// A3.3c-1 (Addendum 9 R3): at freeze, before any evidence append, every newly reserved create pair matches exactly one
/// create of the unit's winning claims, irrespective of order: the same target, sentinel, placement key and placement
/// epoch the claim's facts name, with both rows owned by the owner derived from the claim's ledger key. Missing,
/// ambiguous or differing pairs abort the unit.
/// </summary>
public sealed class CreatePairsTests
{
    private static readonly PlacementScope Scope = PlacementScope.Parse("east");
    private static readonly LedgerFixture First = new("a", "create");
    private static readonly LedgerFixture Second = new("b", "create");
    private static readonly QualifiedIdentity A = First.Identities[0];
    private static readonly QualifiedIdentity B = Second.Identities[0];

    [Fact]
    public void TheOwner_IsDerivedFromTheLedgerKeyAlone_AndDiffersPerKey()
    {
        string l1 = new('1', 64);
        string l2 = new('2', 64);

        ReservationOwners.OfLedgerEntry(l1).ShouldBe(ReservationOwners.OfLedgerEntry(l1));
        ReservationOwners.OfLedgerEntry(l1).ShouldNotBe(ReservationOwners.OfLedgerEntry(l2));
        ReservationOwners.OfLedgerEntry(l1).Value.ShouldNotBe(l1, "the owner is not L itself");
        Should.Throw<ArgumentException>(() => ReservationOwners.OfLedgerEntry("not-a-ledger-key"));
    }

    [Fact]
    public void EveryPairMatchingItsClaim_InAnyOrder_Agrees()
    {
        Claim a = Create(First, A);
        Claim b = Create(Second, B);

        CreatePairs.MatchAtFreeze([a.Intent, b.Intent], [Pair(b.Owed), Pair(a.Owed)]).ShouldBeTrue();
        CreatePairs.MatchAtFreeze([], []).ShouldBeTrue("a unit with no create reserves nothing");
    }

    [Fact]
    public void AClaimThatCreatesNothing_OwesNoPair()
    {
        LedgerIntent update = new LedgerFixture("u").Intent();

        CreatePairs.MatchAtFreeze([update], []).ShouldBeTrue();
        CreatePairs.MatchAtFreeze([update], [Pair(Create(First, A).Owed)]).ShouldBeFalse("no claim owes the pair");
    }

    public static TheoryData<string> Disagreements =>
    [
        "a claim with no pair",
        "a pair with no claim",
        "a pair with another sentinel",
        "a pair with another owner",
        "a pair with another placement key",
        "a pair with another placement epoch",
        "a pair on another shard alias",
        "two claims with the same target",
        "the same pair twice",
    ];

    [Theory]
    [MemberData(nameof(Disagreements))]
    public void AnyOtherMatch_AbortsTheUnit(string disagreement)
    {
        Claim a = Create(First, A);
        Claim b = Create(Second, B);
        LedgerIntent[] claims = [a.Intent, b.Intent];
        ReservedCreate[] pairs = disagreement switch
        {
            "a claim with no pair" => [Pair(a.Owed)],
            "a pair with no claim" => [Pair(a.Owed), Pair(b.Owed), Pair(Create(First, Identity(A.ShardAlias, "unclaimed")).Owed)],
            "a pair with another sentinel" => [Pair(a.Owed), Pair(b.Owed with { Sentinel = SentinelId.New() })],
            "a pair with another owner" => [Pair(a.Owed), Pair(b.Owed with { Owner = a.Owed.Owner })],
            "a pair with another placement key" => [Pair(a.Owed), Pair(b.Owed with { Key = PlacementKey.CreateResource(Scope, B.Type, B.Id) })],
            "a pair with another placement epoch" => [Pair(a.Owed), Pair(b.Owed with { Epoch = b.Owed.Epoch + 1 })],
            "a pair on another shard alias" => [Pair(a.Owed), Pair(b.Owed with { Target = Identity(ShardAlias.Parse("m3x9"), B.Id.Value) })],
            "two claims with the same target" => [Pair(a.Owed), Pair(b.Owed)],
            _ => [Pair(a.Owed), Pair(a.Owed), Pair(b.Owed)],
        };
        if (disagreement == "two claims with the same target")
        {
            claims = [a.Intent, b.Intent, Create(Second, A).Intent];
        }

        CreatePairs.MatchAtFreeze(claims, pairs).ShouldBeFalse();
    }

    private static QualifiedIdentity Identity(ShardAlias alias, string id) => new(alias, ResourceType.Parse("Patient"), ResourceId.Parse(id));

    // A standalone create of target under the fixture's admission and ledger key, with a fresh sentinel and the target's
    // own resource key in the fixture's scope.
    private static Claim Create(LedgerFixture fixture, QualifiedIdentity target)
    {
        var sentinel = SentinelId.New();
        PlacementKey key = PlacementKey.CreateResource(PlacementScope.Parse("fixture"), target.Type, target.Id);
        var binding = new AdmissionBinding(
            fixture.LedgerKey, fixture.AdmissionId, fixture.Fingerprint, fixture.Target, DispatchInteraction.Create, [target],
            new Dictionary<QualifiedIdentity, SentinelId> { [target] = sentinel });
        var claimFacts = new ClaimFacts(
            fixture.AdmissionId,
            fixture.Interaction,
            [new IdentityMapEntry(0, 0, target)],
            [new ClaimTarget(0, fixture.Target)],
            [ClaimExpectation.Absent(0)],
            [new CreateFact(0, sentinel, key)]);
        LedgerIntent intent = LedgerIntent.Create(LedgerFixture.Federation, binding, fixture.Facts(identities: [target]), claimFacts, LedgerFixture.Keys);
        return new Claim(intent, new Reservation(target, sentinel, key, fixture.Target.PlacementEpoch, ReservationOwners.OfLedgerEntry(fixture.LedgerKey)));
    }

    private static ReservedCreate Pair(Reservation owed) => new(
        new IdentityRecord(owed.Target, owed.Key, owed.Epoch, IdentityState.Reserved, owed.Owner),
        new IdentityRecord(owed.Sentinel.For(owed.Target), owed.Key, owed.Epoch, IdentityState.Reserved, owed.Owner));

    // The fields of the pair a claim owes, built by hand rather than through CreateEvidence, so a test can vary any one.
    private sealed record Reservation(QualifiedIdentity Target, SentinelId Sentinel, PlacementKey Key, long Epoch, ReservationOwner Owner);

    private sealed record Claim(LedgerIntent Intent, Reservation Owed);
}
