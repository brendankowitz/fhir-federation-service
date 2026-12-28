using Ignixa.Federation.Core.UnitTests.Ledger;
using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The activation gate's schema (<c>unit/0004_activation_gate</c>, vNext A3.4a) against a real SQL Server. The migration
/// closes an <c>Open</c> activation with one <c>MigrationClose</c> transition, leaves a <c>Closed</c> one and an empty
/// table unchanged, and from then on <c>CK_Activation_Open</c> refuses an <c>Open</c> row unless every pin, the seal key
/// floor, the incarnation and a live approval are present and no recovery is active. A migrated database stays
/// <c>Closed</c> until A3.4c's reopen.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class ActivationGateTests(SqlServerContainer sql)
{
    private const int ConstraintViolation = 547;
    private const string GateScript = "unit/0004_activation_gate";

    private static readonly Guid Activation = Guid.Parse("8d2e4f61-3a5b-4c7d-9e0f-1a2b3c4d5e6f");

    // A valid value for each paired column, as SQL.
    private static readonly Dictionary<string, string> PairedValues = new(StringComparer.Ordinal)
    {
        ["ActiveRecoveryId"] = "NEWID()",
        ["RecoveryPhase"] = "1",
        ["ApprovalId"] = "NEWID()",
        ["ApprovalDigest"] = "CONVERT(binary(32), REPLICATE(CHAR(34), 32))",
        ["IncarnationServer"] = "N'placement-sql-tests'",
        ["IncarnationCreated"] = "CONVERT(datetime, '2026-01-01T00:00:00', 126)",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The unit scripts from the gate's on, which an upgrade from before the gate applies.
    private static IEnumerable<string> FromTheGate =>
        MigrationCatalog.Default.Sets.Single(set => set.Name == "unit").Scripts.Select(script => script.Id).SkipWhile(id => id != GateScript);

    // Every production script but the gate's: the database an upgrade to A3.4a starts from.
    internal static MigrationCatalog BeforeTheGate => new(
        [
            .. MigrationCatalog.Default.Sets.Select(set => set.Name == "unit"
                ? new MigrationSet(set.Name, [.. set.Scripts.TakeWhile(script => script.Id != GateScript)])
                : set),
        ],
        manifest: null);

    [Fact]
    public async Task Migrating_AnOpenActivation_ClosesIt_WithOneMigrationCloseTransition()
    {
        await using TestDatabase db = await BeforeTheGateAsync();
        await OpenActivation.InsertBeforeTheGateAsync(db, Activation, LedgerFixture.KeyId);

        (await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct)).ShouldBe(FromTheGate);

        (await ActivationAsync(db)).ShouldBe($"{Activation}|Closed|1|7|{LedgerFixture.KeyId}|True");
        (await TransitionsAsync(db)).ShouldBe([$"1|MigrationClose|{Activation}|NULL|NULL"]);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Publication];")).ShouldBe(0);
        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);

        // Closed until A3.4c: the migrated row has no pins, floor, incarnation or approval, so it cannot be reopened.
        await RefusedByTheGateCheckAsync(() => OpenActivation.ReopenAsync(db));
    }

    [Fact]
    public async Task Migrating_AClosedActivation_ChangesItNot_AndRecordsNoTransition()
    {
        await using TestDatabase db = await BeforeTheGateAsync();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), 'Closed', 7, @keyId);",
            new SqlParameter("@activation", Activation),
            new SqlParameter("@keyId", LedgerFixture.KeyId));

        (await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct)).ShouldBe(FromTheGate);

        (await ActivationAsync(db)).ShouldBe($"{Activation}|Closed|0|7|{LedgerFixture.KeyId}|True");
        (await TransitionsAsync(db)).ShouldBeEmpty();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Publication];")).ShouldBe(0);
    }

    [Fact]
    public async Task Migrating_WithNoActivation_WritesNoRow()
    {
        await using TestDatabase db = await BeforeTheGateAsync();

        (await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct)).ShouldBe(FromTheGate);

        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);
        (await TransitionsAsync(db)).ShouldBeEmpty();
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Publication];")).ShouldBe(0);
    }

    // [unit].[CloseActivation] on rows an upgrade leaves: a pre-gate Closed row stays at GateVersion 0, and a pre-gate Open
    // row is closed by the migration at GateVersion 1. Neither has an incarnation, pins, floor, approval or predecessor;
    // the close keeps every one of them NULL, sets the recovery, and records the Close after the history it finds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_OnAnUpgradedPreGateRow_Succeeds_AndKeepsItsNullColumns(bool wasOpen)
    {
        await using TestDatabase db = await BeforeTheGateAsync();
        if (wasOpen)
        {
            await OpenActivation.InsertBeforeTheGateAsync(db, Activation, LedgerFixture.KeyId);
        }
        else
        {
            await db.ExecuteAsync(
                "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), 'Closed', 7, @keyId);",
                new SqlParameter("@activation", Activation),
                new SqlParameter("@keyId", LedgerFixture.KeyId));
        }

        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        long version = wasOpen ? 1 : 0;
        IReadOnlyList<string> upgraded = await TransitionsAsync(db);
        upgraded.ShouldBe(wasOpen ? [$"1|MigrationClose|{Activation}|NULL|NULL"] : []);
        (await ActivationAsync(db)).ShouldBe($"{Activation}|Closed|{version}|7|{LedgerFixture.KeyId}|True");

        Guid recovery = Guid.NewGuid();
        (await ActivationProcedures.InTransactionAsync(
            db.ConnectionString,
            (connection, transaction) => ActivationProcedures.CloseAsync(connection, transaction, Guid.NewGuid(), Activation, recovery, version, db.Name)))
            .ShouldBe(version + 1);

        (await db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [ActivationId])), '|', [GateState], '|', [GateVersion], '|', [PublishedWatermark], '|', [KeyId], '|',
                LOWER(CONVERT(varchar(36), [ActiveRecoveryId])), '/', [RecoveryPhase], '|',
                CASE WHEN [RegistryVersion] IS NULL AND [PolicyVersion] IS NULL AND [TopologyGeneration] IS NULL AND [SealKeyFloor] IS NULL
                    AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL AND [PredecessorActivationId] IS NULL
                    AND [IncarnationServer] IS NULL AND [IncarnationCreated] IS NULL
                THEN 'NULLs kept' ELSE 'changed' END)
            FROM [unit].[Activation];
            """)).ShouldHaveSingleItem().ShouldBe($"{Activation}|Closed|{version + 1}|7|{LedgerFixture.KeyId}|{recovery}/1|NULLs kept");
        (await TransitionsAsync(db)).ShouldBe([.. upgraded, $"{version + 1}|Close|{Activation}|{recovery}|NULL"]);
    }

    [Fact]
    public async Task AFullyFilledOpenRow_IsAccepted()
    {
        await using TestDatabase db = await MigratedAsync();

        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);

        (await db.ScalarAsync<string>("SELECT [GateState] FROM [unit].[Activation];")).ShouldBe("Open");
    }

    /// <summary>Gets each column <c>CK_Activation_Open</c> requires on an <c>Open</c> row.</summary>
    public static TheoryData<string> RequiredColumns => [.. OpenActivation.RequiredColumns];

    [Theory]
    [MemberData(nameof(RequiredColumns))]
    public async Task AnOpenRow_WithARequiredColumnNull_IsRefused_OnInsertAndOnUpdate(string column)
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedByTheGateCheckAsync(() => OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId, withNull: column));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);

        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
        string nulled = string.Join(", ", OpenActivation.NulledWith(column).Select(name => $"[{name}] = NULL"));
        await RefusedByTheGateCheckAsync(() => db.ExecuteAsync($"UPDATE [unit].[Activation] SET {nulled};"));
        (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM [unit].[Activation] WHERE [{column}] IS NOT NULL;")).ShouldBe(1);
    }

    [Fact]
    public async Task AnOpenRow_WithAnActiveRecovery_IsRefused_OnInsertAndOnUpdate()
    {
        await using TestDatabase db = await MigratedAsync();

        await RefusedByTheGateCheckAsync(() => OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId, activeRecoveryId: Guid.NewGuid()));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);

        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);
        await RefusedByTheGateCheckAsync(() => db.ExecuteAsync("UPDATE [unit].[Activation] SET [ActiveRecoveryId] = NEWID(), [RecoveryPhase] = 1;"));
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [ActiveRecoveryId] IS NULL;")).ShouldBe(1);
    }

    [Fact]
    public async Task AClosedRow_NeedsNoneOfTheOpenColumns_ButCannotBeReopenedWithoutThem()
    {
        await using TestDatabase db = await MigratedAsync();
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [ActiveRecoveryId], [RecoveryPhase]) VALUES (@activation, DB_NAME(), 'Closed', 0, @keyId, NEWID(), 1);",
            new SqlParameter("@activation", Activation),
            new SqlParameter("@keyId", LedgerFixture.KeyId));

        await RefusedByTheGateCheckAsync(() => OpenActivation.ReopenAsync(db));
        (await db.ScalarAsync<string>("SELECT [GateState] FROM [unit].[Activation];")).ShouldBe("Closed");
    }

    // Each pair is present together or absent together. Shown on a Closed row, where CK_Activation_Open does not apply, in
    // both directions; then with both present, which is accepted.
    [Theory]
    [InlineData("CK_Activation_Recovery", "ActiveRecoveryId", "RecoveryPhase")]
    [InlineData("CK_Activation_Recovery", "RecoveryPhase", "ActiveRecoveryId")]
    [InlineData("CK_Activation_Approval", "ApprovalId", "ApprovalDigest")]
    [InlineData("CK_Activation_Approval", "ApprovalDigest", "ApprovalId")]
    [InlineData("CK_Activation_Incarnation", "IncarnationServer", "IncarnationCreated")]
    [InlineData("CK_Activation_Incarnation", "IncarnationCreated", "IncarnationServer")]
    public async Task APairedColumn_IsRefusedWithoutItsPartner(string constraint, string present, string absent)
    {
        await using TestDatabase db = await MigratedAsync();
        Task Insert(params string[] columns) => db.ExecuteAsync(
            $"""
            INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], {string.Join(", ", columns.Select(column => $"[{column}]"))})
            VALUES (@activation, DB_NAME(), 'Closed', 0, @keyId, {string.Join(", ", columns.Select(column => PairedValues[column]))});
            """,
            new SqlParameter("@activation", Activation),
            new SqlParameter("@keyId", LedgerFixture.KeyId));

        SqlException error = await Should.ThrowAsync<SqlException>(() => Insert(present));
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain(constraint);
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation];")).ShouldBe(0);

        await Insert(present, absent);
        (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM [unit].[Activation] WHERE [{present}] IS NOT NULL AND [{absent}] IS NOT NULL;")).ShouldBe(1);
    }

    [Fact]
    public async Task AnOpenRow_CannotHoldARecoveryPhaseWithoutARecovery()
    {
        await using TestDatabase db = await MigratedAsync();
        await OpenActivation.InsertAsync(db, Activation, LedgerFixture.KeyId);

        SqlException error = await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync("UPDATE [unit].[Activation] SET [RecoveryPhase] = 1;"));
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain("CK_Activation_Recovery");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[Activation] WHERE [RecoveryPhase] IS NULL;")).ShouldBe(1);
    }

    // The enumerating CHECKs hold A3.4a's values only; A3.4c widens them in its own script.
    [Theory]
    [InlineData("MigrationClose", true)]
    [InlineData("Bootstrap", true)]
    [InlineData("Close", true)]
    [InlineData("Rekey", true)]
    [InlineData("Repin", true)]
    [InlineData("RaiseSealKeyFloor", true)]
    [InlineData("RaiseCatalogCounter", true)]
    [InlineData("Approve", false)]
    [InlineData("Reopen", false)]
    [InlineData("close", false)]
    public async Task ATransitionKind_IsOneOfA34a(string kind, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();

        // Each row carries the recovery its kind requires, so only the kind CHECK can refuse it.
        Task Insert() => InsertTransitionAsync(db, kind, withRecovery: kind is not ("MigrationClose" or "Bootstrap"));

        if (accepted)
        {
            await Insert();
        }
        else
        {
            SqlException error = await Should.ThrowAsync<SqlException>(Insert);
            error.Number.ShouldBe(ConstraintViolation);
            error.Message.ShouldContain("CK_GateTransition_Kind");
        }
    }

    // RecoveryId is NULL exactly for MigrationClose and Bootstrap; every other kind is a recovery act. Both directions,
    // for every A3.4a kind.
    [Theory]
    [InlineData("MigrationClose", false, true)]
    [InlineData("MigrationClose", true, false)]
    [InlineData("Bootstrap", false, true)]
    [InlineData("Bootstrap", true, false)]
    [InlineData("Close", true, true)]
    [InlineData("Close", false, false)]
    [InlineData("Rekey", true, true)]
    [InlineData("Rekey", false, false)]
    [InlineData("Repin", true, true)]
    [InlineData("Repin", false, false)]
    [InlineData("RaiseSealKeyFloor", true, true)]
    [InlineData("RaiseSealKeyFloor", false, false)]
    [InlineData("RaiseCatalogCounter", true, true)]
    [InlineData("RaiseCatalogCounter", false, false)]
    public async Task ATransitionCarriesARecovery_ExactlyWhenItIsARecoveryAct(string kind, bool withRecovery, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();

        if (accepted)
        {
            await InsertTransitionAsync(db, kind, withRecovery);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[GateTransition];")).ShouldBe(1);
        }
        else
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => InsertTransitionAsync(db, kind, withRecovery));
            error.Number.ShouldBe(ConstraintViolation);
            error.Message.ShouldContain("CK_GateTransition_Recovery");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[GateTransition];")).ShouldBe(0);
        }
    }

    // unit/0007_gate_transition_predecessor: PredecessorActivationId is set exactly on a Rekey transition, the lineage that
    // keeps an activation id from coming back. Both directions, for every A3.4a kind.
    [Theory]
    [InlineData("Rekey", true, true)]
    [InlineData("Rekey", false, false)]
    [InlineData("MigrationClose", false, true)]
    [InlineData("MigrationClose", true, false)]
    [InlineData("Bootstrap", false, true)]
    [InlineData("Bootstrap", true, false)]
    [InlineData("Close", false, true)]
    [InlineData("Close", true, false)]
    [InlineData("Repin", false, true)]
    [InlineData("Repin", true, false)]
    [InlineData("RaiseSealKeyFloor", false, true)]
    [InlineData("RaiseSealKeyFloor", true, false)]
    [InlineData("RaiseCatalogCounter", false, true)]
    [InlineData("RaiseCatalogCounter", true, false)]
    public async Task ATransitionCarriesAPredecessor_ExactlyWhenItIsARekey(string kind, bool withPredecessor, bool accepted)
    {
        await using TestDatabase db = await MigratedAsync();
        bool withRecovery = kind is not ("MigrationClose" or "Bootstrap");

        if (accepted)
        {
            await InsertTransitionAsync(db, kind, withRecovery, withPredecessor);
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[GateTransition];")).ShouldBe(1);
        }
        else
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => InsertTransitionAsync(db, kind, withRecovery, withPredecessor));
            error.Number.ShouldBe(ConstraintViolation);
            error.Message.ShouldContain("CK_GateTransition_Predecessor");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[GateTransition];")).ShouldBe(0);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ARecoveryPhase_OtherThanA34asOne_IsRefused(int phase)
    {
        await using TestDatabase db = await MigratedAsync();

        SqlException error = await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [ActiveRecoveryId], [RecoveryPhase]) VALUES (NEWID(), DB_NAME(), 'Closed', 0, @keyId, NEWID(), @phase);",
            new SqlParameter("@keyId", LedgerFixture.KeyId),
            new SqlParameter("@phase", phase)));
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain("CK_Activation_RecoveryPhase");
    }

    [Fact]
    public async Task EachGateVersion_HasAtMostOneTransition_AndPublicationHoldsOneRow()
    {
        await using TestDatabase db = await MigratedAsync();
        const string Transition = "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 1, 'Close', NEWID(), NEWID(), NULL);";
        const string Publication = "INSERT INTO [unit].[Publication] ([ActivationId], [Watermark]) VALUES (NEWID(), 0);";

        await db.ExecuteAsync(Transition);
        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(Transition));
        await db.ExecuteAsync(Publication);
        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(Publication));
    }

    // Each lower bound and the Publication key, by an explicit value, refused by its own named CHECK.
    [Theory]
    [InlineData("CK_Publication_Singleton", "INSERT INTO [unit].[Publication] ([Singleton], [ActivationId], [Watermark]) VALUES (2, NEWID(), 0);")]
    [InlineData("CK_Publication_Singleton", "INSERT INTO [unit].[Publication] ([Singleton], [ActivationId], [Watermark]) VALUES (0, NEWID(), 0);")]
    [InlineData("CK_Publication_Watermark", "INSERT INTO [unit].[Publication] ([Singleton], [ActivationId], [Watermark]) VALUES (1, NEWID(), -1);")]
    [InlineData(
        "CK_Activation_GateVersion",
        "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [GateVersion]) VALUES (NEWID(), DB_NAME(), 'Closed', 0, 'k', -1);")]
    [InlineData(
        "CK_Activation_SealKeyFloor",
        "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [SealKeyFloor]) VALUES (NEWID(), DB_NAME(), 'Closed', 0, 'k', 0);")]
    [InlineData(
        "CK_GateTransition_GateVersion",
        "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), 0, 'Bootstrap', NULL, NEWID(), NULL);")]
    [InlineData(
        "CK_GateTransition_GateVersion",
        "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest]) VALUES (NEWID(), -1, 'Bootstrap', NULL, NEWID(), NULL);")]
    public async Task AValueOutsideItsBound_IsRefusedByItsCheck(string constraint, string insert)
    {
        await using TestDatabase db = await MigratedAsync();

        SqlException error = await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(insert));
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain(constraint);
    }

    // SQL Server pads varchar operands for IN and =, even under BIN2, so a padded kind passes CK_GateTransition_Kind and
    // CK_GateTransition_Recovery; CK_GateTransition_KindCanonical refuses its bytes.
    [Theory]
    [InlineData("Close ", true)]
    [InlineData("MigrationClose ", false)]
    public async Task APaddedKind_IsRefusedAsNotCanonical(string kind, bool withRecovery)
    {
        await using TestDatabase db = await MigratedAsync();

        SqlException error = await Should.ThrowAsync<SqlException>(() => InsertTransitionAsync(db, kind, withRecovery));
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain("CK_GateTransition_KindCanonical");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM [unit].[GateTransition];")).ShouldBe(0);
    }

    // A transition row with the recovery its test chooses. The re-key predecessor (unit/0007_gate_transition_predecessor)
    // defaults to what the kind requires, so only the CHECK under test can refuse the row; a test about that CHECK passes
    // it explicitly.
    private static Task InsertTransitionAsync(TestDatabase db, string kind, bool withRecovery, bool? withPredecessor = null) =>
        db.ExecuteAsync(
            "INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest], [PredecessorActivationId]) VALUES (NEWID(), 1, @kind, @recovery, NEWID(), NULL, @predecessor);",
            new SqlParameter("@kind", kind),
            new SqlParameter("@recovery", System.Data.SqlDbType.UniqueIdentifier) { Value = withRecovery ? Guid.NewGuid() : DBNull.Value },
            new SqlParameter("@predecessor", System.Data.SqlDbType.UniqueIdentifier)
            {
                Value = (withPredecessor ?? string.Equals(kind, "Rekey", StringComparison.Ordinal)) ? Guid.NewGuid() : DBNull.Value,
            });

    private static async Task RefusedByTheGateCheckAsync(Func<Task> write)
    {
        SqlException error = await Should.ThrowAsync<SqlException>(write);
        error.Number.ShouldBe(ConstraintViolation);
        error.Message.ShouldContain("CK_Activation_Open");
    }

    // ActivationId|GateState|GateVersion|PublishedWatermark|KeyId|whether the gate's other columns are all NULL.
    private static async Task<string> ActivationAsync(TestDatabase db) =>
        (await db.ColumnAsync(
            """
            SELECT CONCAT(LOWER(CONVERT(varchar(36), [ActivationId])), '|', [GateState], '|', [GateVersion], '|', [PublishedWatermark], '|', [KeyId], '|',
                CASE WHEN [RegistryVersion] IS NULL AND [PolicyVersion] IS NULL AND [TopologyGeneration] IS NULL AND [SealKeyFloor] IS NULL
                    AND [ActiveRecoveryId] IS NULL AND [RecoveryPhase] IS NULL AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL
                    AND [PredecessorActivationId] IS NULL AND [IncarnationServer] IS NULL AND [IncarnationCreated] IS NULL
                THEN 'True' ELSE 'False' END)
            FROM [unit].[Activation];
            """)).ShouldHaveSingleItem();

    // GateVersion|Kind|ActivationId|RecoveryId|EvidenceDigest, in GateVersion order.
    private static Task<IReadOnlyList<string>> TransitionsAsync(TestDatabase db) =>
        db.ColumnAsync(
            """
            SELECT CONCAT([GateVersion], '|', [Kind], '|', LOWER(CONVERT(varchar(36), [ActivationId])), '|',
                COALESCE(LOWER(CONVERT(varchar(36), [RecoveryId])), 'NULL'), '|', COALESCE(CONVERT(varchar(64), [EvidenceDigest], 2), 'NULL'))
            FROM [unit].[GateTransition]
            ORDER BY [GateVersion];
            """);

    private Task<TestDatabase> BeforeTheGateAsync() =>
        sql.PreparedDatabaseAsync(async db =>
        {
            await PlacementSchema.MigrateAsync(BeforeTheGate, db.ConnectionString, new PlacementMigrationOptions(), Ct);
            (await db.ExistsAsync("[unit].[GateTransition]")).ShouldBeFalse();
        });

    private Task<TestDatabase> MigratedAsync() =>
        sql.PreparedDatabaseAsync(db => PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct));
}
