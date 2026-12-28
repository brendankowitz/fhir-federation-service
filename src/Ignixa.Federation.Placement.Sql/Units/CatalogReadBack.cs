using System.Data;
using System.Globalization;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The freeze-time read-back of every catalog row a unit wrote: assignment inserts, identity inserts and state transitions,
/// and create pair inserts. A catalog write is decided by the keys its <c>OUTPUT</c> returns, so a trigger, or anything
/// else that changes a stored value while <c>OUTPUT</c> still reports the key, goes unseen there; at freeze the unit reads
/// every row back latest-committed and requires each to be exactly the row its write recorded.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> The rows read are the recorded ones, by primary key. A write that recorded nothing is caught another way:
/// the recorded writes must be exactly what the unit's Placement-stream changes say it wrote (the changes the manifest's
/// <see cref="EvidenceManifest.CatalogMutations"/> is built from, one member per change), compared as a multiset of
/// (<see cref="CatalogWriteKind"/>, <see cref="Target"/>). A row written by no catalog call at all, with no
/// change either, is outside what the unit can see.
/// </para>
/// <para>
/// <b>Locks.</b> It runs under F and K and before C, on the unit's transaction. Each table is read
/// <c>WITH (READCOMMITTEDLOCK, FORCESEEK)</c>, never with <c>ROWLOCK</c>: every key is the table's whole primary key, so
/// the plan seeks each row by key (the <c>VALUES</c> list outer, the table inner). An unhinted plan could scan a small
/// table and wait on another unit's uncommitted rows while this unit holds its own exclusively, a deadlock between units
/// with disjoint K. The seek avoids scanning unrelated rows; SQL Server chooses the lock granularity, so page or table
/// locks, or lock escalation, can still make it wait, up to the command timeout, which is then a 503. Batches of at most
/// <see cref="MaxKeysPerBatch"/> keys keep each request under SQL Server's 2,100-parameter limit; a unit has up to 8,192
/// members, and K keeps every row still between batches.
/// </para>
/// <para>
/// <b>A row is written at most once per unit.</b> Each stored row is checked against the one write that produced it, so a
/// row with two recorded writes (an identity reserved and then transitioned in the same unit, Q6) is refused rather than
/// composed. The catalog refuses that transition first anyway: a reserved identity's chain has no committed head until
/// its unit commits, and a transition must follow one.
/// </para>
/// </remarks>
internal static class CatalogReadBack
{
    /// <summary>The most keys one batch binds, each one parameter: under the 2,100-parameter limit of one request.</summary>
    internal const int MaxKeysPerBatch = 2000;

    private const string AssignmentSelect =
        "SELECT a.[PlacementKeyId], a.[PlacementKey], a.[ShardAlias], a.[PlacementEpoch], a.[Version] "
        + "FROM (VALUES {keys}) n([k]) JOIN [placement].[Assignment] a WITH (READCOMMITTEDLOCK, FORCESEEK) ON a.[PlacementKeyId] = n.[k];";

    private const string IdentitySelect =
        "SELECT i.[IdentityKeyId], i.[ShardAlias], i.[ResourceType], i.[ResourceId], i.[PlacementKeyId], i.[PlacementEpoch], i.[State], i.[ReservationOwner] "
        + "FROM (VALUES {keys}) n([k]) JOIN [placement].[Identity] i WITH (READCOMMITTEDLOCK, FORCESEEK) ON i.[IdentityKeyId] = n.[k];";

    private const string PairSelect =
        "SELECT p.[TargetKeyId], p.[SentinelKeyId], p.[ExpectedOwner] "
        + "FROM (VALUES {keys}) n([k]) JOIN [placement].[CreatePair] p WITH (READCOMMITTEDLOCK, FORCESEEK) ON p.[TargetKeyId] = n.[k];";

