using System.Buffers.Binary;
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

    /// <summary>
    /// The encryptions one claim makes per body run: the claim facts, then the replay facts that name their ciphertext
    /// hash. A caller takes <c>Sealing.TakeAsync(EncryptionsPerClaim, …)</c> before the claim's unit runs.
    /// </summary>
    internal const int EncryptionsPerClaim = 2;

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
        FROM [ledger].[OperationIdentity] WITH (READCOMMITTEDLOCK) WHERE [LedgerKey] = @ledgerKey;
        """;

    // The latest attempt on the ledger key's lock and whether it is settled (has a seal row).
    private const string LatestLedgerAttempt =
        """
        SELECT TOP (1) CASE WHEN EXISTS (SELECT 1 FROM [unit].[Seal] s WITH (READCOMMITTEDLOCK) WHERE s.[AttemptId] = p.[AttemptId]) THEN 1 ELSE 0 END
        FROM [unit].[PendingMembership] p WITH (READCOMMITTEDLOCK)
        WHERE p.[KeyClass] = 1 AND p.[Keyed] = @keyed
        ORDER BY p.[AttemptSeq] DESC;
        """;

    // The receipts of the claim's two genesis records, ClaimFacts and Claimed, by their positions.
    private const string ReadClaimReceipts =
        """
        SELECT [RecordKey], [AttemptId], [ContentHash]
        FROM [unit].[Receipt] WITH (READCOMMITTEDLOCK)
        WHERE [Stream] = @stream AND [Sequence] = 1 AND [RecordKey] IN (@claimed, @claimFacts);
        """;

    // A read's locks, in a unit's order: F shared (the activation row, as a unit's fence holds it), then the frame's ledger
    // lock K shared, both held to the end of the read's short transaction. K is the lock a claim holds exclusively from
    // before it seals until it commits, so a read waits for a claim in flight even before its Intent row exists. Both
    // waits are bounded by the lock timeout (LOCK_TIMEOUT for F, prefixed per store; @timeout for K).
    private const string TakeReadLocks =
        """
        DECLARE @fence int = (SELECT COUNT(*) FROM [unit].[Activation] WITH (HOLDLOCK, ROWLOCK) WHERE [Singleton] = 1);
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = @timeout;
        SELECT @result;
        """;

    // Every read that feeds a replay decision is a locking read (READCOMMITTEDLOCK), never a row version: under
    // READ_COMMITTED_SNAPSHOT a row-versioned read would see a first claim still in flight as absent, and the replay would
    // report an operation in flight as absent. (It could not claim again: the claim takes UPDLOCK, HOLDLOCK.) A locking
    // read waits for that claim to commit or roll back, bounded by the command timeout (503).
    private const string ReadIntent =
        """
        SELECT [State], [AdmissionId], [TargetShardAlias], [TargetGeneration], [TargetEpoch], [FactsKeyVersion], [Facts], [RowVersion]
        FROM [ledger].[Intent] WITH (READCOMMITTEDLOCK) WHERE [LedgerKey] = @ledgerKey;
        SELECT [IdentityKey], [AdmissionId] FROM [ledger].[OperationIdentity] WITH (READCOMMITTEDLOCK) WHERE [LedgerKey] = @ledgerKey;
        """;

    private readonly string _connectionString;
    private readonly string _federation;
    private readonly IPlacementKeyProtector _keys;
    private readonly IReplayFactProtector _opener;
    private readonly IEvidenceWriter _evidence;
    private readonly TimeSpan _evidenceTimeout;
    private readonly int _lockTimeoutMilliseconds;
    private readonly string _takeReadLocks;

    /// <param name="connectionString">The runtime identity's connection string.</param>
    /// <param name="federation">The configured federation identity, from which every read rebuilds L.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <param name="sealing">
    /// The counted replay fact sealing; required. The ledger seals only through an allotment taken from it and opens through
    /// its open-only protector, so it has no uncounted encryption path.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString"/> or <paramref name="federation"/> is empty, or the connection string sets
    /// <c>Command Timeout=0</c> (an infinite wait).
    /// </exception>
    /// <param name="evidence">
    /// The evidence store the claim's units write to: a read opens the claim facts from its ClaimFacts record and checks
    /// them against its Claimed record and the replay facts.
    /// </param>
    /// <param name="evidenceTimeout">
    /// The bound on one evidence read, 30 seconds when omitted: a read whose task is still running then is abandoned,
    /// whether or not the store honours cancellation, and the ledger read is 503. It bounds only the task the store
    /// returns; a store that blocks before returning it breaks the <see cref="IEvidenceWriter"/> contract and is not
    /// bounded.
    /// </param>
    /// <param name="lockTimeout">
    /// How long a read waits for F and for the frame's ledger lock K, each, 30 seconds when omitted; past it the read is 503.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> or <paramref name="evidence"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="evidenceTimeout"/> or <paramref name="lockTimeout"/> is not positive or is longer than
    /// <see cref="PlacementTimeouts.Max"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">No replay fact sealing is configured (<see cref="NoReplayFactSealing"/>).</exception>
    public SqlMutationLedger(
        string connectionString,
        string federation,
        IPlacementKeyProtector keys,
        ReplayFactSealing? sealing,
        IEvidenceWriter evidence,
        TimeSpan? evidenceTimeout = null,
        TimeSpan? lockTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(federation);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(evidence);
        _evidence = evidence;
        _evidenceTimeout = PlacementTimeouts.Require(evidenceTimeout ?? TimeSpan.FromSeconds(30), nameof(evidenceTimeout));
        _lockTimeoutMilliseconds = PlacementMigrationOptions.Milliseconds(PlacementTimeouts.Require(lockTimeout ?? TimeSpan.FromSeconds(30), nameof(lockTimeout)));
        _takeReadLocks = string.Create(CultureInfo.InvariantCulture, $"SET LOCK_TIMEOUT {_lockTimeoutMilliseconds};\n{TakeReadLocks}");
        // Never enlisted, whatever the string says: a read inside a caller's TransactionScope must not join it, see its
        // uncommitted work or keep it, and any lock taken in it, open across the evidence reads. Never an infinite command
        // timeout: a locking replay read waits on a claim in flight only as long as the command timeout allows.
        var builder = new SqlConnectionStringBuilder(connectionString) { Enlist = false };
        if (builder.CommandTimeout == 0)
        {
            throw new ArgumentException("Command Timeout=0 waits forever; the ledger needs a positive command timeout.", nameof(connectionString));
        }

        _connectionString = builder.ConnectionString;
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

        ISqlUnitContext context = unit;
        bool won;
        try
        {
            // Everything derivable is derived before any SQL: the locks and the change a winning claim registers. A
            // protector failure here writes nothing; it still dooms the unit and is mapped like every failure in this
            // claim, so a key provider cancelling itself is the payload-free 503.
            unit.RequireLocks(ClaimLocks(intent.Facts));
            ProtectedPayload? sealedClaimFacts = await ClaimAsync(intent, allotment.Protector, context.Connection, context.Transaction, cancellationToken).ConfigureAwait(false);
            won = sealedClaimFacts is not null;

            // Only a winning insert is a change; a losing claim wrote nothing. Registration stays inside the scope that
            // dooms the unit, so a winning insert can never be left in an open unit with no registered change. The claim
            // facts come first: Claimed never names an envelope that is not yet durable.
            if (sealedClaimFacts is not null)
            {
                unit.RecordChange(ClaimFactsChange(intent, sealedClaimFacts));
                unit.RecordChange(ClaimChange(intent, sealedClaimFacts.ComputeCiphertextHash()));
            }
        }
        catch (SqlException sql) when (!cancellationToken.IsCancellationRequested
            && sql.Errors.Cast<SqlError>().Any(error => error.Number == SqlPlacementUnits.DeadlockVictimError))
        {
            unit.MarkDeadlockVictim();
            throw new PlacementDeadlockVictimException();
        }
        catch (Exception failure)
        {
            // Every failure dooms the unit. SqlClient's failures and a cancellation that is not the caller's own (a seal
            // whose protector cancels itself, #151) are the payload-free 503; anything else, a doomed unit's error
            // included, propagates as it is.
            unit.Doom();
            Exception translated = PlacementSqlFailures.Translate(failure, cancellationToken);
            if (ReferenceEquals(translated, failure))
            {
                throw;
            }

            throw translated;
        }

        return won;
    }

    /// <summary>
    /// The drafts a winning <see cref="TryClaimAsync(LedgerIntent, SqlPlacementUnitOfWork, EncryptionAllotment, CancellationToken)"/>
    /// registered, in order: the <c>ClaimFacts</c> record, genesis of the claim-facts chain, carrying the claim facts
    /// sealed before any SQL; then the <c>Claimed</c> record, genesis of the claim's ledger chain. Both carry no facts,
    /// which the unit derives at commit.
    /// </summary>
    /// <param name="intent">The claimed intent.</param>
    /// <param name="unit">The unit the claim won in.</param>
    /// <param name="utc">The time of the decision.</param>
    /// <returns>The drafts to pass to <see cref="IPlacementUnitOfWork.CommitAsync"/>.</returns>
    /// <exception cref="InvalidOperationException">The unit holds no winning claim of <paramref name="intent"/>.</exception>
    internal EvidenceDraft[] ClaimedDrafts(LedgerIntent intent, SqlPlacementUnitOfWork unit, DateTimeOffset utc)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(unit);
        string claimFactsKey = ClaimFactsRecordKey(intent.Facts);
        ProtectedPayload payload = unit.Changes.FirstOrDefault(change =>
                change.Stream == EvidenceStream.Ledger && change.Transition == EvidenceTransitions.ClaimFacts && change.RecordKey == claimFactsKey)?.Payload
            ?? throw new InvalidOperationException("The unit holds no winning claim of this intent.");
        var none = new Dictionary<string, string>(StringComparer.Ordinal);
        return
        [
            new EvidenceDraft(EvidenceStream.Ledger, claimFactsKey, EvidenceTransitions.ClaimFacts, intent.Binding.Target, unit.ActivationId, 1, utc, none, payload),
            new EvidenceDraft(EvidenceStream.Ledger, LedgerRecordKey(intent.Facts), EvidenceTransitions.Claimed, intent.Binding.Target, unit.ActivationId, 1, utc, none),
        ];
    }

    // The claim facts as a sealable change: genesis of the claim-facts chain over the claim's ledger frame, carrying the
    // payload sealed once before any SQL, and the common ledger facts every ledger record carries (the same values as its
    // Claimed record), which the writer's adoption rule requires on a 412. The unit derives the unit binding.
    private UnitChange ClaimFactsChange(LedgerIntent intent, ProtectedPayload payload) =>
        new(
            EvidenceStream.Ledger,
            ClaimFactsRecordKey(intent.Facts),
            1,
            EvidenceTransitions.ClaimFacts,
            intent.Binding.Target,
            CommonLedgerFacts(intent),
            _keys.ProtectLock(PlacementLockClass.EvidenceHead, ClaimFactsChain(intent.Facts)),
            payload);

    // The facts every ledger record carries: the keyed fingerprint, caller scope and grant digest, and the interaction kind.
    private static Dictionary<string, string> CommonLedgerFacts(LedgerIntent intent) => new(StringComparer.Ordinal)
    {
        [ClaimedFactNames.Fingerprint] = intent.Binding.Fingerprint,
        [ClaimedFactNames.CallerScopeHash] = intent.Facts.CallerScopeHash,
        [ClaimedFactNames.GrantDigest] = intent.Facts.GrantDigest,
        [ClaimedFactNames.InteractionKind] = intent.Facts.InteractionKind,
    };

    // The claim as a sealable change: genesis of the ledger chain for the claim's ledger frame, from this store's
    // federation and protector, with the semantic facts adoption compares (IEvidenceWriter), and the hash of the claim
    // facts' ciphertext. The caller-scope and grant digests are carried as the claim supplies them; their purposes are
    // checked under #110.
    private UnitChange ClaimChange(LedgerIntent intent, string claimFactsHash)
    {
        LedgerReplayFacts facts = intent.Facts;
        return new UnitChange(
            EvidenceStream.Ledger,
            LedgerRecordKey(facts),
            1,
            EvidenceTransitions.Claimed,
            intent.Binding.Target,
            new Dictionary<string, string>(CommonLedgerFacts(intent), StringComparer.Ordinal)
            {
                [ClaimedFactNames.AdmissionId] = intent.Binding.AdmissionId.ToString("D"),
                [ClaimedFactNames.ClaimFactsHash] = claimFactsHash,
            },
            _keys.ProtectLock(PlacementLockClass.EvidenceHead, LedgerChain(facts)));
    }

    private PlacementFrame LedgerFrame(LedgerReplayFacts facts) =>
        PlacementFrame.Ledger(_federation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken);

    // The claim's ledger chain: its record key names the chain, and its evidence head lock serializes the chain's head.
    private PlacementFrame LedgerChain(LedgerReplayFacts facts) => PlacementFrame.Chain(EvidenceChainKind.Ledger, LedgerFrame(facts));

    private string LedgerRecordKey(LedgerReplayFacts facts) => _keys.ProtectRecordKey(LedgerChain(facts));

    // The claim-facts chain over the same ledger frame L derives from, so its record key fixes L (#118).
    private PlacementFrame ClaimFactsChain(LedgerReplayFacts facts) => PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, LedgerFrame(facts));

    private string ClaimFactsRecordKey(LedgerReplayFacts facts) => _keys.ProtectRecordKey(ClaimFactsChain(facts));

    /// <summary>The fact names of a <c>Claimed</c> record.</summary>
    internal static class ClaimedFactNames
    {
        internal const string AdmissionId = "admissionId";
        internal const string Fingerprint = "fingerprint";
        internal const string CallerScopeHash = "callerScopeHash";
        internal const string GrantDigest = "grantDigest";
        internal const string InteractionKind = "interactionKind";

        /// <summary>The SHA-256 of the claim facts' ciphertext (<see cref="UnitChanges.ClaimFactsHashFact"/>).</summary>
        internal const string ClaimFactsHash = UnitChanges.ClaimFactsHashFact;
    }

    // The locks a claim writes under: the ledger-frame lock for L, the identity lock of every exact identity and the
    // evidence head locks of its ledger chain and its claim-facts chain, from this store's federation and protector, never
    // from the intent's own lists. The head locks put both chains' heads in the manifest's affected keys and pending
    // membership.
    private PlacementLockKey[] ClaimLocks(LedgerReplayFacts facts) =>
    [
        _keys.ProtectLock(PlacementLockClass.Ledger, LedgerFrame(facts)),
        .. facts.Identities.Select(identity => _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity))),
        _keys.ProtectLock(PlacementLockClass.EvidenceHead, LedgerChain(facts)),
        _keys.ProtectLock(PlacementLockClass.EvidenceHead, ClaimFactsChain(facts)),
    ];

    // The claim's statements on its unit's connection and transaction, which it never commits or rolls back. Never
    // exposed, so no caller can write a claim into a unit's transaction without the unit knowing.
    // Returns the sealed claim facts when the claim won, null when L already had a record and nothing was written.
    private async Task<ProtectedPayload?> ClaimAsync(
        LedgerIntent intent, IReplayFactProtector counted, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        AdmissionBinding binding = intent.Binding;

        // Before anything is written: the intent must be this store's, or ReadAsync could never verify what it wrote.
        intent.RequireBuiltWith(_federation, _keys);

        // This store's own capability limit: no create can be claimed until the catalog slice, as the claim facts cannot
        // carry a create's assigned IDs or reservations yet (#118 covers update and delete). Only the frozen interactions
        // that cannot create are admitted (upserts are rejected, V1), and neither binds a sentinel; this check runs before
        // any encryption. LedgerIntent.Create admits no other interaction today, so it stays unreachable until that
        // vocabulary widens.
        if (binding.Interaction is not (DispatchInteraction.Update or DispatchInteraction.Delete))
        {
            throw new ArgumentException("The ledger cannot claim a create, or an interaction that may create, until the catalog slice.", nameof(intent));
        }

        // Both encryptions, counted, before any SQL: the claim facts once, then the replay facts that name the hash of
        // their ciphertext. Every retry within the attempt writes these frozen bytes; resealing needs a new attempt.
        ProtectedPayload claimFacts;
        ReplayFactsEnvelope envelope;
        try
        {
            claimFacts = intent.ClaimFacts.Seal(counted, ClaimFactsRecordKey(intent.Facts), binding.LedgerKey);
            envelope = intent.Facts.WithClaimFactsHash(claimFacts.ComputeCiphertextHash()).Seal(counted, binding.LedgerKey, binding.Target);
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
                return null;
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

        return claimFacts;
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
    public async Task<LedgerRecord?> ReadAsync(string stableCaller, string interactionKind, string idempotencyToken, CancellationToken cancellationToken)
    {
        // The frame from this store's configured federation, never the caller's: L and the frame's ledger lock are derived
        // from it here, as a claim derives them. An invalid input is the caller's ArgumentException.
        PlacementFrame frame = PlacementFrame.Ledger(_federation, stableCaller, interactionKind, idempotencyToken);
        try
        {
            string ledgerKey = _keys.ProtectLedgerLookup(frame);
            PlacementLockKey ledgerLock = _keys.ProtectLock(PlacementLockClass.Ledger, frame);

            // Every SQL read first, on a connection that is closed before either evidence read (#151): an evidence store that
            // stalls holds no pooled connection and no SQL lock, so stalled replays cannot exhaust the pool or block writers.
            ClaimRow? row = await ReadRowAsync(ledgerKey, ledgerLock, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            ClaimFacts claimFacts = await ReadClaimFactsAsync(ledgerKey, row, cancellationToken).ConfigureAwait(false);
            return Verify(_federation, _keys, ledgerKey, row.Stored, row.Facts, row.Target, claimFacts, row.Identities);
        }
        catch (Exception failure)
        {
            // Only the caller's own cancellation is cancellation (#151): anything else, a protector cancelling itself while
            // opening the replay facts or the claim facts included, is the payload-free 503, as is any SqlClient failure,
            // an exhausted pool or a broken connection's InvalidOperationException included.
            Exception translated = PlacementSqlFailures.Translate(failure, cancellationToken);
            if (ReferenceEquals(translated, failure))
            {
                throw;
            }

            throw translated;
        }
    }

    // What the SQL half of a read found: the row and its identity rows, the replay facts opened from it, and the receipts of
    // the claim's two evidence records.
    private sealed record ClaimRow(
        StoredIntent Stored,
        IReadOnlyList<(string Key, Guid AdmissionId)> Identities,
        LedgerReplayFacts Facts,
        Target Target,
        EvidenceReceipt Claimed,
        EvidenceReceipt ClaimFacts);

    // The SQL half of a read, on its own connection, which is disposed (closed, and returned to the pool) when this method
    // returns, before any evidence read. Never enlisted (see the constructor), so it runs outside any transaction and its
    // locking reads hold nothing past their statements. A short read is never trusted: the stored identities must be
    // exactly the ones the sealed facts recompute, so a result truncated by the session's settings is refused as
    // unavailable, never a smaller set.
    private async Task<ClaimRow?> ReadRowAsync(string ledgerKey, PlacementLockKey ledgerLock, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // A short read transaction holding F and K shared; committed below, before the connection closes and before any
        // evidence read, so nothing is held across evidence I/O. Disposing it on a failure rolls it back, which releases both.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // The text is a constant with the configured lock timeout, an int, prefixed; every value is a parameter.
        await using (var locks = new SqlCommand(_takeReadLocks, connection, transaction))
#pragma warning restore CA2100
        {
            locks.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = ledgerLock.LockName });
            locks.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = _lockTimeoutMilliseconds });

            // 0 or 1 is held; a timeout (-1), a deadlock (-3), any other result or none at all is the payload-free 503.
            if (AppLockResult.Read(await locks.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) is not (0 or 1))
            {
                throw new PlacementUnavailableException();
            }
        }

        StoredIntent? stored;
        var identities = new List<(string Key, Guid AdmissionId)>();
        await using (var read = new SqlCommand(ReadIntent, connection, transaction))
        {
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

        if (stored is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        (LedgerReplayFacts facts, Target target) = Open(_opener, ledgerKey, stored, identities);

        // A record is returned only once its attempt is settled: while the latest attempt on the ledger key has no seal
        // row, the committed row may never be sealed, so the read fails closed rather than return an unsealed record.
        await using (var latest = new SqlCommand(LatestLedgerAttempt, connection, transaction))
        {
            latest.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32)
            {
                Value = Convert.FromHexString(_keys.ProtectLock(PlacementLockClass.Ledger, LedgerFrame(facts)).Keyed),
            });
            if (await latest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1)
            {
                throw new PlacementUnavailableException();
            }
        }

        // The receipts of both records, from one attempt: the claim's.
        string claimedKey = LedgerRecordKey(facts);
        string claimFactsKey = ClaimFactsRecordKey(facts);
        var receipts = new Dictionary<string, EvidenceReceipt>(StringComparer.Ordinal);
        await using (var read = new SqlCommand(ReadClaimReceipts, connection, transaction))
        {
            read.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)EvidenceStream.Ledger });
            read.Parameters.Add(new SqlParameter("@claimed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(claimedKey) });
            read.Parameters.Add(new SqlParameter("@claimFacts", SqlDbType.Binary, 32) { Value = Convert.FromHexString(claimFactsKey) });
            await using SqlDataReader rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                byte[] key = (byte[])rows.GetValue(0);
                EvidenceReceipt receipt = EvidenceReceipt.ForRecord(
                    rows.GetGuid(1), EvidenceStream.Ledger, key, 1, Convert.ToHexStringLower((byte[])rows.GetValue(2)));
                if (!receipts.TryAdd(Convert.ToHexStringLower(key), receipt))
                {
                    throw new PlacementUnavailableException();
                }
            }
        }

        if (!receipts.TryGetValue(claimedKey, out EvidenceReceipt? claimedReceipt)
            || !receipts.TryGetValue(claimFactsKey, out EvidenceReceipt? claimFactsReceipt)
            || claimedReceipt.AttemptId != claimFactsReceipt.AttemptId)
        {
            throw new PlacementUnavailableException();
        }

        // Releases F and K; the connection then closes as this method returns, before either evidence read.
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ClaimRow(stored, identities, facts, target, claimedReceipt, claimFactsReceipt);
    }

    // The evidence half of a read, with no SQL connection open: the claim's two records, the agreements (Agree), then the
    // claim facts opened under associated data rebuilt from the record's path (its record key), L and the stored
    // admission: never from its time or fact strings, so a record adopted on 412 opens too.
    private async Task<ClaimFacts> ReadClaimFactsAsync(string ledgerKey, ClaimRow row, CancellationToken cancellationToken)
    {
        EvidenceRecord claimed = await ReadRecordAsync(row.Claimed, EvidenceTransitions.Claimed, cancellationToken).ConfigureAwait(false);
        EvidenceRecord envelope = await ReadRecordAsync(row.ClaimFacts, EvidenceTransitions.ClaimFacts, cancellationToken).ConfigureAwait(false);
        ProtectedPayload payload = Agree(claimed, envelope, row.Stored, row.Facts, row.Target);
        try
        {
            return ClaimFacts.Open(_opener, payload, envelope.RecordKey, ledgerKey, row.Stored.AdmissionId);
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// The agreements a read requires of the claim's two evidence records before it opens the claim facts, each failing
    /// closed with the payload-free <see cref="PlacementUnavailableException"/>:
    /// <list type="bullet">
    /// <item>the SHA-256 of the ClaimFacts record's ciphertext is the Claimed record's <c>claimFactsHash</c>, which is the
    /// hash the sealed replay facts name;</item>
    /// <item>the Claimed record's admission is the SQL row's and the replay facts', and its fingerprint, caller scope, grant
    /// digest and interaction kind are the replay facts' (#151);</item>
    /// <item>both records' targets are the row's pinned target, which the replay facts are sealed with (#151).</item>
    /// </list>
    /// A missing fact never agrees. <see cref="LedgerRecord.Restore"/> never sees the Claimed record, so this is the only
    /// place its facts are checked.
    /// </summary>
    /// <returns>The ClaimFacts record's payload.</returns>
    /// <exception cref="PlacementUnavailableException">The records disagree.</exception>
    internal static ProtectedPayload Agree(EvidenceRecord claimed, EvidenceRecord envelope, StoredIntent stored, LedgerReplayFacts facts, Target target)
    {
        bool Names(string name, string expected) =>
            claimed.Facts.TryGetValue(name, out string? value) && string.Equals(value, expected, StringComparison.Ordinal);

        return envelope.Payload is { } payload
            && Names(ClaimedFactNames.ClaimFactsHash, payload.ComputeCiphertextHash())
            && facts.ClaimFactsHash is { } sealedHash && Names(ClaimedFactNames.ClaimFactsHash, sealedHash)
            && stored.AdmissionId == facts.AdmissionId
            && Names(ClaimedFactNames.AdmissionId, facts.AdmissionId.ToString("D"))
            && Names(ClaimedFactNames.Fingerprint, facts.Fingerprint)
            && Names(ClaimedFactNames.CallerScopeHash, facts.CallerScopeHash)
            && Names(ClaimedFactNames.GrantDigest, facts.GrantDigest)
            && Names(ClaimedFactNames.InteractionKind, facts.InteractionKind)
            && claimed.Target == target
            && envelope.Target == target
            ? payload
            : throw new PlacementUnavailableException();
    }

    /// <summary>
    /// Runs one evidence read bounded by <paramref name="bound"/>. A returned read still running then is abandoned, even if
    /// the store ignores cancellation, and its outcome, whenever it comes, is observed and dropped. The bound covers only a
    /// returned task: a store that blocks before returning it is outside the bound, which is why
    /// <see cref="IEvidenceWriter"/> requires its implementations to return promptly. Only the caller's own cancellation is
    /// cancellation; anything else, the store's own timeout or cancellation included, is the payload-free
    /// <see cref="PlacementUnavailableException"/>.
    /// </summary>
    internal static async Task<T> ReadEvidenceBoundedAsync<T>(Func<CancellationToken, Task<T>> read, TimeSpan bound, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(bound);
        Task<T>? pending = null;
        try
        {
            pending = read(deadline.Token);
            return await pending.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // A read abandoned at the bound may still fault: observe it, so it never surfaces as an UnobservedTaskException.
            pending?.ContinueWith(static late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
    }

    // One record read back for its receipt: it must be the receipt's attempt, position and transition, or the read is 503.
    private async Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, string transition, CancellationToken cancellationToken)
    {
        EvidenceRecord record = await ReadEvidenceBoundedAsync(
            bounded => _evidence.ReadRecordAsync(receipt, bounded), _evidenceTimeout, cancellationToken).ConfigureAwait(false);
        return record.AttemptId == receipt.AttemptId && record.Stream == EvidenceStream.Ledger && record.Sequence == 1
            && string.Equals(record.Transition, transition, StringComparison.Ordinal)
            && EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, receipt.ContentHash) == receipt
            ? record
            : throw new PlacementUnavailableException();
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

    /// <summary>
    /// Opens a stored row's replay facts, after checking that its identity rows are all its admission's. A row that does
    /// not open (tampered or sealed for another L) is the payload-free unavailable failure.
    /// </summary>
    /// <exception cref="PlacementUnavailableException">The stored row does not open.</exception>
    internal static (LedgerReplayFacts Facts, Target Target) Open(
        IReplayFactProtector opener, string ledgerKey, StoredIntent stored, IReadOnlyList<(string Key, Guid AdmissionId)> identities)
    {
        try
        {
            if (identities.Any(identity => identity.AdmissionId != stored.AdmissionId))
            {
                throw new PlacementUnavailableException();
            }

            var target = new Target(ShardAlias.Parse(stored.Alias), stored.Generation, stored.Epoch);
            return (LedgerReplayFacts.Open(opener, ledgerKey, target, new ReplayFactsEnvelope(stored.KeyVersion, stored.Facts)), target);
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// Restores an opened row with its identity rows and its claim facts. A row that does not verify (inconsistent with its
    /// facts, holding an interaction kind no claim admits, or with claim facts of another admission) is the payload-free
    /// unavailable failure, never the <see cref="ArgumentException"/> a caller's bad input gets.
    /// </summary>
    /// <exception cref="PlacementUnavailableException">The stored row does not verify.</exception>
    internal static LedgerRecord Verify(
        string federation,
        IPlacementKeyProtector keys,
        string ledgerKey,
        StoredIntent stored,
        LedgerReplayFacts facts,
        Target target,
        ClaimFacts claimFacts,
        IReadOnlyList<(string Key, Guid AdmissionId)> identities)
    {
        try
        {
            return LedgerRecord.Restore(
                federation, ledgerKey, stored.State, target, stored.AdmissionId, facts, claimFacts, [.. identities.Select(identity => identity.Key)], stored.Version, keys);
        }
        catch (ArgumentException)
        {
            throw new PlacementUnavailableException();
        }
    }

    internal sealed record StoredIntent(string State, Guid AdmissionId, string Alias, long Generation, long Epoch, int KeyVersion, byte[] Facts, ulong Version);
}
