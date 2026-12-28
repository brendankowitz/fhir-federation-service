using System.Data;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The one writer of <c>Open</c> activation rows in the container tests. It runs as the container's <c>sa</c>, the
/// operator trust boundary: no product type, and no seam the product exposes to tests, can write <c>Open</c> (vNext
/// A3.4a). A3.4a has no reopen; an <c>Open</c> row must carry every column <c>CK_Activation_Open</c> requires, so this
/// fills them with fixed test values (the pins, the seal key floor, the incarnation and a live approval) and leaves no
/// recovery active.
/// </summary>
internal static class OpenActivation
{
    /// <summary>The columns <c>CK_Activation_Open</c> requires to be non-NULL on an <c>Open</c> row.</summary>
    public static readonly IReadOnlyList<string> RequiredColumns =
    [
        "RegistryVersion", "PolicyVersion", "TopologyGeneration", "SealKeyFloor",
        "IncarnationServer", "IncarnationCreated", "ApprovalId", "ApprovalDigest",
    ];

    // Each required column that is half of a pair the schema keeps present or absent together, with its partner.
    private static readonly Dictionary<string, string> Partners = new(StringComparer.Ordinal)
    {
        ["ApprovalId"] = "ApprovalDigest",
        ["ApprovalDigest"] = "ApprovalId",
        ["IncarnationServer"] = "IncarnationCreated",
        ["IncarnationCreated"] = "IncarnationServer",
    };

    /// <summary>Gets the columns <see cref="InsertAsync"/> leaves NULL for <paramref name="column"/>: it and any partner.</summary>
    public static IReadOnlyList<string> NulledWith(string column) =>
        Partners.TryGetValue(column, out string? partner) ? [column, partner] : [column];

    /// <summary>
    /// Inserts the <c>Open</c> activation row for <paramref name="activationId"/> in the key lineage
    /// <paramref name="keyId"/>, in this database, with every column the gate's CHECK requires.
    /// </summary>
    /// <param name="db">The database, migrated through <c>unit/0004_activation_gate</c>.</param>
    /// <param name="activationId">The activation the row serves.</param>
    /// <param name="keyId">The identity-key lineage ID.</param>
    /// <param name="withNull">
    /// A required column to leave NULL, so a test can show <c>CK_Activation_Open</c> refusing the row. A column that is
    /// half of a pair (the approval, the incarnation) is left NULL with its partner, so the pair's own CHECK holds and
    /// only <c>CK_Activation_Open</c> can refuse.
    /// </param>
    /// <param name="activeRecoveryId">A recovery to leave active (phase 1), so a test can show the CHECK refusing the row.</param>
    public static Task InsertAsync(TestDatabase db, Guid activationId, string keyId, string? withNull = null, Guid? activeRecoveryId = null)
    {
        string? partner = withNull is null ? null : Partners.GetValueOrDefault(withNull);
        SqlParameter Value(string column, SqlDbType type, object value, int size = 0) =>
            new($"@{column}", type, size) { Value = column == withNull || column == partner ? DBNull.Value : value };

        return db.ExecuteAsync(
            """
            INSERT INTO [unit].[Activation]
                ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId],
                 [RegistryVersion], [PolicyVersion], [TopologyGeneration], [SealKeyFloor], [IncarnationServer], [IncarnationCreated],
                 [ApprovalId], [ApprovalDigest], [ActiveRecoveryId], [RecoveryPhase])
            VALUES
                (@activation, DB_NAME(), 'Open', 0, @keyId,
                 @RegistryVersion, @PolicyVersion, @TopologyGeneration, @SealKeyFloor, @IncarnationServer, @IncarnationCreated,
                 @ApprovalId, @ApprovalDigest, @activeRecoveryId, @recoveryPhase);
            """,
            new SqlParameter("@activation", activationId),
            new SqlParameter("@keyId", keyId),
            Value("RegistryVersion", SqlDbType.Binary, Enumerable.Repeat((byte)0x11, 32).ToArray(), 32),
            Value("PolicyVersion", SqlDbType.Int, 1),
            Value("TopologyGeneration", SqlDbType.BigInt, 1L),
            Value("SealKeyFloor", SqlDbType.Int, 1),
            Value("IncarnationServer", SqlDbType.NVarChar, "placement-sql-tests", 128),
            Value("IncarnationCreated", SqlDbType.DateTime, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Value("ApprovalId", SqlDbType.UniqueIdentifier, Guid.Parse("5a0f3c2e-7d41-4b8e-9f6a-2c1d0e3b4a59")),
            Value("ApprovalDigest", SqlDbType.Binary, Enumerable.Repeat((byte)0x22, 32).ToArray(), 32),
            new SqlParameter("@activeRecoveryId", SqlDbType.UniqueIdentifier) { Value = activeRecoveryId is { } recovery ? recovery : DBNull.Value },
            new SqlParameter("@recoveryPhase", SqlDbType.TinyInt) { Value = activeRecoveryId is null ? DBNull.Value : (byte)1 });
    }

    /// <summary>
    /// Inserts an <c>Open</c> activation row into a database migrated only up to <c>unit/0003</c>, before the gate's
    /// columns and CHECK exist, as an upgraded database could hold one: the state <c>unit/0004</c> must close.
    /// </summary>
    public static Task InsertBeforeTheGateAsync(TestDatabase db, Guid activationId, string keyId) =>
        db.ExecuteAsync(
            "INSERT INTO [unit].[Activation] ([ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId]) VALUES (@activation, DB_NAME(), 'Open', 7, @keyId);",
            new SqlParameter("@activation", activationId),
            new SqlParameter("@keyId", keyId));

    /// <summary>Sets the existing row's gate to <c>Open</c> without touching any other column, to show the CHECK refusing it.</summary>
    public static Task ReopenAsync(TestDatabase db) =>
        db.ExecuteAsync("UPDATE [unit].[Activation] SET [GateState] = 'Open' WHERE [Singleton] = 1;");

    /// <summary>
    /// Pads an <c>Open</c> row's gate to <c>'Open '</c>. SQL Server pads varchar operands for <c>IN</c> and <c>=</c>
    /// even under BIN2, so the row's CHECKs read it as <c>Open</c> (every column is still required); the fence must
    /// still refuse it, because it accepts only exactly <c>"Open"</c>.
    /// </summary>
    public static Task PadGateAsync(TestDatabase db) =>
        db.ExecuteAsync("UPDATE [unit].[Activation] SET [GateState] = 'Open ' WHERE [Singleton] = 1;");
}
