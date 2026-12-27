using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Ledger;

/// <summary>
/// The SQL Server mutation ledger over <c>[ledger].[Intent]</c> and <c>[ledger].[OperationIdentity]</c>: a <c>Claimed</c>
/// insert enlisted in a placement unit under F+K, which registers a sealable change so the unit's commit appends and
/// seals its evidence (A3.3a), and a verified read by ledger key L. There is no standalone claim: one committed on its
/// own connection would be outside every unit, lock and seal. Nothing here dispatches.
/// </summary>
/// <remarks>
/// <para>
/// The replay facts are sealed with the <see cref="IReplayFactProtector"/> before they reach SQL and opened and verified
/// on every read: a record whose envelope does not authenticate for its L and key version, whose facts do not rebuild L
/// from the configured federation, or whose stored operation identities differ from the facts is unavailable, never
/// absent. There is no production protector yet, so no host can construct this store.
/// </para>
/// <para>
/// Every failure is reported as the payload-free <see cref="PlacementUnavailableException"/>: SQL errors can quote key
/// values. Cancellation surfaces as <see cref="OperationCanceledException"/>. Thread-safe; a read opens its own
/// connection, and a claim runs on its unit's.
/// </para>
/// </remarks>
internal sealed class SqlMutationLedger : IMutationLedger
{
    /// <summary>The refusal when no counted replay fact sealing is configured.</summary>
    internal const string NoReplayFactSealing =
        "The mutation ledger needs counted replay fact sealing (ReplayFactSealing: a replay fact protector behind a durable encryption counter) "
        + "to seal its replay facts, and none is configured. The ledger never stores replay facts unencrypted, and never encrypts uncounted; "
        + "production replay key custody is not implemented yet.";

    // The interaction kinds a claim is admitted for until #118: neither can create (upserts are rejected, V1).
    private static readonly FrozenSet<string> ClaimableKinds = FrozenSet.ToFrozenSet(["update", "delete"], StringComparer.Ordinal);

    // SQL Server allows 2100 parameters per command; each identity row takes one.
    private const int IdentitiesPerBatch = 1000;

    private const string InsertIntent =
        """
        SET XACT_ABORT ON;
        INSERT INTO [ledger].[Intent] ([LedgerKey], [State], [AdmissionId], [TargetShardAlias], [TargetGeneration], [TargetEpoch], [FactsKeyVersion], [Facts])
        OUTPUT INSERTED.[AdmissionId]
        SELECT @ledgerKey, 'Claimed', @admissionId, @alias, @generation, @epoch, @keyVersion, @facts
        WHERE NOT EXISTS (SELECT 1 FROM [ledger].[Intent] WITH (UPDLOCK, HOLDLOCK) WHERE [LedgerKey] = @ledgerKey);
        """;

    // What the claim actually wrote under L, as one aggregate row whatever the session's ROWCOUNT: the row count, the rows
    // of this admission, and SHA-256 over the keys' uppercase hex in key order.
    private const string VerifyIdentities =
        """
        SELECT COUNT_BIG(*),
               COALESCE(SUM(CASE WHEN [AdmissionId] = @admissionId THEN 1 ELSE 0 END), 0),
               HASHBYTES('SHA2_256', STRING_AGG(CONVERT(varchar(max), CONVERT(varchar(64), [IdentityKey], 2)), '') WITHIN GROUP (ORDER BY [IdentityKey]))
        FROM [ledger].[OperationIdentity] WHERE [LedgerKey] = @ledgerKey;
        """;

    // The latest attempt on the ledger key's lock and whether it is settled (has a seal row).
    private const string LatestLedgerAttempt =
        """
        SELECT TOP (1) CASE WHEN EXISTS (SELECT 1 FROM [unit].[Seal] s WHERE s.[AttemptId] = p.[AttemptId]) THEN 1 ELSE 0 END
        FROM [unit].[PendingMembership] p
        WHERE p.[KeyClass] = 1 AND p.[Keyed] = @keyed
        ORDER BY p.[AttemptSeq] DESC;
        """;

    private const string ReadIntent =
        """
        SELECT [State], [AdmissionId], [TargetShardAlias], [TargetGeneration], [TargetEpoch], [FactsKeyVersion], [Facts], [RowVersion]
        FROM [ledger].[Intent] WHERE [LedgerKey] = @ledgerKey;
        SELECT [IdentityKey], [AdmissionId] FROM [ledger].[OperationIdentity] WHERE [LedgerKey] = @ledgerKey;
        """;

