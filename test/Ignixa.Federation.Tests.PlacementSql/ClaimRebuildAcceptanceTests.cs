using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The #152 acceptance on evidence the production SQL path emitted: an update or a delete claimed through
/// <see cref="SqlMutationLedger"/> in a unit that commits and seals, every row the claim inserted then deleted (the
/// encryption counter it advances and the activation it reads remain), and <see cref="ClaimEvidence.Rebuild"/> given
/// only the evidence store's bytes and the replay fact protector rebuilds the same replay facts, claim facts, ledger key
/// L, operation identity keys and locks that SQL held, as does <see cref="ClaimEvidence.RebuildUnit"/> given the whole
/// ledger-only unit's stored bytes (#164), with no catalog row. The Core rebuild tests build their own evidence; this
/// one catches the writer and the rebuild drifting apart.
/// </summary>
public sealed class ClaimRebuildAcceptanceTests(SqlServerContainer sql)
{
    private static readonly TestReplayFactProtector Facts = new();

    private static readonly Guid Activation = Guid.Parse("3f6b2c1d-8e4a-4d7b-9a2c-5e1f0b3d7c9a");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AClaimSealedThroughSql_RebuildsFromItsEvidenceAlone_AfterEveryRowItInsertedIsDeleted(string interactionKind)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0), (2, 0);");
        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
        var store = new DurableEvidenceStore();
        var units = new SqlPlacementUnits(
            db.ConnectionString, new SqlConnectionStringBuilder(db.ConnectionString).InitialCatalog, Activation, LedgerFixture.KeyId, TimeSpan.FromSeconds(60), store);
        var ledger = new SqlMutationLedger(
            units, LedgerFixture.Federation, LedgerFixture.Keys, new ReplayFactSealing(Facts, new SqlEncryptionCounter(db.ConnectionString)), store);
        var fixture = new LedgerFixture(interactionKind: interactionKind);
        LedgerIntent intent = fixture.Intent();
        IReadOnlyList<string> rowsBeforeTheClaim = await RowCountsAsync(db);

        // 1. Claim as production does: one unit under the claim's locks, committed with the Claimed drafts, which settles
        // its own attempt.
        PlacementUnitOutcome outcome = PlacementUnitOutcome.NotFinished;
        using (EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct))
        {
            await units.RunAsync(PlacementLockSet.Create(ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, intent.Facts)), async (unit, token) =>
            {
                (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
                await unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), token);
                outcome = unit.Outcome;
                return 0;
            }, Ct);
        }

        outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);

        // 2. What SQL holds for the claim: the ledger row as the production read opens it, and the raw L, identity keys,
        // locks and attempt.
        LedgerRecord original = (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();
        string sqlLedgerKey = (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(64), [LedgerKey], 2)) FROM [ledger].[Intent];")).ShouldHaveSingleItem();
        IReadOnlyList<string> sqlIdentityKeys = await db.ColumnAsync(
            "SELECT LOWER(CONVERT(varchar(64), [IdentityKey], 2)) FROM [ledger].[OperationIdentity] ORDER BY [IdentityKey];");
        IReadOnlyList<string> sqlLocks = await db.ColumnAsync(
            "SELECT CONCAT([KeyClass], ':', LOWER(CONVERT(varchar(64), [Keyed], 2))) FROM [unit].[PendingMembership];");
        Guid sqlAttempt = Guid.Parse((await db.ColumnAsync("SELECT [AttemptId] FROM [unit].[Attempt];")).ShouldHaveSingleItem());
        string sqlManifestHash = (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(64), [ManifestContentHash], 2)) FROM [unit].[Attempt];")).ShouldHaveSingleItem();
        string sqlSealHash = (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(64), [ContentHash], 2)) FROM [unit].[Seal];")).ShouldHaveSingleItem();
        sqlLedgerKey.ShouldBe(fixture.LedgerKey);
        original.Binding.LedgerKey.ShouldBe(sqlLedgerKey);
        original.IdentityKeys.ShouldBe(sqlIdentityKeys);

        // The locks the claim must hold, derived from the fixture's inputs and the frame constructors rather than through
        // ClaimEvidence.ClaimLocks: the ledger lock, each identity's lock and the head locks of the two chains over the
        // ledger frame. SQL holds exactly these.
        PlacementFrame ledgerFrame = PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, interactionKind, fixture.Token);
        PlacementLockKey[] expectedLocks =
        [
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, ledgerFrame),
            .. fixture.Identities.Select(identity => LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Ledger, ledgerFrame)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, ledgerFrame)),
        ];
        expectedLocks.Select(Held).ShouldBe(sqlLocks, ignoreOrder: true);

        // 3. Delete every row the claim inserted, children first. The encryption counter rows it advances and the activation
        // it reads remain, as they were provisioned before it. Every table is back to its row count from before the claim,
        // and SQL no longer knows it.
        await db.ExecuteAsync(
            """
            DELETE FROM [ledger].[OperationIdentity];
            DELETE FROM [ledger].[Intent];
            DELETE FROM [unit].[PendingMembership];
            DELETE FROM [unit].[Seal];
            DELETE FROM [unit].[ChainHead];
            DELETE FROM [unit].[Receipt];
            DELETE FROM [unit].[Attempt];
            """);
        (await RowCountsAsync(db)).ShouldBe(rowsBeforeTheClaim);
        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldBeNull();

        // 4. Rebuild from the evidence store's stored bytes and the protector alone: Rebuild takes no connection. The
        // manifest and seal bytes decode through the production codecs under the hashes SQL recorded before the delete;
        // the record bytes go to Rebuild as stored, which decodes them against their receipts itself.
        Guid attempt = store.ManifestAttempts().ShouldHaveSingleItem();
        attempt.ShouldBe(sqlAttempt);
        byte[] manifestBytes = store.ManifestBytes(attempt).ShouldNotBeNull();
        Sha256(manifestBytes).ShouldBe(sqlManifestHash);
        var manifestReceipt = new ManifestReceipt(attempt, Sha256(manifestBytes));
        EvidenceManifest manifest = EvidenceManifest.Decode(manifestBytes, manifestReceipt);
        byte[] sealBytes = store.SealBytes(attempt).ShouldNotBeNull();
        Sha256(sealBytes).ShouldBe(sqlSealHash);
        CommitSeal seal = CommitSeal.Decode(sealBytes, manifest, manifestReceipt);
        (byte[] claimedBytes, EvidenceReceipt claimedReceipt) = StoredRecord(store, manifest, EvidenceTransitions.Claimed);
        (byte[] claimFactsBytes, EvidenceReceipt claimFactsReceipt) = StoredRecord(store, manifest, EvidenceTransitions.ClaimFacts);

        LedgerRecord rebuilt = ClaimEvidence.Rebuild(
            LedgerFixture.Federation,
            LedgerFixture.Keys,
            ledger.Sealing.Opener,
            manifest,
            manifestReceipt,
            seal,
            claimedBytes,
            claimedReceipt,
            claimFactsBytes,
            claimFactsReceipt);

        // 5. The same result as before: the replay facts byte for byte, the claim facts, L, the identity keys and the locks.
        // The SQL read opens its claim facts from the same ClaimFacts record, so they are also checked against the intent's.
        Encoded(rebuilt.Facts).ShouldBe(Encoded(original.Facts));
        ShouldBeTheSame(rebuilt.ClaimFacts, original.ClaimFacts);
        ShouldBeTheSame(rebuilt.ClaimFacts, intent.ClaimFacts);
        rebuilt.Binding.LedgerKey.ShouldBe(sqlLedgerKey);
        rebuilt.Binding.AdmissionId.ShouldBe(original.Binding.AdmissionId);
        rebuilt.Binding.Target.ShouldBe(original.Binding.Target);
        rebuilt.State.Transition.ShouldBe(original.State.Transition);
        rebuilt.IdentityKeys.ShouldBe(sqlIdentityKeys);
        PlacementLockKey[] rebuiltLocks = ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, rebuilt.Facts);
        rebuiltLocks.ShouldBe(expectedLocks);
        rebuiltLocks.Select(Held).ShouldBe(sqlLocks, ignoreOrder: true);

        // 6. The whole unit through RebuildUnit (#164), from the same stored bytes: the manifest and seal as stored, and
        // every member's bytes in manifest order. This ledger-only unit rebuilds the one claim SQL held, the same as the
        // single-claim Rebuild, and no catalog row, so the writer and RebuildUnit cannot drift apart unseen either.
        StoredMember[] members = [.. manifest.Members.Select(member => new StoredMember(member.Receipt, store.RecordBytes(member.Receipt).ShouldNotBeNull()))];
        RebuiltUnit unit = ClaimEvidence.RebuildUnit(
            LedgerFixture.Federation, LedgerFixture.Keys, ledger.Sealing.Opener, manifestBytes, manifestReceipt, sealBytes, members);

        LedgerRecord unitClaim = unit.Claims.ShouldHaveSingleItem();
        Encoded(unitClaim.Facts).ShouldBe(Encoded(original.Facts));
        ShouldBeTheSame(unitClaim.ClaimFacts, original.ClaimFacts);
        unitClaim.Binding.LedgerKey.ShouldBe(sqlLedgerKey);
        unitClaim.Binding.AdmissionId.ShouldBe(original.Binding.AdmissionId);
        unitClaim.Binding.Target.ShouldBe(original.Binding.Target);
        unitClaim.State.Transition.ShouldBe(original.State.Transition);
        unitClaim.IdentityKeys.ShouldBe(sqlIdentityKeys);
        ClaimEvidence.ClaimLocks(LedgerFixture.Federation, LedgerFixture.Keys, unitClaim.Facts).ShouldBe(expectedLocks);
        unit.Assignments.ShouldBeEmpty();
        unit.Pairs.ShouldBeEmpty();
        unit.CatalogVersions.ShouldBeEmpty();
        unit.MinimumCatalogCounter.ShouldBe(0);
    }

    // A lock as a pending membership row holds it: its class number and its keyed digest.
    private static string Held(PlacementLockKey key) => $"{(int)key.Class}:{key.Keyed}";

    // ClaimFacts has reference equality; its parts are records, so compare them member by member, in order.
    private static void ShouldBeTheSame(ClaimFacts actual, ClaimFacts expected)
    {
        actual.AdmissionId.ShouldBe(expected.AdmissionId);
        actual.InteractionKind.ShouldBe(expected.InteractionKind);
        actual.IdentityMap.ShouldBe(expected.IdentityMap);
        actual.Targets.ShouldBe(expected.Targets);
        actual.Expectations.ShouldBe(expected.Expectations);
    }

    // The one member record with the transition: its stored bytes, which hash to its receipt and decode against it.
    private static (byte[] Bytes, EvidenceReceipt Receipt) StoredRecord(DurableEvidenceStore store, EvidenceManifest manifest, string transition)
    {
        var found = new List<(byte[], EvidenceReceipt)>();
        foreach (ManifestMember member in manifest.Members)
        {
            byte[] bytes = store.RecordBytes(member.Receipt).ShouldNotBeNull();
            Sha256(bytes).ShouldBe(member.Receipt.ContentHash);
            if (EvidenceRecord.Decode(bytes, member.Receipt).Transition == transition)
            {
                found.Add((bytes, member.Receipt));
            }
        }

        return found.ShouldHaveSingleItem();
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Every user table's row count, as "schema.table=count" in ordinal order.
    private static async Task<IReadOnlyList<string>> RowCountsAsync(TestDatabase db) =>
        [.. (await db.ColumnAsync(
            """
            DECLARE @counts nvarchar(max) = (
                SELECT STRING_AGG(CAST(CONCAT('SELECT N''', s.[name], '.', t.[name], '='' + CAST(COUNT_BIG(*) AS nvarchar(20)) FROM ', QUOTENAME(s.[name]), '.', QUOTENAME(t.[name])) AS nvarchar(max)), N' UNION ALL ')
                FROM sys.tables t JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]
                WHERE t.[is_ms_shipped] = 0);
            EXEC sp_executesql @counts;
            """)).Order(StringComparer.Ordinal)];

    // The facts' canonical encoding (format v1), reached through the public Seal: this protector seals to the plaintext.
    private static byte[] Encoded(LedgerReplayFacts facts) =>
        facts.Seal(new PlaintextProtector(), new string('0', 64), new Target(ShardAlias.Parse(LedgerFixture.Alias), 1, 1)).Ciphertext.ToArray();

    private sealed class PlaintextProtector : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => plaintext.ToArray();

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
    }
}
