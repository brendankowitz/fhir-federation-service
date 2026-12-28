using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Catalog;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// #164 parity: what the SQL catalog writes and records for a create is exactly what <see cref="CreateEvidence"/> derives.
/// Through the real catalog, before the unit is refused and rolled back, the test reads on the unit's own session the
/// changes it recorded, the pair it reserved and the Assignment, Identity and CreatePair rows it wrote, and compares each
/// with the Core derivation. The unit's locks are the Core's too, so a lock the catalog requires and the Core does not
/// derive asks to widen.
/// </summary>
/// <remarks>
/// The file compares the values the catalog stores and records with what <see cref="CreateEvidence"/> derives. It was
/// written against the catalog's former inline derivations and kept unchanged when the catalog began calling
/// <see cref="CreateEvidence"/> (#164), so that swap changed nothing that is written.
/// </remarks>
public sealed class CreateEvidenceParityTests(SqlServerContainer sql)
{
    private const string KeyId = "federation-identity.1";
    private static readonly Guid Activation = Guid.Parse("5d1c7a3e-8b2f-4e69-a0d4-7f3b9c2e1a68");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private static readonly HmacPlacementKeyProtector Keys = new([.. Enumerable.Range(41, 32).Select(i => (byte)i)], KeyId);

    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly QualifiedIdentity Target = new(East, Patient, ResourceId.Parse("parity-create"));
    private static readonly SentinelId Sentinel = SentinelId.New();
    private static readonly ReservationOwner Owner = ReservationOwners.OfLedgerEntry(new string('3', 64));

    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [
            new ShardOptions
            {
                Id = "east",
                Alias = East.Value,
                BaseUrl = "https://east.example/fhir",
                Profile = "MicrosoftFhirServer",
                Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example" },
            },
        ],
        [new BackendProfile("MicrosoftFhirServer", SupportsPostSearch: true, MaxCount: 1000, NextLinkRedemption.RepostToSearch, null)]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Keyings => ["resource", "partition"];

    // A fresh key: the claim assigns it (epoch 1) and the reservation places the pair under that assignment, in one unit.
    [Theory]
    [MemberData(nameof(Keyings))]
    public async Task AClaimAndReservation_WriteAndRecordWhatTheCoreDerives(string keying)
    {
        await using TestDatabase db = await ActivatedAsync();
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = new(units, Keys, Registry, 1);
        PlacementKey key = KeyOf(keying);
        (PlacementLockKey placementLock, PlacementLockKey assignmentHead) = CreateEvidence.AssignmentLocks(Keys, key);
        ReserveLocks reserveLocks = CreateEvidence.ReserveLocks(Keys, Target, Sentinel.For(Target));
        PlacementLockSet locks = PlacementLockSet.Create(
            [placementLock, assignmentHead, reserveLocks.Target, reserveLocks.Sentinel, reserveLocks.TargetHead, reserveLocks.SentinelHead]);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            await catalog.ClaimAsync(key, East, 0, unit, Ct);
            ReservedCreate reserved = await catalog.ReserveCreateAsync(Target, Sentinel, key, Owner, unit, Ct);

            ReservedCreate pair = CreateEvidence.Pair(Target, Sentinel, key, 1, Owner);
            reserved.ShouldBe(pair);
            (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(Keys, pair);
            Describe(unit.Changes).ShouldBe(
            [
                Describe(CreateEvidence.Assigned(Keys, key, East), assignmentHead),
                Describe(target, reserveLocks.TargetHead),
                Describe(sentinel, reserveLocks.SentinelHead),
            ]);
            await ShouldHoldRowsAsync(unit, pair, East);
            ShouldHaveRecordedTheCoreRows(unit, pair);

            await RefusedAsync(unit);
        }

        (await CountAsync(db, "Assignment")).ShouldBe(0);
        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    // An existing assignment under a later epoch: the reservation alone, so its pair, both genesis records' targets and
    // both rows carry that epoch.
    [Theory]
    [MemberData(nameof(Keyings))]
    public async Task AReservationUnderAnExistingAssignment_CarriesItsEpoch_AsTheCoreDerives(string keying)
    {
        const long epoch = 5;
        await using TestDatabase db = await ActivatedAsync();
        PlacementKey key = KeyOf(keying);
        await db.ExecuteAsync(
            "INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version]) VALUES (@id, @key, @alias, @epoch, 2);",
            new SqlParameter("@id", Convert.FromHexString(CreateEvidence.PlacementKeyId(Keys, key))),
            new SqlParameter("@key", Convert.FromHexString(key.Value)),
            new SqlParameter("@alias", East.Value),
            new SqlParameter("@epoch", epoch));
        SqlPlacementUnits units = Units(db);
        SqlPlacementCatalog catalog = new(units, Keys, Registry, 1);
        ReserveLocks reserveLocks = CreateEvidence.ReserveLocks(Keys, Target, Sentinel.For(Target));
        PlacementLockSet locks = PlacementLockSet.Create([reserveLocks.Target, reserveLocks.Sentinel, reserveLocks.TargetHead, reserveLocks.SentinelHead]);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(locks, Ct))
        {
            ReservedCreate reserved = await catalog.ReserveCreateAsync(Target, Sentinel, key, Owner, unit, Ct);

            ReservedCreate pair = CreateEvidence.Pair(Target, Sentinel, key, epoch, Owner);
            reserved.ShouldBe(pair);
            (GenesisChange target, GenesisChange sentinel) = CreateEvidence.Reserved(Keys, pair);
            target.Target.ShouldBe(new Target(East, 1, epoch));
            Describe(unit.Changes).ShouldBe([Describe(target, reserveLocks.TargetHead), Describe(sentinel, reserveLocks.SentinelHead)]);
            await ShouldHoldRowsAsync(unit, pair, East, assignmentEpoch: epoch);
            ShouldHaveRecordedTheCoreRows(unit, pair);

            await RefusedAsync(unit);
        }

        (await CountAsync(db, "Assignment")).ShouldBe(1, "the seeded assignment");
        (await CountAsync(db, "Identity")).ShouldBe(0);
        (await CountAsync(db, "CreatePair")).ShouldBe(0);
    }

