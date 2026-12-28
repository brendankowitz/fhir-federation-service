using System.Data;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// Single-attempt settlement for SQL placement units (A3.3a: ledger-only attempts). It is the runner's settle delegate
/// and each sealed commit's own settlement after COMMIT.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SettleAsync"/> reads the attempt's durable manifest first and takes its lock set from
/// <see cref="EvidenceManifest.AffectedKeys"/>, never from SQL. In a fresh settlement unit (shared F and exactly those
/// K locks, never C) it reads the attempt row, its pending membership and its receipts latest-committed, and requires
/// each to match the manifest, every external predecessor to be the canonical receipt at its position, and every
/// dependency to be the canonical manifest of its attempt. Only then does it finish the original seal: it adopts a
/// verified seal already in the store, or writes one, and requires it to equal the seal derived from the manifest and
/// the attempt row's committed range (<see cref="CommitSeal.FromCommitted"/>: exactly the manifest's n catalog members,
/// an empty range for a ledger-only attempt). It records the seal row, which clears the attempt's pending membership, in the same
/// transaction, and commits.
/// </para>
/// <para>
/// <b>Fail closed.</b> No manifest, a manifest of another activation, any SQL that disagrees with it, a seal that
/// differs, or a seal row with another hash is <see cref="AttemptOutcome.Uncertain"/>. A missing attempt row is also
/// <see cref="AttemptOutcome.Uncertain"/>: in v1 absence stays uncertain, because nothing proves an intact primary,
/// so this settler never returns <see cref="AttemptOutcome.ProvenRolledBack"/>. Only fenced recovery exclusion sets
/// such an attempt aside, and that is not a rollback (see "Single-attempt settlement" in
/// <c>docs/vnext/write-placement.md</c>). An attempt whose committed range does not cover exactly its manifest's catalog
/// members is <see cref="AttemptOutcome.Uncertain"/>; one that does seals with that range, unless a catalog member is
/// after its chain's genesis (sequence above 1), which no rebuild restores yet: that attempt is
/// <see cref="AttemptOutcome.Uncertain"/> too.
/// </para>
/// <para>
/// Store failures are payload-free <see cref="PlacementUnavailableException"/>, and so is a deadlock: only
/// <c>BeginAsync</c> and operations on an open unit raise <see cref="PlacementDeadlockVictimException"/>. The caller's
/// cancellation propagates as <see cref="OperationCanceledException"/> and leaves the attempt unsettled.
/// </para>
/// </remarks>
internal sealed class SqlAttemptSettler : IEvidenceRecovery
{
    // The attempt row is read with an update lock held to the end of the settlement transaction, through the seal insert:
    // [placement].[AdvanceCatalogCounter] cannot give the attempt a range between this read of its range and the seal
    // built from it. An advance waits on the row, and once the seal commits it refuses the sealed attempt. UPDLOCK reads
    // the latest committed row, as READCOMMITTEDLOCK did; it is the row settlement already reads, after F and K, so no
    // new lock order. The attempt and its seal are single rows read by primary key. Its membership (through
    // IX_PendingMembership_AttemptId) and its receipts (the prefix of PK_Receipt) are several rows each, sought
    // (FORCESEEK, #178) so they never scan past other units' uncommitted rows.
    private const string ReadAttempt =
        """
        SELECT [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst]
        FROM [unit].[Attempt] WITH (UPDLOCK, ROWLOCK) WHERE [AttemptId] = @attempt;
        SELECT [KeyClass], [Keyed]
        FROM [unit].[PendingMembership] WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE [AttemptId] = @attempt ORDER BY [KeyClass], [Keyed];
        SELECT [Stream], [RecordKey], [Sequence], [ContentHash]
        FROM [unit].[Receipt] WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE [AttemptId] = @attempt ORDER BY [Ordinal];
        SELECT [ContentHash] FROM [unit].[Seal] WITH (READCOMMITTEDLOCK) WHERE [AttemptId] = @attempt;
        """;

    // One row, but by UQ_Receipt_Position and a key lookup for ContentHash, not by the primary key: the shape the chain head
    // read's receipt join had when it scanned unhinted (CI run 52293629350), so it is sought too (FORCESEEK, #178).
    private const string ReadPosition =
        """
        SELECT [AttemptId], [ContentHash]
        FROM [unit].[Receipt] WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE [Stream] = @stream AND [RecordKey] = @key AND [Sequence] = @sequence;
        """;

    private const string ReadManifestHash =
        """
        SELECT [ManifestContentHash] FROM [unit].[Attempt] WITH (READCOMMITTEDLOCK) WHERE [AttemptId] = @attempt;
        """;