    private readonly string _connectionString;
    private readonly string _federation;
    private readonly IPlacementKeyProtector _keys;
    private readonly IReplayFactProtector _opener;

    /// <param name="connectionString">The runtime identity's connection string.</param>
    /// <param name="federation">The configured federation identity, from which every read rebuilds L.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <param name="sealing">
    /// The counted replay fact sealing; required. The ledger seals only through an allotment taken from it and opens through
    /// its open-only protector, so it has no uncounted encryption path.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> or <paramref name="federation"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">No replay fact sealing is configured (<see cref="NoReplayFactSealing"/>).</exception>
    public SqlMutationLedger(string connectionString, string federation, IPlacementKeyProtector keys, ReplayFactSealing? sealing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(federation);
        ArgumentNullException.ThrowIfNull(keys);
        _connectionString = connectionString;
        _federation = federation;
        _keys = keys;
        Sealing = sealing ?? throw new InvalidOperationException(NoReplayFactSealing);
        _opener = sealing.Opener;
    }

    /// <summary>Gets the counted sealing a caller takes each request's <see cref="EncryptionAllotment"/> from, before its unit runs.</summary>
    internal ReplayFactSealing Sealing { get; }

    /// <summary>
    /// Claims <paramref name="intent"/> inside <paramref name="unit"/>, enlisted in its transaction: the ledger's only
    /// enlisted claim. Before any SQL it requires the unit to be in this store's key lineage and to hold the claim's
    /// locks: the ledger-frame lock and every exact identity's lock, derived with this store's protector. It records the
    /// effective change only when its insert won (a losing claim is not a change), and any failure, or an outcome it
    /// cannot read, dooms the unit, so nothing it wrote can commit unrecorded.
    /// </summary>
    /// <returns><see langword="true"/> when it inserted the claim; <see langword="false"/> when L already had a record and nothing was written.</returns>
    /// <exception cref="PlacementLockWideningRequiredException">The unit does not hold one of the claim's locks; nothing is written and the unit is doomed.</exception>
    /// <exception cref="PlacementUnavailableException">
    /// The unit is in another key lineage, or the claim failed or did not write what it should; the unit is doomed.
    /// </exception>
    /// <exception cref="PlacementDeadlockVictimException">The claim was chosen as a deadlock victim; the unit is doomed.</exception>
    /// <exception cref="ArgumentException">
    /// The intent was built for another federation or identity key, or <paramref name="allotment"/> was not issued by
    /// <see cref="Sealing"/>; nothing is written, and a foreign allotment dooms the unit.
    /// </exception>
    /// <param name="intent">The admission to claim.</param>
    /// <param name="unit">The open unit the claim is enlisted in.</param>
    /// <param name="allotment">
    /// The request's encryption allotment, taken from <see cref="Sealing"/> before the unit ran: the replay facts are sealed
    /// only through it, never refilled here. An exhausted allotment fails the claim (503) and dooms the unit.
    /// </param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    internal async Task<bool> TryClaimAsync(LedgerIntent intent, SqlPlacementUnitOfWork unit, EncryptionAllotment allotment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(allotment);

        // Before any encryption or SQL: the allotment must be this ledger's, or it would charge another counter and seal
        // facts this ledger's opener cannot read.
        if (!allotment.IsIssuedBy(Sealing))
        {
            unit.Doom();
            throw new ArgumentException("The encryption allotment was not issued by this ledger's replay fact sealing.", nameof(allotment));
        }

        // Before any SQL: the unit's locks must come from this store's key, and cover this claim.
        if (!string.Equals(unit.Locks.KeyId, _keys.KeyId, StringComparison.Ordinal))
        {
            unit.Doom();
            throw new PlacementUnavailableException();
        }

        // Everything derivable is derived before any SQL: the locks and the change a winning claim registers. A protector
        // failure here writes nothing; it still dooms the unit, like every failure in this claim.
        PlacementLockKey[] locks;
        UnitChange change;
        try
        {
            locks = ClaimLocks(intent.Facts);
            change = ClaimChange(intent);
        }
        catch
        {
            unit.Doom();
            throw;
        }

