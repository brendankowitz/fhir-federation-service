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
    /// The encryptions one claim makes per body run: the claim facts, then the replay facts that name the hash of their
    /// canonical payload. A caller takes <c>Sealing.TakeAsync(EncryptionsPerClaim, …)</c> before the claim's unit runs.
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
    // of this admission, and SHA-256 over the keys' uppercase hex in key order. L is only the first column of
    // PK_OperationIdentity (LedgerKey, IdentityKey), so the read is sought on that prefix (FORCESEEK, #178): a scan would
    // wait on other units' uncommitted identity rows.
    private const string VerifyIdentities =
        """
        SELECT COUNT_BIG(*),
               COALESCE(SUM(CASE WHEN [AdmissionId] = @admissionId THEN 1 ELSE 0 END), 0),
               HASHBYTES('SHA2_256', STRING_AGG(CONVERT(varchar(max), CONVERT(varchar(64), [IdentityKey], 2)), '') WITHIN GROUP (ORDER BY [IdentityKey]))
        FROM [ledger].[OperationIdentity] WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE [LedgerKey] = @ledgerKey;
        """;

    // The latest attempt on the ledger key's lock and whether it is settled (has a seal row). Sought by the primary keys'
    // prefix and key (FORCESEEK, #178), as the units' own latest-attempt read. Internal for its plan test: a read that
    // finds no member, or no seal, is a 503 by design, as a statement that cannot be planned would be.
    internal const string LatestLedgerAttempt =
        """
        SELECT TOP (1) CASE WHEN EXISTS (SELECT 1 FROM [unit].[Seal] s WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE s.[AttemptId] = p.[AttemptId]) THEN 1 ELSE 0 END
        FROM [unit].[PendingMembership] p WITH (READCOMMITTEDLOCK, FORCESEEK)
        WHERE p.[KeyClass] = 1 AND p.[Keyed] = @keyed
        ORDER BY p.[AttemptSeq] DESC;
        """;

    // The receipts of the claim's two genesis records, ClaimFacts and Claimed, by their positions: two seeks on
    // UQ_Receipt_Position, each with a key lookup for ContentHash (FORCESEEK, #178). Unhinted, a nearly empty Receipt was
    // scanned and waited on another unit's uncommitted receipts (CI run 52293629350). Internal for its plan test: a read
    // that finds no receipt is a 503 by design, as a statement that cannot be planned would be.
    internal const string ReadClaimReceipts =
        """
        SELECT [RecordKey], [AttemptId], [ContentHash]
        FROM [unit].[Receipt] WITH (READCOMMITTEDLOCK, FORCESEEK)
        WHERE [Stream] = @stream AND [Sequence] = 1 AND [RecordKey] IN (@claimed, @claimFacts);
        """;

    // The frame's ledger lock K, shared, held to the end of the read's transaction; F is already held by then (the units'
    // open-and-fence path). The wait is bounded by the units' lock timeout (@timeout).
    private const string TakeSharedLedgerLock =
        """
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = @timeout;
        SELECT @result;
        """;

    // Every read that feeds a replay decision is a locking read (READCOMMITTEDLOCK), never a row version: under
    // READ_COMMITTED_SNAPSHOT a row-versioned read would see a first claim still in flight as absent, and the replay would
    // report an operation in flight as absent. (It could not claim again: the claim takes UPDLOCK, HOLDLOCK.) A locking
    // read waits for that claim to commit or roll back, bounded by the command timeout (503). The intent is one row by its
    // primary key; its identities are several rows on the prefix of PK_OperationIdentity, sought (FORCESEEK, #178) so the
    // access path touches only its own L's rows, never another unit's uncommitted identity rows. That is the access path
    // only: SQL Server still chooses the lock granularity, so a page or table lock, or a schema lock, can still wait.
    private const string ReadIntent =
        """
        SELECT [State], [AdmissionId], [TargetShardAlias], [TargetGeneration], [TargetEpoch], [FactsKeyVersion], [Facts], [RowVersion]
        FROM [ledger].[Intent] WITH (READCOMMITTEDLOCK) WHERE [LedgerKey] = @ledgerKey;
        SELECT [IdentityKey], [AdmissionId] FROM [ledger].[OperationIdentity] WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE [LedgerKey] = @ledgerKey;
        """;

    private readonly string _federation;
    private readonly IPlacementKeyProtector _keys;
    private readonly IReplayFactProtector _opener;
    private readonly IEvidenceWriter _evidence;
    private readonly TimeSpan _evidenceTimeout;
    private readonly SqlPlacementUnits _units;

    /// <param name="units">
    /// The placement units of the same database and key lineage: a read opens through their one open-and-fence path (F, with
    /// every check the fence makes), on their connection, and with their lock and command timeouts.
    /// </param>
    /// <param name="federation">The configured federation identity, from which every read rebuilds L.</param>
    /// <param name="keys">The federation identity key protector; its key lineage must be the units'.</param>
    /// <param name="sealing">
    /// The counted replay fact sealing; required. The ledger seals only through an allotment taken from it and opens through
    /// its open-only protector, so it has no uncounted encryption path.
    /// </param>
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
    /// <exception cref="ArgumentException">
    /// <paramref name="federation"/> is empty, or <paramref name="keys"/> is of another key lineage than <paramref name="units"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="units"/>, <paramref name="keys"/> or <paramref name="evidence"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="evidenceTimeout"/> is not positive or is longer than <see cref="PlacementTimeouts.Max"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">No replay fact sealing is configured (<see cref="NoReplayFactSealing"/>).</exception>
    public SqlMutationLedger(
        SqlPlacementUnits units,
        string federation,
        IPlacementKeyProtector keys,
        ReplayFactSealing? sealing,
        IEvidenceWriter evidence,
        TimeSpan? evidenceTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentException.ThrowIfNullOrEmpty(federation);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(evidence);
        if (!string.Equals(units.KeyId, keys.KeyId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The key protector is of another key lineage than the placement units.", nameof(keys));
        }

        _units = units;
        _evidence = evidence;
        _evidenceTimeout = PlacementTimeouts.Require(evidenceTimeout ?? TimeSpan.FromSeconds(30), nameof(evidenceTimeout));
        _federation = federation;
        _keys = keys;
        Sealing = sealing ?? throw new InvalidOperationException(NoReplayFactSealing);
        _opener = sealing.Opener;
    }

    /// <summary>Gets the counted sealing a caller takes each request's <see cref="EncryptionAllotment"/> from, before its unit runs.</summary>
    internal ReplayFactSealing Sealing { get; }

    /// <summary>
    /// Claims <paramref name="intent"/> inside <paramref name="unit"/>, enlisted in its transaction: the ledger's only
    /// enlisted claim. Before any SQL it requires the unit to be one this store's placement units opened (so of this
    /// store's key lineage, which those units' every lock set must carry) and to hold the claim's locks: the ledger-frame
    /// lock and every exact identity's lock, derived with this store's protector. It records the
    /// effective change only when its insert won (a losing claim is not a change), and any failure, or an outcome it
    /// cannot read, dooms the unit, so nothing it wrote can commit unrecorded.
    /// </summary>
    /// <returns><see langword="true"/> when it inserted the claim; <see langword="false"/> when L already had a record and nothing was written.</returns>
    /// <exception cref="PlacementLockWideningRequiredException">The unit does not hold one of the claim's locks; nothing is written and the unit is doomed.</exception>
    /// <exception cref="PlacementSettlementRequiredException">
    /// The unit found an unsettled attempt on one of its keys when it opened; nothing is written, and the unit is not
    /// doomed: it keeps asking for the settlement, its commit included, so the runner settles and restarts.
    /// </exception>
    /// <exception cref="PlacementUnavailableException">
    /// The claim failed or did not write what it should; the unit is doomed.
    /// </exception>
    /// <exception cref="PlacementDeadlockVictimException">The claim was chosen as a deadlock victim; the unit is doomed.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="unit"/> was not opened by this ledger's placement units, a unit of another key lineage included
    /// (not doomed: it is not this ledger's), the
    /// intent was built for another federation or identity key, or <paramref name="allotment"/> was not issued by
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

        // Before any encryption or SQL: the unit must be one this ledger's units opened. Another opener's unit (another
        // database, perhaps, under the same activation and key lineage) would commit the claim where this ledger never
        // reads it, and never contend with its reads on K. Not doomed: it is not this ledger's to doom. This also keeps
        // the unit in this ledger's key lineage: the constructor requires the units' lineage to be the key protector's,
        // and the units open no lock set of another lineage.
        if (!unit.OpenedBy(_units))
        {
            throw new ArgumentException("The unit was not opened by this ledger's placement units.", nameof(unit));
        }

        // Before any encryption or SQL: the allotment must be this ledger's, or it would charge another counter and seal
        // facts this ledger's opener cannot read.
        if (!allotment.IsIssuedBy(Sealing))
        {
            unit.Doom();
            throw new ArgumentException("The encryption allotment was not issued by this ledger's replay fact sealing.", nameof(allotment));
        }

        // Before the dooming scope, with nothing encrypted or written yet, the unit's own refusals: "no longer usable", and
        // for a usable unit its settle-before-any-write signal, which is the runner's control signal, not a failure. Both
        // leave the unit as it is; the unit keeps repeating the signal, its commit included. Past this check the unit has
        // no unsettled predecessor, so nothing in the scope below can raise it.
        unit.RequireUsable();

        ISqlUnitContext context = unit;
        bool won;
        try
        {
            // Everything derivable is derived before any SQL: the locks and the change a winning claim registers. A
            // protector failure here writes nothing; it still dooms the unit and is mapped like every failure in this
            // claim, so a key provider cancelling itself is the payload-free 503.
            unit.RequireLocks(ClaimLocks(intent.Facts));
            ProtectedPayload? sealedClaimFacts = await ClaimAsync(intent, unit.ActivationId, allotment.Protector, context.Connection, context.Transaction, cancellationToken).ConfigureAwait(false);
            won = sealedClaimFacts is not null;

            // Only a winning insert is a change; a losing claim wrote nothing. Registration stays inside the scope that
            // dooms the unit, so a winning insert can never be left in an open unit with no registered change. The claim
            // facts come first: Claimed never names an envelope that is not yet durable.
            if (sealedClaimFacts is not null)
            {
                unit.RecordChange(ClaimFactsChange(intent, sealedClaimFacts));
                unit.RecordChange(ClaimChange(intent, sealedClaimFacts.ComputePayloadHash()));
                unit.RecordWinningClaim(intent);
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
            // Every failure dooms the unit (a widening request has already doomed it itself, RequireLocks; the runner
            // disposes it and restarts under the wider set either way). A SQL error (it can quote key values) and a
            // cancellation that is not the caller's own (a seal or key provider cancelling itself, #151) are the
            // payload-free 503, or the caller's cancellation; SqlClient's other failures are already 503 at the boundary.
            // Anything else, a doomed unit's error or a widening request included, propagates as it is.
            unit.Doom();
            if (failure is SqlException || (failure is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new PlacementUnavailableException();
            }

            throw;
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
    // facts' canonical payload. The caller-scope and grant digests are carried as the claim supplies them; their purposes are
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

    // The claim's derivations are Core's (ClaimEvidence), shared with the zero-SQL rebuild; these bind this store's
    // federation and protector.
    private PlacementFrame LedgerFrame(LedgerReplayFacts facts) => ClaimEvidence.LedgerFrame(_federation, facts);

    private PlacementFrame LedgerChain(LedgerReplayFacts facts) => ClaimEvidence.LedgerChain(LedgerFrame(facts));

    private string LedgerRecordKey(LedgerReplayFacts facts) => LedgerRecordKey(LedgerFrame(facts));

    private string LedgerRecordKey(PlacementFrame ledgerFrame) => ClaimEvidence.LedgerRecordKey(_keys, ledgerFrame);

    private PlacementFrame ClaimFactsChain(LedgerReplayFacts facts) => ClaimEvidence.ClaimFactsChain(LedgerFrame(facts));

    private string ClaimFactsRecordKey(LedgerReplayFacts facts) => ClaimFactsRecordKey(LedgerFrame(facts));

    private string ClaimFactsRecordKey(PlacementFrame ledgerFrame) => ClaimEvidence.ClaimFactsRecordKey(_keys, ledgerFrame);

    private PlacementLockKey[] ClaimLocks(LedgerReplayFacts facts) => ClaimEvidence.ClaimLocks(_federation, _keys, facts);

    // The claim's statements on its unit's connection and transaction, which it never commits or rolls back. Never
    // exposed, so no caller can write a claim into a unit's transaction without the unit knowing.
    // Returns the sealed claim facts when the claim won, null when L already had a record and nothing was written. The
    // activation is the unit's, which its ClaimFacts record carries and the claim facts are bound to.
    private async Task<ProtectedPayload?> ClaimAsync(
        LedgerIntent intent,
        Guid activationId,
        IReplayFactProtector counted,
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        AdmissionBinding binding = intent.Binding;

        // Before anything is written: the intent must be this store's, or ReadAsync could never verify what it wrote.
        intent.RequireBuiltWith(_federation, _keys);

        // This store's own capability limit: an update, a delete or a single standalone create, whose claim facts carry
        // its one CreatePair (#164). A create's unit must still reserve exactly that pair, which the freeze match checks
        // before anything is appended. An interaction that may create inside a bundle or transaction stays refused until
        // its claim facts can name every create it makes (#170); upserts are rejected (V1). This check runs before any
        // encryption. LedgerIntent.Create admits no other interaction today, so it stays unreachable until that
        // vocabulary widens.
        if (binding.Interaction is not (DispatchInteraction.Update or DispatchInteraction.Delete or DispatchInteraction.Create))
        {
            throw new ArgumentException("The ledger cannot claim an interaction that may create more than one resource until its claim facts can name them (#170).", nameof(intent));
        }

        // Both encryptions, counted, before any SQL: the claim facts once, carrying the image of the replay facts (#152),
        // then the replay facts that name the hash of the claim facts' canonical payload. Every retry within the attempt
        // writes these frozen bytes; resealing needs a new attempt.
        ProtectedPayload claimFacts;
        ReplayFactsEnvelope envelope;
        try
        {
            claimFacts = intent.ClaimFacts.Seal(counted, ClaimFactsRecordKey(intent.Facts), activationId, intent.Facts);
            envelope = intent.Facts.WithClaimFactsHash(claimFacts.ComputePayloadHash()).Seal(counted, binding.LedgerKey, binding.Target);
        }
        catch (CryptographicException)
        {
            throw new PlacementUnavailableException();
        }

        byte[] ledgerKey = Convert.FromHexString(binding.LedgerKey);

        // The inserted row decides, never a row count: a session with NOCOUNT ON reports none. No row means L already had a
        // record and nothing was written; a row that is not this admission is an outcome that cannot be read.
        object? inserted = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand insert = Command(InsertIntent, connection, transaction);
                    insert.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = ledgerKey });
                    insert.Parameters.Add(new SqlParameter("@admissionId", SqlDbType.UniqueIdentifier) { Value = binding.AdmissionId });
                    insert.Parameters.Add(new SqlParameter("@alias", SqlDbType.VarChar, 32) { Value = binding.Target.ShardAlias.Value });
                    insert.Parameters.Add(new SqlParameter("@generation", SqlDbType.BigInt) { Value = binding.Target.Generation });
                    insert.Parameters.Add(new SqlParameter("@epoch", SqlDbType.BigInt) { Value = binding.Target.PlacementEpoch });
                    insert.Parameters.Add(new SqlParameter("@keyVersion", SqlDbType.Int) { Value = envelope.KeyVersion });
                    insert.Parameters.Add(new SqlParameter("@facts", SqlDbType.VarBinary, -1) { Value = envelope.Ciphertext.ToArray() });
                    return await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (inserted is null)
        {
            return null;
        }

        if (inserted is not Guid admission || admission != binding.AdmissionId)
        {
            throw new PlacementUnavailableException();
        }

        foreach (string[] batch in intent.IdentityKeys.Chunk(IdentitiesPerBatch))
        {
            await PlacementSqlBoundary.RunAsync(
                    async () =>
                    {
                        await using SqlCommand identities = InsertIdentities(connection, transaction, ledgerKey, binding.AdmissionId, batch);
                        return await identities.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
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

    private async Task<bool> WroteExactlyAsync(
        SqlConnection connection, SqlTransaction transaction, byte[] ledgerKey, Guid admissionId, IReadOnlyList<string> identityKeys, CancellationToken cancellationToken)
    {
        object?[]? row = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand verify = Command(VerifyIdentities, connection, transaction);
                    verify.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = ledgerKey });
                    verify.Parameters.Add(new SqlParameter("@admissionId", SqlDbType.UniqueIdentifier) { Value = admissionId });
                    await using SqlDataReader reader = await verify.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? new object?[] { reader[0], reader[1], reader[2] } : null;
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null || row[0] is not long rows || row[2] is not byte[] digest)
        {
            return false;
        }

        // The keys are in ordinal order of their lowercase hex, which is their byte order, as ORDER BY [IdentityKey] sorts.
        byte[] expected = SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(identityKeys).ToUpperInvariant()));
        return rows == identityKeys.Count && Convert.ToInt64(row[1], CultureInfo.InvariantCulture) == identityKeys.Count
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
            // Every key the SQL half needs is derived from the frame before any SQL: L, the ledger lock K (whose
            // keyed value is also the key the settlement check reads), and the record keys of the claim's two records.
            ReadKeys keys = new(
                _keys.ProtectLedgerLookup(frame),
                _keys.ProtectLock(PlacementLockClass.Ledger, frame),
                LedgerRecordKey(frame),
                ClaimFactsRecordKey(frame));
            string ledgerKey = keys.LedgerKey;

            // Every SQL read first, under F and K, in a transaction committed and on a connection closed before anything
            // else: no protector call and no evidence read runs while F or K is held, so a protector (a remote KMS, say) or
            // an evidence store that stalls holds no pooled connection and no SQL lock (#151).
            LockedRow? locked = await ReadRowAsync(keys, cancellationToken).ConfigureAwait(false);
            if (locked is null)
            {
                return null;
            }

            // Only now, with F and K released, open the sealed replay facts. The keys the SQL half read under came from the
            // frame, not the facts; Verify requires the facts to rebuild the frame's L, so facts of another frame are 503.
            (LedgerReplayFacts facts, Target target) = Open(_opener, ledgerKey, locked.Stored, locked.Identities);
            var row = new ClaimRow(locked.Stored, locked.Identities, facts, target, locked.Claimed, locked.ClaimFacts);
            ClaimFacts claimFacts = await ReadClaimFactsAsync(row, cancellationToken).ConfigureAwait(false);
            return Verify(_federation, _keys, ledgerKey, row.Stored, row.Facts, row.Target, claimFacts, row.Identities);
        }
        catch (Exception failure) when (failure is SqlException || (failure is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A SQL error can quote key values, so it never leaves as it is: the caller's cancellation, or the payload-free
            // 503. So is a cancellation that is not the caller's own (#151), a protector cancelling itself while opening
            // the replay facts or the claim facts included. SqlClient's other failures are already 503 at the boundary.
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
    }

    // The keys a read derives from its frame before any SQL: L, the frame's ledger lock K, and the record keys of the
    // claim's Claimed and ClaimFacts records.
    private sealed record ReadKeys(string LedgerKey, PlacementLockKey LedgerLock, string ClaimedKey, string ClaimFactsKey);

    // What the SQL half of a read found under F and K, still sealed: the row and its identity rows, and the receipts of the
    // claim's two evidence records.
    private sealed record LockedRow(
        StoredIntent Stored,
        IReadOnlyList<(string Key, Guid AdmissionId)> Identities,
        EvidenceReceipt Claimed,
        EvidenceReceipt ClaimFacts);

    // What a read found once it opened the row's replay facts, with F and K released: the row and its identity rows, the
    // replay facts, and the receipts of the claim's two evidence records.
    private sealed record ClaimRow(
        StoredIntent Stored,
        IReadOnlyList<(string Key, Guid AdmissionId)> Identities,
        LedgerReplayFacts Facts,
        Target Target,
        EvidenceReceipt Claimed,
        EvidenceReceipt ClaimFacts);

    // The SQL half of a read, in a short read transaction opened through the units' one open-and-fence path, so it holds F
    // shared with every check the fence makes (the activation, the database, the open gate, the key lineage, durability);
    // a check that fails is 503 with nothing read. It then takes the frame's ledger lock K shared, in a unit's order (F then
    // K), so it cannot deadlock with a unit. A claim holds K exclusively from before it seals until it commits, so the read
    // waits for a claim in flight even before its Intent row exists. The transaction commits, releasing F and K, and the
    // connection closes as this method returns, before any evidence read. A short read is never trusted: the stored
    // identities must be exactly the ones the sealed facts recompute, so a result truncated by the session's settings is
    // refused as unavailable, never a smaller set.
    private async Task<LockedRow?> ReadRowAsync(ReadKeys keys, CancellationToken cancellationToken)
    {
        (SqlConnection connection, SqlTransaction transaction) = await _units.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        bool failed = false;
        try
        {
            return await ReadUnderLocksAsync(keys, connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            await ReleaseAsync(connection, transaction, failed, cancellationToken).ConfigureAwait(false);
        }
    }

    // Disposing the transaction (a rollback, unless it committed) and then the connection is SqlClient I/O too, so it runs
    // inside the boundary: SqlClient's own failure there is the payload-free 503, never its InvalidOperationException. The
    // connection is disposed even when the transaction's disposal fails. After a read that already failed, a failure here
    // never replaces the read's own.
    private static async Task ReleaseAsync(SqlConnection connection, SqlTransaction transaction, bool readFailed, CancellationToken cancellationToken)
    {
        try
        {
            await PlacementSqlBoundary.RunAsync(
                    async () =>
                    {
                        try
                        {
                            await transaction.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            await connection.DisposeAsync().ConfigureAwait(false);
                        }
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception failure) when (readFailed && failure is PlacementUnavailableException or OperationCanceledException or SqlException)
        {
            // The read's own failure stands. (What leaves the boundary is a 503, the caller's cancellation or a SQL error,
            // which ReadAsync maps.)
        }
    }

    // The read itself, on the fenced connection and transaction: K shared, the locked reads, then COMMIT, which releases F
    // and K before ReadRowAsync disposes the transaction and the connection. SQL only: every key was derived before, and the
    // row is opened after, so no protector call runs while F or K is held.
    private async Task<LockedRow?> ReadUnderLocksAsync(ReadKeys keys, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        object? locked = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand take = Command(TakeSharedLedgerLock, connection, transaction);
                    take.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = keys.LedgerLock.LockName });
                    take.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = _units.LockTimeoutMilliseconds });
                    return await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);

        // 0 or 1 is held; a timeout (-1), a deadlock (-3), any other result or none at all is the payload-free 503.
        if (AppLockResult.Read(locked) is not (0 or 1))
        {
            throw new PlacementUnavailableException();
        }

        (StoredIntent? stored, List<(string Key, Guid AdmissionId)> identities) = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand read = Command(ReadIntent, connection, transaction);
                    read.Parameters.Add(new SqlParameter("@ledgerKey", SqlDbType.Binary, 32) { Value = Convert.FromHexString(keys.LedgerKey) });
                    await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    StoredIntent? row = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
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
                    var found = new List<(string Key, Guid AdmissionId)>();
                    await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        found.Add((Convert.ToHexStringLower((byte[])reader.GetValue(0)), reader.GetGuid(1)));
                    }

                    return (row, found);
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (stored is null)
        {
            await PlacementSqlBoundary.RunAsync(() => transaction.CommitAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            return null;
        }

        // A record is returned only once its attempt is settled: while the latest attempt on the ledger key has no seal
        // row, the committed row may never be sealed, so the read fails closed rather than return an unsealed record.
        object? settled = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand latest = Command(LatestLedgerAttempt, connection, transaction);
                    latest.Parameters.Add(new SqlParameter("@keyed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(keys.LedgerLock.Keyed) });
                    return await latest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (settled is not 1)
        {
            throw new PlacementUnavailableException();
        }

        // The receipts of both records, from one attempt: the claim's.
        string claimedKey = keys.ClaimedKey;
        string claimFactsKey = keys.ClaimFactsKey;
        List<(byte[] Key, Guid Attempt, byte[] Hash)> rows = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand read = Command(ReadClaimReceipts, connection, transaction);
                    read.Parameters.Add(new SqlParameter("@stream", SqlDbType.TinyInt) { Value = (byte)EvidenceStream.Ledger });
                    read.Parameters.Add(new SqlParameter("@claimed", SqlDbType.Binary, 32) { Value = Convert.FromHexString(claimedKey) });
                    read.Parameters.Add(new SqlParameter("@claimFacts", SqlDbType.Binary, 32) { Value = Convert.FromHexString(claimFactsKey) });
                    await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    var found = new List<(byte[] Key, Guid Attempt, byte[] Hash)>();
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        found.Add(((byte[])reader.GetValue(0), reader.GetGuid(1), (byte[])reader.GetValue(2)));
                    }

                    return found;
                },
                cancellationToken)
            .ConfigureAwait(false);

        var receipts = new Dictionary<string, EvidenceReceipt>(StringComparer.Ordinal);
        foreach ((byte[] key, Guid attempt, byte[] hash) in rows)
        {
            if (!receipts.TryAdd(Convert.ToHexStringLower(key), EvidenceReceipt.ForRecord(attempt, EvidenceStream.Ledger, key, 1, Convert.ToHexStringLower(hash))))
            {
                throw new PlacementUnavailableException();
            }
        }

        if (!receipts.TryGetValue(claimedKey, out EvidenceReceipt? claimedReceipt)
            || !receipts.TryGetValue(claimFactsKey, out EvidenceReceipt? claimFactsReceipt)
            || claimedReceipt.AttemptId != claimFactsReceipt.AttemptId)
        {
            throw new PlacementUnavailableException();
        }

        // Releases F and K; the connection then closes as this method returns, before either evidence read.
        await PlacementSqlBoundary.RunAsync(() => transaction.CommitAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        return new LockedRow(stored, identities, claimedReceipt, claimFactsReceipt);
    }

    // Every ledger statement runs with the units' command timeout: above their server-side lock wait, and never infinite.
    // Only this class's constant statements are passed; every value is a parameter.
