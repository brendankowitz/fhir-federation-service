using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The recovery identity's re-key, re-pin and seal-key-floor procedures (<c>unit/0008_rekey_activation</c>,
/// <c>unit/0009_repin_activation</c> and <c>unit/0010_raise_seal_key_floor</c>, vNext A3.4a-3, Addendum 17) against a real
/// SQL Server. Each takes exclusive F first, refuses forced delayed durability, names its destination database, resolves a
/// lost reply only by an exact match on kind, recovery, activation and evidence digest, compares the expected
/// <c>GateVersion</c>, raises it by one, clears the approval and records one transition. Re-key moves a restored copy to a
/// fresh activation under a fresh name and leaves it <c>Closed</c>; re-pin and the floor raise act only for the active
/// recovery and never lower a value. None can open the gate.
/// </summary>
/// <remarks>
/// A restored copy is simulated as the container's <c>sa</c>: the activation row is renamed to the source database's
/// name, so this database holds a row that names another. This proves SQL Server behaviour on one container, not Azure
/// SQL; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class RekeyRepinFloorTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;

    private const int RekeyOutsideTransaction = 51042;
    private const int RekeyDurabilityForced = 51043;
    private const int RekeyArgumentsRefused = 51044;
    private const int RekeyNotThisDatabase = 51045;
    private const int RekeyNameNotFresh = 51046;
    private const int RekeyNoActivation = 51047;
    private const int RekeyNotTheAuthorizedPair = 51048;
    private const int RekeyTransitionMismatch = 51049;
    private const int RekeyVersionMismatch = 51050;
    private const int RekeyActivationUsed = 51051;
    private const int RekeyRecoveryRecorded = 51053;

    private const int RepinOutsideTransaction = 51060;
    private const int RepinDurabilityForced = 51061;
    private const int RepinArgumentsRefused = 51062;
    private const int RepinNotThisDatabase = 51063;
    private const int RepinNotTheRowsDatabase = 51064;
    private const int RepinTransitionMismatch = 51065;
    private const int RepinNoActivation = 51066;
    private const int RepinWrongActivation = 51067;
    private const int RepinVersionMismatch = 51068;
    private const int RepinNotTheActiveRecovery = 51069;
    private const int RepinLowered = 51070;
    private const int RepinUnchanged = 51071;

    private const int FloorOutsideTransaction = 51080;
    private const int FloorDurabilityForced = 51081;
    private const int FloorArgumentsRefused = 51082;
    private const int FloorNotThisDatabase = 51083;
    private const int FloorNotTheRowsDatabase = 51084;
    private const int FloorTransitionMismatch = 51085;
    private const int FloorNoActivation = 51086;
    private const int FloorWrongActivation = 51087;
    private const int FloorVersionMismatch = 51088;
    private const int FloorNotTheActiveRecovery = 51089;
    private const int FloorNotARaise = 51090;

    private const string SourceName = "placement_source";
    private const string Password = "Recovery-Pa55word-For-Tests";

    private static readonly Guid Source = Guid.Parse("5e0a1b2c-3d4e-4f50-8a1b-2c3d4e5f6071");
    private static readonly Guid Fresh = Guid.Parse("f7e6d5c4-b3a2-4918-8776-655443322110");
    private static readonly Guid RecoveryA = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid RecoveryB = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");
    private static readonly byte[] Authorization = [.. Enumerable.Repeat((byte)0x5a, 32)];
    private static readonly byte[] RegistryOne = [.. Enumerable.Repeat((byte)0x33, 32)];
    private static readonly byte[] RegistryTwo = [.. Enumerable.Repeat((byte)0x44, 32)];

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    /// <summary>The procedure a shared theory exercises.</summary>
    public enum Procedure
    {
        /// <summary><c>[unit].[RekeyActivation]</c>.</summary>
        Rekey,

        /// <summary><c>[unit].[RepinActivation]</c>.</summary>
        Repin,

        /// <summary><c>[unit].[RaiseSealKeyFloor]</c>.</summary>
        Floor,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AuthorizationHex => Convert.ToHexString(Authorization);

    // ---- Re-key ------------------------------------------------------------------------------------------------------

    // Rule 1: re-key accepts an Open restored copy and leaves it Closed in the same statement, the approval cleared, the
    // new activation in place with its predecessor, this database's name and the incarnation observed here; KeyId, the
    // watermark, the pins and the floor are kept (Q1, Q3). A fresh recovery becomes active at phase 1.
    [Fact]
    public async Task Rekey_OfAnOpenRestoredCopy_ClosesIt_UnderAFreshRecovery_AndRecordsTheNewActivation()
    {
        await using TestDatabase db = await MigratedAsync();
        await OpenActivation.InsertAsync(db, Source, LedgerFixture.KeyId);
        await RenameRowAsync(db, SourceName);
        Guid transition = Guid.NewGuid();

        (await RekeyAsync(db, RekeyArgs(db, transition, expected: 0))).ShouldBe(1);

        (await RowAsync(db)).ShouldBe(
            $"{Fresh}|{db.Name}|Closed|1|0|{LedgerFixture.KeyId}|{Hex(0x11)}|1|1|1|{RecoveryA}|1|NULL|NULL|{Source}|platform");
        (await TransitionsAsync(db)).ShouldBe([$"{transition}|1|Rekey|{Fresh}|{RecoveryA}|{AuthorizationHex}"]);
        (await db.ScalarAsync<Guid>("SELECT [PredecessorActivationId] FROM [unit].[GateTransition];")).ShouldBe(Source);
    }

    // A Closed copy whose active recovery re-keys it continues under that recovery; the history is kept.
    [Fact]
    public async Task Rekey_OfAClosedCopy_ByItsActiveRecovery_ContinuesIt()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        Guid transition = Guid.NewGuid();

        (await RekeyAsync(db, RekeyArgs(db, transition, expected: 2))).ShouldBe(3);

        (await RowAsync(db)).ShouldBe(
            $"{Fresh}|{db.Name}|Closed|3|0|{LedgerFixture.KeyId}|NULL|NULL|NULL|NULL|{RecoveryA}|1|NULL|NULL|{Source}|platform");
        IReadOnlyList<string> history = await TransitionsAsync(db);
        history.Count.ShouldBe(3);
        history[2].ShouldBe($"{transition}|3|Rekey|{Fresh}|{RecoveryA}|{AuthorizationHex}");
    }

    // Q2 (b): re-key may replace a different active recovery, but only with a fresh, unrecorded recovery id.
    [Fact]
    public async Task Rekey_UnderAFreshRecovery_SupersedesTheActiveOne_AndKeepsTheHistory()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        IReadOnlyList<string> before = await TransitionsAsync(db);

        (await RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { RecoveryId = RecoveryB })).ShouldBe(3);

        (await db.ScalarAsync<Guid>("SELECT [ActiveRecoveryId] FROM [unit].[Activation];")).ShouldBe(RecoveryB);
        (await TransitionsAsync(db)).Take(2).ShouldBe(before);
    }

    // A recorded recovery that is not the active one is stale or superseded: refused whether another recovery is active
    // or none is.
    [Fact]
    public async Task Rekey_WithARecordedRecoveryThatIsNotActive_IsRefused_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db);
        await CloseAsync(db, RecoveryB, expected: 1);
        await CloseAsync(db, RecoveryA, expected: 2);
        await RenameRowAsync(db, SourceName);
        string before = await RowAsync(db);

        await RefusedAsync(RekeyRecoveryRecorded, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 3) with { RecoveryId = RecoveryB }));

        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [ActiveRecoveryId] = NULL, [RecoveryPhase] = NULL;");
        await RefusedAsync(RekeyRecoveryRecorded, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 3)));

        (await TransitionsAsync(db)).Count.ShouldBe(3);
        (await RowAsync(db)).ShouldBe(before.Replace($"|{RecoveryA}|1|", "|NULL|NULL|", StringComparison.Ordinal));
    }

    // Upgraded rows: a pre-gate Closed row at GateVersion 0 and a migrated Open row at 1, both with no incarnation, pins,
    // floor, approval or predecessor. Re-key observes the incarnation and keeps every other NULL.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rekey_OfAnUpgradedPreGateRow_Succeeds_AndObservesTheIncarnation(bool wasOpen)
    {
        (TestDatabase db, long version, IReadOnlyList<string> upgraded) = await UpgradedAsync(wasOpen);
        await using (db)
        {
            await RenameRowAsync(db, SourceName);
            Guid transition = Guid.NewGuid();

            (await RekeyAsync(db, RekeyArgs(db, transition, expected: version))).ShouldBe(version + 1);

            (await RowAsync(db)).ShouldBe(
                $"{Fresh}|{db.Name}|Closed|{version + 1}|7|{LedgerFixture.KeyId}|NULL|NULL|NULL|NULL|{RecoveryA}|1|NULL|NULL|{Source}|platform");
            (await TransitionsAsync(db)).ShouldBe([.. upgraded, $"{transition}|{version + 1}|Rekey|{Fresh}|{RecoveryA}|{AuthorizationHex}"]);
        }
    }

    [Theory]
    [InlineData("padded")]
    [InlineData("upper case")]
    [InlineData("emoji")]
    public async Task Rekey_ForADestinationThatIsNotThisDatabase_IsRefused(string destination)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string before = await RowAsync(db);

        await RefusedAsync(RekeyNotThisDatabase, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { DatabaseName = Altered(db.Name, destination) }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // Q4: freshness refuses a destination equal to the source under Latin1_General_100_CI_AI, including case-only,
    // accent-only and padding-only differences; the row names that old name, so only freshness can refuse.
    [Theory]
    [InlineData("exact")]
    [InlineData("upper case")]
    [InlineData("accent")]
    [InlineData("padded")]
    public async Task Rekey_ToANameThatIsNotFresh_IsRefused(string old)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string oldName = Altered(db.Name, old);
        await RenameRowAsync(db, oldName);
        string before = await RowAsync(db);

        await RefusedAsync(RekeyNameNotFresh, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { ExpectedOldDatabaseName = oldName }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // Every allowed old name: one character, 128 characters, letters outside ASCII, and a name a single letter away.
    [Theory]
    [InlineData("s")]
    [InlineData("128")]
    [InlineData("källa_ā_źródło")]
    [InlineData("near")]
    public async Task Rekey_FromAnyFreshOldName_Succeeds(string old)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string oldName = old switch
        {
            "128" => new string('s', 128),
            "near" => "u" + db.Name[1..],
            _ => old,
        };
        await RenameRowAsync(db, oldName);

        (await RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { ExpectedOldDatabaseName = oldName })).ShouldBe(3);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [DatabaseName] = DB_NAME() COLLATE Latin1_General_100_BIN2;")).ShouldBe(1);
    }

    // The destination may be any database name: 128 characters, and a supplementary-character collation's database.
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 128)]
    [InlineData("Latin1_General_100_CI_AS_SC", 0)]
    public async Task Rekey_IntoAnyDestinationDatabase_Succeeds(string collation, int nameLength)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(collation: collation, nameLength: nameLength);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await ReadyAsync(Procedure.Rekey, db);

        (await RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2))).ShouldBe(3);
        (await db.ScalarAsync<int>("SELECT DATALENGTH([DatabaseName]) FROM [unit].[Activation];")).ShouldBe(System.Text.Encoding.Unicode.GetByteCount(db.Name));
    }

    // Rule 2: the authorized pair is the stored activation with its old name, exactly. Any half of it wrong is refused.
    [Theory]
    [InlineData("longer old name")]
    [InlineData("case-only old name")]
    [InlineData("another predecessor")]
    public async Task Rekey_WithAMismatchedSourcePair_IsRefused(string mismatch)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string before = await RowAsync(db);
        RekeyArguments call = RekeyArgs(db, Guid.NewGuid(), expected: 2);
        call = mismatch switch
        {
            "longer old name" => call with { ExpectedOldDatabaseName = SourceName + "_x" },
            "case-only old name" => call with { ExpectedOldDatabaseName = SourceName.ToUpperInvariant() },
            _ => call with { PredecessorActivationId = Guid.NewGuid() },
        };

        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // Two copies restored from different sources: each accepts only its own source pair.
    [Fact]
    public async Task Rekey_CannotMixUpTwoCopiesFromDifferentSources()
    {
        await using TestDatabase one = await MigratedAsync();
        await using TestDatabase two = await MigratedAsync();
        Guid other = Guid.NewGuid();
        await OpenActivation.InsertAsync(one, Source, LedgerFixture.KeyId);
        await RenameRowAsync(one, "source_one");
        await OpenActivation.InsertAsync(two, other, LedgerFixture.KeyId);
        await RenameRowAsync(two, "source_two");
        RekeyArguments intoOne = RekeyArgs(one, Guid.NewGuid(), expected: 0) with { ExpectedOldDatabaseName = "source_one" };

        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(one, intoOne with { PredecessorActivationId = other, ExpectedOldDatabaseName = "source_two" }));
        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(one, intoOne with { ExpectedOldDatabaseName = "source_two" }));
        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(one, intoOne with { PredecessorActivationId = other }));
        (await TransitionsAsync(one)).ShouldBeEmpty();

        (await RekeyAsync(one, intoOne)).ShouldBe(1);
    }

    // A lost reply: the retry returns the recorded version after later transitions moved the version. The row then names
    // this database (state (b)), so the old name is no longer compared: a retry with another old name still succeeds,
    // because only the authorization digest binds it (unit/0008's header).
    [Fact]
    public async Task ARekeyRetry_ReturnsTheOriginalOutcome_AfterTheVersionMoved_WhateverOldNameItCarries()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        Guid transition = Guid.NewGuid();
        await RekeyAsync(db, RekeyArgs(db, transition, expected: 2));
        await FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 3) with { ActivationId = Fresh });
        string before = await RowAsync(db);

        (await RekeyAsync(db, RekeyArgs(db, transition, expected: 2))).ShouldBe(3);
        (await RekeyAsync(db, RekeyArgs(db, transition, expected: 9) with { ExpectedOldDatabaseName = "another_source" })).ShouldBe(3);

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(4);
    }

    // Addendum 17: a retry with a changed authorization, recovery or activation, or under a transition id recorded for
    // another kind, is refused; so is a second re-key under a new transition id once the row is this re-key's result.
    [Fact]
    public async Task ARekeyRetry_ThatDoesNotMatchExactly_IsRefused_AndSoIsASecondRekey()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        Guid transition = Guid.NewGuid();
        await RekeyAsync(db, RekeyArgs(db, transition, expected: 2));
        Guid floor = Guid.NewGuid();
        await FloorAsync(db, FloorArgs(db, floor, expected: 3) with { ActivationId = Fresh });
        string before = await RowAsync(db);
        RekeyArguments retry = RekeyArgs(db, transition, expected: 2);

        await RefusedAsync(RekeyTransitionMismatch, () => RekeyAsync(db, retry with { AuthorizationDigest = [.. Enumerable.Repeat((byte)0x5b, 32)] }));
        await RefusedAsync(RekeyTransitionMismatch, () => RekeyAsync(db, retry with { RecoveryId = RecoveryB }));
        await RefusedAsync(RekeyTransitionMismatch, () => RekeyAsync(db, retry with { TransitionId = floor }));
        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(db, retry with { ActivationId = Guid.NewGuid() }));
        await RefusedAsync(RekeyNotTheAuthorizedPair, () => RekeyAsync(db, retry with { TransitionId = Guid.NewGuid(), ExpectedGateVersion = 4 }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(4);
    }

    // The lineage is kept in the history (unit/0007_gate_transition_predecessor): each Rekey records its predecessor, so an
    // activation id never comes back, even the first one of an upgraded pre-gate row that was already Closed, which no
    // transition records as an ActivationId (an Open one's MigrationClose records it). A -> B -> C -> A is refused on an upgraded row at GateVersion 0, a migrated row at 1, and a
    // bootstrapped row, with the row and the history unchanged.
    [Theory]
    [InlineData("upgraded at version 0")]
    [InlineData("migrated at version 1")]
    [InlineData("bootstrapped")]
    public async Task Rekey_BackToAnEarlierActivationInTheLineage_IsRefused(string start)
    {
        TestDatabase db;
        long version;
        if (start == "bootstrapped")
        {
            db = await sql.PreparedDatabaseAsync(async prepared =>
            {
                await PlacementSchema.MigrateAsync(prepared.ConnectionString, cancellationToken: Ct);
                await BootstrapAsync(prepared);
            });
            version = 1;
        }
        else
        {
            (db, version, _) = await UpgradedAsync(wasOpen: start == "migrated at version 1");
        }

        await using (db)
        {
            Guid b = Guid.NewGuid();
            Guid c = Guid.NewGuid();
            await RenameRowAsync(db, "source_one");
            (await RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: version) with { ActivationId = b, ExpectedOldDatabaseName = "source_one" })).ShouldBe(version + 1);
            await RenameRowAsync(db, "source_two");
            (await RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: version + 1) with { PredecessorActivationId = b, ActivationId = c, ExpectedOldDatabaseName = "source_two" })).ShouldBe(version + 2);
            await RenameRowAsync(db, "source_three");
            string before = await RowAsync(db);
            IReadOnlyList<string> history = await TransitionsAsync(db);

            await RefusedAsync(
                RekeyActivationUsed,
                () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: version + 2) with { PredecessorActivationId = c, ActivationId = Source, ExpectedOldDatabaseName = "source_three" }));
            await RefusedAsync(
                RekeyActivationUsed,
                () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: version + 2) with { PredecessorActivationId = c, ActivationId = b, ExpectedOldDatabaseName = "source_three" }));

            (await RowAsync(db)).ShouldBe(before);
            (await TransitionsAsync(db)).ShouldBe(history);
            (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(36), [PredecessorActivationId])) FROM [unit].[GateTransition] WHERE [Kind] = 'Rekey' ORDER BY [GateVersion];"))
                .ShouldBe([Source.ToString(), b.ToString()]);
        }
    }

    // A retry is bound by the recorded transition's predecessor: a row edited so that state (b) names another predecessor
    // lets that retry past the pair check, and the transition refuses it.
    [Fact]
    public async Task ARekeyRetry_WhosePredecessorIsNotTheRecordedOne_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        Guid transition = Guid.NewGuid();
        await RekeyAsync(db, RekeyArgs(db, transition, expected: 2));
        Guid other = Guid.NewGuid();
        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [PredecessorActivationId] = @other;", new SqlParameter("@other", other));
        string before = await RowAsync(db);

        await RefusedAsync(RekeyTransitionMismatch, () => RekeyAsync(db, RekeyArgs(db, transition, expected: 2) with { PredecessorActivationId = other }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    // An activation id is never reused: not the row's recorded predecessor, and not one any transition records.
    [Fact]
    public async Task Rekey_ToAnActivationIdUsedBefore_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        Guid older = Guid.NewGuid();
        Guid recorded = Guid.NewGuid();
        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [PredecessorActivationId] = @older;", new SqlParameter("@older", older));
        await db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 50, 'Close', @r, @a, NULL);",
            new SqlParameter("@r", RecoveryB),
            new SqlParameter("@a", recorded));
        string before = await RowAsync(db);

        await RefusedAsync(RekeyActivationUsed, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { ActivationId = older }));
        await RefusedAsync(RekeyActivationUsed, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 2) with { ActivationId = recorded }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Rekey_WithNoRow_WithAStaleVersion_OrOutsideATransaction_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await RefusedAsync(RekeyNoActivation, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 0)));
        await ReadyAsync(Procedure.Rekey, db);
        string before = await RowAsync(db);

        await RefusedAsync(RekeyVersionMismatch, () => RekeyAsync(db, RekeyArgs(db, Guid.NewGuid(), expected: 1)));
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await RefusedAsync(RekeyOutsideTransaction, () => ActivationProcedures.RekeyAsync(connection, null, RekeyArgs(db, Guid.NewGuid(), expected: 2)));
        }

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // Every parameter sent as a typed NULL.
    [Theory]
    [InlineData("transitionId")]
    [InlineData("recoveryId")]
    [InlineData("predecessorActivationId")]
    [InlineData("activationId")]
    [InlineData("expectedGateVersion")]
    [InlineData("expectedOldDatabaseName")]
    [InlineData("databaseName")]
    [InlineData("authorizationDigest")]
    public async Task Rekey_WithANullArgument_IsRefused_AndChangesNothing(string parameter)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string before = await RowAsync(db);
        RekeyArguments call = RekeyArgs(db, Guid.NewGuid(), expected: 2);
        call = parameter switch
        {
            "transitionId" => call with { TransitionId = null },
            "recoveryId" => call with { RecoveryId = null },
            "predecessorActivationId" => call with { PredecessorActivationId = null },
            "activationId" => call with { ActivationId = null },
            "expectedGateVersion" => call with { ExpectedGateVersion = null },
            "expectedOldDatabaseName" => call with { ExpectedOldDatabaseName = null },
            "databaseName" => call with { DatabaseName = null },
            _ => call with { AuthorizationDigest = null },
        };

        await RefusedAsync(RekeyArgumentsRefused, () => RekeyAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("zero transition")]
    [InlineData("zero recovery")]
    [InlineData("zero predecessor")]
    [InlineData("zero activation")]
    [InlineData("zero authorization")]
    [InlineData("authorization of 0 bytes")]
    [InlineData("authorization of 31 bytes")]
    [InlineData("authorization of 33 bytes")]
    [InlineData("activation equals predecessor")]
    [InlineData("negative version")]
    [InlineData("empty old name")]
    [InlineData("old name of 129 characters")]
    [InlineData("empty name")]
    public async Task Rekey_WithAnInvalidArgument_IsRefused_AndChangesNothing(string invalid)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        string before = await RowAsync(db);
        RekeyArguments call = RekeyArgs(db, Guid.NewGuid(), expected: 2);
        call = invalid switch
        {
            "zero transition" => call with { TransitionId = Guid.Empty },
            "zero recovery" => call with { RecoveryId = Guid.Empty },
            "zero predecessor" => call with { PredecessorActivationId = Guid.Empty },
            "zero activation" => call with { ActivationId = Guid.Empty },
            "zero authorization" => call with { AuthorizationDigest = new byte[32] },
            "authorization of 0 bytes" => call with { AuthorizationDigest = [] },
            "authorization of 31 bytes" => call with { AuthorizationDigest = new byte[31] },
            "authorization of 33 bytes" => call with { AuthorizationDigest = [.. Authorization, 0x5a] },
            "activation equals predecessor" => call with { ActivationId = Source },
            "negative version" => call with { ExpectedGateVersion = -1 },
            "empty old name" => call with { ExpectedOldDatabaseName = string.Empty },
            "old name of 129 characters" => call with { ExpectedOldDatabaseName = new string('s', 129) },
            _ => call with { DatabaseName = string.Empty },
        };

        await RefusedAsync(RekeyArgumentsRefused, () => RekeyAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // ---- Re-pin ------------------------------------------------------------------------------------------------------

    // The first pin over NULLs sets the three pins and nothing else, and records the digest the header documents,
    // computed here independently in C#.
    [Fact]
    public async Task Repin_OverNullPins_SetsThem_AndRecordsTheDocumentedDigest()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        Guid transition = Guid.NewGuid();
        RepinArguments call = RepinArgs(db, transition, expected: 2) with { PolicyVersion = 0x01020304, TopologyGeneration = 0x0102030405060708 };

        (await RepinAsync(db, call)).ShouldBe(3);

        (await RowAsync(db)).ShouldBe(
            $"{Source}|{db.Name}|Closed|3|0|{LedgerFixture.KeyId}|{Hex(0x33)}|{0x01020304}|{0x0102030405060708}|NULL|{RecoveryA}|1|NULL|NULL|NULL|platform");
        (await TransitionsAsync(db))[2].ShouldBe($"{transition}|3|Repin|{Source}|{RecoveryA}|{Convert.ToHexString(call.Digest())}");
    }

    // Each pin changes on its own; the policy and generation only rise (Q7 bounds, int and bigint maxima accepted); the
    // registry digest has no order. A lowered pin and the identical triple are refused for a new transition (Q8).
    [Fact]
    public async Task Repin_ChangesEachPin_NeverLowersOne_AndRefusesTheIdenticalTriple()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        RepinArguments pin = RepinArgs(db, Guid.NewGuid(), expected: 2) with { PolicyVersion = 2, TopologyGeneration = 2 };

        (await RepinAsync(db, pin)).ShouldBe(3);
        (await RepinAsync(db, pin with { TransitionId = Guid.NewGuid(), ExpectedGateVersion = 3, RegistryVersion = RegistryTwo })).ShouldBe(4);
        (await RepinAsync(db, pin with { TransitionId = Guid.NewGuid(), ExpectedGateVersion = 4, RegistryVersion = RegistryTwo, PolicyVersion = 3 })).ShouldBe(5);
        (await RepinAsync(db, pin with { TransitionId = Guid.NewGuid(), ExpectedGateVersion = 5, RegistryVersion = RegistryTwo, PolicyVersion = 3, TopologyGeneration = 3 })).ShouldBe(6);
        string before = await RowAsync(db);

        RepinArguments next = pin with { TransitionId = Guid.NewGuid(), ExpectedGateVersion = 6, RegistryVersion = RegistryTwo, PolicyVersion = 3, TopologyGeneration = 3 };
        await RefusedAsync(RepinLowered, () => RepinAsync(db, next with { PolicyVersion = 2 }));
        await RefusedAsync(RepinLowered, () => RepinAsync(db, next with { TopologyGeneration = 2 }));
        await RefusedAsync(RepinUnchanged, () => RepinAsync(db, next));
        (await RowAsync(db)).ShouldBe(before);

        (await RepinAsync(db, next with { PolicyVersion = int.MaxValue, TopologyGeneration = long.MaxValue })).ShouldBe(7);
    }

    // A lost reply is resolved by the recorded digest, after later transitions and even when the current pins equal the
    // retry's (Q8 refuses no-ops for new transitions only); a changed pin under the same transition id is refused.
    [Fact]
    public async Task ARepinRetry_IsResolvedByItsDigest_ButNotWithAChangedPinOrRecovery()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        RepinArguments first = RepinArgs(db, Guid.NewGuid(), expected: 2);
        RepinArguments second = RepinArgs(db, Guid.NewGuid(), expected: 3) with { RegistryVersion = RegistryTwo, PolicyVersion = 2, TopologyGeneration = 2 };
        await RepinAsync(db, first);
        await RepinAsync(db, second);
        string before = await RowAsync(db);

        (await RepinAsync(db, first with { ExpectedGateVersion = 9 })).ShouldBe(3);
        (await RepinAsync(db, second)).ShouldBe(4);

        await RefusedAsync(RepinTransitionMismatch, () => RepinAsync(db, first with { RegistryVersion = RegistryTwo }));
        await RefusedAsync(RepinTransitionMismatch, () => RepinAsync(db, first with { PolicyVersion = 2 }));
        await RefusedAsync(RepinTransitionMismatch, () => RepinAsync(db, first with { TopologyGeneration = 2 }));
        await RefusedAsync(RepinTransitionMismatch, () => RepinAsync(db, first with { RecoveryId = RecoveryB }));
        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(4);
    }

    [Theory]
    [InlineData("zero transition")]
    [InlineData("zero activation")]
    [InlineData("zero recovery")]
    [InlineData("registry of 0 bytes")]
    [InlineData("registry of 31 bytes")]
    [InlineData("registry of 33 bytes")]
    [InlineData("zero registry")]
    [InlineData("policy 0")]
    [InlineData("policy -1")]
    [InlineData("generation 0")]
    [InlineData("generation -1")]
    [InlineData("negative version")]
    public async Task Repin_WithAnInvalidArgument_IsRefused_AndChangesNothing(string invalid)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        string before = await RowAsync(db);
        RepinArguments call = RepinArgs(db, Guid.NewGuid(), expected: 2);
        call = invalid switch
        {
            "zero transition" => call with { TransitionId = Guid.Empty },
            "zero activation" => call with { ActivationId = Guid.Empty },
            "zero recovery" => call with { RecoveryId = Guid.Empty },
            "registry of 0 bytes" => call with { RegistryVersion = [] },
            "registry of 31 bytes" => call with { RegistryVersion = RegistryOne[..31] },
            "registry of 33 bytes" => call with { RegistryVersion = [.. RegistryOne, 0x33] },
            "zero registry" => call with { RegistryVersion = new byte[32] },
            "policy 0" => call with { PolicyVersion = 0 },
            "policy -1" => call with { PolicyVersion = -1 },
            "generation 0" => call with { TopologyGeneration = 0 },
            "generation -1" => call with { TopologyGeneration = -1 },
            _ => call with { ExpectedGateVersion = -1 },
        };

        await RefusedAsync(RepinArgumentsRefused, () => RepinAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("transitionId")]
    [InlineData("activationId")]
    [InlineData("recoveryId")]
    [InlineData("expectedGateVersion")]
    [InlineData("databaseName")]
    [InlineData("registryVersion")]
    [InlineData("policyVersion")]
    [InlineData("topologyGeneration")]
    public async Task Repin_WithANullArgument_IsRefused_AndChangesNothing(string parameter)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        string before = await RowAsync(db);
        RepinArguments call = RepinArgs(db, Guid.NewGuid(), expected: 2);
        call = parameter switch
        {
            "transitionId" => call with { TransitionId = null },
            "activationId" => call with { ActivationId = null },
            "recoveryId" => call with { RecoveryId = null },
            "expectedGateVersion" => call with { ExpectedGateVersion = null },
            "databaseName" => call with { DatabaseName = null },
            "registryVersion" => call with { RegistryVersion = null },
            "policyVersion" => call with { PolicyVersion = null },
            _ => call with { TopologyGeneration = null },
        };

        await RefusedAsync(RepinArgumentsRefused, () => RepinAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Repin_WithNoRow_AnotherActivation_AStaleVersion_NoActiveRecovery_OrOutsideATransaction_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await RefusedAsync(RepinNoActivation, () => RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 0)));
        await BootstrapAsync(db);
        await RefusedAsync(RepinNotTheActiveRecovery, () => RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 1)));
        await CloseAsync(db, RecoveryA, expected: 1);
        string before = await RowAsync(db);

        await RefusedAsync(RepinWrongActivation, () => RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 2) with { ActivationId = Fresh }));
        await RefusedAsync(RepinVersionMismatch, () => RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 1)));
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await RefusedAsync(RepinOutsideTransaction, () => ActivationProcedures.RepinAsync(connection, null, RepinArgs(db, Guid.NewGuid(), expected: 2)));
        }

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // ---- Seal key floor ----------------------------------------------------------------------------------------------

    // The first floor over NULL accepts any value from 1 to int.MaxValue and records the documented digest.
    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task Floor_OverANullFloor_SetsIt_AndRecordsTheDocumentedDigest(int floor)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        Guid transition = Guid.NewGuid();
        FloorArguments call = FloorArgs(db, transition, expected: 2) with { SealKeyFloor = floor };

        (await FloorAsync(db, call)).ShouldBe(3);

        (await RowAsync(db)).ShouldBe(
            $"{Source}|{db.Name}|Closed|3|0|{LedgerFixture.KeyId}|NULL|NULL|NULL|{floor}|{RecoveryA}|1|NULL|NULL|NULL|platform");
        (await TransitionsAsync(db))[2].ShouldBe($"{transition}|3|RaiseSealKeyFloor|{Source}|{RecoveryA}|{Convert.ToHexString(call.Digest())}");
    }

    // The floor only rises: an equal floor (a no-op, Q8) and a lower one are refused for a new transition.
    [Fact]
    public async Task Floor_Rises_AndRefusesAnEqualOrLowerFloor()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        (await FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 2) with { SealKeyFloor = 5 })).ShouldBe(3);
        (await FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 3) with { SealKeyFloor = 6 })).ShouldBe(4);
        string before = await RowAsync(db);

        await RefusedAsync(FloorNotARaise, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 4) with { SealKeyFloor = 6 }));
        await RefusedAsync(FloorNotARaise, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 4) with { SealKeyFloor = 5 }));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(4);
    }

    [Fact]
    public async Task AFloorRetry_IsResolvedByItsDigest_ButNotWithAChangedFloorOrRecovery()
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        FloorArguments first = FloorArgs(db, Guid.NewGuid(), expected: 2) with { SealKeyFloor = 3 };
        FloorArguments second = FloorArgs(db, Guid.NewGuid(), expected: 3) with { SealKeyFloor = 4 };
        await FloorAsync(db, first);
        await FloorAsync(db, second);
        string before = await RowAsync(db);

        (await FloorAsync(db, first with { ExpectedGateVersion = 9 })).ShouldBe(3);
        (await FloorAsync(db, second)).ShouldBe(4);

        await RefusedAsync(FloorTransitionMismatch, () => FloorAsync(db, first with { SealKeyFloor = 5 }));
        await RefusedAsync(FloorTransitionMismatch, () => FloorAsync(db, first with { RecoveryId = RecoveryB }));
        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(4);
    }

    [Theory]
    [InlineData("zero transition")]
    [InlineData("zero activation")]
    [InlineData("zero recovery")]
    [InlineData("floor 0")]
    [InlineData("floor -1")]
    [InlineData("negative version")]
    public async Task Floor_WithAnInvalidArgument_IsRefused_AndChangesNothing(string invalid)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        string before = await RowAsync(db);
        FloorArguments call = FloorArgs(db, Guid.NewGuid(), expected: 2);
        call = invalid switch
        {
            "zero transition" => call with { TransitionId = Guid.Empty },
            "zero activation" => call with { ActivationId = Guid.Empty },
            "zero recovery" => call with { RecoveryId = Guid.Empty },
            "floor 0" => call with { SealKeyFloor = 0 },
            "floor -1" => call with { SealKeyFloor = -1 },
            _ => call with { ExpectedGateVersion = -1 },
        };

        await RefusedAsync(FloorArgumentsRefused, () => FloorAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("transitionId")]
    [InlineData("activationId")]
    [InlineData("recoveryId")]
    [InlineData("expectedGateVersion")]
    [InlineData("databaseName")]
    [InlineData("sealKeyFloor")]
    public async Task Floor_WithANullArgument_IsRefused_AndChangesNothing(string parameter)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        string before = await RowAsync(db);
        FloorArguments call = FloorArgs(db, Guid.NewGuid(), expected: 2);
        call = parameter switch
        {
            "transitionId" => call with { TransitionId = null },
            "activationId" => call with { ActivationId = null },
            "recoveryId" => call with { RecoveryId = null },
            "expectedGateVersion" => call with { ExpectedGateVersion = null },
            "databaseName" => call with { DatabaseName = null },
            _ => call with { SealKeyFloor = null },
        };

        await RefusedAsync(FloorArgumentsRefused, () => FloorAsync(db, call));

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Floor_WithNoRow_AnotherActivation_AStaleVersion_NoActiveRecovery_OrOutsideATransaction_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await RefusedAsync(FloorNoActivation, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 0)));
        await BootstrapAsync(db);
        await RefusedAsync(FloorNotTheActiveRecovery, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 1)));
        await CloseAsync(db, RecoveryA, expected: 1);
        string before = await RowAsync(db);

        await RefusedAsync(FloorWrongActivation, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 2) with { ActivationId = Fresh }));
        await RefusedAsync(FloorVersionMismatch, () => FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 1)));
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await RefusedAsync(FloorOutsideTransaction, () => ActivationProcedures.RaiseSealKeyFloorAsync(connection, null, FloorArgs(db, Guid.NewGuid(), expected: 2)));
        }

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // ---- Re-pin and floor together -----------------------------------------------------------------------------------

    // A recovery superseded by another's Close acts no more: re-pin and floor raise refuse it, and a retry of its own
    // earlier transition still returns that outcome without conferring authority.
    [Theory]
    [InlineData(Procedure.Repin)]
    [InlineData(Procedure.Floor)]
    public async Task ASupersededRecovery_IsRefused_ButItsEarlierRetryStillResolves(Procedure procedure)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(procedure, db);
        Guid earlier = Guid.NewGuid();
        (await CallAsync(procedure, db, earlier, expected: 2)).ShouldBe(3);
        await CloseAsync(db, RecoveryB, expected: 3);
        string before = await RowAsync(db);

        await RefusedAsync(procedure == Procedure.Repin ? RepinNotTheActiveRecovery : FloorNotTheActiveRecovery, () => procedure == Procedure.Repin
            ? RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 4) with { RegistryVersion = RegistryTwo })
            : FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 4) with { SealKeyFloor = 2 }));
        (await CallAsync(procedure, db, earlier, expected: 2)).ShouldBe(3);

        (await RowAsync(db)).ShouldBe(before);
    }

    // The row must name this database, byte for byte, and this database must be the one named (51063/51064 and
    // 51083/51084), before a retry is resolved: a renamed copy, or one renamed only in case, is refused, retry included.
    [Theory]
    [InlineData(Procedure.Repin)]
    [InlineData(Procedure.Floor)]
    public async Task RepinAndFloor_ForAnotherDatabase_OrOnARenamedCopy_AreRefused_RetryIncluded(Procedure procedure)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(procedure, db);
        Guid earlier = Guid.NewGuid();
        await CallAsync(procedure, db, earlier, expected: 2);
        int notThis = procedure == Procedure.Repin ? RepinNotThisDatabase : FloorNotThisDatabase;
        int notTheRows = procedure == Procedure.Repin ? RepinNotTheRowsDatabase : FloorNotTheRowsDatabase;
        string before = await RowAsync(db);

        foreach (string destination in new[] { "padded", "upper case", "emoji" })
        {
            await RefusedAsync(notThis, () => CallAsync(procedure, db, earlier, expected: 2, databaseName: Altered(db.Name, destination)), destination);
        }

        (await RowAsync(db)).ShouldBe(before);

        foreach (string renamed in new[] { "[DatabaseName] + N'_origin'", "UPPER([DatabaseName])" })
        {
            await db.ExecuteAsync($"UPDATE [unit].[Activation] SET [DatabaseName] = {renamed};");
            string renamedRow = await RowAsync(db);
            await RefusedAsync(notTheRows, () => CallAsync(procedure, db, earlier, expected: 2), renamed);
            await RefusedAsync(notTheRows, () => CallAsync(procedure, db, Guid.NewGuid(), expected: 3, variant: true), renamed);
            (await RowAsync(db)).ShouldBe(renamedRow);
            await RenameRowAsync(db, db.Name);
        }

        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    // Q9: the incarnation is not compared; a row whose stored incarnation differs from this platform's is still re-pinned
    // and its floor raised, and the stored incarnation is kept.
    [Theory]
    [InlineData(Procedure.Repin)]
    [InlineData(Procedure.Floor)]
    public async Task RepinAndFloor_WhenTheIncarnationDiffers_StillSucceed_AndKeepIt(Procedure procedure)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(procedure, db);
        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [IncarnationServer] = N'elsewhere';");

        (await CallAsync(procedure, db, Guid.NewGuid(), expected: 2)).ShouldBe(3);

        (await db.ScalarAsync<string>("SELECT [IncarnationServer] FROM [unit].[Activation];")).ShouldBe("elsewhere");
    }

    // ---- All three ---------------------------------------------------------------------------------------------------

    // #141: forced delayed durability is refused before a retry is resolved and before any write, a retry of a call that
    // succeeded included; DISABLED and ALLOWED are accepted.
    [Theory]
    [InlineData(Procedure.Rekey, "FORCED", false)]
    [InlineData(Procedure.Rekey, "ALLOWED", true)]
    [InlineData(Procedure.Rekey, "DISABLED", true)]
    [InlineData(Procedure.Repin, "FORCED", false)]
    [InlineData(Procedure.Repin, "ALLOWED", true)]
    [InlineData(Procedure.Repin, "DISABLED", true)]
    [InlineData(Procedure.Floor, "FORCED", false)]
    [InlineData(Procedure.Floor, "ALLOWED", true)]
    [InlineData(Procedure.Floor, "DISABLED", true)]
    public async Task UnderDelayedDurability_EachIsRefusedOnlyWhenForced_RetryIncluded(Procedure procedure, string durability, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(procedure, db);
        await db.ExecuteAsync($"ALTER DATABASE CURRENT SET DELAYED_DURABILITY = {durability};");
        Guid transition = Guid.NewGuid();

        if (accepted)
        {
            (await CallAsync(procedure, db, transition, expected: 2)).ShouldBe(3);
            return;
        }

        string before = await RowAsync(db);
        int forced = procedure switch { Procedure.Rekey => RekeyDurabilityForced, Procedure.Repin => RepinDurabilityForced, _ => FloorDurabilityForced };
        await RefusedAsync(forced, () => CallAsync(procedure, db, transition, expected: 2));
        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);

        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = DISABLED;");
        (await CallAsync(procedure, db, transition, expected: 2)).ShouldBe(3);
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;");
        await RefusedAsync(forced, () => CallAsync(procedure, db, transition, expected: 2));
    }

    // Exclusive F as the first statement: behind another session's shared F each call waits at its first read, requesting
    // RangeX-X, with nothing changed; a call whose expected version is stale waits there too, so the exclusive lock comes
    // from the first statement, not from the UPDATE.
    [Theory]
    [InlineData(Procedure.Rekey, false)]
    [InlineData(Procedure.Rekey, true)]
    [InlineData(Procedure.Repin, false)]
    [InlineData(Procedure.Repin, true)]
    [InlineData(Procedure.Floor, false)]
    [InlineData(Procedure.Floor, true)]
    public async Task EachWaitsAtExclusiveF_BehindSharedF_BeforeAnyWrite(Procedure procedure, bool stale)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(procedure, db);
        string before = await RowAsync(db);
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var read = new SqlCommand("SELECT [GateState] FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;", holder, holding))
        {
            await read.ExecuteNonQueryAsync(Ct);
        }

        await using var caller = new SqlConnection(db.ConnectionString);
        await caller.OpenAsync(Ct);
        await using SqlTransaction calling = (SqlTransaction)await caller.BeginTransactionAsync(Ct);
        short session = await BootstrapCloseTests.SessionAsync(caller, calling);
        using var cancel = new CancellationTokenSource();