    private static PlacementKey KeyOf(string keying) =>
        keying == "resource"
            ? PlacementKey.CreateResource(PlacementScope.Parse("parity"), Patient, Target.Id)
            : PlacementKey.CreatePartition(PlacementScope.Parse("parity"));

    // The unit's rows, read through its own transaction before it is refused: the key's assignment, both identity rows and
    // the pair row, under the keyed ids, epoch and owner the Core derives.
    private static async Task ShouldHoldRowsAsync(ISqlUnitContext unit, ReservedCreate pair, ShardAlias alias, long assignmentEpoch = 1)
    {
        CreateKeyIds ids = CreateEvidence.KeyIds(Keys, pair);
        long epoch = pair.Target.PlacementEpoch;
        string owner = pair.Target.ReservationOwner.Value;

        (await ReadAsync(unit, "SELECT [PlacementKeyId], [ShardAlias], [PlacementEpoch] FROM [placement].[Assignment];"))
            .ShouldBe([$"{ids.PlacementKeyId} {alias.Value} {assignmentEpoch}"]);
        (await ReadAsync(
                unit,
                "SELECT [IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner] FROM [placement].[Identity];"))
            .ShouldBe(
                [
                    $"{ids.TargetKeyId} {alias.Value} Patient {pair.Target.Identity.Id.Value} {ids.PlacementKeyId} {epoch} 0 {owner}",
                    $"{ids.SentinelKeyId} {alias.Value} Patient {pair.Sentinel.Identity.Id.Value} {ids.PlacementKeyId} {epoch} 0 {owner}",
                ],
                ignoreOrder: true);
        (await ReadAsync(unit, "SELECT [TargetKeyId], [SentinelKeyId], [ExpectedOwner] FROM [placement].[CreatePair];"))
            .ShouldBe([$"{ids.TargetKeyId} {ids.SentinelKeyId} {owner}"]);
        ids.TargetKeyId.ShouldBe(CreateEvidence.IdentityKeyId(Keys, pair.Target.Identity));
        ids.SentinelKeyId.ShouldBe(CreateEvidence.IdentityKeyId(Keys, pair.Sentinel.Identity));
    }

    // A3.3c-2b parity: the rows the unit recorded for its freeze-time read-back, from the keyed ids the reservation already
    // held, are exactly the rows of the Core's KeyIds for the recorded pair, so the read-back checks the pair the match sees.
    private static void ShouldHaveRecordedTheCoreRows(SqlPlacementUnitOfWork unit, ReservedCreate pair)
    {
        CatalogRowSet expected = CatalogWrite.Reserve(pair, CreateEvidence.KeyIds(Keys, pair)).Rows;
        CatalogRowSet recorded = unit.CatalogWrites.Single(write => write.Rows.Pairs.Count != 0).Rows;
        recorded.Identities.ShouldBe(expected.Identities);
        recorded.Pairs.ShouldBe(expected.Pairs);
    }

    // No winning claim in the unit accounts for the pair, so the freeze-time match refuses its commit and it rolls back,
    // after the read-back found every row as recorded.
    private static async Task RefusedAsync(SqlPlacementUnitOfWork unit)
    {
        await Should.ThrowAsync<PlacementUnavailableException>(() => unit.CommitAsync([], Ct));
        unit.CatalogRowsVerified.ShouldBe(true);
        unit.RefusedAt.ShouldBe(SqlUnitStage.PairMatch);
        unit.Commit.ShouldBe(SqlUnitCommit.RolledBack);
    }

    private static Recorded[] Describe(IEnumerable<UnitChange> changes) =>
        [.. changes.Select(change =>
            new Recorded(change.Stream, change.RecordKey, change.Sequence, change.Transition, change.Target, change.Facts.Count, change.HeadLock, change.Payload is not null))];

    // A genesis placement change as the unit records it: sequence 1, no facts, no payload, under its chain's head lock.
    private static Recorded Describe(GenesisChange change, PlacementLockKey head) =>
        new(EvidenceStream.Placement, change.RecordKey, 1, change.Transition, change.Target, 0, head, false);

    // Reads every row of the query through the unit's transaction, as space-separated columns; binary columns as
    // lowercase hex, which is how a keyed id and an owner are written.
    private static async Task<List<string>> ReadAsync(ISqlUnitContext unit, string query)
    {
#pragma warning disable CA2100 // The query is one of this class's literals.
        await using var read = new SqlCommand(query, unit.Connection, unit.Transaction);
#pragma warning restore CA2100
        await using SqlDataReader reader = await read.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(string.Join(' ', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
            {
                byte[] bytes => Convert.ToHexStringLower(bytes),
                object value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            })));
        }

        return rows;
    }

    private sealed record Recorded(
        EvidenceStream Stream, string RecordKey, long Sequence, string Transition, Target Target, int Facts, PlacementLockKey Head, bool Payload);

    private static Task<int> CountAsync(TestDatabase db, string table) => db.ScalarAsync<int>($"SELECT COUNT(*) FROM [placement].[{table}];");

    private static SqlPlacementUnits Units(TestDatabase db) => new(db.ConnectionString, db.Name, Activation, KeyId, Long, new DurableEvidenceStore());

    private async Task<TestDatabase> ActivatedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), 'Open', 0, @keyId);",
            new SqlParameter("@activation", Activation),
            new SqlParameter("@keyId", KeyId));
        return db;
    }
}
