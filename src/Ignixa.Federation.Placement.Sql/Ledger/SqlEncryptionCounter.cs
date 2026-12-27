using System.Data;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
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
        WHERE [KeyVersion] = @keyVersion AND [Reserved] + @count <= 268435456;
        SELECT [Reserved] FROM [ledger].[EncryptionCounter] WHERE [KeyVersion] = @keyVersion;
        """;

    private readonly string _connectionString;

    /// <param name="connectionString">The runtime identity's connection string.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty.</exception>
    public SqlEncryptionCounter(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Its own pool, never enlisted: a reservation commits on its own, whatever transaction the caller is in.
        _connectionString = new SqlConnectionStringBuilder(connectionString) { Enlist = false, ApplicationName = "Ignixa encryption counter" }.ConnectionString;
    }

    /// <inheritdoc/>
    public async Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyVersion, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, ReplayFactSealing.MinBlockSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, ReplayFactSealing.MaxBlockSize);
        long? granted = null;
        long? current = null;
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var reserve = new SqlCommand(Reserve, connection);
            reserve.Parameters.Add(new SqlParameter("@keyVersion", SqlDbType.Int) { Value = keyVersion });
            reserve.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
            await using SqlDataReader rows = await reserve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                granted = rows[0] is long value ? value : throw new PlacementUnavailableException();
            }

            if (await rows.NextResultAsync(cancellationToken).ConfigureAwait(false) && await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                current = rows[0] is long value ? value : throw new PlacementUnavailableException();
            }

            // Read to the end: the OUTPUT row may precede the commit, so only a fully drained batch reports a grant, and an
            // error raised after the OUTPUT row is never mistaken for one.
            while (await rows.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
            }
        }
        catch (Exception failure) when (failure is SqlException or InvalidOperationException)
        {
            // Never rethrown: a SQL error can quote values. Whether the server counted is unknown, so the block is used.
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }

        return granted is long reserved
            ? EncryptionReservation.Granted(reserved)
            : current is long atLimit ? EncryptionReservation.LimitReached(atLimit) : EncryptionReservation.Missing;
    }
}
