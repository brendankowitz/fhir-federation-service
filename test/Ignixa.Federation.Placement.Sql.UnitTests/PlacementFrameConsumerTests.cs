using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// This assembly is not a friend of Core. A provider here must still be able to build the canonical frames and derive
/// lock, record and ledger lookup keys from them through public API alone.
/// </summary>
public sealed class PlacementFrameConsumerTests
{
    [Fact]
    public void ANonFriendAssembly_BuildsFramesAndDerivesLockRecordAndLedgerLookupKeys()
    {
        var protector = new HmacPlacementKeyProtector(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(), "federation-identity.1");
        var identity = new QualifiedIdentity(ShardAlias.Parse("a1"), ResourceType.Parse("Patient"), ResourceId.Parse("abc"));

        PlacementFrame exact = PlacementFrame.Exact(identity);
        PlacementLockKey identityLock = protector.ProtectLock(PlacementLockClass.Identity, exact);
        string recordKey = protector.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Identity, exact));

        string token = protector.ProtectIdempotencyKey("order-1"u8);
        PlacementFrame ledger = PlacementFrame.Ledger("federation", "caller", "create", token);
        string lookup = protector.ProtectLedgerLookup(ledger);

        identityLock.Keyed.ShouldNotBeNullOrEmpty();
        recordKey.Length.ShouldBe(64);
        lookup.Length.ShouldBe(64);
        new[] { identityLock.Keyed, recordKey, lookup }.Distinct().Count().ShouldBe(3);
        protector.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).ShouldBe(identityLock);
    }
}
