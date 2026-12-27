using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The <c>unit</c> and <c>ledger</c> sets against a real SQL Server (A3.1): they migrate and verify, the ledger refuses a
/// second claim for the same L, its replay facts are stored sealed and a tampered envelope is refused, no raw value lands
/// in any column, and the runtime identity can do exactly the documented DML.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container, not Azure SQL failover, restore or Entra identities; see
/// docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class LedgerTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const string Runtime = "ledger_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly TestReplayFactProtector Facts = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreshDatabase_AppliesTheUnitAndLedgerSets_AndVerifies()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync();

        IReadOnlyList<string> applied = await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);

        applied.ShouldBe(
        [
            "control/0001_control_schema", "control/0002_schema_migration",
            "unit/0001_unit_schema", "unit/0002_activation",
            "ledger/0001_ledger_schema", "ledger/0002_intent",
        ]);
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

        (await ledger.TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();
        LedgerRecord? record = await ledger.ReadAsync(fixture.LedgerKey, Ct);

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
        (await ledger.ReadAsync(new LedgerFixture("absent").LedgerKey, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task ASecondClaimForTheSameLedgerKey_IsRefused_AndWritesNothing()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        var ledger = Ledger(db.ConnectionString);
        (await ledger.TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();
        string before = await RowsAsync(db);

        // The same L under a new admission, as a concurrent or retried admission would produce.
        LedgerIntent retry = IntentWithNewAdmission(fixture);

        (await ledger.TryClaimAsync(retry, Ct)).ShouldBeFalse();
        (await RowsAsync(db)).ShouldBe(before);
        (await ledger.ReadAsync(fixture.LedgerKey, Ct))!.Binding.AdmissionId.ShouldBe(fixture.AdmissionId);
    }

    [Fact]
    public async Task ConcurrentClaimsForOneLedgerKey_CreateExactlyOneRecord()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        var ledger = Ledger(db.ConnectionString);

        bool[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ledger.TryClaimAsync(IntentWithNewAdmission(fixture), Ct)));

        results.Count(created => created).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(1);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(fixture.Identities.Length);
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
        (await ledger.TryClaimAsync(first.Intent(), Ct)).ShouldBeTrue();
        (await ledger.TryClaimAsync(second.Intent(), Ct)).ShouldBeTrue();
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

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(first.LedgerKey, Ct));
        (await ledger.ReadAsync(second.LedgerKey, Ct)).ShouldNotBeNull();
    }

    // The barrier stores each exact identity as its identity lock's Keyed value, the one persisted index key.
    [Fact]
    public async Task AClaim_StoresEachIdentityAsItsIdentityLockKeyed()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();

        (await Ledger(db.ConnectionString).TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();

        (await db.ColumnAsync("SELECT LOWER(CONVERT(varchar(64), [IdentityKey], 2)) FROM [ledger].[OperationIdentity];"))
            .ShouldBe([LedgerFixture.Keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(fixture.Identities[0])).Keyed]);
    }

    /// <summary>
    /// A claim enlisted in a unit records an effective change before it writes. A3.2 cannot seal one, so the unit's commit
    /// is refused and nothing commits: the claim can never ride a unit's transaction as a unit with no effective change.
    /// </summary>
    [Fact]
    public async Task AClaimThroughAUnit_Is503_AndNothingCommits()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        bool claimed = false;

        SqlPlacementUnits units = await UnitsAsync(db);
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync<int>(UnitLocks, async (unit, token) =>
        {
            claimed = await ledger.TryClaimAsync(fixture.Intent(), unit, token);
            await unit.CommitAsync([], token);
            return 0;
        }, Ct));

        claimed.ShouldBeTrue("the claim was written in the unit's transaction");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    /// <summary>
    /// A session with NOCOUNT ON reports no row counts, so a skipped insert cannot be told apart by its count. The claim
    /// decides by the row it actually inserted: a second claim for the same L, in a unit whose session has NOCOUNT ON,
    /// reports that L already has a record.
    /// </summary>
    [Fact]
    public async Task ASecondClaim_OnASessionWithNocountOn_ReportsTheExistingRecord()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        (await ledger.TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();
        string before = await RowsAsync(db);
        bool? second = null;

        SqlPlacementUnits units = await UnitsAsync(db);
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync<int>(UnitLocks, async (unit, token) =>
        {
            await SetOnUnitSessionAsync(unit, "SET NOCOUNT ON;", token);
            second = await ledger.TryClaimAsync(IntentWithNewAdmission(fixture, [AnotherIdentity]), unit, token);
            await unit.CommitAsync([], token);
            return 0;
        }, Ct));

        second.ShouldBe(false);
        (await RowsAsync(db)).ShouldBe(before);
    }

    /// <summary>
    /// SET ROWCOUNT 1 on the claim's session silently truncates the two-row identity insert. The claim checks what it
    /// actually wrote and fails, dooming its unit; a fresh connection finds neither the intent nor any identity.
    /// </summary>
    [Fact]
    public async Task ARowcountOnTheClaimSession_FailsTheClaim_AndNothingCommits()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        LedgerIntent twoIdentities = IntentWithNewAdmission(fixture, [fixture.Identities[0], AnotherIdentity]);
        Exception? claimFailure = null;

        SqlPlacementUnits units = await UnitsAsync(db);
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.RunAsync<int>(UnitLocks, async (unit, token) =>
        {
            await SetOnUnitSessionAsync(unit, "SET ROWCOUNT 1;", token);
            claimFailure = await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.TryClaimAsync(twoIdentities, unit, token));
            throw claimFailure;
        }, Ct));

        claimFailure.ShouldNotBeNull();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
    }

    // A read truncated by the session's ROWCOUNT is refused, never returned as a smaller identity set: the stored identities
    // must be exactly the ones the sealed facts recompute.
    [Fact]
    public async Task ARowcountOnTheReadSession_IsRefused_AsUnavailable()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        SqlMutationLedger ledger = Ledger(db.ConnectionString);
        (await ledger.TryClaimAsync(IntentWithNewAdmission(fixture, [fixture.Identities[0], AnotherIdentity]), Ct)).ShouldBeTrue();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(2);
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await TestDatabase.ExecuteAsync(connection, "SET ROWCOUNT 1;");

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.LedgerKey, connection, transaction: null, Ct));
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

        await Should.ThrowAsync<ArgumentException>(() => Ledger(db.ConnectionString).TryClaimAsync(foreign, Ct));

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[Intent];")).ShouldBe(0);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [ledger].[OperationIdentity];")).ShouldBe(0);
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
        (await ledger.TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();

        await db.ExecuteAsync(tamper);

        await Should.ThrowAsync<PlacementUnavailableException>(() => ledger.ReadAsync(fixture.LedgerKey, Ct));
    }

    [Fact]
    public async Task NoRawIdempotencyKeyCallerResourceIdOrBody_LandsInAnyColumn()
    {
        await using TestDatabase db = await MigratedAsync();
        var fixture = new LedgerFixture();
        (await Ledger(db.ConnectionString).TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();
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
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[control] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [{Runtime}];
            GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [{Runtime}];
            """);
        string runtime = db.ConnectionStringFor(Runtime, Password);
        var fixture = new LedgerFixture();
        var ledger = Ledger(runtime);

        await PlacementSchema.VerifyAsync(runtime, Ct);
        (await ledger.TryClaimAsync(fixture.Intent(), Ct)).ShouldBeTrue();
        (await ledger.ReadAsync(fixture.LedgerKey, Ct)).ShouldNotBeNull();
        await using var connection = new SqlConnection(runtime);
        await connection.OpenAsync(Ct);

        // A3.1 has no runtime reader of the activation row; A3.2's fence F is the first and adds SELECT on it.
        foreach (string statement in new[]
        {
            "SELECT COUNT(*) FROM [unit].[Activation];",
            "UPDATE [ledger].[Intent] SET [State] = 'Unknown';",
            "DELETE FROM [ledger].[Intent];",
            "DELETE FROM [ledger].[OperationIdentity];",
            "UPDATE [ledger].[OperationIdentity] SET [AdmissionId] = NEWID();",
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (NEWID(), N'x', 'Closed', 0, 'k');",
            "UPDATE [unit].[Activation] SET [PublishedWatermark] = 1;",
            "DELETE FROM [control].[SchemaMigration];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBe(PermissionDenied, statement);
        }

        await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, "CREATE TABLE [ledger].[Extra] ([Id] int NOT NULL);"));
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

    private const string UnitKeyId = "federation-key-1";

    private static readonly Guid UnitActivation = Guid.Parse("7c1d9e2a-4b3f-4e8a-9c6d-1f2e3a4b5c6d");

    private static PlacementLockSet UnitLocks { get; } =
        PlacementLockSet.Create([PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('1', 64), UnitKeyId)]);

    // Opens units on this database: the activation row the unit of work's fence F requires, then the unit opener.
    private static async Task<SqlPlacementUnits> UnitsAsync(TestDatabase db)
    {
        await db.ExecuteAsync(
            "IF NOT EXISTS (SELECT 1 FROM [unit].[Activation]) INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), 'Open', 0, @keyId);",
            new SqlParameter("@activation", UnitActivation),
            new SqlParameter("@keyId", UnitKeyId));
        return new SqlPlacementUnits(db.ConnectionString, db.Name, UnitActivation, UnitKeyId, TimeSpan.FromSeconds(60));
    }

    private static async Task SetOnUnitSessionAsync(ISqlUnitContext unit, string setting, CancellationToken token)
    {
        SqlCommand command = setting switch
        {
            "SET NOCOUNT ON;" => new SqlCommand("SET NOCOUNT ON;", unit.Connection, unit.Transaction),
            "SET ROWCOUNT 1;" => new SqlCommand("SET ROWCOUNT 1;", unit.Connection, unit.Transaction),
            _ => throw new ArgumentOutOfRangeException(nameof(setting)),
        };
        await using (command)
        {
            await command.ExecuteNonQueryAsync(token);
        }
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        return db;
    }

    private static bool Contains(byte[] value, byte[] needle) => value.AsSpan().IndexOf(needle) >= 0;

    private static SqlMutationLedger Ledger(string connectionString, IReplayFactProtector? protector = null) =>
        new SqlMutationLedger(connectionString, LedgerFixture.Federation, LedgerFixture.Keys, protector ?? Facts);

    private static QualifiedIdentity AnotherIdentity { get; } =
        new(ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse("another-identity"));

    private static LedgerIntent IntentWithNewAdmission(LedgerFixture fixture, QualifiedIdentity[]? identities = null)
    {
        Guid admission = Guid.NewGuid();
        QualifiedIdentity[] frozen = identities ?? fixture.Identities;
        return LedgerIntent.Create(
            LedgerFixture.Federation,
            new AdmissionBinding(fixture.LedgerKey, admission, fixture.Fingerprint, fixture.Target, frozen),
            fixture.Facts(admissionId: admission, identities: frozen),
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
        return LedgerIntent.Create(federation, new AdmissionBinding(ledgerKey, fixture.AdmissionId, fingerprint, fixture.Target, fixture.Identities), facts, keys);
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
