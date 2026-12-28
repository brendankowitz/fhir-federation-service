using Ignixa.Federation.Placement.Sql;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>
/// The A3.3a commit bookkeeping tables (<c>unit/0003_attempt_tables</c>) against a real SQL Server: they migrate and
/// verify, their constraints refuse malformed rows, and the runtime identity can insert into all five and update only
/// the chain head's compare-and-set columns, never delete.
/// </summary>
/// <remarks>
/// This proves SQL Server behaviour on one container (SQL Server 2025, READ_COMMITTED_SNAPSHOT ON, a CI_AS database), not
/// Azure SQL failover or restore; see docs/vnext/placement-sql.md, "What only Azure can prove".
/// </remarks>
public sealed class AttemptTablesTests(SqlServerContainer sql)
{
    private const int PermissionDenied = 229;
    private const int ColumnPermissionDenied = 230;
    private const string Runtime = "attempt_runtime";
    private const string Password = "Runtime-Pa55word-For-Tests";

    private static readonly Guid Attempt = Guid.Parse("1b8e1f53-0c6c-4c57-9b5f-6a4f0a3e2d11");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFiveTables_Migrate_AndVerify()
    {
        await using TestDatabase db = await MigratedAsync();

        foreach (string table in new[] { "[unit].[Attempt]", "[unit].[Receipt]", "[unit].[ChainHead]", "[unit].[PendingMembership]", "[unit].[Seal]" })
        {
            (await db.ExistsAsync(table)).ShouldBeTrue(table);
        }

        await PlacementSchema.VerifyAsync(db.ConnectionString, Ct);
    }

    public static TheoryData<string> MalformedRows =>
    [
        "a catalog count without a first version",
        "a first version without a catalog count",
        "an undefined stream",
        "a zero sequence",
        "a repeated chain position",
        "a second genesis head for a chain",
        "membership naming another attempt's sequence",
        "an undefined lock class",
        "a seal for no attempt",
        "a seal for another manifest of the attempt",
    ];