#pragma warning disable CA2100
    private SqlCommand Command(string text, SqlConnection connection, SqlTransaction transaction) =>
        new(text, connection, transaction) { CommandTimeout = _units.CommandTimeoutSeconds };
#pragma warning restore CA2100

    // The evidence half of a read, with no SQL connection open: the claim's two records, the agreements (Agree), then the
    // claim facts opened and matched to the row's replay facts (OpenClaimFacts).
    private async Task<ClaimFacts> ReadClaimFactsAsync(ClaimRow row, CancellationToken cancellationToken)
    {
        EvidenceRecord claimed = await ReadRecordAsync(row.Claimed, EvidenceTransitions.Claimed, cancellationToken).ConfigureAwait(false);
        EvidenceRecord envelope = await ReadRecordAsync(row.ClaimFacts, EvidenceTransitions.ClaimFacts, cancellationToken).ConfigureAwait(false);
        ProtectedPayload payload = Agree(claimed, envelope, row.Stored, row.Facts, row.Target);
        return OpenClaimFacts(_opener, envelope, payload, row.Facts);
    }

    /// <summary>
    /// Opens the claim facts a ClaimFacts record carries, under associated data rebuilt from the record (its record key and
    /// activation) and the replay facts' admission, never from its time or fact strings, so a record adopted on 412 opens
    /// too. L is not in the associated data: the record key derives from the same ledger frame as L. The image of the
    /// replay facts the claim facts carry (#152) must then be the row's replay facts in every field but the claim-facts
    /// hash, the one excluded field.
    /// </summary>
    /// <param name="opener">The replay fact opener.</param>
    /// <param name="envelope">The ClaimFacts record, already agreed with its Claimed record (<see cref="Agree"/>).</param>
    /// <param name="payload">The record's payload.</param>
    /// <param name="facts">The row's opened replay facts, carrying the claim-facts hash.</param>
    /// <returns>The claim facts.</returns>
    /// <exception cref="PlacementUnavailableException">The payload does not open, or its image is not the row's facts.</exception>
    internal static ClaimFacts OpenClaimFacts(IReplayFactProtector opener, EvidenceRecord envelope, ProtectedPayload payload, LedgerReplayFacts facts)
    {
        (ClaimFacts claim, LedgerReplayFacts image) opened;
        try
        {
            opened = ClaimFacts.Open(opener, payload, envelope.RecordKey, envelope.ActivationId, facts.AdmissionId);
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw new PlacementUnavailableException();
        }

        return opened.image.IsImageOf(facts) ? opened.claim : throw new PlacementUnavailableException();
    }

    /// <summary>
    /// The agreements a read requires of the claim's two evidence records before it opens the claim facts, each failing
    /// closed with the payload-free <see cref="PlacementUnavailableException"/>:
    /// <list type="bullet">
    /// <item>the SHA-256 of the ClaimFacts record's canonical payload is the Claimed record's <c>claimFactsHash</c>, which
    /// is the hash the sealed replay facts name;</item>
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
            && Names(ClaimedFactNames.ClaimFactsHash, payload.ComputePayloadHash())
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
    /// Runs one evidence read through the assembly's one bounded evidence-call helper (<see cref="BoundedEvidenceCall"/>),
    /// which bounds the returned task and observes a read abandoned at the bound. The ledger's read maps every other store
    /// failure too: only the caller's own cancellation is cancellation, and anything else, the bound, the store's own
    /// timeout or cancellation, or its own error, is the payload-free <see cref="PlacementUnavailableException"/>.
    /// </summary>
    internal static async Task<T> ReadEvidenceBoundedAsync<T>(Func<CancellationToken, Task<T>> read, TimeSpan bound, CancellationToken cancellationToken)
    {
        try
        {
            return await BoundedEvidenceCall.RunAsync(read, bound, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // The caller's own cancellation first, whatever failed, the store's own 503 included; then an existing 503
            // passes through unchanged and anything else becomes one.
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is PlacementUnavailableException)
            {
                throw;
            }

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

    private SqlCommand InsertIdentities(SqlConnection connection, SqlTransaction transaction, byte[] ledgerKey, Guid admissionId, string[] identityKeys)
    {
        var text = new StringBuilder("INSERT INTO [ledger].[OperationIdentity] ([LedgerKey], [AdmissionId], [IdentityKey]) VALUES ");
        var command = new SqlCommand { Connection = connection, Transaction = transaction, CommandTimeout = _units.CommandTimeoutSeconds };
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
