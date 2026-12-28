using System.Data;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Ledger;

/// <summary>
/// The SQL Server encryption counter over <c>[ledger].[EncryptionCounter]</c> (A3.3b): one autocommitted
/// <c>UPDATE … OUTPUT</c> per reservation, on its own pooled connection, never inside a placement unit or under its locks.
/// </summary>
/// <remarks>
/// <para>
/// A reservation is granted only by the row its <c>OUTPUT</c> returns, never by a row count, so <c>NOCOUNT</c> and
/// <c>ROWCOUNT</c> cannot mislead it. The <c>OUTPUT</c> row alone does not prove the reservation committed: the server can
/// send it before the autocommitted <c>UPDATE</c> commits, and an error or a lost connection after it can leave the
/// statement rolled back. What proves the commit is draining the whole batch: the following <c>SELECT</c> runs only after
/// the <c>UPDATE</c> statement has completed, and the reader is read to its last result before a grant is reported. Any
/// failure before that, the connection lost mid-reply included, reports no grant. The <c>WHERE</c> clause never lets the
/// count pass <see cref="ReplayFactSealing.Limit"/>. Without a grant, the same batch reads the row to tell the limit from
/// a missing (unprovisioned) row.
/// </para>
/// <para>
/// <b>Durable commits only (#141).</b> With <c>DELAYED_DURABILITY = FORCED</c> the server acknowledges a commit before its
/// log is on disk, so a crash could lose a reservation already handed out and used. The <c>UPDATE</c> counts only while
/// the database's <c>delayed_durability</c> is <c>DISABLED</c> or <c>ALLOWED</c> (an autocommitted statement never opts
/// in), and the batch's closing read returns the setting with the count, on the same connection and in the same round
/// trip. FORCED at the closing read is <see cref="EncryptionReservation.DurabilityForced"/>, with or without a grant: a
/// granted block may not be durable, so it counts as used and is never handed out, and the refusal pages. A setting the
/// closing read cannot read, a grant whose row is missing or lower there, and a refusal with room for the block (the
/// setting changed between the statements) are uncertain: unavailable, the block counted as used. A switch to FORCED after
/// the closing read cannot affect a commit already made.
/// </para>
/// <para>
/// Every failure, including a timeout or a lost reply after the server counted, is the payload-free
/// <see cref="PlacementUnavailableException"/>: the caller treats the block as used. Cancellation surfaces as
/// <see cref="OperationCanceledException"/>. Thread-safe; each call opens its own connection.
/// </para>
/// </remarks>
internal sealed class SqlEncryptionCounter : IEncryptionCounter
{
    private const string Reserve =
        """
        SET IMPLICIT_TRANSACTIONS OFF;
        UPDATE [ledger].[EncryptionCounter] SET [Reserved] = [Reserved] + @count
        OUTPUT INSERTED.[Reserved]
        WHERE [KeyVersion] = @keyVersion AND [Reserved] + @count <= 268435456
          AND EXISTS (SELECT 1 FROM [sys].[databases] WHERE [database_id] = DB_ID() AND [delayed_durability] IN (0, 1));
        SELECT CAST(d.[delayed_durability] AS int), c.[Reserved]
        FROM [sys].[databases] AS d
        LEFT JOIN [ledger].[EncryptionCounter] AS c ON c.[KeyVersion] = @keyVersion
        WHERE d.[database_id] = DB_ID();
        """;

    // sys.databases.delayed_durability: 0 DISABLED, 1 ALLOWED, 2 FORCED.
    private const int DurabilityForced = 2;

    // The reservation's own command timeout, so the connection string's (0: forever) is never used. The refill's deadline,
    // which it is given as its cancellation, normally ends a slow reservation sooner.
    private const int CommandTimeoutSeconds = 30;

    private readonly string _connectionString;

    /// <param name="connectionString">The runtime identity's connection string.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty.</exception>
    public SqlEncryptionCounter(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Its own pool, never enlisted: a reservation commits on its own, whatever transaction the caller is in.
        _connectionString = new SqlConnectionStringBuilder(connectionString) { Enlist = false, ApplicationName = "Ignixa encryption counter" }.ConnectionString;
    }