    private const string InsertSeal =
        """
        INSERT INTO [unit].[Seal] ([AttemptId], [ManifestContentHash], [ContentHash]) VALUES (@attempt, @manifest, @hash);
        """;

    private static readonly string Genesis = new('0', 64);

    private readonly SqlPlacementUnits _units;
    private readonly IEvidenceWriter _writer;

    internal SqlAttemptSettler(SqlPlacementUnits units, IEvidenceWriter writer)
    {
        _units = units;
        _writer = writer;
    }

    /// <inheritdoc/>
    public async Task<AttemptOutcome> SettleAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        (EvidenceManifest Manifest, ManifestReceipt Receipt)? found =
            await _units.BoundedAsync(token => _writer.GetManifestAsync(attemptId, token), cancellationToken).ConfigureAwait(false);
        if (found is not { } durable || durable.Manifest.AttemptId != attemptId || durable.Receipt.AttemptId != attemptId
            || durable.Manifest.ActivationId != _units.ExpectedActivation)
        {
            return AttemptOutcome.Uncertain;
        }

        EvidenceManifest manifest = durable.Manifest;
        SqlPlacementUnitOfWork unit;
        try
        {
            unit = await _units.BeginAsync(manifest.AffectedKeys, forSettlement: true, cancellationToken).ConfigureAwait(false);
        }
        catch (PlacementDeadlockVictimException)
        {
            throw new PlacementUnavailableException();
        }

        await using (unit.ConfigureAwait(false))
        {
            try
            {
                return await SettleUnderLocksAsync(unit, manifest, durable.Receipt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is SqlException or InvalidOperationException)
            {
                // Never rethrown: a SQL error can quote key values. Cancellation wins.
                cancellationToken.ThrowIfCancellationRequested();
                throw new PlacementUnavailableException();
            }
        }
    }

    /// <summary>Fails closed: reconciliation needs an activation fence, which is not implemented.</summary>
    /// <exception cref="PlacementUnavailableException">Always.</exception>
    public Task ReconcileAsync(Guid previousActivationId, Guid newActivationId, CancellationToken cancellationToken = default) =>
        throw new PlacementUnavailableException();

    private async Task<AttemptOutcome> SettleUnderLocksAsync(
        SqlPlacementUnitOfWork unit, EvidenceManifest manifest, ManifestReceipt manifestReceipt, CancellationToken cancellationToken)
    {
        Guid attemptId = manifest.AttemptId;
        (SqlAttempt sql, string? sealRow, int catalogCount, long? catalogFirst) = await ReadAsync(unit, manifest, manifestReceipt, cancellationToken).ConfigureAwait(false);
        if (sql != SqlAttempt.Committed)
        {
            return AttemptSettlement.Classify(attemptId, manifest, sql, SealStatus.Unavailable);
        }

        // Committed SQL that matches the manifest: finish the original seal, adopting one already durable. Its range is the
        // attempt row's, which must cover exactly the manifest's n catalog members (n derived from the verified manifest,
        // never from a caller); any other range writes no seal and leaves the attempt pending.
        if (CommitSeal.FromCommitted(manifest, manifestReceipt, catalogCount, catalogFirst) is not { } expected)
        {
            return AttemptOutcome.Uncertain;
        }

        // A3.3c-2c-1 (b): only placement geneses are sealed. A rebuild restores nothing after a chain's genesis, so an
        // attempt with any placement member after sequence 1 is not sealed here, whatever its range, until #168 can rebuild
        // it. From the verified manifest alone, no record read: it returns without verifying or adopting an evidence-store seal,
        // without writing one, and without inserting a SQL seal row. A SQL seal row already there, read above, is left alone.
        if (manifest.CatalogMutations.Any(member => member.Sequence != 1))
        {
            return AttemptOutcome.Uncertain;
        }

        // Blob I/O under F and K, bounded so a hung store never holds them (no C is taken here).
        SealReceipt? seal = await _units.BoundedAsync(token => _writer.VerifySealAsync(attemptId, token), cancellationToken).ConfigureAwait(false);
        if (seal is null)
        {
            // The original seal is absent: before writing it, the evidence it seals must read back and verify. Anything
            // unreadable or inconsistent leaves the attempt pending.
            if (!await MembersVerifyAsync(manifest, cancellationToken).ConfigureAwait(false)
                || !await DependenciesVerifyAsync(manifest, cancellationToken).ConfigureAwait(false))
            {
                return AttemptOutcome.Uncertain;
            }

            seal = await _units.BoundedAsync(token => _writer.AppendSealAsync(expected, token), cancellationToken).ConfigureAwait(false);
        }

        if (!seal.Seal.Equals(expected) || (sealRow is not null && !string.Equals(sealRow, seal.ContentHash, StringComparison.Ordinal)))
        {
            return AttemptSettlement.Classify(attemptId, manifest, sql, SealStatus.Invalid);
        }

        if (sealRow is null)
        {
            await using SqlCommand insert = Command(unit, InsertSeal);
            insert.Parameters.Add(Id("@attempt", attemptId));
            insert.Parameters.Add(Binary("@manifest", Convert.FromHexString(manifestReceipt.ContentHash)));
            insert.Parameters.Add(Binary("@hash", Convert.FromHexString(seal.ContentHash)));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await unit.CommitAsync([], cancellationToken).ConfigureAwait(false);
        }

        return AttemptSettlement.Classify(attemptId, manifest, sql, SealStatus.Verified);
    }