#pragma warning disable CA2025 // Drained in the finally below, before the connection and the transaction are disposed.
        Task<long?> call = InvokeAsync(procedure, caller, calling, db, Guid.NewGuid(), stale ? 9 : 2, cancellationToken: cancel.Token);
#pragma warning restore CA2025
        try
        {
            await BootstrapCloseTests.ShouldWaitAtExclusiveFBehindAHolderAsync(db, session);
            (await BootstrapCloseTests.LocksAsync(db, session, "GRANT")).ShouldBeEmpty("nothing is written before exclusive F is granted");
            call.IsCompleted.ShouldBeFalse();
            (await RowAsync(db)).ShouldBe(before);

            await holding.RollbackAsync(Ct);
            if (stale)
            {
                SqlException refused = await Should.ThrowAsync<SqlException>(() => call.WaitAsync(Long, Ct));
                refused.Number.ShouldBe(procedure switch { Procedure.Rekey => RekeyVersionMismatch, Procedure.Repin => RepinVersionMismatch, _ => FloorVersionMismatch });
            }
            else
            {
                (await call.WaitAsync(Long, Ct)).ShouldBe(3);
                await calling.CommitAsync(Ct);
            }
        }
        finally
        {
            await ActivationProcedures.DrainAsync(call, cancel);
        }
    }

    // S4.1: each change NULLs a live approval and raises GateVersion by one. The row is a Closed row with an active
    // recovery and an approval, built as sa (no A3.4a procedure sets an approval).
    [Theory]
    [InlineData(Procedure.Rekey)]
    [InlineData(Procedure.Repin)]
    [InlineData(Procedure.Floor)]
    public async Task Each_ClearsTheApproval_AndRaisesTheGateVersionByOne(Procedure procedure)
    {
        await using TestDatabase db = await MigratedAsync();
        await OpenActivation.InsertAsync(db, Source, LedgerFixture.KeyId);
        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [GateState] = 'Closed', [GateVersion] = 2, [ActiveRecoveryId] = @r, [RecoveryPhase] = 1;", new SqlParameter("@r", RecoveryA));
        if (procedure == Procedure.Rekey)
        {
            await RenameRowAsync(db, SourceName);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [ApprovalId] IS NOT NULL AND [ApprovalDigest] IS NOT NULL;")).ShouldBe(1);

        (await CallAsync(procedure, db, Guid.NewGuid(), expected: 2, variant: true)).ShouldBe(3);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL AND [GateVersion] = 3 AND [GateState] = 'Closed';")).ShouldBe(1);
    }

    // Upgraded rows for re-pin and floor: the pre-gate row is closed under recovery A first, then changed; the NULL
    // incarnation and every other column survive the whole-row read-back.
    [Theory]
    [InlineData(Procedure.Repin, false)]
    [InlineData(Procedure.Repin, true)]
    [InlineData(Procedure.Floor, false)]
    [InlineData(Procedure.Floor, true)]
    public async Task RepinAndFloor_OnAnUpgradedPreGateRow_Succeed_AndKeepItsNullColumns(Procedure procedure, bool wasOpen)
    {
        (TestDatabase db, long version, _) = await UpgradedAsync(wasOpen);
        await using (db)
        {
            await CloseAsync(db, RecoveryA, expected: version);

            (await CallAsync(procedure, db, Guid.NewGuid(), expected: version + 1)).ShouldBe(version + 2);

            string pins = procedure == Procedure.Repin ? $"{Hex(0x33)}|1|1|NULL" : "NULL|NULL|NULL|1";
            (await RowAsync(db)).ShouldBe(
                $"{Source}|{db.Name}|Closed|{version + 2}|7|{LedgerFixture.KeyId}|{pins}|{RecoveryA}|1|NULL|NULL|NULL|NULL");
        }
    }

    /// <summary>
    /// The recovery identity re-keys, re-pins and raises the floor with EXECUTE on the procedures, reaching both tables by
    /// ownership chaining; the runtime, under its documented grants, and the publisher, with none, cannot EXECUTE any of
    /// the three.
    /// </summary>
    [Fact]
    public async Task OnlyTheRecoveryIdentity_CanExecuteRekeyRepinAndFloor()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [gate_recovery] WITH PASSWORD = '{Password}';
            GRANT EXECUTE ON OBJECT::[unit].[BootstrapActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[CloseActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[RekeyActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[RepinActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[RaiseSealKeyFloor] TO [gate_recovery];
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [gate_recovery];
            CREATE USER [gate_publisher] WITH PASSWORD = '{Password}';
            CREATE USER [gate_runtime] WITH PASSWORD = '{Password}';
            {BootstrapCloseTests.RuntimeGrants("gate_runtime")}
            """);

        foreach (string denied in new[] { "gate_runtime", "gate_publisher" })
        {
            string connectionString = db.ConnectionStringFor(denied, Password);
            foreach (Procedure procedure in Enum.GetValues<Procedure>())
            {
                SqlException error = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
                    connectionString, (connection, transaction) => InvokeAsync(procedure, connection, transaction, db, Guid.NewGuid(), 0)));
                error.Number.ShouldBe(PermissionDenied, $"{denied} {procedure}");
            }
        }

        string recovery = db.ConnectionStringFor("gate_recovery", Password);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Source, db.Name, LedgerFixture.KeyId))).ShouldBe(1);
        await RenameRowAsync(db, SourceName);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.RekeyAsync(connection, transaction, RekeyArgs(db, Guid.NewGuid(), expected: 1)))).ShouldBe(2);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.RepinAsync(connection, transaction, RepinArgs(db, Guid.NewGuid(), expected: 2) with { ActivationId = Fresh }))).ShouldBe(3);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.RaiseSealKeyFloorAsync(connection, transaction, FloorArgs(db, Guid.NewGuid(), expected: 3) with { ActivationId = Fresh }))).ShouldBe(4);
    }

    // ---- One argument changed on a retry (each header's retry table) -------------------------------------------------

    // Against a successful re-key followed by a floor raise: every argument changed alone gets the documented outcome,
    // and an unchanged retry, or one with another expected version or another valid old name, returns the original.
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("transitionId", RekeyNotTheAuthorizedPair)]
    [InlineData("recoveryId", RekeyTransitionMismatch)]
    [InlineData("predecessorActivationId", RekeyNotTheAuthorizedPair)]
    [InlineData("activationId", RekeyNotTheAuthorizedPair)]
    [InlineData("expectedGateVersion", 0)]
    [InlineData("expectedOldDatabaseName", 0)]
    [InlineData("databaseName", RekeyNotThisDatabase)]
    [InlineData("authorizationDigest", RekeyTransitionMismatch)]
    public async Task ARekeyRetry_WithOneArgumentChanged_IsTreatedAsTheHeaderDocuments(string changed, int refusal)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Rekey, db);
        RekeyArguments original = RekeyArgs(db, Guid.NewGuid(), expected: 2);
        (await RekeyAsync(db, original)).ShouldBe(3);
        await FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 3) with { ActivationId = Fresh });
        string before = await RowAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);
        RekeyArguments retry = changed switch
        {
            "transitionId" => original with { TransitionId = Guid.NewGuid() },
            "recoveryId" => original with { RecoveryId = RecoveryB },
            "predecessorActivationId" => original with { PredecessorActivationId = Guid.NewGuid() },
            "activationId" => original with { ActivationId = Guid.NewGuid() },
            "expectedGateVersion" => original with { ExpectedGateVersion = 4 },
            "expectedOldDatabaseName" => original with { ExpectedOldDatabaseName = "another_source" },
            "databaseName" => original with { DatabaseName = db.Name + " " },
            "authorizationDigest" => original with { AuthorizationDigest = [.. Enumerable.Repeat((byte)0x5b, 32)] },
            _ => original,
        };

        await RetriedAsync(refusal, () => RekeyAsync(db, retry), changed);

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    // Against a successful re-pin followed by a floor raise.
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("transitionId", RepinVersionMismatch)]
    [InlineData("activationId", RepinTransitionMismatch)]
    [InlineData("recoveryId", RepinTransitionMismatch)]
    [InlineData("expectedGateVersion", 0)]
    [InlineData("databaseName", RepinNotThisDatabase)]
    [InlineData("registryVersion", RepinTransitionMismatch)]
    [InlineData("policyVersion", RepinTransitionMismatch)]
    [InlineData("topologyGeneration", RepinTransitionMismatch)]
    public async Task ARepinRetry_WithOneArgumentChanged_IsTreatedAsTheHeaderDocuments(string changed, int refusal)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Repin, db);
        RepinArguments original = RepinArgs(db, Guid.NewGuid(), expected: 2);
        (await RepinAsync(db, original)).ShouldBe(3);
        await FloorAsync(db, FloorArgs(db, Guid.NewGuid(), expected: 3));
        string before = await RowAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);
        RepinArguments retry = changed switch
        {
            "transitionId" => original with { TransitionId = Guid.NewGuid() },
            "activationId" => original with { ActivationId = Guid.NewGuid() },
            "recoveryId" => original with { RecoveryId = RecoveryB },
            "expectedGateVersion" => original with { ExpectedGateVersion = 4 },
            "databaseName" => original with { DatabaseName = db.Name + " " },
            "registryVersion" => original with { RegistryVersion = RegistryTwo },
            "policyVersion" => original with { PolicyVersion = 2 },
            "topologyGeneration" => original with { TopologyGeneration = 2 },
            _ => original,
        };

        await RetriedAsync(refusal, () => RepinAsync(db, retry), changed);

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    // Against a successful floor raise followed by a re-pin.
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("transitionId", FloorVersionMismatch)]
    [InlineData("activationId", FloorTransitionMismatch)]
    [InlineData("recoveryId", FloorTransitionMismatch)]
    [InlineData("expectedGateVersion", 0)]
    [InlineData("databaseName", FloorNotThisDatabase)]
    [InlineData("sealKeyFloor", FloorTransitionMismatch)]
    public async Task AFloorRetry_WithOneArgumentChanged_IsTreatedAsTheHeaderDocuments(string changed, int refusal)
    {
        await using TestDatabase db = await MigratedAsync();
        await ReadyAsync(Procedure.Floor, db);
        FloorArguments original = FloorArgs(db, Guid.NewGuid(), expected: 2);
        (await FloorAsync(db, original)).ShouldBe(3);
        await RepinAsync(db, RepinArgs(db, Guid.NewGuid(), expected: 3));
        string before = await RowAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);
        FloorArguments retry = changed switch
        {
            "transitionId" => original with { TransitionId = Guid.NewGuid() },
            "activationId" => original with { ActivationId = Guid.NewGuid() },
            "recoveryId" => original with { RecoveryId = RecoveryB },
            "expectedGateVersion" => original with { ExpectedGateVersion = 4 },
            "databaseName" => original with { DatabaseName = db.Name + " " },
            "sealKeyFloor" => original with { SealKeyFloor = 2 },
            _ => original,
        };

        await RetriedAsync(refusal, () => FloorAsync(db, retry), changed);

        (await RowAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    // A retry's documented outcome: the refusal, or (0) the original GateVersion, 3 in every retry theory.
    private static async Task RetriedAsync(int refusal, Func<Task<long?>> retry, string changed)
    {
        if (refusal == 0)
        {
            (await retry()).ShouldBe(3, changed);
        }
        else
        {
            await RefusedAsync(refusal, retry, changed);
        }
    }

    private static string Hex(byte value) => Convert.ToHexString([.. Enumerable.Repeat(value, 32)]);

    // A name that is the given one altered in one way; each must be refused where it is used.
    private static string Altered(string name, string how) => how switch
    {
        "exact" => name,
        "padded" => name + " ",
        "upper case" => name.ToUpperInvariant(),
        "accent" => "\u0165" + name[1..],
        "emoji" => name + "\U0001F600",
        _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
    };

    private static RekeyArguments RekeyArgs(TestDatabase db, Guid transition, long expected) =>
        new(transition, RecoveryA, Source, Fresh, expected, SourceName, db.Name, Authorization);

    private static RepinArguments RepinArgs(TestDatabase db, Guid transition, long expected) =>
        new(transition, Source, RecoveryA, expected, db.Name, RegistryOne, 1, 1);

    private static FloorArguments FloorArgs(TestDatabase db, Guid transition, long expected) =>
        new(transition, Source, RecoveryA, expected, db.Name, 1);

    // Each procedure's call from the state ReadyAsync leaves; a variant changes the value so a new transition is no no-op.
    private static Task<long?> InvokeAsync(
        Procedure procedure, SqlConnection connection, SqlTransaction? transaction, TestDatabase db, Guid transition, long expected, string? databaseName = null, bool variant = false, CancellationToken cancellationToken = default) =>
        procedure switch
        {
            Procedure.Rekey => ActivationProcedures.RekeyAsync(
                connection, transaction, RekeyArgs(db, transition, expected) with { DatabaseName = databaseName ?? db.Name }, cancellationToken),
            Procedure.Repin => ActivationProcedures.RepinAsync(
                connection, transaction, RepinArgs(db, transition, expected) with { DatabaseName = databaseName ?? db.Name, RegistryVersion = variant ? RegistryTwo : RegistryOne }, cancellationToken),
            _ => ActivationProcedures.RaiseSealKeyFloorAsync(
                connection, transaction, FloorArgs(db, transition, expected) with { DatabaseName = databaseName ?? db.Name, SealKeyFloor = variant ? 2 : 1 }, cancellationToken),
        };

    private static Task<long?> CallAsync(Procedure procedure, TestDatabase db, Guid transition, long expected, string? databaseName = null, bool variant = false) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString, (connection, transaction) => InvokeAsync(procedure, connection, transaction, db, transition, expected, databaseName: databaseName, variant: variant));

    private static Task<long?> RekeyAsync(TestDatabase db, RekeyArguments arguments) =>
        ActivationProcedures.InTransactionAsync(db.ConnectionString, (connection, transaction) => ActivationProcedures.RekeyAsync(connection, transaction, arguments));

    private static Task<long?> RepinAsync(TestDatabase db, RepinArguments arguments) =>
        ActivationProcedures.InTransactionAsync(db.ConnectionString, (connection, transaction) => ActivationProcedures.RepinAsync(connection, transaction, arguments));

    private static Task<long?> FloorAsync(TestDatabase db, FloorArguments arguments) =>
        ActivationProcedures.InTransactionAsync(db.ConnectionString, (connection, transaction) => ActivationProcedures.RaiseSealKeyFloorAsync(connection, transaction, arguments));

    private static Task<long?> BootstrapAsync(TestDatabase db) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Source, db.Name, LedgerFixture.KeyId));

    private static Task<long?> CloseAsync(TestDatabase db, Guid recovery, long expected) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString, (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Source, recovery, expected, db.Name));

    // The state each procedure starts from: activation Source bootstrapped and closed under recovery A (GateVersion 2);
    // for re-key the row then names the source database, as a restored copy under this fresh name holds it.
    private static async Task ReadyAsync(Procedure procedure, TestDatabase db)
    {
        await BootstrapAsync(db);
        await CloseAsync(db, RecoveryA, expected: 1);
        if (procedure == Procedure.Rekey)
        {
            await RenameRowAsync(db, SourceName);
        }
    }

    private static Task RenameRowAsync(TestDatabase db, string name) =>
        db.ExecuteAsync("UPDATE [unit].[Activation] SET [DatabaseName] = @name;", new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 128) { Value = name });

    // A database upgraded from before the gate holding activation Source: Closed at GateVersion 0 with no history, or a
    // pre-gate Open row the migration closed at 1 with its MigrationClose. Watermark 7, no incarnation, pins or floor.
    private async Task<(TestDatabase Db, long Version, IReadOnlyList<string> History)> UpgradedAsync(bool wasOpen)
    {
        IReadOnlyList<string> history = [];
        TestDatabase db = await sql.PreparedDatabaseAsync(async prepared =>
        {
            await PlacementSchema.MigrateAsync(ActivationGateTests.BeforeTheGate, prepared.ConnectionString, new PlacementMigrationOptions(), Ct);
            await prepared.ExecuteAsync(
                "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), @state, 7, @keyId);",
                new SqlParameter("@activation", Source),
                new SqlParameter("@state", wasOpen ? "Open" : "Closed"),
                new SqlParameter("@keyId", LedgerFixture.KeyId));
            await PlacementSchema.MigrateAsync(prepared.ConnectionString, cancellationToken: Ct);
            history = await TransitionsAsync(prepared);
        });
        return (db, wasOpen ? 1 : 0, history);
    }

    // The whole row: ActivationId|DatabaseName|GateState|GateVersion|PublishedWatermark|KeyId|RegistryVersion|
    // PolicyVersion|TopologyGeneration|SealKeyFloor|ActiveRecoveryId|RecoveryPhase|ApprovalId|ApprovalDigest|
    // PredecessorActivationId|incarnation, where the incarnation reads NULL, "platform" when it equals what the
    // procedures observe, or "other". Every text column is compared under one explicit collation.
    private static async Task<string> RowAsync(TestDatabase db) =>
        (await db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                [DatabaseName] COLLATE Latin1_General_100_BIN2, '|',
                CONVERT(nvarchar(16), [GateState]) COLLATE Latin1_General_100_BIN2, '|', [GateVersion], '|', [PublishedWatermark], '|',
                CONVERT(nvarchar(64), [KeyId]) COLLATE Latin1_General_100_BIN2, '|',
                COALESCE(CONVERT(varchar(64), [RegistryVersion], 2), 'NULL'), '|',
                COALESCE(CONVERT(varchar(11), [PolicyVersion]), 'NULL'), '|',
                COALESCE(CONVERT(varchar(20), [TopologyGeneration]), 'NULL'), '|',
                COALESCE(CONVERT(varchar(11), [SealKeyFloor]), 'NULL'), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [ActiveRecoveryId])), 'NULL'), '|',
                COALESCE(CONVERT(varchar(3), [RecoveryPhase]), 'NULL'), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [ApprovalId])), 'NULL'), '|',
                COALESCE(CONVERT(varchar(64), [ApprovalDigest], 2), 'NULL'), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [PredecessorActivationId])), 'NULL'), '|',
                CASE
                    WHEN [IncarnationServer] IS NULL AND [IncarnationCreated] IS NULL THEN 'NULL'
                    WHEN [IncarnationServer] = CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))
                        AND DATALENGTH([IncarnationServer]) = DATALENGTH(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')))
                        AND [IncarnationCreated] = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID())
                    THEN 'platform' ELSE 'other' END)
            FROM [unit].[Activation];
            """)).ShouldHaveSingleItem();

    // TransitionId|GateVersion|Kind|ActivationId|RecoveryId|EvidenceDigest (upper-case hex), in GateVersion order.
    private static Task<IReadOnlyList<string>> TransitionsAsync(TestDatabase db) =>
        db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [TransitionId])), '|', [GateVersion], '|', [Kind], '|', LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [RecoveryId])), 'NULL'), '|', COALESCE(CONVERT(varchar(64), [EvidenceDigest], 2), 'NULL'))
            FROM [unit].[GateTransition]
            ORDER BY [GateVersion];
            """);

    private static async Task RefusedAsync(int number, Func<Task> call, string? because = null)
    {
        SqlException error = await Should.ThrowAsync<SqlException>(call, because);
        error.Number.ShouldBe(number, because);
    }

    private Task<TestDatabase> MigratedAsync() =>
        sql.PreparedDatabaseAsync(db => PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct));
}