        unit.RequireLocks(locks);
        ISqlUnitContext context = unit;
        bool won;
        try
        {
            won = await ClaimAsync(intent, allotment.Protector, context.Connection, context.Transaction, cancellationToken).ConfigureAwait(false);

            // Only a winning insert is a change; a losing claim wrote nothing. Registration stays inside the scope that
            // dooms the unit, so a winning insert can never be left in an open unit with no registered change.
            if (won)
            {
                unit.RecordChange(change);
            }
        }
        catch (SqlException sql)
        {
            if (sql.Errors.Cast<SqlError>().Any(error => error.Number == SqlPlacementUnits.DeadlockVictimError) && !cancellationToken.IsCancellationRequested)
            {
                unit.MarkDeadlockVictim();
                throw new PlacementDeadlockVictimException();
            }

            unit.Doom();
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
        catch
        {
            unit.Doom();
            throw;
        }

        return won;
    }

    /// <summary>
    /// The draft of the <c>Claimed</c> record a winning <see cref="TryClaimAsync(LedgerIntent, SqlPlacementUnitOfWork, EncryptionAllotment, CancellationToken)"/>
    /// registers: genesis of the claim's ledger chain, with no facts, which the unit derives at commit.
    /// </summary>
    /// <param name="intent">The claimed intent.</param>
    /// <param name="activationId">The unit's activation.</param>
    /// <param name="utc">The time of the decision.</param>
    /// <returns>The draft to pass to <see cref="IPlacementUnitOfWork.CommitAsync"/>.</returns>
    internal EvidenceDraft ClaimedDraft(LedgerIntent intent, Guid activationId, DateTimeOffset utc)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return new EvidenceDraft(
            EvidenceStream.Ledger, LedgerRecordKey(intent.Facts), EvidenceTransitions.Claimed, intent.Binding.Target, activationId, 1, utc,
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    // The claim as a sealable change: genesis of the ledger chain for the claim's ledger frame, from this store's
    // federation and protector, with the semantic facts adoption compares (IEvidenceWriter). The caller-scope and grant
    // digests are carried as the claim supplies them; their purposes are checked under #110.
    private UnitChange ClaimChange(LedgerIntent intent)
    {
        LedgerReplayFacts facts = intent.Facts;
        return new UnitChange(
            EvidenceStream.Ledger,
            LedgerRecordKey(facts),
            1,
            EvidenceTransitions.Claimed,
            intent.Binding.Target,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ClaimFacts.AdmissionId] = intent.Binding.AdmissionId.ToString("D"),
                [ClaimFacts.Fingerprint] = intent.Binding.Fingerprint,
                [ClaimFacts.CallerScopeHash] = facts.CallerScopeHash,
                [ClaimFacts.GrantDigest] = facts.GrantDigest,
                [ClaimFacts.InteractionKind] = facts.InteractionKind,
            },
            _keys.ProtectLock(PlacementLockClass.EvidenceHead, LedgerChain(facts)));
    }

    private PlacementFrame LedgerFrame(LedgerReplayFacts facts) =>
        PlacementFrame.Ledger(_federation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken);

    // The claim's ledger chain: its record key names the chain, and its evidence head lock serializes the chain's head.
    private PlacementFrame LedgerChain(LedgerReplayFacts facts) => PlacementFrame.Chain(EvidenceChainKind.Ledger, LedgerFrame(facts));

    private string LedgerRecordKey(LedgerReplayFacts facts) => _keys.ProtectRecordKey(LedgerChain(facts));

    /// <summary>The fact names of a <c>Claimed</c> record.</summary>
    internal static class ClaimFacts
    {
        internal const string AdmissionId = "admissionId";
        internal const string Fingerprint = "fingerprint";
        internal const string CallerScopeHash = "callerScopeHash";
        internal const string GrantDigest = "grantDigest";
        internal const string InteractionKind = "interactionKind";
    }

    // The locks a claim writes under: the ledger-frame lock for L, the identity lock of every exact identity and the
    // evidence head lock of its ledger chain, from this store's federation and protector, never from the intent's own
    // lists. The head lock puts the chain's head in the manifest's affected keys and pending membership.
    private PlacementLockKey[] ClaimLocks(LedgerReplayFacts facts) =>
    [
        _keys.ProtectLock(PlacementLockClass.Ledger, LedgerFrame(facts)),
        .. facts.Identities.Select(identity => _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
        _keys.ProtectLock(PlacementLockClass.EvidenceHead, LedgerChain(facts)),
    ];

    // The claim's statements on its unit's connection and transaction, which it never commits or rolls back. Never
    // exposed, so no caller can write a claim into a unit's transaction without the unit knowing.
    private async Task<bool> ClaimAsync(
        LedgerIntent intent, IReplayFactProtector counted, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        AdmissionBinding binding = intent.Binding;

        // Before anything is written: the intent must be this store's, or ReadAsync could never verify what it wrote.
        intent.RequireBuiltWith(_federation, _keys);

        // No create can be claimed until the Claimed evidence and replay facts are complete (#118): they cannot carry a
        // create's frozen sentinels, assigned IDs or reservations yet. The interaction kind is free text, so only kinds
        // that cannot create are admitted, whatever the sentinel map says; a binding with sentinels is refused too.
        if (!ClaimableKinds.Contains(intent.Facts.InteractionKind) || binding.Sentinels.Count > 0)
        {
            throw new ArgumentException("The ledger cannot claim a create, or an interaction that may create, yet (#118).", nameof(intent));
        }

        ReplayFactsEnvelope envelope;
        try
        {
            envelope = intent.Facts.Seal(counted, binding.LedgerKey, binding.Target);
        }
        catch (CryptographicException)
        {
            throw new PlacementUnavailableException();
        }

        byte[] ledgerKey = Convert.FromHexString(binding.LedgerKey);
        await using (var insert = new SqlCommand(InsertIntent, connection, transaction))
        {
            insert.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = ledgerKey });
            insert.Parameters.Add(new SqlParameter("@admissionId", SqlDbType.UniqueIdentifier) { Value = binding.AdmissionId });
            insert.Parameters.Add(new SqlParameter("@alias", SqlDbType.VarChar, 32) { Value = binding.Target.ShardAlias.Value });
            insert.Parameters.Add(new SqlParameter("@generation", SqlDbType.BigInt) { Value = binding.Target.Generation });
            insert.Parameters.Add(new SqlParameter("@epoch", SqlDbType.BigInt) { Value = binding.Target.PlacementEpoch });
            insert.Parameters.Add(new SqlParameter("@keyVersion", SqlDbType.Int) { Value = envelope.KeyVersion });
            insert.Parameters.Add(new SqlParameter("@facts", SqlDbType.VarBinary, -1) { Value = envelope.Ciphertext.ToArray() });
            // The inserted row decides, never a row count: a session with NOCOUNT ON reports none. No row means L already
            // had a record and nothing was written; a row that is not this admission is an outcome that cannot be read.
            object? inserted = await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (inserted is null)
            {
                return false;
            }

            if (inserted is not Guid admission || admission != binding.AdmissionId)
            {
                throw new PlacementUnavailableException();
            }
        }

        foreach (string[] batch in intent.IdentityKeys.Chunk(IdentitiesPerBatch))
        {
            await using SqlCommand identities = InsertIdentities(connection, transaction, ledgerKey, binding.AdmissionId, batch);
            await identities.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // The outcome, not the session's settings, decides: a nonzero SET ROWCOUNT silently truncates an INSERT, so the
        // claim confirms that exactly the expected identity rows exist under L before it reports success. Otherwise it
        // throws, and the caller's transaction must not commit (the standalone claim's is rolled back on disposal).
        if (!await WroteExactlyAsync(connection, transaction, ledgerKey, binding.AdmissionId, intent.IdentityKeys, cancellationToken).ConfigureAwait(false))
        {
            throw new PlacementUnavailableException();
        }

        return true;
    }

    private static async Task<bool> WroteExactlyAsync(
        SqlConnection connection, SqlTransaction transaction, byte[] ledgerKey, Guid admissionId, IReadOnlyList<string> identityKeys, CancellationToken cancellationToken)
    {
        await using var verify = new SqlCommand(VerifyIdentities, connection, transaction);
        verify.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = ledgerKey });
        verify.Parameters.Add(new SqlParameter("@admissionId", SqlDbType.UniqueIdentifier) { Value = admissionId });
        await using SqlDataReader row = await verify.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await row.ReadAsync(cancellationToken).ConfigureAwait(false) || row[2] is not byte[] digest)
        {
            return false;
        }

        // The keys are in ordinal order of their lowercase hex, which is their byte order, as ORDER BY [IdentityKey] sorts.
        byte[] expected = SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(identityKeys).ToUpperInvariant()));
        return row.GetInt64(0) == identityKeys.Count && Convert.ToInt64(row[1], CultureInfo.InvariantCulture) == identityKeys.Count
            && CryptographicOperations.FixedTimeEquals(digest, expected);
    }

    /// <inheritdoc/>
    public async Task<LedgerRecord?> ReadAsync(string ledgerKey, CancellationToken cancellationToken)
    {
        if (!IsSha256Hex(ledgerKey))
        {
            throw new ArgumentException("Must be 64 lowercase hex characters.", nameof(ledgerKey));
        }

        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await ReadAsync(ledgerKey, connection, transaction: null, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// Reads L on a caller's connection (and transaction, if any). A short read is never trusted: the stored identities
    /// must be exactly the ones the sealed facts recompute, so a result truncated by the session's settings is refused as
    /// unavailable rather than returned as a smaller set.
    /// </summary>
    internal async Task<LedgerRecord?> ReadAsync(string ledgerKey, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        if (!IsSha256Hex(ledgerKey))
        {
            throw new ArgumentException("Must be 64 lowercase hex characters.", nameof(ledgerKey));
        }

        StoredIntent? stored;
        var identities = new List<(string Key, Guid AdmissionId)>();
        try
        {
            await using var read = new SqlCommand(ReadIntent, connection, transaction);
            read.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = Convert.FromHexString(ledgerKey) });
            await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            stored = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new StoredIntent(
                    reader.GetString(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt32(5),
                    (byte[])reader.GetValue(6),
                    BinaryPrimitives.ReadUInt64BigEndian((byte[])reader.GetValue(7)))
                : null;
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                identities.Add((Convert.ToHexStringLower((byte[])reader.GetValue(0)), reader.GetGuid(1)));
            }
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlacementUnavailableException();
        }

        if (stored is null)
        {
            return null;
        }

        LedgerRecord record = Verify(_federation, _keys, _opener, ledgerKey, stored, identities);

        // A record is returned only once its attempt is settled: while the latest attempt on the ledger key has no seal
        // row, the committed row may never be sealed, so the read fails closed rather than return an unsealed record.
        try
        {
            await using var latest = new SqlCommand(LatestLedgerAttempt, connection, transaction);
            latest.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32)
            {
                Value = Convert.FromHexString(_keys.ProtectLock(PlacementLockClass.Ledger, LedgerFrame(record.Facts)).Keyed),
            });
            if (await latest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1)
            {
                throw new PlacementUnavailableException();
            }
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlacementUnavailableException();
        }

        return record;
    }

    private static SqlCommand InsertIdentities(SqlConnection connection, SqlTransaction transaction, byte[] ledgerKey, Guid admissionId, string[] identityKeys)
    {
        var text = new StringBuilder("INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey]) VALUES ");
        var command = new SqlCommand { Connection = connection, Transaction = transaction };
        command.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = ledgerKey });
        command.Parameters.Add(new SqlParameter("@admissionId", SqlDbType.UniqueIdentifier) { Value = admissionId });
        for (int i = 0; i < identityKeys.Length; i++)
        {
            text.Append(i == 0 ? string.Empty : ", ").Append(CultureInfo.InvariantCulture, $"(@ledgerKey, @admissionId, @identity{i})");
            command.Parameters.Add(new SqlParameter($"@identity{i}", SqlDbType.Binary, 32) { Value = Convert.FromHexString(identityKeys[i]) });
        }

        // Only parameter names are composed into the text; every value is a parameter.
