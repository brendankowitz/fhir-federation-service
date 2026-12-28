using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// A3.3c-1 (Addendum 9 R3): at freeze, before any evidence append, every newly reserved create pair matches exactly one
/// create entry of the unit's winning claims, irrespective of order, with both rows owned by the owner derived from that
/// entry's ledger key. Missing, ambiguous or differing bindings abort the unit.
/// </summary>
public sealed class CreatePairsTests
{
    private static readonly ShardAlias Shard = ShardAlias.Parse("k7q2");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly PlacementScope Scope = PlacementScope.Parse("east");
    private static readonly QualifiedIdentity A = Identity("create-a");
    private static readonly QualifiedIdentity B = Identity("create-b");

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
    public void EveryPairMatchingItsEntry_InAnyOrder_Agrees()
    {
        Claim claim = Create(new string('1', 64), A, B);

        CreatePairs.MatchAtFreeze([claim.Binding], [claim.PairFor(B), claim.PairFor(A)]).ShouldBeTrue();
        CreatePairs.MatchAtFreeze([], []).ShouldBeTrue("a unit with no create reserves nothing");
    }

    public static TheoryData<string> Disagreements =>
    [
        "an entry with no pair",
        "a pair with no entry",
        "a pair with another sentinel",
        "a pair with another owner",
        "two claims with the same target",
        "the same pair twice",
    ];

    [Theory]
    [MemberData(nameof(Disagreements))]
    public void AnyOtherMatch_AbortsTheUnit(string disagreement)
    {
        Claim claim = Create(new string('1', 64), A, B);
        Claim other = Create(new string('2', 64), A);
        AdmissionBinding[] claims = [claim.Binding];
        ReservedCreate[] pairs;
        switch (disagreement)
        {
            case "an entry with no pair":
                pairs = [claim.PairFor(A)];
                break;
            case "a pair with no entry":
                pairs = [claim.PairFor(A), claim.PairFor(B), Pair(Identity("unclaimed"), SentinelId.New(), claim.Owner)];
                break;
            case "a pair with another sentinel":
                pairs = [claim.PairFor(A), Pair(B, SentinelId.New(), claim.Owner)];
                break;
            case "a pair with another owner":
                pairs = [claim.PairFor(A), Pair(B, claim.Binding.Sentinels[B], other.Owner)];
                break;
            case "two claims with the same target":
                claims = [claim.Binding, other.Binding];
                pairs = [claim.PairFor(A), claim.PairFor(B), other.PairFor(A)];
                break;
            default:
                pairs = [claim.PairFor(A), claim.PairFor(A), claim.PairFor(B)];
                break;
        }

        CreatePairs.MatchAtFreeze(claims, pairs).ShouldBeFalse();
    }

    private static QualifiedIdentity Identity(string id) => new(Shard, Patient, ResourceId.Parse(id));

    private static Claim Create(string ledgerKey, params QualifiedIdentity[] targets)
    {
        var sentinels = targets.ToDictionary(target => target, _ => SentinelId.New());
        var binding = new AdmissionBinding(ledgerKey, Guid.NewGuid(), new string('f', 64), new Target(Shard, 1, 1), targets.Length == 1 ? DispatchInteraction.Create : DispatchInteraction.Transaction, targets, sentinels);
        return new Claim(binding, ReservationOwners.OfLedgerEntry(ledgerKey));
    }

    private static ReservedCreate Pair(QualifiedIdentity target, SentinelId sentinel, ReservationOwner owner)
    {
        PlacementKey key = PlacementKey.CreateResource(Scope, target.Type, target.Id);
        return new ReservedCreate(
            new IdentityRecord(target, key, 1, IdentityState.Reserved, owner),
            new IdentityRecord(sentinel.For(target), key, 1, IdentityState.Reserved, owner));
    }

    private sealed record Claim(AdmissionBinding Binding, ReservationOwner Owner)
    {
        public ReservedCreate PairFor(QualifiedIdentity target) => Pair(target, Binding.Sentinels[target], Owner);
    }
}