    [Theory]
    [MemberData(nameof(MalformedRows))]
    public async Task AMalformedRow_IsRefused(string row)
    {
        await using TestDatabase db = await MigratedAsync();
        long seq = await InsertAttemptAsync(db, Attempt);
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Receipt] VALUES (@a, 0, 1, @key, 1, @hash); INSERT INTO [unit].[ChainHead] VALUES (1, @key, 1, @hash, @a);",
            new SqlParameter("@a", Attempt), Key(1), Hash(2));

        string statement = row switch
        {
            "a catalog count without a first version" => "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (NEWID(), NEWID(), @key, @hash, 1, NULL);",
            "a first version without a catalog count" => "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (NEWID(), NEWID(), @key, @hash, 0, 5);",
            "an undefined stream" => "INSERT INTO [unit].[Receipt] VALUES (@a, 1, 2, @key, 2, @hash);",
            "a zero sequence" => "INSERT INTO [unit].[Receipt] VALUES (@a, 1, 1, @key, 0, @hash);",
            "a repeated chain position" => "INSERT INTO [unit].[Receipt] VALUES (@a, 1, 1, @key, 1, @hash);",
            "a second genesis head for a chain" => "INSERT INTO [unit].[ChainHead] VALUES (1, @key, 1, @hash, @a);",
            "membership naming another attempt's sequence" => "INSERT INTO [unit].[PendingMembership] VALUES (1, @key, @seq + 1000, @a);",
            "an undefined lock class" => "INSERT INTO [unit].[PendingMembership] VALUES (5, @key, @seq, @a);",
            "a seal for no attempt" => "INSERT INTO [unit].[Seal] VALUES (NEWID(), @hash, @hash);",
            _ => "INSERT INTO [unit].[Seal] VALUES (@a, @hash, @hash);", // the attempt's manifest hash is another value
        };

        await Should.ThrowAsync<SqlException>(() => db.ExecuteAsync(statement, new SqlParameter("@a", Attempt), new SqlParameter("@seq", seq), Key(1), Hash(3)));
    }

    /// <summary>
    /// The runtime identity holds SELECT on the five tables, INSERT on all but <c>[unit].[Attempt]</c> (an attempt is
    /// inserted only through <c>[placement].[InsertAttempt]</c>, A3.3c-2a), and UPDATE only on the chain head's
    /// compare-and-set columns. It can do everything the commit sequence does; a direct attempt insert, every other UPDATE
    /// and every DELETE is denied.
    /// </summary>
    [Fact]
    public async Task TheRuntimeIdentity_CanDoExactlyTheGrantedDml()
    {
        await using TestDatabase db = await sql.CreateDatabaseAsync(contained: true);
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        await db.ExecuteAsync(
            $"""
            CREATE USER [{Runtime}] WITH PASSWORD = '{Password}';
            GRANT SELECT ON OBJECT::[unit].[Attempt] TO [{Runtime}];
            GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [{Runtime}];
            GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [{Runtime}];
            """);
        await using var connection = new SqlConnection(db.ConnectionStringFor(Runtime, Password));
        await connection.OpenAsync(Ct);
        Guid second = Guid.NewGuid();

        // Everything the commit sequence does: two attempts, a receipt and genesis head, an advance, membership and seals.
        await TestDatabase.ExecuteAsync(
            connection,
            """
            BEGIN TRANSACTION;
            DECLARE @seq bigint, @first bigint, @activation uniqueidentifier = NEWID();
            EXEC [placement].[InsertAttempt] @attemptId = @a, @activationId = @activation, @unitBinding = @key, @manifestContentHash = @hash,
                @catalogCount = 0, @attemptSeq = @seq OUTPUT, @catalogFirst = @first OUTPUT;
            INSERT INTO [unit].[Receipt] VALUES (@a, 0, 1, @key, 1, @hash);
            INSERT INTO [unit].[ChainHead] VALUES (1, @key, 1, @hash, @a);
            INSERT INTO [unit].[PendingMembership] VALUES (1, @key, @seq, @a);
            INSERT INTO [unit].[Seal] VALUES (@a, @hash, @hash);
            EXEC [placement].[InsertAttempt] @attemptId = @b, @activationId = @activation, @unitBinding = @key, @manifestContentHash = @hash,
                @catalogCount = 0, @attemptSeq = @seq OUTPUT, @catalogFirst = @first OUTPUT;
            INSERT INTO [unit].[Receipt] VALUES (@b, 0, 1, @key, 2, @hash);
            UPDATE [unit].[ChainHead] SET [Sequence] = 2, [ContentHash] = @hash, [AttemptId] = @b WHERE [Stream] = 1 AND [RecordKey] = @key AND [Sequence] = 1;
            COMMIT TRANSACTION;
            """,
            new SqlParameter("@a", Attempt), new SqlParameter("@b", second), Key(1), Hash(2));

        foreach (string statement in new[]
        {
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (NEWID(), NEWID(), 0x00, 0x00, 0, NULL);",
            "UPDATE [unit].[ChainHead] SET [RecordKey] = [RecordKey];",
            "UPDATE [unit].[ChainHead] SET [Stream] = 0;",
            "UPDATE [unit].[Attempt] SET [CatalogCount] = 0;",
            "UPDATE [unit].[Receipt] SET [ContentHash] = [ContentHash];",
            "UPDATE [unit].[PendingMembership] SET [AttemptSeq] = [AttemptSeq];",
            "UPDATE [unit].[Seal] SET [ContentHash] = [ContentHash];",
            "DELETE FROM [unit].[Seal];",
            "DELETE FROM [unit].[PendingMembership];",
            "DELETE FROM [unit].[ChainHead];",
            "DELETE FROM [unit].[Receipt];",
            "DELETE FROM [unit].[Attempt];",
        })
        {
            SqlException error = await Should.ThrowAsync<SqlException>(() => TestDatabase.ExecuteAsync(connection, statement), statement);
            error.Number.ShouldBeOneOf([PermissionDenied, ColumnPermissionDenied], statement);
        }
    }

    private static SqlParameter Key(byte fill) => new("@key", System.Data.SqlDbType.Binary, 32) { Value = Enumerable.Repeat(fill, 32).ToArray() };

    private static SqlParameter Hash(byte fill) => new("@hash", System.Data.SqlDbType.Binary, 32) { Value = Enumerable.Repeat(fill, 32).ToArray() };

    private static async Task<long> InsertAttemptAsync(TestDatabase db, Guid attempt)
    {
        await db.ExecuteAsync(
            "INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]) VALUES (@a, NEWID(), @key, @hash, 0, NULL);",
            new SqlParameter("@a", attempt), Key(7), Hash(8));
        return await db.ScalarAsync<long>("SELECT [AttemptSeq] FROM [unit].[Attempt] WHERE [AttemptId] = @a;", new SqlParameter("@a", attempt));
    }

    private async Task<TestDatabase> MigratedAsync()
    {
        TestDatabase db = await sql.CreateDatabaseAsync();
        await PlacementSchema.MigrateAsync(db.ConnectionString, cancellationToken: Ct);
        return db;
    }
}
