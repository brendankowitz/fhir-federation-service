using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// Control-bearing units are excluded from the Part 1 candidate (decisions, Addendum 14, #180): until control evidence
/// exists (#187) the catalog refuses every staged unit before it opens a connection, whatever the stages are.
/// </summary>
public sealed class ControlStageRefusalTests
{
    private const string ConnectionString = "Server=127.0.0.1,1;Database=placement;User ID=runtime;Password=unused;";

    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-identity.1");
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ShardAlias West = ShardAlias.Parse("p9xm");

    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [Shard("east", East), Shard("west", West)],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    public static TheoryData<string, PlacementControlStages> EveryStagedShape() => new()
    {
        { "authorization", PlacementControlStages.ForAuthorization(East) },
        { "membership change", PlacementControlStages.ForMembershipChange([East, West]) },
        { "fence initiation", PlacementControlStages.ForFenceInitiation([East]) },
    };

    [Theory]
    [MemberData(nameof(EveryStagedShape))]
    public void AStagedUnit_IsRefused_BeforeAnythingIsOpened(string shape, PlacementControlStages stages)
    {
        var catalog = new SqlPlacementCatalog(
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys.KeyId, TimeSpan.FromSeconds(5), new NoWriter()),
            Keys,
            Registry,
            policyVersion: 1);
        PlacementLockSet locks = PlacementLockSet.Create(
            [Keys.ProtectLock(PlacementLockClass.Placement, PlacementFrame.Placement(PlacementKey.CreatePartition(PlacementScope.Parse("east"))))]);

        // Refused synchronously, not by a failed connection to the unreachable server above.
        NotSupportedException refused = Should.Throw<NotSupportedException>(() => catalog.BeginAsync(stages, locks), shape);

        refused.Message.ShouldContain("#187");
    }

    private static ShardOptions Shard(string id, ShardAlias alias) => new()
    {
        Id = id,
        Alias = alias.Value,
        BaseUrl = $"https://{id}.example/fhir",
        Profile = "MicrosoftFhirServer",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
    };

    // Only the refusal is under test; nothing is ever appended.
    private sealed class NoWriter : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
