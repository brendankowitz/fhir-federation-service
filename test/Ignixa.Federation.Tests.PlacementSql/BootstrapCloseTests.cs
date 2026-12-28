using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The recovery identity's bootstrap and close procedures (<c>unit/0005_bootstrap_activation</c> and
/// <c>unit/0006_close_activation</c>, vNext A3.4a-2) against a real SQL Server. Bootstrap inserts the first activation
/// row, <c>Closed</c>, with one <c>Bootstrap</c> transition; close takes exclusive F, compares the expected
/// <c>GateVersion</c>, closes the gate under a new recovery and records a <c>Close</c> transition. Both refuse a call
/// outside a transaction, and a retry with the same <c>TransitionId</c> returns the original outcome only when the
/// recorded transition matches exactly. Neither can open the gate.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class BootstrapCloseTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int OutsideTransaction = 51021;
    private const int BootstrapArguments = 51022;
    private const int AlreadyBootstrapped = 51023;
    private const int WrongDatabase = 51024;
    private const int BootstrapTransitionMismatch = 51025;
    private const int InvalidKeyId = 51028;
    private const int DurabilityForced = 51029;
    private const int BootstrapNotTheRowsDatabase = 51030;
    private const int CloseOutsideTransaction = 51031;
    private const int CloseArguments = 51032;
    private const int NoActivation = 51033;
    private const int WrongActivation = 51034;
    private const int CloseTransitionMismatch = 51035;
    private const int VersionMismatch = 51036;
    private const int RecoveryRecorded = 51037;
    private const int CloseDurabilityForced = 51039;
    private const int CloseNotThisDatabase = 51040;
    private const int CloseNotTheRowsDatabase = 51041;
    private const string Password = "Recovery-Pa55word-For-Tests";

    private static readonly Guid Activation = Guid.Parse("2c4e6a80-1b3d-4f5a-8c7e-9d0b1a2c3e4f");
    private static readonly Guid RecoveryA = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid RecoveryB = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Bootstrap_OnAnEmptyTable_InsertsTheClosedRow_AndOneBootstrapTransition()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();

        (await BootstrapAsync(db, transition)).ShouldBe(1);

        (await ActivationAsync(db)).ShouldBe(
            $"{Activation}|{db.Name}|Closed|1|0|{LedgerFixture.KeyId}|pins:NULL|recovery:NULL|approval:NULL|predecessor:NULL|incarnation:platform");
        (await TransitionsAsync(db)).ShouldBe([$"{transition}|1|Bootstrap|{Activation}|NULL|NULL"]);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Publication];")).ShouldBe(0);
    }

    [Fact]
    public async Task Bootstrap_OutsideATransaction_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);

        await RefusedAsync(OutsideTransaction, () => ActivationProcedures.BootstrapAsync(connection, null, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId));

        await NothingWrittenAsync(db);
    }

    [Fact]
    public async Task Bootstrap_ForAnotherDatabaseName_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name + " "));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name.ToUpperInvariant()));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name.PadRight(200, 'x')));

        await NothingWrittenAsync(db);
    }

    [Theory]
    [InlineData("a 65-character key id", 65, "")]
    [InlineData("64 valid characters and a trailing space", 64, " ")]
    [InlineData("a Cyrillic look-alike letter", 0, "federation-k\u0435y-1")]
    [InlineData("a Latin letter with a macron, which a CP1252 varchar would best-fit to a", 0, "federation-k\u0101y-1")]
    [InlineData("a space inside", 0, "federation key")]
    [InlineData("an empty key id", 0, "")]
    public async Task Bootstrap_WithAKeyIdOutsideItsAlphabetOrLength_IsRefusedBeforeAnyConversion(string because, int length, string suffix)
    {
        await using TestDatabase db = await MigratedAsync();
        string keyId = new string('k', length) + suffix;

        await RefusedAsync(InvalidKeyId, () => BootstrapAsync(db, Guid.NewGuid(), keyId: keyId), because);

        await NothingWrittenAsync(db);
    }

    // Every character class the key id allows is accepted, and stored exactly, in the default test database and in one
    // with a supplementary-character collation: letters of both cases, digits, '.', '_', and '-' first, inside and last.
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "ABCXYZ")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "abcxyz")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "0123456789")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "a.b")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "a_b")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "-ab")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "a-b")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "ab-")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "federation-identity.1")]
    [InlineData("Latin1_General_100_CI_AS_SC", "ABCXYZ")]
    [InlineData("Latin1_General_100_CI_AS_SC", "abcxyz")]
    [InlineData("Latin1_General_100_CI_AS_SC", "0123456789")]
    [InlineData("Latin1_General_100_CI_AS_SC", "a.b")]
    [InlineData("Latin1_General_100_CI_AS_SC", "a_b")]
    [InlineData("Latin1_General_100_CI_AS_SC", "-ab")]
    [InlineData("Latin1_General_100_CI_AS_SC", "a-b")]
    [InlineData("Latin1_General_100_CI_AS_SC", "ab-")]
    [InlineData("Latin1_General_100_CI_AS_SC", "federation-identity.1")]
    public async Task Bootstrap_AcceptsEveryAllowedKeyIdCharacter_AndStoresItExactly(string collation, string keyId)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(collation: collation);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        (await BootstrapAsync(db, Guid.NewGuid(), keyId: keyId)).ShouldBe(1);

        (await db.ScalarAsync<string>("SELECT [KeyId] FROM [unit].[Activation];")).ShouldBe(keyId);
        (await db.ScalarAsync<int>("SELECT DATALENGTH([KeyId]) FROM [unit].[Activation];")).ShouldBe(System.Text.Encoding.ASCII.GetByteCount(keyId));
    }

    [Fact]
    public async Task Bootstrap_WithA64CharacterKeyId_StoresItExactly()
    {
        await using TestDatabase db = await MigratedAsync();
        string keyId = new string('k', 63) + "9";

        (await BootstrapAsync(db, Guid.NewGuid(), keyId: keyId)).ShouldBe(1);

        (await db.ScalarAsync<string>("SELECT [KeyId] FROM [unit].[Activation];")).ShouldBe(keyId);
        (await db.ScalarAsync<int>("SELECT DATALENGTH([KeyId]) FROM [unit].[Activation];")).ShouldBe(64);
    }

    // A caller session with ANSI_WARNINGS OFF does not let an overlong argument through truncated: the procedure turns the
    // setting on, and its parameters are longer than any valid value.
    [Fact]
    public async Task Bootstrap_FromASessionWithAnsiWarningsOff_StillRefusesOverlongArguments()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await TestDatabase.ExecuteAsync(connection, "SET ANSI_WARNINGS OFF;");

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            await RefusedAsync(InvalidKeyId, () => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, new string('k', 100)));
        }

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct))
        {
            await RefusedAsync(WrongDatabase, () => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name.PadRight(300, 'x'), LedgerFixture.KeyId));
        }

        await NothingWrittenAsync(db);
    }

    [Theory]
    [InlineData("transition")]
    [InlineData("activation")]
    public async Task Bootstrap_WithAnAllZeroId_IsRefused(string id)
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedAsync(
            BootstrapArguments,
            () => BootstrapAsync(db, id == "transition" ? Guid.Empty : Guid.NewGuid(), activationId: id == "activation" ? Guid.Empty : Activation));

        await NothingWrittenAsync(db);
    }

    // The database name is a routing check, made before a retry is resolved: a retry sent to the wrong database fails
    // rather than reporting the recorded success.
    [Fact]
    public async Task ABootstrapRetry_SentToAnotherDatabaseName_IsRefused_NotResolved()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await BootstrapAsync(db, transition);

        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, transition, databaseName: db.Name + " "));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, transition, databaseName: db.Name.ToUpperInvariant()));
        (await BootstrapAsync(db, transition)).ShouldBe(1);
    }

    // Under a supplementary-character (_SC) collation SQL Server narrows a too-long nvarchar argument before a surrogate
    // pair, which could drop a trailing emoji and leave a valid value; the procedure takes both strings as nvarchar(max)
    // and checks their byte length first. The migrator checks only that every column declares a _BIN2 collation, so it
    // accepts an _SC database default, as does verification.
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Latin1_General_100_CI_AS_SC")]
    public async Task Bootstrap_WithAnEmojiAfterValidText_IsRefused_NotNarrowed(string collation)
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(collation: collation, nameLength: 128);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        const string Emoji = "\U0001F600";

        await RefusedAsync(InvalidKeyId, () => BootstrapAsync(db, Guid.NewGuid(), keyId: new string('k', 64) + Emoji));
        await RefusedAsync(WrongDatabase, () => BootstrapAsync(db, Guid.NewGuid(), databaseName: db.Name + Emoji));
        await NothingWrittenAsync(db);

        (await BootstrapAsync(db, Guid.NewGuid())).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT DATALENGTH([DatabaseName]) FROM [unit].[Activation];")).ShouldBe(256);
        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
    }

    // A key id of 62 ASCII letters and one emoji is exactly 128 bytes, inside the length guard, so in an _SC database it
    // reaches the code-unit loop, which must refuse it.
    [Fact]
    public async Task Bootstrap_WithAnEmojiInsideTheLengthGuard_IsRefusedByTheAlphabet_InAnScDatabase()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(collation: "Latin1_General_100_CI_AS_SC");
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        string keyId = new string('k', 62) + "\U0001F600";
        System.Text.Encoding.Unicode.GetByteCount(keyId).ShouldBe(128);

        await RefusedAsync(InvalidKeyId, () => BootstrapAsync(db, Guid.NewGuid(), keyId: keyId));
        await NothingWrittenAsync(db);
    }

    // #141: a forced delayed durability acknowledges a commit before its log is on disk, so a gate transition could be
    // lost after its caller acted on it. Under exclusive F both procedures read the database's delayed_durability and
    // refuse FORCED before any write; DISABLED and ALLOWED are accepted (the caller commits without opting in).
    [Theory]
    [InlineData("FORCED", false)]
    [InlineData("ALLOWED", true)]
    [InlineData("DISABLED", true)]
    public async Task Bootstrap_UnderDelayedDurability_IsRefusedOnlyWhenForced(string durability, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();
        await db.ExecuteAsync($"ALTER DATABASE CURRENT SET DELAYED_DURABILITY = {durability};");

        if (accepted)
        {
            (await BootstrapAsync(db, Guid.NewGuid())).ShouldBe(1);
        }
        else
        {
            await RefusedAsync(DurabilityForced, () => BootstrapAsync(db, Guid.NewGuid()));
            await NothingWrittenAsync(db);
        }
    }

    [Theory]
    [InlineData("FORCED", false)]
    [InlineData("ALLOWED", true)]
    [InlineData("DISABLED", true)]
    public async Task Close_UnderDelayedDurability_IsRefusedOnlyWhenForced(string durability, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);
        await db.ExecuteAsync($"ALTER DATABASE CURRENT SET DELAYED_DURABILITY = {durability};");

        if (accepted)
        {
            (await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1)).ShouldBe(2);
        }
        else
        {
            await RefusedAsync(CloseDurabilityForced, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1));
            (await ActivationAsync(db)).ShouldBe(before);
            (await TransitionsAsync(db)).Count.ShouldBe(1);
        }
    }

    // The durability check comes before a retry is resolved: a retry must not report success on a database that may
    // lose it.
    [Fact]
    public async Task ARetry_UnderForcedDurability_IsRefused_NotResolved()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid bootstrap = Guid.NewGuid();
        Guid close = Guid.NewGuid();
        await BootstrapAsync(db, bootstrap);
        await CloseAsync(db, close, RecoveryA, expected: 1);
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED;");

        await RefusedAsync(DurabilityForced, () => BootstrapAsync(db, bootstrap));
        await RefusedAsync(CloseDurabilityForced, () => CloseAsync(db, close, RecoveryA, expected: 1));

        await db.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = DISABLED;");
        (await BootstrapAsync(db, bootstrap)).ShouldBe(1);
        (await CloseAsync(db, close, RecoveryA, expected: 1)).ShouldBe(2);
    }

    // The recovery identity reads GateVersion from the activation row as a hint, closes with it, and on 51036 reads again
    // and decides again: another recovery may have moved the version, so it never retries blindly on the new one.
    [Fact]
    public async Task Close_WithTheVersionReadAsAHint_Succeeds_AndAStaleCallIsRefused_UntilTheCallerReadsAgain()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid recoveryC = Guid.NewGuid();

        long hint = await db.ScalarAsync<long>("SELECT [GateVersion] FROM [unit].[Activation];");
        (await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: hint)).ShouldBe(hint + 1);

        long stale = await db.ScalarAsync<long>("SELECT [GateVersion] FROM [unit].[Activation];");
        await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: stale);
        await RefusedAsync(VersionMismatch, () => CloseAsync(db, Guid.NewGuid(), recoveryC, expected: stale));

        (await db.ColumnAsync("SELECT CONCAT([GateVersion], '/', LOWER(CONVERT(varchar(36), [ActiveRecoveryId]))) FROM [unit].[Activation];"))
            .ShouldBe([$"{stale + 1}/{RecoveryB}"], "the fresh read shows another recovery moved the version");
        (await CloseAsync(db, Guid.NewGuid(), recoveryC, expected: stale + 1)).ShouldBe(stale + 2);
    }

    // Every parameter sent as a typed NULL is refused with the argument refusal, and nothing is written.
    [Theory]
    [InlineData("transitionId")]
    [InlineData("activationId")]
    [InlineData("databaseName")]
    [InlineData("keyId")]
    public async Task Bootstrap_WithANullArgument_IsRefused_AndWritesNothing(string parameter)
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedAsync(BootstrapArguments, () => ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.BootstrapAsync(
                connection,
                transaction,
                parameter == "transitionId" ? null : Guid.NewGuid(),
                parameter == "activationId" ? null : Activation,
                parameter == "databaseName" ? null : db.Name,
                parameter == "keyId" ? null : LedgerFixture.KeyId)));

        await NothingWrittenAsync(db);
    }

    [Theory]
    [InlineData("transitionId")]
    [InlineData("activationId")]
    [InlineData("recoveryId")]
    [InlineData("expectedGateVersion")]
    [InlineData("databaseName")]
    public async Task Close_WithANullArgument_IsRefused_AndChangesNothing(string parameter)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(CloseArguments, () => ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.CloseAsync(
                connection,
                transaction,
                parameter == "transitionId" ? null : Guid.NewGuid(),
                parameter == "activationId" ? null : Activation,
                parameter == "recoveryId" ? null : RecoveryA,
                parameter == "expectedGateVersion" ? null : 1,
                parameter == "databaseName" ? null : db.Name)));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    // Close names the database it means to close, compared byte for byte with DB_NAME() (51040) and with the activation
    // row's DatabaseName (51041), before a retry is resolved: a restored copy under another name keeps the activation id,
    // version and transitions, and is never closed before it is re-keyed.
    [Fact]
    public async Task Close_ForAnotherDatabaseName_IsRefused_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(CloseNotThisDatabase, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1, databaseName: db.Name + " "));
        await RefusedAsync(CloseNotThisDatabase, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1, databaseName: db.Name.ToUpperInvariant()));
        await RefusedAsync(CloseNotThisDatabase, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1, databaseName: db.Name + "\U0001F600"));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
        (await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1)).ShouldBe(2);
    }

    [Fact]
    public async Task CloseAndItsRetry_OnARenamedCopy_AreRefused_AndChangeNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);

        // The row still names the database it was activated in; this database is now a copy under another name.
        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [DatabaseName] = [DatabaseName] + N'_origin';");
        string before = await ActivationAsync(db);

        await RefusedAsync(CloseNotTheRowsDatabase, () => CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2));
        await RefusedAsync(CloseNotTheRowsDatabase, () => CloseAsync(db, transition, RecoveryA, expected: 1));
        await RefusedAsync(CloseNotThisDatabase, () => CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2, databaseName: db.Name + "_origin"));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // The same retry where the row's DatabaseName differs from this database's name only in case, at the same length:
    // only the BIN2 comparison can refuse it, since the byte lengths agree (the "_origin" case above differs in length).
    [Fact]
    public async Task CloseRetry_WhenTheRowsDatabaseNameDiffersOnlyInCase_IsRefused_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        db.Name.ToUpperInvariant().ShouldNotBe(db.Name, "the test needs a database name with a lowercase letter");
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);

        await db.ExecuteAsync("UPDATE [unit].[Activation] SET [DatabaseName] = UPPER([DatabaseName]);");
        (await db.ScalarAsync<int>("SELECT DATALENGTH([DatabaseName]) FROM [unit].[Activation];")).ShouldBe(System.Text.Encoding.Unicode.GetByteCount(db.Name));
        string before = await ActivationAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);

        await RefusedAsync(CloseNotTheRowsDatabase, () => CloseAsync(db, transition, RecoveryA, expected: 1));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    // Bootstrap compares the activation row's DatabaseName with @databaseName (51030) before a retry is resolved, as close
    // does (51041): a restored or renamed copy keeps the row and the transition, so a retry with the copy's name must not
    // report the source's bootstrap as its own. The case-only change keeps the byte length, so only the BIN2 comparison
    // can refuse it.
    [Theory]
    [InlineData("[DatabaseName] + N'_origin'")]
    [InlineData("UPPER([DatabaseName])")]
    public async Task BootstrapRetry_WhenTheRowNamesAnotherDatabase_IsRefused_AndChangesNothing(string renamed)
    {
        await using TestDatabase db = await MigratedAsync();
        db.Name.ToUpperInvariant().ShouldNotBe(db.Name, "the case-only change needs a database name with a lowercase letter");
        Guid transition = Guid.NewGuid();
        (await BootstrapAsync(db, transition)).ShouldBe(1);

        // The row still names the database it was bootstrapped in; this database is now a copy under another name.
        await db.ExecuteAsync($"UPDATE [unit].[Activation] SET [DatabaseName] = {renamed};");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [DatabaseName] = DB_NAME() COLLATE Latin1_General_100_BIN2;")).ShouldBe(0);
        string before = await ActivationAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);

        await RefusedAsync(BootstrapNotTheRowsDatabase, () => BootstrapAsync(db, transition));
        await RefusedAsync(BootstrapNotTheRowsDatabase, () => BootstrapAsync(db, Guid.NewGuid()));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    [Fact]
    public async Task ASecondBootstrap_IsRefused_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid first = Guid.NewGuid();
        await BootstrapAsync(db, first);
        string before = await ActivationAsync(db);

        await RefusedAsync(AlreadyBootstrapped, () => BootstrapAsync(db, Guid.NewGuid()));
        await RefusedAsync(AlreadyBootstrapped, () => BootstrapAsync(db, Guid.NewGuid(), activationId: Guid.NewGuid()));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldHaveSingleItem().ShouldStartWith(first.ToString());
    }

    // Exclusive F on an empty table: with another session holding a shared key-range lock on the missing key, a bootstrap
    // waits at its first statement, requesting an exclusive range lock, before it has inserted anything.
    [Fact]
    public async Task Bootstrap_WaitsAtExclusiveF_BehindASharedKeyRangeLock_BeforeAnyInsert()
    {
        await using TestDatabase db = await MigratedAsync();
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await RunAsync(holder, holding, "SELECT COUNT(*) FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;");
        (await LocksAsync(db, await SessionAsync(holder, holding), "GRANT")).ShouldNotBeEmpty("the holder holds a lock on the activation table");

        await using var caller = new SqlConnection(db.ConnectionString);
        await caller.OpenAsync(Ct);
        await using SqlTransaction calling = (SqlTransaction)await caller.BeginTransactionAsync(Ct);
        short session = await SessionAsync(caller, calling);
        using var cancel = new CancellationTokenSource();
#pragma warning disable CA2025 // Drained in the finally below, before the connection and the transaction are disposed.
        Task<long?> bootstrap = ActivationProcedures.BootstrapAsync(caller, calling, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId, cancel.Token);
#pragma warning restore CA2025
        try
        {
            await ShouldWaitAtExclusiveFBehindAHolderAsync(db, session);
            (await LocksAsync(db, session, "GRANT")).ShouldBeEmpty("nothing is inserted before exclusive F is granted");
            bootstrap.IsCompleted.ShouldBeFalse();

            await holding.RollbackAsync(Ct);
            (await bootstrap).ShouldBe(1);
            await calling.CommitAsync(Ct);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(1);
        }
        finally
        {
            // A pending call must end before its transaction and connection are disposed, or the disposal fails and hides
            // the first failure.
            await ActivationProcedures.DrainAsync(bootstrap, cancel);
        }
    }

    // Exclusive F on the row: with another session holding shared F on the row's key (its mode is recorded), a close waits
    // at its first statement, requesting RangeX-X on that key, before it has changed anything.
    [Fact]
    public async Task Close_WaitsAtExclusiveF_BehindSharedF_BeforeAnyWrite()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);
        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using SqlTransaction holding = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await RunAsync(holder, holding, "SELECT [GateState] FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1;");
        (await LocksAsync(db, await SessionAsync(holder, holding), "GRANT")).ShouldNotBeEmpty("the holder holds shared F on the row");

        await using var caller = new SqlConnection(db.ConnectionString);
        await caller.OpenAsync(Ct);
        await using SqlTransaction calling = (SqlTransaction)await caller.BeginTransactionAsync(Ct);
        short session = await SessionAsync(caller, calling);
        using var cancel = new CancellationTokenSource();