#pragma warning disable CA2100
        command.CommandText = text.Append(';').ToString();
#pragma warning restore CA2100
        return command;
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// Opens and restores a stored row and its identity rows. A row that does not verify (tampered, sealed for another L,
    /// inconsistent with its facts, or holding an interaction kind no claim admits) is the payload-free unavailable
    /// failure, never the <see cref="ArgumentException"/> a caller's bad input gets.
    /// </summary>
    /// <exception cref="PlacementUnavailableException">The stored row does not verify.</exception>
    internal static LedgerRecord Verify(
        string federation,
        IPlacementKeyProtector keys,
        IReplayFactProtector opener,
        string ledgerKey,
        StoredIntent stored,
        IReadOnlyList<(string Key, Guid AdmissionId)> identities)
    {
        try
        {
            if (identities.Any(identity => identity.AdmissionId != stored.AdmissionId))
            {
                throw new PlacementUnavailableException();
            }

            var target = new Target(ShardAlias.Parse(stored.Alias), stored.Generation, stored.Epoch);
            LedgerReplayFacts facts = LedgerReplayFacts.Open(opener, ledgerKey, target, new ReplayFactsEnvelope(stored.KeyVersion, stored.Facts));
            return LedgerRecord.Restore(
                federation, ledgerKey, stored.State, target, stored.AdmissionId, facts, [.. identities.Select(identity => identity.Key)], stored.Version, keys);
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    internal sealed record StoredIntent(string State, Guid AdmissionId, string Alias, long Generation, long Epoch, int KeyVersion, byte[] Facts, ulong Version);
}