    /// <summary>
    /// Test instrumentation only, null in production: awaited right after the reservation's <c>OUTPUT</c> row is read and
    /// before the rest of its reply. A cut-reply test uses it to break the connection only once that row was consumed.
    /// </summary>
    internal Func<Task>? AfterOutputRowRead { get; init; }

    /// <inheritdoc/>
    public async Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyVersion, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, ReplayFactSealing.MinBlockSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, ReplayFactSealing.MaxBlockSize);
        (bool HasGrant, object? Grant, bool HasClose, object? Durability, object? Current) read;
        try
        {
            // SqlClient I/O only, under the boundary; what it returned is decided below, outside it.
            read = await PlacementSqlBoundary.RunAsync(
                    async () =>
                    {
                        await using var connection = new SqlConnection(_connectionString);
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                        await using var reserve = new SqlCommand(Reserve, connection) { CommandTimeout = CommandTimeoutSeconds };
                        reserve.Parameters.Add(new SqlParameter("@keyVersion", SqlDbType.Int) { Value = keyVersion });
                        reserve.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
                        await using SqlDataReader rows = await reserve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        bool hasGrant = await rows.ReadAsync(cancellationToken).ConfigureAwait(false);
                        object? grant = hasGrant ? rows[0] : null;
                        if (hasGrant && AfterOutputRowRead is { } instrumentation)
                        {
                            await instrumentation().ConfigureAwait(false);
                        }

                        bool hasClose = await rows.NextResultAsync(cancellationToken).ConfigureAwait(false) && await rows.ReadAsync(cancellationToken).ConfigureAwait(false);
                        object? durabilityRead = hasClose ? rows[0] : null;
                        object? currentRead = hasClose ? rows[1] : null;

                        // Read to the end: the OUTPUT row may precede the commit, so only a fully drained batch reports a
                        // grant, and an error raised after the OUTPUT row is never mistaken for one.
                        while (await rows.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                        }

                        return (hasGrant, grant, hasClose, durabilityRead, currentRead);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SqlException)
        {
            // A SQL error is never rethrown as it is, since it can quote values. Whether the server counted is unknown, so
            // the block is used.
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }

        long? granted = read.HasGrant ? (read.Grant is long grant ? grant : throw new PlacementUnavailableException()) : null;
        int? durability = read.HasClose ? read.Durability as int? : null;
        long? current = !read.HasClose
            ? null
            : read.Current switch
            {
                long value => value,
                DBNull => null,
                _ => throw new PlacementUnavailableException(),
            };

        return Outcome(granted, durability, current, count);
    }

    /// <summary>Decides a drained batch's outcome from its reads.</summary>
    /// <param name="granted">The count the <c>UPDATE</c>'s <c>OUTPUT</c> row returned, if any.</param>
    /// <param name="durability">The database's <c>delayed_durability</c> at the closing read; null when not visible.</param>
    /// <param name="current">The key version's count at the closing read; null when it has no row.</param>
    /// <param name="count">The block size asked for.</param>
    /// <returns>The definite outcome.</returns>
    /// <exception cref="PlacementUnavailableException">The outcome is uncertain: the block counts as used.</exception>
    internal static EncryptionReservation Outcome(long? granted, int? durability, long? current, int count)
    {
        bool durable = durability is 0 or 1;
        return (granted, durable) switch
        {
            // The closing read sees this grant or a later one; a missing or lower count contradicts it.
            ({ } reserved, true) when current >= reserved => EncryptionReservation.Granted(reserved),

            // FORCED, with or without a grant: a granted block counts as used and is never handed out.
            (_, false) when durability == DurabilityForced => EncryptionReservation.DurabilityForced,
            (null, true) when current is null => EncryptionReservation.Missing,
            (null, true) when current + count > ReplayFactSealing.Limit => EncryptionReservation.LimitReached(current.Value),

            // A contradictory grant, a refusal with room for the block, or a setting that cannot be read.
            _ => throw new PlacementUnavailableException(),
        };
    }
}
