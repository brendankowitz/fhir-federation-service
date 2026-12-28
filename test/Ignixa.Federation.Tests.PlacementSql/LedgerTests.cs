using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The <c>unit</c> and <c>ledger</c> sets against a real SQL Server (A3.1, claims sealed since A3.3a): they migrate and
/// verify, the ledger refuses a second claim for the same L, its replay facts are stored sealed and a tampered envelope is refused, no raw value lands
/// in any column, and the runtime identity can do exactly the documented DML.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container, not Azure SQL failover, restore or Entra identities; see
/// docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class LedgerTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int ColumnPermissionDenied = 230;
    private const string Runtime = "ledger_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly TestReplayFactProtector Facts = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The outer bound on a wait a test expects to end: a replay blocked or stalled past it has hung.
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task FreshDatabase_AppliesTheDefaultCatalog_CreatesTheUnitAndLedgerTables_AndVerifies()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        IReadOnlyList<string> applied = await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        // Derived from the catalog, so a new set or script does not break this test; the unit and ledger scripts are
        // pinned by name in MigrationCatalogLoadTests.
        applied.ShouldBe(MigrationCatalog.Default.Sets.SelectMany(set => set.Scripts).Select(script => script.Id));
        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
        (await db.ExistsAsync("[unit].[Activation]")).ShouldBeTrue();
        (await db.ExistsAsync("[ledger].[Intent]")).ShouldBeTrue();
        (await db.ExistsAsync("[ledger].[OperationIdentity]")).ShouldBeTrue();
    }

    [Fact]
    public async Task EveryCharacterColumnInTheUnitAndLedgerSchemas_IsBin2_AndVerifyChecksTheLedger()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        (await db.ColumnAsync(
            """
            SELECT CONCAT(s.name, '.', o.name, '.', c.name)
            FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name IN ('unit', 'ledger') AND c.collation_name IS NOT NULL
              AND c.collation_name NOT LIKE '%[_]BIN2' AND c.collation_name NOT LIKE '%[_]BIN2[_]UTF8';
            """)).ShouldBeEmpty();

        await db.ExecuteAsync("ALTER TABLE [ledger].[Intent] ADD [Folding] nvarchar(10) NULL;");
        PlacementSchemaException error = await Should.ThrowAsync<PlacementSchemaException>(() => PlacementSchema.VerifyAsync(db.ConnectionString, Ct));
        error.Kind.ShouldBe(PlacementSchemaFailure.NonBinaryCollation);
        error.Message.ShouldContain("[ledger].[Intent].[Folding]");
    }

    [Fact]
    public async Task AClaim_ReadsBack_WithItsSealedFactsOpenedAndVerified()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        var ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);

        (await ClaimSealedAsync(units, ledger, fixture.Intent())).ShouldBeTrue();
        LedgerRecord? record = await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct);

        record.ShouldNotBeNull();
        record.State.Transition.ShouldBe(EvidenceTransitions.Claimed);
        record.Binding.LedgerKey.ShouldBe(fixture.LedgerKey);
        record.Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
        record.Binding.Fingerprint.ShouldBe(fixture.Fingerprint);
        record.Binding.Target.ShouldBe(fixture.Target);
        record.Binding.Identities.ShouldBe(fixture.Identities, ignoreOrder: true);
        record.Facts.StableCaller.ShouldBe(fixture.StableCaller);
        record.Facts.IdempotencyToken.ShouldBe(fixture.Token);
        record.IdentityKeys.ShouldBe(fixture.Intent().IdentityKeys);
        var absent = new LedgerFixture("absent");
        (await ledger.ReadAsync(absent.StableCaller, absent.Interaction, absent.Token, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task ASecondClaimForTheSameLedgerKey_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        var ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);
        (await ClaimSealedAsync(units, ledger, fixture.Intent())).ShouldBeTrue();
        string before = await RowsAsync(db);

        // The same L under a new admission, as a concurrent or retried admission would produce.
        LedgerIntent retry = IntentWithNewAdmission(fixture);

        (await ClaimSealedAsync(units, ledger, retry)).ShouldBeFalse();
        (await RowsAsync(db)).ShouldBe(before);
        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct))!.Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    [Fact]
    public async Task ConcurrentClaimsForOneLedgerKey_CreateExactlyOneRecord()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        var ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);

        // Each runs in its own unit under the same ledger lock; a loser that finds the winner's attempt not yet settled
        // settles it and restarts, then loses with no effective change.
        bool[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ClaimSealedAsync(units, ledger, IntentWithNewAdmission(fixture))));

        results.Count(created => created).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(fixture.Identities.Length);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
    }

    [Theory]
    [InlineData("flip")]
    [InlineData("swap")]
    [InlineData("version")]
    public async Task ATamperedEnvelope_IsRefused_AsUnavailable(string tamper)
    {
        await using TestDatabase db = await MigratedAsync();
        var first = new LedgerFixture("1");
        var second = new LedgerFixture("2");
        var ledger = Ledger(db.ConnectionString, new TestReplayFactProtector(currentKeyVersion: 1, 2));
        SqlPlacementUnits units = await UnitsAsync(db);
        (await ClaimSealedAsync(units, ledger, first.Intent())).ShouldBeTrue();
        (await ClaimSealedAsync(units, ledger, second.Intent())).ShouldBeTrue();
        var key = new SqlParameter("@key", Convert.FromHexString(first.LedgerKey));

        await db.ExecuteAsync(
            tamper switch
            {
                // One bit of the ciphertext; the other row's sealed facts moved onto this row; the key version relabelled.
                "flip" => "UPDATE [ledger].[Intent] SET [Facts] = CAST(SUBSTRING([Facts], 1, 20) AS varbinary(max)) + CAST(CAST(SUBSTRING([Facts], 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING([Facts], 22, DATALENGTH([Facts])) WHERE [LedgerKey] = @key;",
                "swap" => "UPDATE [ledger].[Intent] SET [Facts] = (SELECT [Facts] FROM [ledger].[Intent] WHERE [LedgerKey] <> @key) WHERE [LedgerKey] = @key;",
                _ => "UPDATE [ledger].[Intent] SET [FactsKeyVersion] = 2 WHERE [LedgerKey] = @key;",
            },
            key);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(first.StableCaller, first.Interaction, first.Token, Ct));
        (await ledger.ReadAsync(second.StableCaller, second.Interaction, second.Token, Ct)).ShouldNotBeNull();
    }

    // The barrier stores each exact identity as its identity lock's Keyed value, the one persisted index key.
    [Fact]
    public async Task AClaim_StoresEachIdentityAsItsIdentityLockKeyed()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();

        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();

        (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(64), [IdentityKey], 2)) FROM [ledger].[OperationIdentity];"))
            .ShouldBe([LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(fixture.Identities[0])).Keyed]);
    }

    /// <summary>
    /// A winning claim enlisted in a unit is a sealable change (A3.3a): committed with its <c>Claimed</c> draft, the unit
    /// appends the record and manifest, persists the attempt, its receipt, the ledger chain's genesis head and one pending
    /// membership per locked key, commits, and settles its own attempt, so it ends committed and sealed.
    /// </summary>
    [Fact]
    public async Task AWinningClaimThroughAUnit_CommitsAndSeals()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        LedgerIntent intent = fixture.Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        PlacementLockSet locks = ClaimLocks(intent);
        PlacementUnitOutcome outcome = PlacementUnitOutcome.NotFinished;
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await units.RunAsync(locks, async (unit, token) =>
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
            await unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), token);
            outcome = unit.Outcome;
            return 0;
        }, Ct);

        outcome.ShouldBe(PlacementUnitOutcome.CommittedAndSealed);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Receipt];")).ShouldBe(2, "ClaimFacts, then Claimed");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[ChainHead] WHERE [Stream] = 1 AND [Sequence] = 1;")).ShouldBe(2, "two chains, each at genesis");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[PendingMembership];")).ShouldBe(locks.Keys.Count);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Seal];")).ShouldBe(1);
    }

    /// <summary>
    /// A winning claim can never ride a unit's transaction as a unit with no effective change: committed with an empty
    /// evidence list, the drafts do not match the unit's changes, so it rolls back with nothing committed.
    /// </summary>
    [Fact]
    public async Task AWinningClaimCommittedWithoutItsDraft_IsRefused_AndNothingCommits()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        LedgerIntent intent = fixture.Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        bool claimed = false;
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await Should.ThrowAsync<ArgumentException>(() => units.RunAsync<int>(ClaimLocks(intent), async (unit, token) =>
        {
            claimed = await ledger.TryClaimAsync(intent, unit, allotment, token);
            await unit.CommitAsync([], token);
            return 0;
        }, Ct));

        claimed.ShouldBeTrue("the claim was written in the unit's transaction");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(0);
    }

    /// <summary>
    /// A losing claim is not a change: a second claim for the same L, in a unit whose session has NOCOUNT ON (so a skipped
    /// insert reports no row count), reads its outcome from the OUTPUT row, reports that L already had a record, and its
    /// unit completes with no effective change.
    /// </summary>
    [Fact]
    public async Task ASecondClaim_OnASessionWithNocountOn_LosesAndCompletesWithNoEffectiveChange()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);
        (await ClaimSealedAsync(units, ledger, fixture.Intent())).ShouldBeTrue();
        string before = await RowsAsync(db);
        LedgerIntent retry = IntentWithNewAdmission(fixture, [AnotherIdentity]);
        bool? second = null;
        PlacementUnitOutcome outcome = PlacementUnitOutcome.NotFinished;
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await units.RunAsync(ClaimLocks(retry), async (unit, token) =>
        {
            await SetOnUnitSessionAsync(unit, "SET NOCOUNT ON;", token);
            second = await ledger.TryClaimAsync(retry, unit, allotment, token);
            await unit.CommitAsync([], token);
            outcome = unit.Outcome;
            return 0;
        }, Ct);

        second.ShouldBe(false);
        outcome.ShouldBe(PlacementUnitOutcome.NoEffectiveChange);
        (await RowsAsync(db)).ShouldBe(before);
    }

    /// <summary>
    /// A claim whose identity insert silently writes other than it asked, here forced by a test-owned trigger on
    /// <c>[ledger].[OperationIdentity]</c>, checks what it actually wrote and fails, dooming its unit: the inserted row
    /// swallowed (too few), written with a second row under another identity key (too many), or written once under the
    /// right identity key but another admission ID, which only the check's admission count catches. The unit's own session
    /// sees the wrong rows, which is what the check reads; a fresh connection finds neither the intent nor any identity.
    /// </summary>
    /// <remarks>
    /// Every claimable intent binds exactly one identity until #170 admits a multi-identity claim, so SET ROWCOUNT cannot
    /// truncate a claim's identity insert yet; the multi-identity SET ROWCOUNT versions of this test and of the read below
    /// return with #170.
    /// </remarks>
    [Theory]
    [InlineData(
        """
        CREATE TRIGGER [ledger].[SwallowIdentityInsert] ON [ledger].[OperationIdentity] INSTEAD OF INSERT AS SET NOCOUNT ON;
        """,
        0, 0, 0)]
    [InlineData(
        """
        CREATE TRIGGER [ledger].[DuplicateIdentityInsert] ON [ledger].[OperationIdentity] INSTEAD OF INSERT AS
        BEGIN
            SET NOCOUNT ON;
            INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey])
            SELECT [LedgerKey], [AdmissionId], [IdentityKey] FROM inserted
            UNION ALL
            SELECT [LedgerKey], [AdmissionId], CONVERT(binary(32), HASHBYTES('SHA2_256', [IdentityKey])) FROM inserted;
        END;
        """,
        2, 2, 1)]
    [InlineData(
        """
        CREATE TRIGGER [ledger].[ReadmitIdentityInsert] ON [ledger].[OperationIdentity] INSTEAD OF INSERT AS
        BEGIN
            SET NOCOUNT ON;
            INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey])
            SELECT [LedgerKey], NEWID(), [IdentityKey] FROM inserted;
        END;
        """,
        1, 0, 1)]
    public async Task AClaimWhoseIdentityInsertWritesOtherThanItAsked_FailsTheClaim_AndNothingCommits(
        string trigger, int rows, int ofTheAdmission, int ofTheIdentity)
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);
        Exception? claimFailure = null;
        (int Rows, int OfTheAdmission, int OfTheIdentity) seenByTheClaim = (-1, -1, -1);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        // Created by the test's own setup, after the migration, as LockTests does: no migration script may create a
        // trigger. The database is the test's own, so the trigger goes with it.
        await db.ExecuteAsync(trigger);

        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync<int>(ClaimLocks(intent), async (unit, token) =>
        {
            // Taken while the unit is open: the failed claim dooms it, and a doomed unit hands out no handles. The failure is
            // the check's own verdict, not a SQL error, so the transaction these name is still live until disposal.
            ISqlUnitContext context = unit;
            SqlConnection connection = context.Connection;
            SqlTransaction transaction = context.Transaction;

            claimFailure = await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.TryClaimAsync(intent, unit, allotment, token));

            // What the claim's own check read, on its session and transaction, before the unit is disposed.
            seenByTheClaim = await IdentityRowsInTransactionAsync(connection, transaction, intent, token);

            // The claim doomed the unit: a body that went on to commit is refused, so the wrong rows cannot commit.
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], token));
            throw claimFailure;
        }, Ct));

        claimFailure.ShouldNotBeNull();
        intent.IdentityKeys.Count.ShouldBe(1);
        seenByTheClaim.ShouldBe((rows, ofTheAdmission, ofTheIdentity));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    public static TheoryData<string> MissingClaimLocks =>
        ["the ledger lock", "one identity lock", "the ledger chain head lock", "the claim-facts chain head lock"];

    /// <summary>
    /// An enlisted claim writes only under its own locks: without the ledger-frame lock, the lock of its exact identity,
    /// or either evidence head lock (its ledger chain's or its claim-facts chain's), it asks to widen before any SQL, dooms
    /// the unit and writes nothing. Opened with BeginAsync, so no runner retries it under the wider set. Each lock dropped
    /// is the exact derived value: a claim holds two evidence head locks, so the class alone does not name one.
    /// </summary>
    [Theory]
    [MemberData(nameof(MissingClaimLocks))]
    public async Task AClaimWithoutOneOfItsLocks_AsksToWiden_AndWritesNothing(string missing)
    {
        await using TestDatabase db = await MigratedAsync();

        // A standalone update, which binds exactly one identity, so its claim takes exactly one identity lock.
        LedgerIntent intent = new LedgerFixture().Intent();
        PlacementLockKey[] all = [.. ClaimLocks(intent).Keys];
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, intent.Facts.StableCaller, intent.Facts.InteractionKind, intent.Facts.IdempotencyToken);
        PlacementLockKey dropped = missing switch
        {
            "the ledger lock" => LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame),
            "one identity lock" => LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(intent.Facts.Identities.Single())),
            "the ledger chain head lock" => LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Ledger, frame)),
            "the claim-facts chain head lock" => LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame)),
            _ => throw new ArgumentOutOfRangeException(nameof(missing), missing, null),
        };
        all.Count(key => key == dropped).ShouldBe(1, "the claim's lock set holds exactly this lock once");
        SqlPlacementUnits units = await UnitsAsync(db);
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(PlacementLockSet.Create(all.Where(key => key != dropped)), Ct))
        {
            PlacementLockWideningRequiredException widen = await Should.ThrowAsync<PlacementLockWideningRequiredException>(
                () => ledger.TryClaimAsync(intent, unit, allotment, Ct));
            widen.Required.Covers(dropped).ShouldBeTrue();
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    /// <summary>
    /// A protector that fails while the claim derives its change (the ledger chain's record key) fails it before any SQL,
    /// and the unit is doomed: a body that swallows the failure and commits cannot commit anything. Before the fix the
    /// record key was derived after the insert and outside the dooming scope, so this committed a bare claim.
    /// </summary>
    [Fact]
    public async Task AProtectorThatFailsWhileTheClaimDerivesItsChange_LeavesNothingCommitted_EvenWhenTheBodySwallowsIt()
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        var ledger = new SqlMutationLedger(ReaderUnits(db.ConnectionString), LedgerFixture.Federation, new FailingRecordKeys(), Sealing(db.ConnectionString), StoreFor(db.ConnectionString));
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            try
            {
                await ledger.TryClaimAsync(intent, unit, allotment, Ct);
            }
            catch (InvalidOperationException)
            {
                // The body swallows the protector's failure and tries to commit what it has.
            }

            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
            unit.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(0);
    }

    // A claim seals only within the request's allotment and never refills inside the unit: an exhausted allotment fails the
    // claim (503) and dooms the unit, and nothing is written.
    [Fact]
    public async Task AClaimWhoseAllotmentIsExhausted_Is503_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        while (allotment.Remaining > 0)
        {
            allotment.Protector.Seal(allotment.KeyVersion, [1], [2]);
        }

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    // An allotment from another sealer (here over another key version, with its own counter) is refused before any
    // encryption or SQL: the unit is doomed, nothing is written, and none of the foreign allotment's counts is used.
    [Fact]
    public async Task AClaimWithAnAllotmentFromAnotherSealer_IsRefused_WritesNothing_AndUsesNoCount()
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        var foreign = new ReplayFactSealing(new TestReplayFactProtector(currentKeyVersion: 2, 1, 2), new SqlEncryptionCounter(db.ConnectionString));
        using EncryptionAllotment allotment = await foreign.TakeAsync(1, Ct);
        long remaining = allotment.Remaining;
        long reserved = await db.ScalarAsync<long>("SELECT SUM([Reserved]) FROM [ledger].[EncryptionCounter];");

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            await Should.ThrowAsync<ArgumentException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        allotment.Remaining.ShouldBe(remaining, "no encryption started from the foreign allotment");
        (await db.ScalarAsync<long>("SELECT SUM([Reserved]) FROM [ledger].[EncryptionCounter];")).ShouldBe(reserved);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    // A unit whose locks come from another key lineage than the store's is refused before any SQL; nothing is written.
    // A unit of another key lineage is necessarily another opener's (a ledger's units are of its key lineage, and a unit
    // carries its opener's): refused as such, before any encryption or SQL, and not doomed.
    [Fact]
    public async Task AClaimInAUnitOfAnotherKeyLineage_IsRefused_NotDoomed_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        const string OtherLineage = "another-lineage.1";
        SqlPlacementUnits units = await UnitsAsync(db, OtherLineage);
        PlacementLockSet foreignLocks = PlacementLockSet.Create(
            ClaimLocks(intent).Keys.Select(key => PlacementLockKey.Parse(PlacementLockKey.FormatVersion, key.Class, key.Keyed, OtherLineage)));

        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(foreignLocks, Ct))
        {
            (await Should.ThrowAsync<ArgumentException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct))).ParamName.ShouldBe("unit");
            await unit.CommitAsync([], Ct);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    // #154 (Juniper): a ledger claims only in a unit its own units opened. A unit another opener opened, here over another
    // database under the same activation and key lineage, would commit the claim where this ledger never reads it, and never
    // contend with its reads on K. It is refused before any encryption or SQL and is not doomed (it is not this ledger's to
    // doom): it can still commit, and nothing is written in either database.
    [Fact]
    public async Task AClaimInAUnitAnotherOpenerOpened_IsRefused_NotDoomed_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await using TestDatabase other = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        await UnitsAsync(db);
        SqlPlacementUnits theirs = await UnitsAsync(other);
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await theirs.BeginAsync(ClaimLocks(intent), Ct))
        {
            (await Should.ThrowAsync<ArgumentException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct))).ParamName.ShouldBe("unit");
            await unit.CommitAsync([], Ct);
        }

        foreach (TestDatabase database in new[] { db, other })
        {
            (await database.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
            (await database.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
        }
    }

    // A read whose identity rows are not exactly the ones the sealed facts recompute is refused, never returned as a smaller
    // or larger identity set: one row too few (as a truncated read would see) or one too many. The rows are changed after
    // a committed one-identity claim; the SET ROWCOUNT version of this test returns with #170's multi-identity claims.
    [Theory]
    [InlineData("DELETE FROM [ledger].[OperationIdentity];", 0)]
    [InlineData(
        """
        INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey])
        SELECT [LedgerKey], [AdmissionId], CONVERT(binary(32), HASHBYTES('SHA2_256', [IdentityKey])) FROM [ledger].[OperationIdentity];
        """,
        2)]
    public async Task AReadWhoseIdentityRowsDifferFromTheFacts_IsRefused_AsUnavailable(string change, int rows)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        (await ClaimSealedAsync(await UnitsAsync(db), ledger, fixture.Intent())).ShouldBeTrue();
        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();

        await db.ExecuteAsync(change);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(rows);
        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));
    }

    // The store rebuilds L and the identity keys with its own federation and key protector before writing anything.
    [Theory]
    [InlineData("federation")]
    [InlineData("identity key")]
    public async Task AnIntentBuiltForAnotherFederationOrIdentityKey_IsRefused_WithNothingWritten(string mismatch)
    {
        await using TestDatabase db = await MigratedAsync();
        string federation = mismatch == "federation" ? "another-federation" : LedgerFixture.Federation;
        IPlacementKeyProtector keys = mismatch == "federation"
            ? LedgerFixture.Keys
            : new HmacPlacementKeyProtector([.. Enumerable.Range(101, 32).Select(i => (byte)i)], LedgerFixture.KeyId);
        LedgerIntent foreign = ForeignIntent(federation, keys);

        SqlPlacementUnits units = await UnitsAsync(db);

        await Should.ThrowAsync<ArgumentException>(() => ClaimSealedAsync(units, Ledger(db.ConnectionString), foreign));

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(0);
    }

    // #118 (test 10): both of a claim's encryptions, the claim facts and the replay facts, go through the counted protector:
    // one body run spends exactly EncryptionsPerClaim counts of its allotment.
    [Fact]
    public async Task AClaim_SpendsExactlyTwoCountedEncryptions()
    {
        await using TestDatabase db = await MigratedAsync();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        long before = allotment.Remaining;

        await units.RunAsync(ClaimLocks(intent), async (unit, token) =>
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
            await unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), token);
            return 0;
        }, Ct);

        (before - allotment.Remaining).ShouldBe(SqlMutationLedger.EncryptionsPerClaim);
    }

    // #118 (test 10): an allotment one count short of a claim seals the claim facts, then cannot seal the replay facts: the
    // claim fails with 503 before any SQL, and the unit is doomed with nothing written.
    [Fact]
    public async Task AnAllotmentOneCountShortOfAClaim_Fails503_WithNothingWritten()
    {
        await using TestDatabase db = await MigratedAsync();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        while (allotment.Remaining > 1)
        {
            allotment.Protector.Seal(allotment.KeyVersion, [1], [2]);
        }

        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync(ClaimLocks(intent), async (unit, token) =>
        {
            await ledger.TryClaimAsync(intent, unit, allotment, token);
            return 0;
        }, Ct));

        allotment.Remaining.ShouldBe(0, "the claim facts took the last count");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Attempt];")).ShouldBe(0);
        StoreFor(db.ConnectionString).Count(DurableEvidenceStore.Boundary.Record).ShouldBe(0);
    }

    // #118 (Juniper): every read feeding a replay is a locking read, so under READ_COMMITTED_SNAPSHOT a replay that meets a
    // first claim still in flight waits for it instead of seeing L as absent: once the claim commits it gets the record (or
    // 503 while the attempt is unsettled), never null; once it rolls back, L is absent.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplayMeetingAFirstClaimInFlight_WaitsForIt_AndNeverSeesItAbsent(bool commits)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        Task<LedgerRecord?>? replay = null;

        Task<int> claim = units.RunAsync(ClaimLocks(intent), async (unit, token) =>
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
            replay = Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct);
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            replay.IsCompleted.ShouldBeFalse("the replay waits on the claim in flight");
            if (!commits)
            {
                throw new ClaimAbandonedException();
            }

            await unit.CommitAsync(ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), token);
            return 0;
        }, Ct);

        if (commits)
        {
            await claim;
            try
            {
                (await replay!.WaitAsync(Long, Ct)).ShouldNotBeNull("a committed claim is never absent");
            }
            catch (PlacementUnavailableException)
            {
                // The attempt was not settled yet when the replay read it: 503, which is allowed; absence is not.
            }
        }
        else
        {
            await Should.ThrowAsync<ClaimAbandonedException>(() => claim);
            (await replay!.WaitAsync(Long, Ct)).ShouldBeNull("the claim rolled back");
        }
    }

    // #118 (Juniper): the wait on a claim in flight is bounded (now by the units' lock timeout, at the claim's ledger lock)
    // and ends in 503.
    [Fact]
    public async Task AReplayBlockedPastTheCommandTimeout_Is503()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        SqlMutationLedger impatient = Ledger(db.ConnectionString, units: ReaderUnits(db.ConnectionString, TimeSpan.FromSeconds(2)));
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await Should.ThrowAsync<ClaimAbandonedException>(() => units.RunAsync<int>(ClaimLocks(intent), async (unit, token) =>
        {
            (await ledger.TryClaimAsync(intent, unit, allotment, token)).ShouldBeTrue();
            await Should.ThrowAsync<PlacementUnavailableException>(() => impatient.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct).WaitAsync(Long, Ct));
            throw new ClaimAbandonedException();
        }, Ct));
    }

    // #118 (Juniper): a replay's evidence reads are bounded, whatever the store does: one that never answers and one that
    // cancels itself are both a prompt, payload-free 503, never a hang or a TaskCanceledException.
    [Theory]
    [InlineData("never answers")]
    [InlineData("cancels itself")]
    public async Task AnEvidenceReadThatHangsOrCancelsItself_Is503(string behaviour)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        IEvidenceWriter evidence = new StallingEvidence(StoreFor(db.ConnectionString), behaviour == "never answers");
        var ledger = new SqlMutationLedger(
            ReaderUnits(db.ConnectionString), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence, evidenceTimeout: TimeSpan.FromMilliseconds(500));

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct).WaitAsync(Long, Ct));
    }

    private sealed class ClaimAbandonedException : Exception
    {
        public ClaimAbandonedException()
        {
        }

        public ClaimAbandonedException(string message)
            : base(message)
        {
        }

        public ClaimAbandonedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    // #151: the ledger's read never enlists in an ambient transaction, whatever the connection string says (Enlist=true
    // here). Enlisted, it would join the caller's transaction, see its uncommitted work and keep that transaction, with any
    // lock taken in it, open across the evidence reads; here, beside the caller's own enlisted connection, it would need a
    // distributed transaction, which .NET refuses, and the read would fail with a non-503 error.
    [Fact]
    public async Task AReadInsideAnAmbientTransactionScope_NeverEnlists()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        string enlisting = new SqlConnectionStringBuilder(db.ConnectionString) { Enlist = true }.ConnectionString;
        SqlMutationLedger ledger = Ledger(enlisting);

        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Required, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var callers = new SqlConnection(enlisting);
            await callers.OpenAsync(Ct);

            (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();
            System.Transactions.Transaction.Current!.TransactionInformation.DistributedIdentifier.ShouldBe(Guid.Empty, "the read never joined the scope");
        }
    }

    // #151: only the caller's own cancellation is cancellation. A protector that cancels itself while opening
    // the replay facts or the claim facts, with the caller's token still live, is the payload-free 503.
    [Theory]
    [InlineData("the replay facts")]
    [InlineData("the claim facts")]
    public async Task AnOpenThatCancelsItself_Is503(string envelope)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        SqlMutationLedger ledger = Ledger(db.ConnectionString, new SelfCancellingOpener(Facts, claimFacts: envelope == "the claim facts"));

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));
    }

    // #151: a read closes its SQL connection before either evidence read, so an evidence store that stalls
    // holds no connection and no lock. Every unit here (the claim's and the read's) is unpooled, so a closed connection
    // leaves no session; at each evidence read the server shows neither a session nor a lock of the units' application in
    // this database.
    [Fact]
    public async Task AReadHoldsNoConnectionOrLock_DuringItsEvidenceReads()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        string unpooled = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
        SqlPlacementUnits claimUnits = await UnitsAsync(db, connectionString: unpooled);
        (await ClaimSealedAsync(claimUnits, Ledger(db.ConnectionString, units: claimUnits), fixture.Intent())).ShouldBeTrue();
        var evidence = new SessionProbingEvidence(StoreFor(db.ConnectionString), db.ConnectionString, "Ignixa placement unit");
        var ledger = new SqlMutationLedger(ReaderUnits(unpooled), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence);

        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();

        evidence.Observed.ShouldBe([(0, 0), (0, 0)], "both evidence reads ran with the ledger's connection closed and no lock of it held");
    }

    // #151: a seal whose protector cancels itself, with the caller's token still live, is the payload-free
    // 503, never the caller's cancellation; the claim writes nothing and its unit cannot commit.
    [Fact]
    public async Task AClaimWhoseSealCancelsItself_Is503_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        SqlMutationLedger ledger = Ledger(db.ConnectionString, new SelfCancellingSealer(Facts));
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
    }

    // #151: SqlClient's InvalidOperationException (here an exhausted pool: the read's units have one pooled
    // connection, held by an open unit, so the read's open times out waiting) is the payload-free 503, never its message.
    [Fact]
    public async Task AReadThatCannotGetAPooledConnection_Is503()
    {
        await using TestDatabase db = await MigratedAsync();
        await UnitsAsync(db);
        string onePooled = new SqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 1, ConnectTimeout = 2 }.ConnectionString;
        SqlPlacementUnits units = ReaderUnits(onePooled);
        SqlMutationLedger ledger = Ledger(db.ConnectionString, units: units);
        await using SqlPlacementUnitOfWork holding = await units.BeginAsync(ClaimLocks(new LedgerFixture("holder").Intent()), Ct);

        var fixture = new LedgerFixture();
        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct).WaitAsync(Long, Ct));
    }

    // #118 follow-up (Juniper): the claim derives its locks inside the scope that dooms the unit and maps failures, so a key
    // provider that cancels itself (its own token, never the caller's) fails the claim with 503 and the unit cannot commit.
    [Fact]
    public async Task AClaimWhoseKeyProviderCancelsItself_Is503_AndDoomsTheUnit()
    {
        await using TestDatabase db = await MigratedAsync();
        LedgerIntent intent = new LedgerFixture().Intent();
        var keys = new SelfCancellingKeys(LedgerFixture.Keys);
        var ledger = new SqlMutationLedger(ReaderUnits(db.ConnectionString), LedgerFixture.Federation, keys, Sealing(db.ConnectionString), StoreFor(db.ConnectionString));
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
            keys.Cancel = true;
            await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.TryClaimAsync(intent, unit, allotment, Ct));
            await Should.ThrowAsync<InvalidOperationException>(() => unit.CommitAsync([], Ct));
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
    }

    // A key provider whose lock derivation cancels itself once Cancel is set; everything else is the inner provider's.
    private sealed class SelfCancellingKeys(IPlacementKeyProtector inner) : IPlacementKeyProtector
    {
        public bool Cancel { get; set; }

        public string KeyId => inner.KeyId;

        public PlacementLockKey ProtectLock(PlacementLockClass lockClass, PlacementFrame frame) =>
            Cancel ? throw new OperationCanceledException(new CancellationToken(canceled: true)) : inner.ProtectLock(lockClass, frame);

        public string ProtectRecordKey(PlacementFrame chainFrame) => inner.ProtectRecordKey(chainFrame);

        public string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest) => inner.ProtectFingerprint(canonicalRequest);

        public string ProtectLedgerLookup(PlacementFrame ledgerFrame) => inner.ProtectLedgerLookup(ledgerFrame);

        public string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey) => inner.ProtectIdempotencyKey(idempotencyKey);
    }

    // #118 follow-up: a claim holds its ledger lock K exclusively while it seals, before any Intent row
    // exists. A replay of the same frame takes F and then K shared before its SQL reads, so it waits for that claim, and
    // then returns the record (or 503 while its attempt is unsettled), never null for the operation in flight.
    [Fact]
    public async Task AReplayDuringAClaimPausedInsideItsSeal_WaitsForIt_AndNeverSeesItAbsent()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        using var sealer = new PausingSealer(Facts);
        SqlMutationLedger claimant = Ledger(db.ConnectionString, sealer);
        SqlPlacementUnits units = await UnitsAsync(db);
        using EncryptionAllotment allotment = await claimant.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);

        await using (SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct))
        {
#pragma warning disable CA2025 // The claim is awaited below, inside this scope, before the unit and the allotment are disposed.
            Task<bool> claim = Task.Run(() => claimant.TryClaimAsync(intent, unit, allotment, Ct), Ct);
#pragma warning restore CA2025
            sealer.Entered.Wait(Long, Ct).ShouldBeTrue("the claim reached its seal");
            Task<LedgerRecord?> replay = Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct);
            await WaitForAppLockWaitAsync(db);
            replay.IsCompleted.ShouldBeFalse("the replay waits on the claim's ledger lock, with no Intent row written yet");

            sealer.Release();
            (await claim.WaitAsync(Long, Ct)).ShouldBeTrue();
            await unit.CommitAsync(claimant.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow), Ct);
            try
            {
                (await replay.WaitAsync(Long, Ct)).ShouldNotBeNull("an operation in flight is never absent");
            }
            catch (PlacementUnavailableException)
            {
                // The claim's attempt was not settled yet when the replay read it: 503, which is allowed; absence is not.
            }
        }
    }

    // #154: a read derives every key from its frame before any SQL and opens the sealed facts only after
    // it has committed, releasing F and K, and closed its connection. A protector that stalls (a remote KMS, say) then holds
    // no placement lock: while it blocks, no session holds F or an application lock, a session takes F exclusively and the
    // frame's K at once, and a claim on the same frame opens its unit under F and K and decides.
    [Fact]
    public async Task AReadWhoseProtectorStalls_HoldsNeitherFNorK_WhileItOpens()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        SqlPlacementUnits units = await UnitsAsync(db);
        SqlMutationLedger claimant = Ledger(db.ConnectionString);
        (await ClaimSealedAsync(units, claimant, intent)).ShouldBeTrue();
        using var opener = new PausingOpener(Facts);
        Task<LedgerRecord?> read = Task.Run(() => Ledger(db.ConnectionString, opener).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct), Ct);
        opener.Entered.Wait(Long, Ct).ShouldBeTrue("the read reached its first open");

        (await PlacementLocksHeldAsync(db)).ShouldBe(0, "no session holds F or an application lock while the protector stalls");
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, fixture.Interaction, fixture.Token);
        string ledgerLock = LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame).LockName;
        await using (var holder = new SqlConnection(db.ConnectionString))
        {
            await holder.OpenAsync(Ct);
            await using SqlTransaction transaction = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
            await using (var f = new SqlCommand(
                "SET LOCK_TIMEOUT 5000; SELECT COUNT(*) FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", holder, transaction))
            {
                await f.ExecuteScalarAsync(Ct);
            }

            await using (var k = new SqlCommand(
                """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 5000;
                SELECT @result;
                """,
                holder,
                transaction))
            {
                k.Parameters.Add(new SqlParameter("@resource", System.Data.SqlDbType.NVarChar, 255) { Value = ledgerLock });
                ((int)(await k.ExecuteScalarAsync(Ct))!).ShouldBeOneOf([0, 1], "the stalled read holds no K");
            }

            await transaction.RollbackAsync(Ct);
        }

        // A claim on the same K opens its unit at once (F shared, K exclusive) and decides: it loses, the record exists.
        using (EncryptionAllotment allotment = await claimant.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct))
        {
            await using SqlPlacementUnitOfWork unit = await units.BeginAsync(ClaimLocks(intent), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            (await claimant.TryClaimAsync(intent, unit, allotment, Ct)).ShouldBeFalse();
            await unit.CommitAsync([], Ct);
        }

        read.IsCompleted.ShouldBeFalse("the protector still blocks the read");
        opener.Release();
        (await read.WaitAsync(Long, Ct)).ShouldNotBeNull();
    }

    public static TheoryData<string> FenceFailures => ["another activation", "another database", "a closed gate", "no activation row"];

    // #118 follow-up (parent): a read opens through the units' one open-and-fence path, so every check F makes holds
    // for it too. Under another activation, with another expected database, behind a closed gate or with no activation row
    // at all, the read is 503 and reads nothing: no evidence record is read, so no record can be returned.
    [Theory]
    [MemberData(nameof(FenceFailures))]
    public async Task AReadWhoseFenceFails_Is503_AndReadsNothing(string failure)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        int evidenceReads = 0;
        var evidence = new ReplacingEvidence(StoreFor(db.ConnectionString), record =>
        {
            Interlocked.Increment(ref evidenceReads);
            return record;
        });
        SqlPlacementUnits units = failure switch
        {
            "another activation" => new SqlPlacementUnits(db.ConnectionString, db.Name, Guid.NewGuid(), LedgerFixture.Keys, TimeSpan.FromSeconds(60), StoreFor(db.ConnectionString)),
            "another database" => new SqlPlacementUnits(db.ConnectionString, "another_database", UnitActivation, LedgerFixture.Keys, TimeSpan.FromSeconds(60), StoreFor(db.ConnectionString)),
            _ => ReaderUnits(db.ConnectionString),
        };
        if (failure == "a closed gate")
        {
            await db.ExecuteAsync("UPDATE [unit].[Activation] SET [GateState] = 'Closed';");
        }

        if (failure == "no activation row")
        {
            await db.ExecuteAsync("DELETE FROM [unit].[Activation];");
        }

        var ledger = new SqlMutationLedger(units, LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct).WaitAsync(Long, Ct));
        evidenceReads.ShouldBe(0, "nothing was read");
        if (failure is "another activation" or "another database")
        {
            (await Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull("under the right fence the record reads");
        }
    }

    // #118 follow-up: a read takes F shared before K shared, the order a unit takes them, so it cannot deadlock
    // with a holder of F that then takes K. Here a session holds F exclusively (as reconciliation does) while the read
    // waits at F holding nothing; the session then takes the same ledger lock K at once, commits, and the read completes.
    // A read that took K before F would hold K while waiting at F, and the session's K request would deadlock with it.
    [Fact]
    public async Task AReadWaitsAtFBeforeTakingK_SoAnFHolderTakingKNeverDeadlocksWithIt()
    {
        await using TestDatabase db = await MigratedAsync();
        await UnitsAsync(db);
        var fixture = new LedgerFixture();
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, fixture.Interaction, fixture.Token);
        string ledgerLock = LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame).LockName;
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using SqlTransaction transaction = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var f = new SqlCommand("SELECT COUNT(*) FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", holder, transaction))
        {
            await f.ExecuteScalarAsync(Ct);
        }

        Task<LedgerRecord?> read = Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct);
        await WaitForActivationRowLockWaitAsync(db);
        read.IsCompleted.ShouldBeFalse("the read waits at F");

        await using (var k = new SqlCommand(
            """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 5000;
            SELECT @result;
            """,
            holder,
            transaction))
        {
            k.Parameters.Add(new SqlParameter("@resource", System.Data.SqlDbType.NVarChar, 255) { Value = ledgerLock });
            ((int)(await k.ExecuteScalarAsync(Ct))!).ShouldBeOneOf([0, 1], "the read holds no K while it waits at F");
        }

        await transaction.CommitAsync(Ct);
        (await read.WaitAsync(Long, Ct)).ShouldBeNull("nothing was claimed");
    }

    // A protector whose first open signals Entered and then blocks the opening thread until Release; later opens do not.
    private sealed class PausingOpener(IReplayFactProtector inner) : IReplayFactProtector, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private int _opens;

        public ManualResetEventSlim Entered { get; } = new();

        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            if (Interlocked.Increment(ref _opens) == 1)
            {
                Entered.Set();
                _released.Wait(TimeSpan.FromMinutes(1));
            }

            return inner.Open(keyVersion, sealedFacts, associatedData);
        }

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
            Entered.Dispose();
        }
    }

    // A protector whose first seal signals Entered and then blocks the sealing thread until Release; later seals do not.
    private sealed class PausingSealer(IReplayFactProtector inner) : IReplayFactProtector, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private int _seals;

        public ManualResetEventSlim Entered { get; } = new();

        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            if (Interlocked.Increment(ref _seals) == 1)
            {
                Entered.Set();
                _released.Wait(TimeSpan.FromMinutes(1));
            }

            return inner.Seal(keyVersion, plaintext, associatedData);
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => inner.Open(keyVersion, sealedFacts, associatedData);

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
            Entered.Dispose();
        }
    }

    // A protector that cancels itself (its own token, never the caller's) whenever it seals.
    private sealed class SelfCancellingSealer(IReplayFactProtector inner) : IReplayFactProtector
    {
        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) =>
            throw new OperationCanceledException(new CancellationToken(canceled: true));

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => inner.Open(keyVersion, sealedFacts, associatedData);
    }

    // A protector that cancels itself (its own token, never the caller's) when it opens one kind of envelope: the claim
    // facts, whose associated data frames the claimFacts label, or the replay facts.
    private sealed class SelfCancellingOpener(IReplayFactProtector inner, bool claimFacts) : IReplayFactProtector
    {
        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) =>
            associatedData.IndexOf("Ignixa.Federation/claimFacts/v1"u8) >= 0 == claimFacts
                ? throw new OperationCanceledException(new CancellationToken(canceled: true))
                : inner.Open(keyVersion, sealedFacts, associatedData);
    }

    // An evidence store that, at each record read, asks the server how many sessions and locks the ledger's application
    // name holds, polling briefly so a close in flight can finish, and records the answer.
    private sealed class SessionProbingEvidence(DurableEvidenceStore inner, string probeConnectionString, string application) : IEvidenceWriter
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Sessions, int Locks)> _observed = new();

        public (int Sessions, int Locks)[] Observed => [.. _observed];

        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => inner.AppendAsync(record, cancellationToken);

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => inner.AppendManifestAsync(manifest, cancellationToken);

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.GetManifestAsync(attemptId, cancellationToken);

        public async Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default)
        {
            (int Sessions, int Locks) seen = await HeldAsync(cancellationToken);
            for (int poll = 0; seen != (0, 0) && poll < 50; poll++)
            {
                await Task.Delay(100, cancellationToken);
                seen = await HeldAsync(cancellationToken);
            }

            _observed.Enqueue(seen);
            return await inner.ReadRecordAsync(receipt, cancellationToken);
        }

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => inner.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.VerifySealAsync(attemptId, cancellationToken);

        private async Task<(int Sessions, int Locks)> HeldAsync(CancellationToken cancellationToken)
        {
            await using var connection = new SqlConnection(probeConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var held = new SqlCommand(
                """
                SELECT
                    (SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE [program_name] = @application AND [database_id] = DB_ID()),
                    (SELECT COUNT(*) FROM sys.dm_tran_locks l JOIN sys.dm_exec_sessions s ON s.[session_id] = l.[request_session_id]
                     WHERE s.[program_name] = @application AND s.[database_id] = DB_ID() AND l.[resource_type] <> 'DATABASE');
                """,
                connection);
            held.Parameters.Add(new SqlParameter("@application", System.Data.SqlDbType.NVarChar, 128) { Value = application });
            await using SqlDataReader row = await held.ExecuteReaderAsync(cancellationToken);
            await row.ReadAsync(cancellationToken);
            return (row.GetInt32(0), row.GetInt32(1));
        }
    }

    // An evidence store whose record reads never answer (ignoring cancellation) or cancel themselves.
    private sealed class StallingEvidence(DurableEvidenceStore inner, bool neverAnswers) : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => inner.AppendAsync(record, cancellationToken);

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => inner.AppendManifestAsync(manifest, cancellationToken);

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.GetManifestAsync(attemptId, cancellationToken);

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) =>
            neverAnswers ? new TaskCompletionSource<EvidenceRecord>().Task : Task.FromCanceled<EvidenceRecord>(new CancellationToken(canceled: true));

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => inner.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.VerifySealAsync(attemptId, cancellationToken);
    }

    // #118: an update or a delete writes its ClaimFacts record before its Claimed record, in one attempt, and a read opens
    // the claim facts and checks them against the admission.
    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AClaim_WritesItsClaimFactsBeforeClaimed_AndAReadOpensThem(string interactionKind)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture(interactionKind: interactionKind);
        LedgerIntent intent = fixture.Intent();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);

        (await ClaimSealedAsync(await UnitsAsync(db), ledger, intent)).ShouldBeTrue();

        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, interactionKind, fixture.Token);
        string claimFacts = LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame));
        string claimed = LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Ledger, frame));
        (await ReceiptKeysInOrderAsync(db)).ShouldBe([claimFacts, claimed]);

        LedgerRecord record = (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();
        record.ClaimFacts.AdmissionId.ShouldBe(fixture.AdmissionId);
        record.ClaimFacts.InteractionKind.ShouldBe(interactionKind);
        record.ClaimFacts.EntryIdentities.ShouldBe(fixture.Identities, ignoreOrder: true);
        record.ClaimFacts.Targets.ShouldAllBe(target => target.Target == fixture.Target);
        record.Facts.ClaimFactsHash.ShouldNotBeNull();
    }

    // #118: a ClaimFacts record whose response was lost and that is adopted on retry (412) keeps its original bytes and
    // time; it still opens at replay, because its associated data is rebuilt from the record path and the sealed facts,
    // never from its time or fact strings.
    [Fact]
    public async Task AClaimFactsRecordAdoptedOn412_OpensAtReplay()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        await UnitsAsync(db);
        DurableEvidenceStore store = StoreFor(db.ConnectionString);
        var units = new SqlPlacementUnits(db.ConnectionString, db.Name, UnitActivation, LedgerFixture.Keys, TimeSpan.FromSeconds(60), new EarlierClaimFactsWrite(store));
        SqlMutationLedger ledger = Ledger(db.ConnectionString, units: units);

        (await ClaimSealedAsync(units, ledger, fixture.Intent())).ShouldBeTrue();

        LedgerRecord record = (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();
        record.ClaimFacts.AdmissionId.ShouldBe(fixture.AdmissionId);
        EarlierClaimFactsWrite.Adopted.ShouldBeGreaterThan(0, "the unit's ClaimFacts append adopted the earlier write");
    }

    // #118 follow-up: the ClaimFacts record carries the common ledger facts (fingerprint, caller scope,
    // grant digest, interaction kind), equal to its Claimed record's, so a writer that requires them on every ledger
    // record (IEvidenceWriter's adoption rule) can adopt it on 412.
    [Fact]
    public async Task TheClaimFactsRecord_CarriesTheCommonLedgerFacts_OfItsClaimedRecord()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        var read = new System.Collections.Concurrent.ConcurrentDictionary<string, EvidenceRecord>(StringComparer.Ordinal);
        var evidence = new ReplacingEvidence(StoreFor(db.ConnectionString), record => read[record.Transition] = record);
        var ledger = new SqlMutationLedger(ReaderUnits(db.ConnectionString), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence);

        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();

        EvidenceRecord claimFacts = read[EvidenceTransitions.ClaimFacts];
        EvidenceRecord claimed = read[EvidenceTransitions.Claimed];
        foreach (string fact in new[] { "fingerprint", "callerScopeHash", "grantDigest", "interactionKind" })
        {
            claimFacts.Facts.TryGetValue(fact, out string? value).ShouldBeTrue(fact);
            value.ShouldBe(claimed.Facts[fact], fact);
        }
    }

    public static TheoryData<string> ClaimFactsDisagreements => ["a ClaimFacts receipt naming other bytes", "an unreadable ClaimFacts record", "another ciphertext than Claimed names", "a pair the replay facts do not name"];

    // #118: replay requires two agreements, each 503: SHA-256(stored payload) == Claimed.claimFactsHash, and that equals
    // the sealed replay facts' hash. The replacement payloads here authenticate, so only the agreements refuse them.
    [Theory]
    [MemberData(nameof(ClaimFactsDisagreements))]
    public async Task AReadWhoseClaimFactsDisagree_Is503(string disagreement)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        LedgerIntent intent = fixture.Intent();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), intent)).ShouldBeTrue();
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, fixture.StableCaller, fixture.Interaction, fixture.Token);
        string claimFactsKey = LedgerFixture.Keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame));
        ProtectedPayload other = intent.ClaimFacts.Seal(Facts, claimFactsKey, UnitActivation, intent.Facts);
        DurableEvidenceStore store = StoreFor(db.ConnectionString);
        IEvidenceWriter evidence = disagreement switch
        {
            "an unreadable ClaimFacts record" => new ReplacingEvidence(store, record => record.Transition == EvidenceTransitions.ClaimFacts ? throw new PlacementUnavailableException() : record),
            "another ciphertext than Claimed names" => new ReplacingEvidence(store, record => record.Transition == EvidenceTransitions.ClaimFacts ? WithPayload(record, other) : record),
            "a pair the replay facts do not name" => new ReplacingEvidence(store, record => record.Transition switch
            {
                EvidenceTransitions.ClaimFacts => WithPayload(record, other),
                EvidenceTransitions.Claimed => WithFact(record, "claimFactsHash", other.ComputePayloadHash()),
                _ => record,
            }),
            _ => store,
        };
        if (disagreement == "a ClaimFacts receipt naming other bytes")
        {
            await db.ExecuteAsync(
                "UPDATE [unit].[Receipt] SET [ContentHash] = @hash WHERE [RecordKey] = @key;",
                new SqlParameter("@hash", System.Data.SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0x5a, 32).ToArray() },
                new SqlParameter("@key", System.Data.SqlDbType.Binary, 32) { Value = Convert.FromHexString(claimFactsKey) });
        }

        var ledger = new SqlMutationLedger(ReaderUnits(db.ConnectionString), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));
        if (evidence != store)
        {
            (await Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull("the stored evidence itself is intact");
        }
    }

    public static TheoryData<string> ClaimRecordDisagreements =>
        ["admission", "fingerprint", "caller scope", "grant digest", "interaction kind", "Claimed target", "ClaimFacts target"];

    // #151: through the real read, a Claimed record whose admission, fingerprint, caller scope, grant digest,
    // interaction kind or target differs from the opened replay facts and the row, or a ClaimFacts record on another target,
    // is 503, while the stored evidence itself still reads.
    [Theory]
    [MemberData(nameof(ClaimRecordDisagreements))]
    public async Task AReadWhoseClaimRecordDisagrees_Is503(string field)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        var other = new Target(fixture.Target.ShardAlias, fixture.Target.Generation + 1, fixture.Target.PlacementEpoch);
        Func<EvidenceRecord, EvidenceRecord> claimed = field switch
        {
            "admission" => record => WithFact(record, "admissionId", Guid.NewGuid().ToString("D")),
            "fingerprint" => record => WithFact(record, "fingerprint", new string('f', 64)),
            "caller scope" => record => WithFact(record, "callerScopeHash", new string('f', 64)),
            "grant digest" => record => WithFact(record, "grantDigest", new string('f', 64)),
            "interaction kind" => record => WithFact(record, "interactionKind", fixture.Interaction == "update" ? "delete" : "update"),
            "Claimed target" => record => WithTarget(record, other),
            _ => record => record,
        };
        Func<EvidenceRecord, EvidenceRecord> claimFacts = field == "ClaimFacts target" ? record => WithTarget(record, other) : record => record;
        var evidence = new ReplacingEvidence(StoreFor(db.ConnectionString), record => record.Transition switch
        {
            EvidenceTransitions.Claimed => claimed(record),
            EvidenceTransitions.ClaimFacts => claimFacts(record),
            _ => record,
        });
        var ledger = new SqlMutationLedger(ReaderUnits(db.ConnectionString), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(db.ConnectionString), evidence);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));
        (await Ledger(db.ConnectionString).ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull("the stored evidence itself is intact");
    }

    // The pinned target sits in plain columns; it is authenticated with the sealed facts, so changing it is refused.
    [Theory]
    [InlineData("UPDATE [ledger].[Intent] SET [TargetGeneration] = [TargetGeneration] + 1;")]
    [InlineData("UPDATE [ledger].[Intent] SET [TargetEpoch] = [TargetEpoch] + 1;")]
    [InlineData("UPDATE [ledger].[Intent] SET [TargetShardAlias] = 'p9xm';")]
    public async Task ATamperedTarget_IsRefused_AsUnavailable(string tamper)
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        (await ClaimSealedAsync(await UnitsAsync(db), ledger, fixture.Intent())).ShouldBeTrue();

        await db.ExecuteAsync(tamper);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct));
    }

    [Fact]
    public async Task NoRawIdempotencyKeyCallerResourceIdOrBody_LandsInAnyColumn()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await ClaimSealedAsync(await UnitsAsync(db), Ledger(db.ConnectionString), fixture.Intent())).ShouldBeTrue();
        string[] secrets = [fixture.RawIdempotencyKey, fixture.StableCaller, fixture.ResourceIdText, fixture.Body, "Body-Marker-1"];

        IReadOnlyList<byte[]> values = await AllValuesAsync(db);

        values.ShouldNotBeEmpty();
        foreach (string secret in secrets)
        {
            byte[][] needles = [Encoding.UTF8.GetBytes(secret), Encoding.Unicode.GetBytes(secret)];
            values.Count(value => needles.Any(needle => Contains(value, needle))).ShouldBe(0, secret);
        }
    }

    [Fact]
    public async Task TheRuntimeIdentity_CanDoExactlyTheGrantedDml()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await ProvisionCountersAsync(db);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [{Runtime}];
            GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        var fixture = new LedgerFixture();
        var ledger = Ledger(runtime);

        await PlacementSchema.VerifyAsync(runtime, Ct);
        (await ClaimSealedAsync(await UnitsAsync(db, connectionString: runtime), ledger, fixture.Intent())).ShouldBeTrue();
        (await ledger.ReadAsync(fixture.StableCaller, fixture.Interaction, fixture.Token, Ct)).ShouldNotBeNull();
        await using var connection = new SqlConnection(runtime);
        await connection.OpenAsync(Ct);

        // Every granted read is allowed: the activation row (fence F) and every ledger and attempt table.
        foreach (string read in new[]
        {
            "SELECT COUNT(*) FROM [unit].[Activation];",
            "SELECT COUNT(*) FROM [ledger].[Intent];",
            "SELECT COUNT(*) FROM [ledger].[OperationIdentity];",
            "SELECT COUNT(*) FROM [unit].[Attempt];",
            "SELECT COUNT(*) FROM [unit].[Receipt];",
            "SELECT COUNT(*) FROM [unit].[ChainHead];",
            "SELECT COUNT(*) FROM [unit].[PendingMembership];",
            "SELECT COUNT(*) FROM [unit].[Seal];",
            "SELECT COUNT(*) FROM [control].[SchemaMigration];",
            "SELECT COUNT(*) FROM [ledger].[EncryptionCounter];",
        })
        {
            await Should.NotThrowAsync(() => TestDatabase.ExecuteAsync(connection, read), read);
        }

        // The claim and its sealed commit run under exactly the documented grants table; nothing else is allowed. Column
        // grants on the chain head make a denied column update error 230 rather than 229.
        foreach (string statement in new[]
        {
            "UPDATE [ledger].[Intent] SET [State] = 'Unknown';",
            "DELETE FROM [ledger].[Intent];",
            "DELETE FROM [ledger].[OperationIdentity];",
            "UPDATE [ledger].[OperationIdentity] SET [AdmissionId] = NEWID();",
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (NEWID(), N'x', 'Closed', 0, 'k');",
            "UPDATE [unit].[Activation] SET [PublishedWatermark] = 1;",
            "DELETE FROM [unit].[Activation];",
            "SELECT COUNT(*) FROM [unit].[GateTransition];",
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 99, 'Close', NEWID(), NEWID(), NULL);",
            "DELETE FROM [unit].[GateTransition];",
            "SELECT COUNT(*) FROM [unit].[Publication];",
            "INSERT INTO [unit].[Publication] ([ActivationId], [Watermark]) VALUES (NEWID(), 0);",
            "DELETE FROM [unit].[Publication];",
            "DECLARE @v bigint; EXEC [unit].[BootstrapActivation] @transitionId = NULL, @activationId = NULL, @databaseName = NULL, @keyId = NULL, @gateVersion = @v OUTPUT;",
            "DECLARE @v bigint; EXEC [unit].[CloseActivation] @transitionId = NULL, @activationId = NULL, @recoveryId = NULL, @expectedGateVersion = NULL, @databaseName = NULL, @gateVersion = @v OUTPUT;",
            "UPDATE [unit].[Attempt] SET [CatalogCount] = 0;",
            "DELETE FROM [unit].[Attempt];",
            "UPDATE [unit].[Receipt] SET [ContentHash] = [ContentHash];",
            "DELETE FROM [unit].[Receipt];",
            "UPDATE [unit].[ChainHead] SET [Stream] = [Stream];",
            "DELETE FROM [unit].[ChainHead];",
            "UPDATE [unit].[PendingMembership] SET [AttemptSeq] = [AttemptSeq];",
            "DELETE FROM [unit].[PendingMembership];",
            "UPDATE [unit].[Seal] SET [ContentHash] = [ContentHash];",
            "DELETE FROM [unit].[Seal];",
            "INSERT INTO [control].[SchemaMigration] ([Set], [Version], [Name], [Sha256], [AppliedAtUtc]) VALUES ('x', 1, 'x', 0x00, SYSUTCDATETIME());",
            "DELETE FROM [control].[SchemaMigration];",
            "INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (9, 0);",
            "UPDATE [ledger].[EncryptionCounter] SET [KeyVersion] = [KeyVersion];",
            "DELETE FROM [ledger].[EncryptionCounter];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBeOneOf([PermissionDenied, ColumnPermissionDenied], statement);
        }

        // The gate's columns and tables take no UPDATE from the runtime. Each probe assigns constants and filters on no
        // column, so it reads nothing: a missing SELECT cannot be what refuses it, and the refusal names UPDATE.
        foreach (string update in new[]
        {
            "UPDATE [unit].[Activation] SET [GateVersion] = 1;",
            "UPDATE [unit].[Activation] SET [ApprovalId] = NULL;",
            "UPDATE [unit].[GateTransition] SET [Kind] = 'Close';",
            "UPDATE [unit].[Publication] SET [Watermark] = 0;",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, update), update);
            error.Number.ShouldBe(PermissionDenied, update);
            error.Message.ShouldContain("UPDATE permission", Case.Sensitive, update);
        }

        await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, "CREATE TABLE [ledger].[Extra] ([Id] int NOT NULL);"));
        await Should.ThrowAsync<SqlException>(
            () => TestDatabase.ExecuteAsync(connection, "CREATE TABLE [placement].[Extra] ([Id] int NOT NULL);"));
    }

    [Fact]
    public async Task TheActivationRow_IsASingleton_WithAWellFormedKeyId()
    {
        await using TestDatabase db = await MigratedAsync();
        const string Insert = "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (NEWID(), DB_NAME(), 'Closed', 0, @keyId);";

        await db.ExecuteAsync(Insert, new SqlParameter("@keyId", LedgerFixture.KeyId));

        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(Insert, new SqlParameter("@keyId", LedgerFixture.KeyId)));
        await db.ExecuteAsync("DELETE FROM [unit].[Activation];");
        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(Insert, new SqlParameter("@keyId", "not a key id")));
        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(Insert.Replace("'Closed'", "'Ajar'", StringComparison.Ordinal), new SqlParameter("@keyId", LedgerFixture.KeyId)));
    }

    private static readonly Guid UnitActivation = Guid.Parse("7c1d9e2a-4b3f-4e8a-9c6d-1f2e3a4b5c6d");

    // The locks an enlisted claim needs, derived as the store derives them: the ledger-frame lock, each identity lock and
    // the evidence head locks of the claim's ledger chain and claim-facts chain.
    private static PlacementLockSet ClaimLocks(LedgerIntent intent)
    {
        PlacementFrame frame = PlacementFrame.Ledger(LedgerFixture.Federation, intent.Facts.StableCaller, intent.Facts.InteractionKind, intent.Facts.IdempotencyToken);
        return PlacementLockSet.Create(
        [
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.Ledger, frame),
            .. intent.Facts.Identities.Select(identity => LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.Ledger, frame)),
            LedgerFixture.Keys.ProtectLock(PlacementLockClass.EvidenceHead, PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, frame)),
        ]);
    }

    // Opens units on this database in the given key lineage (the fixture's by default): the activation row the unit of
    // work's fence F requires, then the unit opener.
    private static async Task<SqlPlacementUnits> UnitsAsync(TestDatabase db, string keyId = LedgerFixture.KeyId, string? connectionString = null)
    {
        if (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];") == 0)
        {
            await OpenActivation.InsertAsync(db, UnitActivation, keyId);
        }

        return OpenerFor(connectionString ?? db.ConnectionString, keyId);
    }

    // One opener per connection string and key lineage, so a test's ledger and its units are the same opener: the ledger
    // refuses a unit another opener opened. UnitsAsync's activation, and the database's evidence store.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string ConnectionString, string KeyId), SqlPlacementUnits> Openers = new();

    // The fixture's protector for its own lineage; any other lineage gets a protector of that id (its keyed ids are never
    // compared: a unit of another lineage is refused at its fence).
    private static HmacPlacementKeyProtector KeysFor(string keyId) =>
        keyId == LedgerFixture.KeyId ? LedgerFixture.Keys : new HmacPlacementKeyProtector(new byte[32], keyId);

    private static SqlPlacementUnits OpenerFor(string connectionString, string keyId = LedgerFixture.KeyId) =>
        Openers.GetOrAdd(
            (connectionString, keyId),
            key => new SqlPlacementUnits(
                key.ConnectionString, new SqlConnectionStringBuilder(key.ConnectionString).InitialCatalog, UnitActivation, KeysFor(key.KeyId), TimeSpan.FromSeconds(60), StoreFor(key.ConnectionString)));

    // Claims as production does: one unit under the claim's locks, committed with the Claimed draft when the claim wins
    // and with no evidence when it loses. There is no other way to write a claim.
    private static async Task<bool> ClaimSealedAsync(SqlPlacementUnits units, SqlMutationLedger ledger, LedgerIntent intent)
    {
        // The request's encryptions are taken before its unit runs, with nothing held.
        using EncryptionAllotment allotment = await ledger.Sealing.TakeAsync(SqlMutationLedger.EncryptionsPerClaim, Ct);
        return await units.RunAsync(ClaimLocks(intent), async (unit, token) =>
        {
            bool won = await ledger.TryClaimAsync(intent, unit, allotment, token);
            await unit.CommitAsync(won ? ledger.ClaimedDrafts(intent, unit, DateTimeOffset.UtcNow) : [], token);
            return won;
        }, Ct);
    }

    private static async Task SetOnUnitSessionAsync(ISqlUnitContext unit, string setting, CancellationToken token)
    {
        SqlCommand command = setting switch
        {
            "SET NOCOUNT ON;" => new SqlCommand("SET NOCOUNT ON;", unit.Connection, unit.Transaction),
            _ => throw new ArgumentOutOfRangeException(nameof(setting)),
        };
        await using (command)
        {
            await command.ExecuteNonQueryAsync(token);
        }
    }

    // The identity rows under the intent's L as a unit's own session and transaction see them, uncommitted writes
    // included: all of them, those under the intent's admission ID, and those under its one identity key.
    private static async Task<(int Rows, int OfTheAdmission, int OfTheIdentity)> IdentityRowsInTransactionAsync(
        SqlConnection connection, SqlTransaction transaction, LedgerIntent intent, CancellationToken token)
    {
        await using var count = new SqlCommand(
            """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN [AdmissionId] = @admissionId THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN [IdentityKey] = @identityKey THEN 1 ELSE 0 END), 0)
            FROM [ledger].[OperationIdentity] WHERE [LedgerKey] = @ledgerKey;
            """,
            connection,
            transaction);
        count.Parameters.Add(new SqlParameter("@ledgerKey", System.Data.SqlDbType.Binary, 32) { Value = Convert.FromHexString(intent.Binding.LedgerKey) });
        count.Parameters.Add(new SqlParameter("@admissionId", System.Data.SqlDbType.UniqueIdentifier) { Value = intent.Binding.AdmissionId });
        count.Parameters.Add(new SqlParameter("@identityKey", System.Data.SqlDbType.Binary, 32) { Value = Convert.FromHexString(intent.IdentityKeys.Single()) });
        await using SqlDataReader row = await count.ExecuteReaderAsync(token);
        (await row.ReadAsync(token)).ShouldBeTrue();
        return (row.GetInt32(0), row.GetInt32(1), row.GetInt32(2));
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await ProvisionCountersAsync(db);
        return db;
    }

    // The operator's step for each replay key version the tests seal under: its encryption counter row, at 0.
    private static Task ProvisionCountersAsync(TestDatabase db) =>
        db.ExecuteAsync("INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (1, 0), (2, 0);");

    private static bool Contains(byte[] value, byte[] needle) => value.AsSpan().IndexOf(needle) >= 0;

    // How many placement locks other sessions hold or wait for in this database: any application lock (K, or a unit's
    // other K-class locks), and any key lock on the activation row (F).
    private static Task<int> PlacementLocksHeldAsync(TestDatabase db) =>
        db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            LEFT JOIN sys.partitions p ON l.[resource_type] = 'KEY' AND p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_database_id] = DB_ID() AND l.[request_session_id] <> @@SPID
              AND (l.[resource_type] = 'APPLICATION' OR p.[object_id] = OBJECT_ID(N'[unit].[Activation]'));
            """);

    // Waits until some session in this database is blocked on an application lock (K): the observed state, not elapsed time.
    private static async Task WaitForAppLockWaitAsync(TestDatabase db)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE [resource_type] = 'APPLICATION' AND [request_status] = 'WAIT' AND [resource_database_id] = DB_ID();") == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, "a session should be waiting on an application lock");
            await Task.Delay(50, Ct);
        }
    }

    // Waits until some session in this database is blocked on the activation row's key lock (F): the observed state, not
    // elapsed time.
    private static async Task WaitForActivationRowLockWaitAsync(TestDatabase db)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (await db.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[request_status] IN ('WAIT', 'CONVERT') AND l.[resource_database_id] = DB_ID()
              AND p.[object_id] = OBJECT_ID(N'[unit].[Activation]');
            """) == 0)
        {
            deadline.Elapsed.ShouldBeLessThan(Long, "a session should be waiting on the activation row");
            await Task.Delay(50, Ct);
        }
    }

    private static SqlMutationLedger Ledger(string connectionString, IReplayFactProtector? protector = null, SqlPlacementUnits? units = null) =>
        new SqlMutationLedger(units ?? ReaderUnits(connectionString), LedgerFixture.Federation, LedgerFixture.Keys, Sealing(connectionString, protector), StoreFor(connectionString));

    // The units a ledger reads through: UnitsAsync's activation and key lineage, whose activation row a read's fence F
    // requires, on the given connection string, with the given lock timeout (60 seconds by default).
    private static SqlPlacementUnits ReaderUnits(string connectionString, TimeSpan? lockTimeout = null) =>
        lockTimeout is null
            ? OpenerFor(connectionString)
            : new(connectionString, new SqlConnectionStringBuilder(connectionString).InitialCatalog, UnitActivation, LedgerFixture.Keys, lockTimeout.Value, StoreFor(connectionString));

    // One evidence store per test database, shared by its units (which write the claim's evidence) and its ledger (whose
    // read opens the claim facts from it).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DurableEvidenceStore> Stores = new(StringComparer.Ordinal);

    private static DurableEvidenceStore StoreFor(string connectionString) =>
        Stores.GetOrAdd(new SqlConnectionStringBuilder(connectionString).InitialCatalog, _ => new DurableEvidenceStore());

    // Counted sealing over the database's own encryption counter (rows provisioned by MigratedAsync).
    private static ReplayFactSealing Sealing(string connectionString, IReplayFactProtector? protector = null) =>
        new(protector ?? Facts, new SqlEncryptionCounter(connectionString));

    private static async Task<string[]> ReceiptKeysInOrderAsync(TestDatabase db)
    {
        var keys = new List<string>();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var read = new SqlCommand("SELECT [RecordKey] FROM [unit].[Receipt] ORDER BY [Ordinal];", connection);
        await using SqlDataReader rows = await read.ExecuteReaderAsync(Ct);
        while (await rows.ReadAsync(Ct))
        {
            keys.Add(Convert.ToHexStringLower((byte[])rows.GetValue(0)));
        }

        return [.. keys];
    }

    private static EvidenceRecord WithPayload(EvidenceRecord record, ProtectedPayload payload) =>
        new(new EvidenceDraft(record.Stream, record.RecordKey, record.Transition, record.Target, record.ActivationId, record.Sequence, record.Utc, record.Facts, payload),
            record.AttemptId, record.PrevHash);

    private static EvidenceRecord WithFact(EvidenceRecord record, string name, string value) =>
        new(new EvidenceDraft(record.Stream, record.RecordKey, record.Transition, record.Target, record.ActivationId, record.Sequence, record.Utc,
                new Dictionary<string, string>(record.Facts, StringComparer.Ordinal) { [name] = value }, record.Payload),
            record.AttemptId, record.PrevHash);

    private static EvidenceRecord WithTarget(EvidenceRecord record, Target target) =>
        new(new EvidenceDraft(record.Stream, record.RecordKey, record.Transition, target, record.ActivationId, record.Sequence, record.Utc, record.Facts, record.Payload),
            record.AttemptId, record.PrevHash);

    // An evidence store whose reads return what a transform makes of each stored record: other bytes behind the same receipt.
    private sealed class ReplacingEvidence(DurableEvidenceStore inner, Func<EvidenceRecord, EvidenceRecord> transform) : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => inner.AppendAsync(record, cancellationToken);

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => inner.AppendManifestAsync(manifest, cancellationToken);

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.GetManifestAsync(attemptId, cancellationToken);

        public async Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) =>
            transform(await inner.ReadRecordAsync(receipt, cancellationToken));

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => inner.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.VerifySealAsync(attemptId, cancellationToken);
    }

    // An evidence store where every ClaimFacts record was already written five minutes earlier by the same attempt (its
    // response lost), so the unit's append adopts that write (412) and gets its receipt, with the earlier time.
    private sealed class EarlierClaimFactsWrite(DurableEvidenceStore inner) : IEvidenceWriter
    {
        private static int _adopted;

        public static int Adopted => Volatile.Read(ref _adopted);

        public async Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default)
        {
            if (record.Transition != EvidenceTransitions.ClaimFacts)
            {
                return await inner.AppendAsync(record, cancellationToken);
            }

            EvidenceRecord earlier = new(
                new EvidenceDraft(record.Stream, record.RecordKey, record.Transition, record.Target, record.ActivationId, record.Sequence, record.Utc.AddMinutes(-5), record.Facts, record.Payload),
                record.AttemptId, record.PrevHash);
            EvidenceReceipt first = await inner.AppendAsync(earlier, cancellationToken);
            EvidenceReceipt adopted = await inner.AppendAsync(record, cancellationToken);
            if (adopted == first)
            {
                Interlocked.Increment(ref _adopted);
            }

            return adopted;
        }

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => inner.AppendManifestAsync(manifest, cancellationToken);

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.GetManifestAsync(attemptId, cancellationToken);

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) => inner.ReadRecordAsync(receipt, cancellationToken);

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => inner.AppendSealAsync(seal, cancellationToken);

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => inner.VerifySealAsync(attemptId, cancellationToken);
    }

    private static QualifiedIdentity AnotherIdentity { get; } =
        new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("another-identity"));

    private static LedgerIntent IntentWithNewAdmission(LedgerFixture fixture, QualifiedIdentity[]? identities = null)
    {
        Guid admission = Guid.NewGuid();
        QualifiedIdentity[] frozen = identities ?? fixture.Identities;

        // The fixture's kind is "update", a standalone update that binds one identity. A standalone create is now claimable
        // too, but it also binds one identity. A claim of more is a transaction's, which no claim admits until #170.
        return LedgerIntent.Create(
            LedgerFixture.Federation,
            new AdmissionBinding(fixture.LedgerKey, admission, fixture.Fingerprint, fixture.Target, DispatchInteraction.Update, frozen),
            fixture.Facts(admissionId: admission, identities: frozen),
            fixture.ClaimFactsFor(admission, frozen),
            LedgerFixture.Keys);
    }

    // A valid intent, but built under another federation or identity key than the store's.
    private static LedgerIntent ForeignIntent(string federation, IPlacementKeyProtector keys)
    {
        var fixture = new LedgerFixture();
        string token = keys.ProtectIdempotencyKey(Encoding.UTF8.GetBytes(fixture.RawIdempotencyKey));
        string ledgerKey = keys.ProtectLedgerLookup(PlacementFrame.Ledger(federation, fixture.StableCaller, LedgerFixture.InteractionKind, token));
        string fingerprint = keys.ProtectFingerprint(Encoding.UTF8.GetBytes(fixture.Body));
        var facts = new LedgerReplayFacts(
            fixture.StableCaller, LedgerFixture.InteractionKind, token, fingerprint, LedgerFixture.CallerScopeHash, LedgerFixture.GrantDigest, fixture.AdmissionId, fixture.Identities);
        return LedgerIntent.Create(
            federation, new AdmissionBinding(ledgerKey, fixture.AdmissionId, fingerprint, fixture.Target, DispatchInteraction.Update, fixture.Identities), facts, fixture.ClaimFactsFor(), keys);
    }

    /// <summary>The fixture's protector, except that deriving a chain's record key fails.</summary>
    private sealed class FailingRecordKeys : IPlacementKeyProtector
    {
        public string KeyId => LedgerFixture.Keys.KeyId;

        public PlacementLockKey ProtectLock(PlacementLockClass lockClass, PlacementFrame frame) => LedgerFixture.Keys.ProtectLock(lockClass, frame);

        public string ProtectRecordKey(PlacementFrame chainFrame) => throw new InvalidOperationException("record key derivation failed");

        public string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest) => LedgerFixture.Keys.ProtectFingerprint(canonicalRequest);

        public string ProtectLedgerLookup(PlacementFrame ledgerFrame) => LedgerFixture.Keys.ProtectLedgerLookup(ledgerFrame);

        public string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey) => LedgerFixture.Keys.ProtectIdempotencyKey(idempotencyKey);
    }

    private static Task<string> RowsAsync(TestDatabase db) =>
        db.ScalarAsync<string>(
            """
            SELECT CONCAT(
                (SELECT STRING_AGG(CONVERT(varchar(max), CAST([LedgerKey] AS varbinary(32)), 2) + ':' + CONVERT(varchar(36), [AdmissionId]) + ':' + CONVERT(varchar(max), [Facts], 2), ',') FROM [ledger].[Intent]),
                '|',
                (SELECT STRING_AGG(CONVERT(varchar(64), [IdentityKey], 2), ',') FROM [ledger].[OperationIdentity]));
            """);

    // Every value of every column of every table in the unit and ledger schemas, as bytes: text both as UTF-8 and as
    // UTF-16, binary as is.
    private static async Task<IReadOnlyList<byte[]>> AllValuesAsync(TestDatabase db)
    {
        IReadOnlyList<string> tables = await db.ColumnAsync(
            "SELECT QUOTENAME(s.name) + '.' + QUOTENAME(t.name) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name IN ('unit', 'ledger');");
        var values = new List<byte[]>();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach (string table in tables)
        {
#pragma warning disable CA2100 // Table names come from sys.tables, quoted.
            await using var command = new SqlCommand($"SELECT * FROM {table};", connection);
#pragma warning restore CA2100
            await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    switch (reader.GetValue(i))
                    {
                        case byte[] bytes:
                            values.Add(bytes);
                            break;
                        case string text:
                            values.Add(Encoding.UTF8.GetBytes(text));
                            values.Add(Encoding.Unicode.GetBytes(text));
                            break;
                    }
                }
            }
        }

        return values;
    }
}