#pragma warning disable CA2025 // Drained in the finally below, before the connection and the transaction are disposed.
        Task<long?> close = ActivationProcedures.CloseAsync(caller, calling, Guid.NewGuid(), Activation, RecoveryA, 1, db.Name, cancel.Token);
#pragma warning restore CA2025
        try
        {
            await ShouldWaitAtExclusiveFBehindAHolderAsync(db, session);
            (await LocksAsync(db, session, "GRANT")).ShouldBeEmpty("nothing is written before exclusive F is granted");
            close.IsCompleted.ShouldBeFalse();
            (await ActivationAsync(db)).ShouldBe(before);

            await holding.RollbackAsync(Ct);
            (await close).ShouldBe(2);
            await calling.CommitAsync(Ct);
            (await TransitionsAsync(db)).Count.ShouldBe(2);
        }
        finally
        {
            await ActivationProcedures.DrainAsync(close, cancel);
        }
    }

    [Fact]
    public async Task ConcurrentBootstraps_LeaveExactlyOneRow_AndOneTransition()
    {
        await using TestDatabase db = await MigratedAsync();

        Task<long?>[] calls =
        [
            .. Enumerable.Range(0, 8).Select(_ => Task.Run(() => ActivationProcedures.InTransactionAsync(
                db.ConnectionString,
                (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId)))),
        ];
        await Task.WhenAll(calls.Select(call => call.ContinueWith(_ => { }, TaskScheduler.Default)));

        calls.Count(call => call.IsCompletedSuccessfully).ShouldBe(1);
        foreach (Task<long?> refused in calls.Where(call => !call.IsCompletedSuccessfully))
        {
            // The refusal, or the deadlock victim of a race the lock order resolves; never a second row.
            refused.Exception!.InnerException.ShouldBeOfType<SqlException>().Number.ShouldBeOneOf([AlreadyBootstrapped, 1205]);
        }

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(1);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ABootstrapRetry_WithTheSameTransition_ReturnsTheOriginalOutcome_AndChangesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await BootstrapAsync(db, transition);
        await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1);
        string before = await ActivationAsync(db);

        (await BootstrapAsync(db, transition)).ShouldBe(1);

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    // The header's retry table, one argument changed at a time against a successful bootstrap that later transitions
    // followed: bound arguments and checked ones are refused, and the unchanged retry returns the original outcome. A new
    // transition id is a new call, refused because the activation exists. The key id is compared with the row's, which
    // bootstrap installed and nothing changes, so a retry with another valid key id, case-only included, is refused.
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("transitionId", AlreadyBootstrapped)]
    [InlineData("activationId", BootstrapTransitionMismatch)]
    [InlineData("databaseName", WrongDatabase)]
    [InlineData("keyId", BootstrapTransitionMismatch)]
    [InlineData("keyId case only", BootstrapTransitionMismatch)]
    public async Task ABootstrapRetry_WithOneArgumentChanged_IsTreatedAsTheHeaderDocuments(string changed, int refusal)
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        (await BootstrapAsync(db, transition)).ShouldBe(1);
        await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1);
        string before = await ActivationAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);

        Task<long?> Retry() => changed switch
        {
            "transitionId" => BootstrapAsync(db, Guid.NewGuid()),
            "activationId" => BootstrapAsync(db, transition, activationId: Guid.NewGuid()),
            "databaseName" => BootstrapAsync(db, transition, databaseName: db.Name + " "),
            "keyId" => BootstrapAsync(db, transition, keyId: "federation-identity.2"),
            "keyId case only" => BootstrapAsync(db, transition, keyId: LedgerFixture.KeyId.ToUpperInvariant()),
            _ => BootstrapAsync(db, transition),
        };

        if (refusal == 0)
        {
            (await Retry()).ShouldBe(1);
        }
        else
        {
            await RefusedAsync(refusal, Retry, changed);
        }

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    // The header's retry table for close, one argument changed at a time against a successful close that another close
    // followed: the activation and the recovery are bound by the recorded transition, the database name is checked first,
    // and the expected version is deliberately not compared, because the recorded GateVersion already fixes the outcome.
    // A new transition id is a new call, refused by the compare-and-set.
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("transitionId", VersionMismatch)]
    [InlineData("activationId", CloseTransitionMismatch)]
    [InlineData("recoveryId", CloseTransitionMismatch)]
    [InlineData("expectedGateVersion", 0)]
    [InlineData("databaseName", CloseNotThisDatabase)]
    public async Task ACloseRetry_WithOneArgumentChanged_IsTreatedAsTheHeaderDocuments(string changed, int refusal)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();
        (await CloseAsync(db, transition, RecoveryA, expected: 1)).ShouldBe(2);
        await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2);
        string before = await ActivationAsync(db);
        IReadOnlyList<string> history = await TransitionsAsync(db);

        Task<long?> Retry() => changed switch
        {
            "transitionId" => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1),
            "activationId" => CloseAsync(db, transition, RecoveryA, expected: 1, activationId: Guid.NewGuid()),
            "recoveryId" => CloseAsync(db, transition, Guid.NewGuid(), expected: 1),
            "expectedGateVersion" => CloseAsync(db, transition, RecoveryA, expected: 3),
            "databaseName" => CloseAsync(db, transition, RecoveryA, expected: 1, databaseName: db.Name.ToUpperInvariant()),
            _ => CloseAsync(db, transition, RecoveryA, expected: 1),
        };

        if (refusal == 0)
        {
            (await Retry()).ShouldBe(2);
        }
        else
        {
            await RefusedAsync(refusal, Retry, changed);
        }

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).ShouldBe(history);
    }

    [Fact]
    public async Task ABootstrapRetry_ThatDoesNotMatchTheRecordedTransitionExactly_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await BootstrapAsync(db, transition);
        Guid closeTransition = Guid.NewGuid();
        await CloseAsync(db, closeTransition, RecoveryA, expected: 1);

        // Another activation under the same TransitionId, and a TransitionId recorded for a Close.
        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, transition, activationId: Guid.NewGuid()));
        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, closeTransition));
        (await TransitionsAsync(db)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ABootstrapRetry_AgainstATransitionRecordedWithEvidence_IsRefused()
    {
        // A NULL digest matches only a NULL: a Bootstrap row carrying a digest is not this call's transition.
        await using TestDatabase db = await MigratedAsync();
        Guid transition = Guid.NewGuid();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (@t, 1, 'Bootstrap', NULL, @a, CONVERT(binary(32), REPLICATE(CHAR(51), 32)));",
            new SqlParameter("@t", transition),
            new SqlParameter("@a", Activation));

        await RefusedAsync(BootstrapTransitionMismatch, () => BootstrapAsync(db, transition));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);
    }

    [Fact]
    public async Task Close_AfterBootstrap_SetsEveryGateColumn_AndRecordsOneCloseTransition()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();

        (await CloseAsync(db, transition, RecoveryA, expected: 1)).ShouldBe(2);

        (await ActivationAsync(db)).ShouldBe(
            $"{Activation}|{db.Name}|Closed|2|0|{LedgerFixture.KeyId}|pins:NULL|recovery:{RecoveryA}/1|approval:NULL|predecessor:NULL|incarnation:platform");
        (await TransitionsAsync(db))[1].ShouldBe($"{transition}|2|Close|{Activation}|{RecoveryA}|NULL");
    }

    [Fact]
    public async Task Close_OfAnOpenGate_ClosesIt_AndClearsTheApproval()
    {
        await using TestDatabase db = await MigratedAsync();
        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
        long version = await db.ScalarAsync<long>("SELECT [GateVersion] FROM [unit].[Activation];");
        Guid transition = Guid.NewGuid();

        (await CloseAsync(db, transition, RecoveryA, expected: version)).ShouldBe(version + 1);

        (await db.ColumnAsync(
            "SELECT CONCAT([GateState], '|', [GateVersion], '|', LOWER(CONVERT(varchar(36), [ActiveRecoveryId])), '|', [RecoveryPhase], '|', CASE WHEN [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL THEN 'NULL' ELSE 'set' END, '|', CASE WHEN [RegistryVersion] IS NOT NULL AND [SealKeyFloor] IS NOT NULL THEN 'pinned' ELSE 'unpinned' END) FROM [unit].[Activation];"))
            .ShouldBe([$"Closed|{version + 1}|{RecoveryA}|1|NULL|pinned"]);
        (await TransitionsAsync(db)).ShouldBe([$"{transition}|{version + 1}|Close|{Activation}|{RecoveryA}|NULL"]);
    }

    [Theory]
    [InlineData("transition")]
    [InlineData("activation")]
    [InlineData("recovery")]
    public async Task Close_WithAnAllZeroId_IsRefused(string id)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(
            CloseArguments,
            () => CloseAsync(
                db,
                id == "transition" ? Guid.Empty : Guid.NewGuid(),
                id == "recovery" ? Guid.Empty : RecoveryA,
                expected: 1,
                activationId: id == "activation" ? Guid.Empty : Activation));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(2L)]
    public async Task Close_WithAnotherExpectedGateVersion_IsRefused_AndChangesNothing(long expected)
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(VersionMismatch, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Close_OfAnotherActivation_OrWithNoRow_OrOutsideATransaction_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        await RefusedAsync(NoActivation, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 0));
        await BootstrapAsync(db, Guid.NewGuid());
        string before = await ActivationAsync(db);

        await RefusedAsync(WrongActivation, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1, activationId: Guid.NewGuid()));
        await using (var connection = new SqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await RefusedAsync(CloseOutsideTransaction, () => ActivationProcedures.CloseAsync(connection, null, Guid.NewGuid(), Activation, RecoveryA, 1, db.Name));
        }

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(1);
    }

    // S4.2: a new RecoveryId replaces the active one under exclusive F; a recovery id already recorded, including a
    // superseded one, never closes again.
    [Fact]
    public async Task Close_UnderANewRecovery_ReplacesTheActiveOne_AndASupersededRecoveryCannotCloseAgain()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        await CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 1);

        (await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2)).ShouldBe(3);
        (await db.ScalarAsync<Guid>("SELECT [ActiveRecoveryId] FROM [unit].[Activation];")).ShouldBe(RecoveryB);

        string before = await ActivationAsync(db);
        await RefusedAsync(RecoveryRecorded, () => CloseAsync(db, Guid.NewGuid(), RecoveryA, expected: 3));
        await RefusedAsync(RecoveryRecorded, () => CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 3));
        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    // A lost reply: the retry returns the recorded outcome even after another transition took the next version, and is
    // never resolved by GateVersion.
    [Fact]
    public async Task ACloseRetry_WithTheSameTransition_ReturnsTheOriginalOutcome_AfterTheVersionMoved()
    {
        await using TestDatabase db = await MigratedAsync();
        await BootstrapAsync(db, Guid.NewGuid());
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);
        await CloseAsync(db, Guid.NewGuid(), RecoveryB, expected: 2);
        string before = await ActivationAsync(db);

        (await CloseAsync(db, transition, RecoveryA, expected: 1)).ShouldBe(2);
        (await CloseAsync(db, transition, RecoveryA, expected: 3)).ShouldBe(2);

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task ACloseRetry_ThatDoesNotMatchTheRecordedTransitionExactly_IsRefused()
    {
        await using TestDatabase db = await MigratedAsync();
        Guid bootstrap = Guid.NewGuid();
        await BootstrapAsync(db, bootstrap);
        Guid transition = Guid.NewGuid();
        await CloseAsync(db, transition, RecoveryA, expected: 1);
        Guid withEvidence = Guid.NewGuid();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (@t, 50, 'Close', @r, @a, CONVERT(binary(32), REPLICATE(CHAR(51), 32)));",
            new SqlParameter("@t", withEvidence),
            new SqlParameter("@r", RecoveryB),
            new SqlParameter("@a", Activation));
        string before = await ActivationAsync(db);

        // Another recovery, another activation, a Bootstrap's TransitionId, and a recorded digest against this NULL one.
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, transition, RecoveryB, expected: 2));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, transition, RecoveryA, expected: 2, activationId: Guid.NewGuid()));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, bootstrap, RecoveryA, expected: 2));
        await RefusedAsync(CloseTransitionMismatch, () => CloseAsync(db, withEvidence, RecoveryB, expected: 2));

        (await ActivationAsync(db)).ShouldBe(before);
        (await TransitionsAsync(db)).Count.ShouldBe(3);
    }

    /// <summary>
    /// The recovery identity bootstraps and closes with EXECUTE on the two procedures, reaching both tables by ownership
    /// chaining, and reads [unit].[Activation] (SELECT, for the GateVersion hint) and nothing else: it cannot read the
    /// transitions or the publication, or write any of the three. The runtime, under its documented grants, and the
    /// publisher, with none yet, cannot EXECUTE either procedure.
    /// </summary>
    [Fact]
    public async Task OnlyTheRecoveryIdentity_CanExecuteBootstrapAndClose()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [gate_recovery] WITH PASSWORD = '{Password}';
            GRANT EXECUTE ON OBJECT::[unit].[BootstrapActivation] TO [gate_recovery];
            GRANT EXECUTE ON OBJECT::[unit].[CloseActivation] TO [gate_recovery];
            GRANT SELECT ON OBJECT::[unit].[Activation] TO [gate_recovery];
            CREATE USER [gate_publisher] WITH PASSWORD = '{Password}';
            CREATE USER [gate_runtime] WITH PASSWORD = '{Password}';
            {RuntimeGrants("gate_runtime")}
            """);

        foreach (string denied in new[] { "gate_runtime", "gate_publisher" })
        {
            string connectionString = db.ConnectionStringFor(denied, Password);
            SqlException bootstrap = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
                connectionString, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId)));
            bootstrap.Number.ShouldBe(PermissionDenied, denied);
            SqlException close = await Should.ThrowAsync<SqlException>(() => ActivationProcedures.InTransactionAsync(
                connectionString, (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Activation, RecoveryA, 0, db.Name)));
            close.Number.ShouldBe(PermissionDenied, denied);
        }

        string recovery = db.ConnectionStringFor("gate_recovery", Password);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.BootstrapAsync(connection, transaction, Guid.NewGuid(), Activation, db.Name, LedgerFixture.KeyId))).ShouldBe(1);
        (await ActivationProcedures.InTransactionAsync(
            recovery, (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Activation, RecoveryA, 1, db.Name))).ShouldBe(2);

        await using var direct = new SqlConnection(recovery);
        await direct.OpenAsync(Ct);
        await Should.NotThrowAsync(() => TestDatabase.ExecuteAsync(direct, "SELECT [GateVersion] FROM [unit].[Activation];"));
        foreach (string write in new[]
        {
            "SELECT COUNT(*) FROM [unit].[GateTransition];",
            "SELECT COUNT(*) FROM [unit].[Publication];",
            "UPDATE [unit].[Activation] SET [GateVersion] = 9;",
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (NEWID(), N'x', 'Closed', 0, 'k');",
            "DELETE FROM [unit].[Activation];",
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 9, 'Bootstrap', NULL, NEWID(), NULL);",
            "UPDATE [unit].[GateTransition] SET [Kind] = 'Close';",
            "DELETE FROM [unit].[GateTransition];",
            "INSERT INTO [unit].[Publication] ([ActivationId], [Watermark]) VALUES (NEWID(), 0);",
            "UPDATE [unit].[Publication] SET [Watermark] = 0;",
            "DELETE FROM [unit].[Publication];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(direct, write), write);
            error.Number.ShouldBe(PermissionDenied, write);
        }
    }

    // The runtime identity's documented grants (docs/vnext/placement-sql.md, "Permission sets"), for a grants test.
    internal static string RuntimeGrants(string user) =>
        $"""
        GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{user}];
        GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{user}];
        GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{user}];
        GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{user}];
        GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [{user}];
        GRANT SELECT ON OBJECT::[unit].[Activation] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{user}];
        GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{user}];
        GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [{user}];
        GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [{user}];
        GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[placement].[Assignment] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[placement].[Identity] TO [{user}];
        GRANT UPDATE ([State]) ON OBJECT::[placement].[Identity] TO [{user}];
        GRANT SELECT, INSERT ON OBJECT::[placement].[CreatePair] TO [{user}];
        GRANT SELECT ON OBJECT::[placement].[CatalogCounter] TO [{user}];
        GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{user}];
        """;

    private static async Task RefusedAsync(int number, Func<Task> call, string? because = null)
    {
        SqlException error = await Should.ThrowAsync<SqlException>(call, because);
        error.Number.ShouldBe(number, because);
    }

    private static Task<long?> BootstrapAsync(TestDatabase db, Guid transitionId, Guid? activationId = null, string? databaseName = null, string keyId = LedgerFixture.KeyId) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.BootstrapAsync(
                connection, transaction, transitionId, activationId ?? Activation, databaseName ?? db.Name, keyId));

    private static Task<long?> CloseAsync(TestDatabase db, Guid transitionId, Guid recoveryId, long expected, Guid? activationId = null, string? databaseName = null) =>
        ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, transitionId, activationId ?? Activation, recoveryId, expected, databaseName ?? db.Name));

    private static async Task NothingWrittenAsync(TestDatabase db)
    {
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);
        (await TransitionsAsync(db)).ShouldBeEmpty();
    }

    // ActivationId|DatabaseName|GateState|GateVersion|PublishedWatermark|KeyId, then the gate's column groups; the
    // incarnation reads "platform" when it equals what the procedure observes.
    private static async Task<string> ActivationAsync(TestDatabase db) =>
        (await db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                [DatabaseName] COLLATE Latin1_General_100_BIN2, '|',
                CONVERT(nvarchar(16), [GateState]) COLLATE Latin1_General_100_BIN2, '|', [GateVersion], '|',
                [PublishedWatermark], '|', CONVERT(nvarchar(64), [KeyId]) COLLATE Latin1_General_100_BIN2, '|',
                'pins:', CASE WHEN [RegistryVersion] IS NULL AND [PolicyVersion] IS NULL AND [TopologyGeneration] IS NULL AND [SealKeyFloor] IS NULL THEN 'NULL' ELSE 'set' END, '|',
                'recovery:', COALESCE(LOWER(CONVERT(varchar(36), [ActiveRecoveryId])) + '/' + CONVERT(varchar(3), [RecoveryPhase]), 'NULL'), '|',
                'approval:', CASE WHEN [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL THEN 'NULL' ELSE 'set' END, '|',
                'predecessor:', COALESCE(LOWER(CONVERT(varchar(36), [PredecessorActivationId])), 'NULL'), '|',
                'incarnation:', CASE
                    WHEN [IncarnationServer] = CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))
                        AND DATALENGTH([IncarnationServer]) = DATALENGTH(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')))
                        AND [IncarnationCreated] = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID())
                    THEN 'platform' ELSE 'other' END)
            FROM [unit].[Activation];
            """)).ShouldHaveSingleItem();

    // TransitionId|GateVersion|Kind|ActivationId|RecoveryId|EvidenceDigest, in GateVersion order.
    private static Task<IReadOnlyList<string>> TransitionsAsync(TestDatabase db) =>
        db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [TransitionId])), '|', [GateVersion], '|', [Kind], '|', LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [RecoveryId])), 'NULL'), '|', COALESCE(CONVERT(varchar(64), [EvidenceDigest], 2), 'NULL'))
            FROM [unit].[GateTransition]
            ORDER BY [GateVersion];
            """);

    // The KEY lock modes the session holds or waits for on the activation table, by request status.
    internal static Task<IReadOnlyList<string>> LocksAsync(TestDatabase db, short session, string status) =>
        db.ColumnAsync(
            """
            SELECT l.[request_mode] FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.[resource_type] = 'KEY' AND l.[resource_database_id] = DB_ID() AND p.[object_id] = OBJECT_ID(N'[unit].[Activation]')
              AND l.[request_session_id] = @session AND l.[request_status] = @status;
            """,
            new SqlParameter("@session", session),
            new SqlParameter("@status", status));

    // The modes other sessions hold, granted, on the very KEY resource the session waits for: who blocks it, and how.
    internal static Task<IReadOnlyList<string>> BlockingModesAsync(TestDatabase db, short session) =>
        db.ColumnAsync(
            """
            SELECT g.[request_mode] FROM sys.dm_tran_locks w
            JOIN sys.dm_tran_locks g
              ON g.[resource_type] = w.[resource_type] AND g.[resource_database_id] = w.[resource_database_id]
             AND g.[resource_associated_entity_id] = w.[resource_associated_entity_id] AND g.[resource_description] = w.[resource_description]
             AND g.[request_status] = 'GRANT' AND g.[request_session_id] <> w.[request_session_id]
            WHERE w.[resource_type] = 'KEY' AND w.[resource_database_id] = DB_ID()
              AND w.[request_session_id] = @session AND w.[request_status] = 'WAIT';
            """,
            new SqlParameter("@session", session));

    // Exclusive F behind a shared lock, as SQL Server records it: the first read's (XLOCK, HOLDLOCK, ROWLOCK) is
    // serializable, so even its equality seek requests RangeX-X, an exclusive lock on the key plus its gap, which costs
    // nothing in a one-row table. The call must be WAITING for it behind a lock another session holds, granted, on that
    // same key. The holder's mode is recorded, not assumed (S, RangeS-S or another shared mode all conflict with
    // RangeX-X), and it is reported in every assertion message.
    internal static async Task ShouldWaitAtExclusiveFBehindAHolderAsync(TestDatabase db, short session)
    {
        string requested = await WaitForLockRequestAsync(db, session);
        IReadOnlyList<string> holders = await BlockingModesAsync(db, session);
        string recorded = $"requested {requested} (WAIT); held by other sessions on the same key: [{string.Join(", ", holders)}]";
        requested.ShouldBe("RangeX-X", recorded);
        holders.ShouldNotBeEmpty(recorded);
    }

    // Waits until the session is blocked on a KEY lock on the activation table and returns the mode it requests: the
    // observed state, not elapsed time.
    internal static async Task<string> WaitForLockRequestAsync(TestDatabase db, short session)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            IReadOnlyList<string> waiting = await LocksAsync(db, session, "WAIT");
            if (waiting.Count > 0)
            {
                return waiting.ShouldHaveSingleItem();
            }

            deadline.Elapsed.ShouldBeLessThan(Long, "the call should wait at exclusive F");
            await Task.Delay(50, Ct);
        }
    }

    internal static async Task<short> SessionAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = new SqlCommand("SELECT CONVERT(smallint, @@SPID);", connection, transaction);
        return (short)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task RunAsync(SqlConnection connection, SqlTransaction transaction, string statement)
    {
#pragma warning disable CA2100 // The statement is one of this class's literals.
        await using var command = new SqlCommand(statement, connection, transaction);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        return db;
    }
}