    /// <summary>
    /// Reads back every row <paramref name="recorded"/> wrote, on the unit's transaction, and decides
    /// <see cref="Matches"/>. Nothing is read when nothing was recorded.
    /// </summary>
    /// <param name="connection">The unit's connection.</param>
    /// <param name="transaction">The unit's transaction, holding F and K.</param>
    /// <param name="commandTimeoutSeconds">Each batch's command timeout.</param>
    /// <param name="recorded">The catalog writes the unit recorded, in order.</param>
    /// <param name="changes">Every change the unit registered; only the Placement stream's are compared.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>
    /// Whether every stored row is exactly as recorded and the recorded writes are exactly the changes; <see langword="false"/>
    /// also when a batch returned fewer result sets than it holds kinds.
    /// </returns>
    /// <exception cref="SqlException">The store failed; it can quote key values, so the caller maps it.</exception>
    /// <exception cref="PlacementUnavailableException">SqlClient failed other than by a SQL error.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal static async Task<bool> VerifyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        IReadOnlyList<CatalogWrite> recorded,
        IReadOnlyList<UnitChange> changes,
        CancellationToken cancellationToken)
    {
        CatalogRowSet expected = CatalogRowSet.Concat(recorded.Select(w => w.Rows));
        var assignments = new List<AssignmentRow>();
        var identities = new List<IdentityRow>();
        var pairs = new List<PairRow>();
        foreach (ReadBatch batch in Plan(expected))
        {
            // The I/O only reads; whether every result set came back is decided outside the SqlClient boundary.
            bool complete = await PlacementSqlBoundary.RunAsync(
                    async () =>
                    {
#pragma warning disable CA2100 // Composed only from this class's constants and parameter indices; every value is a parameter.
                        await using var command = new SqlCommand(Text(batch), connection, transaction) { CommandTimeout = commandTimeoutSeconds };
#pragma warning restore CA2100
                        Bind(command, "@a", batch.AssignmentKeys);
                        Bind(command, "@i", batch.IdentityKeys);
                        Bind(command, "@p", batch.PairKeys);
                        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                        // One result set per kind the batch holds, in Text's order; a SELECT returns its set even when
                        // empty. The reader starts on the first set, and each later kind moves to the next.
                        bool first = true;
                        if (batch.AssignmentKeys.Count > 0)
                        {
                            if (!first && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                                return false;
                            }

                            first = false;
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                assignments.Add(new AssignmentRow(
                                    Hex(reader, 0), Hex(reader, 1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4)));
                            }
                        }

                        if (batch.IdentityKeys.Count > 0)
                        {
                            if (!first && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                                return false;
                            }

                            first = false;
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                identities.Add(new IdentityRow(
                                    Hex(reader, 0),
                                    reader.GetString(1),
                                    reader.GetString(2),
                                    reader.GetString(3),
                                    Hex(reader, 4),
                                    reader.GetInt64(5),
                                    reader.GetByte(6),
                                    Hex(reader, 7)));
                            }
                        }

                        if (batch.PairKeys.Count > 0)
                        {
                            if (!first && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                                return false;
                            }

                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                pairs.Add(new PairRow(Hex(reader, 0), Hex(reader, 1), Hex(reader, 2)));
                            }
                        }

                        return true;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!complete)
            {
                return false;
            }
        }

        return Matches(recorded, changes, new CatalogRowSet(assignments, identities, pairs));
    }

    /// <summary>
    /// Whether <paramref name="stored"/> is exactly the rows <paramref name="recorded"/> wrote, and
    /// <paramref name="recorded"/> exactly what the Placement-stream <paramref name="changes"/> say the catalog wrote.
    /// </summary>
    /// <param name="recorded">The catalog writes the unit recorded.</param>
    /// <param name="changes">Every change the unit registered; other streams are ignored.</param>
    /// <param name="stored">The rows read back.</param>
    /// <returns>
    /// <see langword="false"/> for any differing field, a missing, extra or duplicated stored row, a row recorded twice,
    /// a change with no recorded write, or a recorded write no change names.
    /// </returns>
    internal static bool Matches(IReadOnlyList<CatalogWrite> recorded, IReadOnlyList<UnitChange> changes, CatalogRowSet stored)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(stored);
        IEnumerable<CatalogEvidence> said = changes.Where(c => c.Stream == EvidenceStream.Placement).Select(CatalogEvidence.Of);
        if (!SameMultiset(said, recorded.SelectMany(w => w.Evidence)))
        {
            return false;
        }

        CatalogRowSet expected = CatalogRowSet.Concat(recorded.Select(w => w.Rows));
        return SameRows(expected.Assignments, stored.Assignments, r => r.PlacementKeyId)
            && SameRows(expected.Identities, stored.Identities, r => r.IdentityKeyId)
            && SameRows(expected.Pairs, stored.Pairs, r => r.TargetKeyId);
    }

    /// <summary>
    /// Plans the read in batches of at most <see cref="MaxKeysPerBatch"/> keys: every recorded row's key once, in order
    /// (assignments, then identities, then pairs), a batch filling across kinds before the next begins.
    /// </summary>
    /// <param name="recorded">The recorded rows.</param>
    /// <returns>The batches; none when nothing was recorded.</returns>
    internal static IReadOnlyList<ReadBatch> Plan(CatalogRowSet recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        IEnumerable<(int Kind, string Key)> keys = recorded.Assignments.Select(r => (0, r.PlacementKeyId))
            .Concat(recorded.Identities.Select(r => (1, r.IdentityKeyId)))
            .Concat(recorded.Pairs.Select(r => (2, r.TargetKeyId)));
        return
        [
            .. keys.Chunk(MaxKeysPerBatch).Select(chunk => new ReadBatch(
                [.. chunk.Where(k => k.Kind == 0).Select(k => k.Key)],
                [.. chunk.Where(k => k.Kind == 1).Select(k => k.Key)],
                [.. chunk.Where(k => k.Kind == 2).Select(k => k.Key)])),
        ];
    }

    /// <summary>
    /// The batch's text: <c>SET ROWCOUNT 0</c>, then one <c>SELECT</c> for each kind the batch holds, joining a
    /// <c>VALUES</c> list of its keys (<c>@a</c>, <c>@i</c> and <c>@p</c>, numbered from 0) to the table's primary key.
    /// </summary>
    /// <param name="batch">The batch.</param>
    /// <returns>The text. Every value is a parameter.</returns>
    internal static string Text(ReadBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        // A missing row is a valid answer to a read, so pin ROWCOUNT in the batch: a session SET ROWCOUNT must not drop a
        // row the comparison would then report missing for the wrong reason, or hide one. The batch binds parameters, so it
        // runs through sp_executesql, and the SET reverts when the batch returns.
        var text = new StringBuilder("SET ROWCOUNT 0;");
        Append(text, AssignmentSelect, "@a", batch.AssignmentKeys.Count);
        Append(text, IdentitySelect, "@i", batch.IdentityKeys.Count);
        Append(text, PairSelect, "@p", batch.PairKeys.Count);
        return text.ToString();
    }

    private static void Append(StringBuilder text, string select, string prefix, int count)
    {
        if (count == 0)
        {
            return;
        }

        string values = string.Join(", ", Enumerable.Range(0, count).Select(n => string.Create(CultureInfo.InvariantCulture, $"({prefix}{n})")));
        text.Append(' ').Append(select.Replace("{keys}", values, StringComparison.Ordinal));
    }

    private static void Bind(SqlCommand command, string prefix, IReadOnlyList<string> keys)
    {
        for (int n = 0; n < keys.Count; n++)
        {
            command.Parameters.Add(new SqlParameter(string.Create(CultureInfo.InvariantCulture, $"{prefix}{n}"), SqlDbType.Binary, 32)
            {
                Value = Convert.FromHexString(keys[n]),
            });
        }
    }

    private static string Hex(SqlDataReader reader, int ordinal) => Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(ordinal));

    // Each recorded key once (a row written twice in one unit is refused), each stored key once, and every stored row equal
    // to the recorded row of its key. With equal counts that is the same set of rows.
    private static bool SameRows<T>(IReadOnlyList<T> recorded, IReadOnlyList<T> stored, Func<T, string> key)
    {
        var byKey = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (T row in recorded)
        {
            if (!byKey.TryAdd(key(row), row))
            {
                return false;
            }
        }

        if (stored.Count != byKey.Count)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return stored.All(row => seen.Add(key(row)) && byKey.TryGetValue(key(row), out T? expected) && EqualityComparer<T>.Default.Equals(row, expected));
    }

    private static bool SameMultiset(IEnumerable<CatalogEvidence> left, IEnumerable<CatalogEvidence> right)
    {
        var counts = new Dictionary<CatalogEvidence, int>();
        foreach (CatalogEvidence item in left)
        {
            counts[item] = counts.GetValueOrDefault(item) + 1;
        }

        foreach (CatalogEvidence item in right)
        {
            if (counts.GetValueOrDefault(item) == 0)
            {
                return false;
            }

            counts[item]--;
        }

        return counts.Values.All(count => count == 0);
    }
}

/// <summary>The keys one read-back batch reads, by row kind.</summary>
/// <param name="AssignmentKeys">Keyed placement-key ids of assignment rows.</param>
/// <param name="IdentityKeys">Keyed identity ids of identity rows.</param>
/// <param name="PairKeys">Keyed target ids of create pair rows.</param>
internal sealed record ReadBatch(IReadOnlyList<string> AssignmentKeys, IReadOnlyList<string> IdentityKeys, IReadOnlyList<string> PairKeys)
{
    /// <summary>Gets the number of keys, which is the number of parameters the batch binds.</summary>
    public int Count => AssignmentKeys.Count + IdentityKeys.Count + PairKeys.Count;
}