    // Reads every member record, and every external predecessor record, through the evidence store (bounded): the bytes
    // must verify against the receipt's hash, belong to this attempt and activation at the receipt's position, carry the
    // manifest's unit binding, and link to the predecessor receipt's hash (64 zeroes only at genesis). An unavailable read
    // is a failure like any other; only the caller's cancellation propagates.
    private async Task<bool> MembersVerifyAsync(EvidenceManifest manifest, CancellationToken cancellationToken)
    {
        Guid attemptId = manifest.AttemptId;
        foreach (ManifestMember member in manifest.Members)
        {
            if (await ReadAsync(member.Receipt, cancellationToken).ConfigureAwait(false) is not { } record
                || record.ActivationId != manifest.ActivationId
                || !record.Facts.TryGetValue(UnitChanges.UnitBindingFact, out string? binding) || binding != manifest.UnitBinding
                || record.PrevHash != (member.Predecessor?.ContentHash ?? Genesis))
            {
                return false;
            }

            if (member.Predecessor is { } predecessor && predecessor.AttemptId != attemptId
                && await ReadAsync(predecessor, cancellationToken).ConfigureAwait(false) is null)
            {
                return false;
            }
        }

        return true;
    }

    // Reads each direct dependency's durable manifest (bounded) and requires the receipt the store reads back to be the
    // one the manifest names. Absent, unreadable or different is a failure.
    private async Task<bool> DependenciesVerifyAsync(EvidenceManifest manifest, CancellationToken cancellationToken)
    {
        foreach (ManifestReceipt dependency in manifest.Dependencies)
        {
            (EvidenceManifest Manifest, ManifestReceipt Receipt)? stored;
            try
            {
                stored = await _units.BoundedAsync(token => _writer.GetManifestAsync(dependency.AttemptId, token), cancellationToken).ConfigureAwait(false);
            }
            catch (PlacementUnavailableException)
            {
                return false;
            }

            if (stored is not { } read || read.Receipt != dependency || read.Manifest.AttemptId != dependency.AttemptId)
            {
                return false;
            }
        }

        return true;
    }

    // One record read back for its receipt: null unless it is readable and its attempt and position are the receipt's.
    private async Task<EvidenceRecord?> ReadAsync(EvidenceReceipt receipt, CancellationToken cancellationToken)
    {
        EvidenceRecord record;
        try
        {
            record = await _units.BoundedAsync(token => _writer.ReadRecordAsync(receipt, token), cancellationToken).ConfigureAwait(false);
        }
        catch (PlacementUnavailableException)
        {
            return null;
        }

        return record.AttemptId == receipt.AttemptId
            && EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, receipt.ContentHash) == receipt
            ? record
            : null;
    }

    // The attempt's SQL as settlement sees it: Committed only when the attempt row, its pending membership, its receipts,
    // every external predecessor and every dependency match the manifest; also the seal row's hash, if any.
    private async Task<(SqlAttempt Sql, string? SealRow, int CatalogCount, long? CatalogFirst)> ReadAsync(
        SqlPlacementUnitOfWork unit, EvidenceManifest manifest, ManifestReceipt manifestReceipt, CancellationToken cancellationToken)
    {
        Guid attemptId = manifest.AttemptId;
        string? sealRow = null;
        int catalogCount;
        long? catalogFirst;
        (SqlAttempt, string?, int, long?) Uncertain = (SqlAttempt.Uncertain, null, 0, null);
        var positions = new (EvidenceStream Stream, byte[] Key)[manifest.Members.Count];
        await using (SqlCommand read = Command(unit, ReadAttempt))
        {
            read.Parameters.Add(Id("@attempt", attemptId));
            await using SqlDataReader rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            // In v1 nothing proves an intact primary, so a missing attempt row proves nothing: Uncertain.
            if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Uncertain;
            }

            // The catalog range (CatalogCount, CatalogFirst) is read here and checked against the manifest by the caller.
            if (rows[0] is not Guid activation || activation != manifest.ActivationId
                || rows[1] is not byte[] binding || Convert.ToHexStringLower(binding) != manifest.UnitBinding
                || rows[2] is not byte[] manifestHash || Convert.ToHexStringLower(manifestHash) != manifestReceipt.ContentHash
                || rows[3] is not int count
                || rows[4] is not (DBNull or long))
            {
                return Uncertain;
            }

            catalogCount = count;
            catalogFirst = rows[4] as long?;

            await rows.NextResultAsync(cancellationToken).ConfigureAwait(false);
            foreach (PlacementLockKey key in manifest.AffectedKeys.Keys)
            {
                if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false)
                    || rows[0] is not byte keyClass || keyClass != (byte)key.Class
                    || rows[1] is not byte[] keyed || Convert.ToHexStringLower(keyed) != key.Keyed)
                {
                    return Uncertain;
                }
            }

            if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Uncertain;
            }

            await rows.NextResultAsync(cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < positions.Length; i++)
            {
                if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false)
                    || rows[0] is not byte stream || !Enum.IsDefined((EvidenceStream)stream)
                    || rows[1] is not byte[] recordKey || rows[2] is not long sequence || sequence < 1
                    || rows[3] is not byte[] hash
                    || EvidenceReceipt.ForRecord(attemptId, (EvidenceStream)stream, recordKey, sequence, Convert.ToHexStringLower(hash)) != manifest.Members[i].Receipt)
                {
                    return Uncertain;
                }

                positions[i] = ((EvidenceStream)stream, recordKey);
            }

            if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Uncertain;
            }

            await rows.NextResultAsync(cancellationToken).ConfigureAwait(false);
            if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sealRow = rows[0] is byte[] sealHash ? Convert.ToHexStringLower(sealHash) : string.Empty;
            }
        }

        // External predecessors must be the canonical record at their position, and dependencies canonical manifests.
        for (int i = 0; i < positions.Length; i++)
        {
            if (manifest.Members[i].Predecessor is { } predecessor && predecessor.AttemptId != attemptId
                && !await IsCanonicalAsync(unit, positions[i].Stream, positions[i].Key, predecessor, cancellationToken).ConfigureAwait(false))
            {
                return Uncertain;
            }
        }

        foreach (ManifestReceipt dependency in manifest.Dependencies)
        {
            await using SqlCommand read = Command(unit, ReadManifestHash);
            read.Parameters.Add(Id("@attempt", dependency.AttemptId));
            if (await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not byte[] hash
                || Convert.ToHexStringLower(hash) != dependency.ContentHash)
            {
                return Uncertain;
            }
        }

        return (SqlAttempt.Committed, sealRow, catalogCount, catalogFirst);
    }

    // Whether an external predecessor is the canonical receipt at its chain position, read by the stream and key of the
    // member's own receipt row, which already matched the manifest.
    private async Task<bool> IsCanonicalAsync(
        SqlPlacementUnitOfWork unit, EvidenceStream stream, byte[] key, EvidenceReceipt predecessor, CancellationToken cancellationToken)
    {
        await using SqlCommand read = Command(unit, ReadPosition);
        read.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)stream });
        read.Parameters.Add(Binary("@key", key));
        read.Parameters.Add(new SqlParameter("@sequence", SqlDbType.BigInt) { Value = predecessor.Sequence });
        await using SqlDataReader row = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await row.ReadAsync(cancellationToken).ConfigureAwait(false)
            && row[0] is Guid attempt && row[1] is byte[] hash
            && EvidenceReceipt.ForRecord(attempt, stream, key, predecessor.Sequence, Convert.ToHexStringLower(hash)) == predecessor;
    }

    // Only this class's constant statements are passed; every value is a parameter.
#pragma warning disable CA2100
    private SqlCommand Command(ISqlUnitContext unit, string text) =>
        new(text, unit.Connection, unit.Transaction) { CommandTimeout = _units.CommandTimeoutSeconds };
#pragma warning restore CA2100

    private static SqlParameter Id(string name, Guid value) => new(name, SqlDbType.UniqueIdentifier) { Value = value };

    private static SqlParameter Binary(string name, byte[] value) => new(name, SqlDbType.Binary, 32) { Value = value };
}
