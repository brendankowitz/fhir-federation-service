-- The close procedure (vNext A3.4a-2, design section 4 step 1): the recovery identity's way to close the activation gate
-- under a recovery. It sets [unit].[Activation] Closed, makes @recoveryId the active recovery at phase 1, clears the
-- approval (both columns; every closure invalidates it, Addendum 10 S4.1), adds 1 to GateVersion and records one
-- GateTransition(Close) carrying @recoveryId, keyed by the caller's @transitionId, chosen before the call is sent. Its
-- EvidenceDigest is NULL: the closure record is written after COMMIT (A8), so its digest cannot be part of the row.
-- It runs inside the caller's transaction and refuses one outside any (51031), with XACT_ABORT, so any refusal or error
-- rolls the whole transaction back, and with ANSI_WARNINGS ON whatever the caller's session set. Its first statement
-- after that check takes exclusive F, a locking read of the singleton row WITH (XLOCK, HOLDLOCK, ROWLOCK): being
-- serializable it requests RangeX-X, an exclusive lock on the row's key plus its gap, which costs nothing in a one-row
-- table, so it waits for every open unit's shared F, every later unit waits behind it, and it holds the key until
-- COMMIT. It takes no K and no C. The same read keeps every column the close does not set. Then, in order:
--   * the database's delayed_durability, read from sys.databases for DB_ID() (visible to every user by metadata
--     visibility), must be DISABLED or ALLOWED: FORCED, or a setting it cannot read, is refused (51039), before any
--     retry is resolved and before any write. A forced delayed durability acknowledges a commit before its log is on
--     disk, so a close, or a retry's report of one, could be lost after the caller acted on it (#141). Under ALLOWED a
--     transaction can still opt in at its COMMIT; the caller must commit without DELAYED_DURABILITY = ON, which the C#
--     entry points (A3.4a-4, A3.4a-6) enforce, since the procedure cannot see how its transaction will commit;
--   * a NULL or all-zero id, a NULL expected version or a NULL database name is refused (51032);
--   * @databaseName, the database the caller means to close, must equal DB_NAME() exactly, by byte length first and
--     then under Latin1_General_100_BIN2 (51040), and, when the activation row exists, the row's DatabaseName the same
--     way (51041). Both come before a retry is resolved and before any write. A restored copy keeps the activation id,
--     the version and the transitions, so without this a close, or a retry of one, sent to a copy would succeed; the
--     design never closes a restored copy before it is re-keyed under a fresh name (F refuses it on the name). It is
--     nvarchar(max), so no argument is narrowed at the boundary. The limit: a copy with the same database name on
--     another server is not detected here. The incarnation cannot decide that, because a close must still work after a
--     failover; reaching the right server is the caller's configuration, and F compares the incarnation for ordinary
--     units (A3.4a-6);
--   * a lost reply: when @transitionId is already recorded, the call returns that transition's GateVersion, changing
--     nothing, only if the recorded row is exactly this call's: Kind 'Close', RecoveryId @recoveryId, ActivationId
--     @activationId and EvidenceDigest NULL. Any other recorded row under that id is refused (51035). It is never
--     resolved by GateVersion: the retry succeeds even after later transitions moved the version, and a version another
--     transition took is never mistaken for this one (Addendum 10 S4.3);
--   * a missing row is refused (51033), and a row for another activation (51034);
--   * the gate's GateVersion must equal @expectedGateVersion (51036), the compare-and-set every transition makes;
--   * @recoveryId must never have been recorded in any transition (51037). A recovery closes the gate once. Closing an
--     already Closed gate under a new RecoveryId replaces the active recovery under exclusive F (Addendum 10 S4.2), and
--     the replaced recovery's every later batch fails its ActiveRecoveryId check; refusing a recorded id keeps a
--     superseded recovery from closing again to make itself active. S4.2's fencing and draining of the replaced
--     recovery's external authority (evidence-writer credentials, accepted Blob requests, the register) is A3.4c's,
--     before the replacement fixes its cut; until then nothing can reopen the gate;
--   * the row is updated, decided by its OUTPUT row, never a row count (51038 when it is not exactly one), and the
--     transition is inserted. Both are read back whole with locking reads (51038 when anything differs): the columns
--     the close sets, and every column it leaves unchanged (the database name, the key id, the published watermark,
--     the incarnation, the pins, the seal key floor and the predecessor) equal to what exclusive F read, character
--     columns byte for byte.
-- Closing an Open gate needs nothing more: an Open row has no active recovery, and the CHECKs hold on the Closed result
-- (CK_Activation_Recovery: recovery and phase together; CK_Activation_Approval: both approval columns NULL).
-- Every predicate on a nullable column uses IS NULL, or pairs IS NOT NULL with its equality, so a NULL never matches.
-- How a retry (a call whose @transitionId is already recorded) treats each argument:
--   @transitionId         bound: it selects the recorded transition (TransitionId);
--   @activationId         bound by the recorded transition (ActivationId), else 51035;
--   @recoveryId           bound by the recorded transition (RecoveryId), else 51035;
--   @expectedGateVersion  deliberately not compared: the recorded GateVersion already fixes the outcome, and a retry
--                         after later transitions moved the version must still resolve (S4.3);
--   @databaseName         checked against DB_NAME() (51040) and the row's DatabaseName (51041), before the retry is
--                         resolved.
-- Kind ('Close') and EvidenceDigest (NULL) are fixed by the procedure and bound the same way.
-- The outcome is the OUTPUT parameter @gateVersion, the new GateVersion on success or the recorded one on a matching
-- retry, NULL until every check has passed; never a result set (a trigger can return one). A caller uses ExecuteNonQuery
-- and ignores any result set.
-- Supported boundary, as for placement/0004: the verified schema has no DML trigger on any [unit] table (VerifyAsync
-- reports one as drift; #167 is to refuse an enabled one at write activation). The OUTPUT check and read-backs are
-- defense in depth, not a guarantee against a trigger.
-- The recovery identity holds EXECUTE on this procedure and SELECT on [unit].[Activation], never a write on
-- [unit].[Activation] or [unit].[GateTransition]: it reaches both tables by ownership chaining, which holds while [unit]
-- keeps its one owner (dbo). Its SELECT is for the expected version: it reads GateVersion from [unit].[Activation] as a
-- hint, calls this procedure with it, and on 51036 reads again and decides again. It never retries blindly on the new
-- version, because another recovery may have moved it; the read is a hint, and only this procedure's compare-and-set
-- under exclusive F decides.
-- The lookup of @recoveryId scans [unit].[GateTransition], which holds one row per gate transition; no index is needed.
EXEC (N'
CREATE PROCEDURE [unit].[CloseActivation]
    @transitionId uniqueidentifier,
    @activationId uniqueidentifier,
    @recoveryId uniqueidentifier,
    @expectedGateVersion bigint,
    @databaseName nvarchar(max),
    @gateVersion bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ANSI_WARNINGS ON;
    SET ROWCOUNT 0;
    SET @gateVersion = NULL;

    IF @@TRANCOUNT = 0
        THROW 51031, N''The activation is closed only inside a transaction.'', 1;

    DECLARE @storedActivation uniqueidentifier = NULL, @storedVersion bigint = NULL, @storedDatabase nvarchar(128) = NULL,
        @keyId varchar(64) = NULL, @watermark bigint = NULL, @server nvarchar(128) = NULL, @created datetime = NULL,
        @registry binary(32) = NULL, @policy int = NULL, @topology bigint = NULL, @floor int = NULL,
        @predecessor uniqueidentifier = NULL;
    SELECT @storedActivation = [ActivationId], @storedVersion = [GateVersion], @storedDatabase = [DatabaseName],
        @keyId = [KeyId], @watermark = [PublishedWatermark], @server = [IncarnationServer], @created = [IncarnationCreated],
        @registry = [RegistryVersion], @policy = [PolicyVersion], @topology = [TopologyGeneration], @floor = [SealKeyFloor],
        @predecessor = [PredecessorActivationId]
    FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK)
    WHERE [Singleton] = 1;

    IF NOT EXISTS (SELECT 1 FROM [sys].[databases] WHERE [database_id] = DB_ID() AND [delayed_durability] IN (0, 1))
        THROW 51039, N''The database forces delayed durability, or its setting cannot be read.'', 1;

    IF @transitionId IS NULL OR @activationId IS NULL OR @recoveryId IS NULL OR @expectedGateVersion IS NULL OR @databaseName IS NULL
       OR @transitionId = ''00000000-0000-0000-0000-000000000000''
       OR @activationId = ''00000000-0000-0000-0000-000000000000''
       OR @recoveryId = ''00000000-0000-0000-0000-000000000000''
        THROW 51032, N''A close needs a transition id, an activation id and a recovery id that are not all zero, the expected gate version and a database name.'', 1;

    IF DATALENGTH(@databaseName) <> DATALENGTH(DB_NAME())
        THROW 51040, N''The database name is not the name of this database.'', 1;

    IF @databaseName <> DB_NAME() COLLATE Latin1_General_100_BIN2
        THROW 51040, N''The database name is not the name of this database.'', 1;

    IF @storedActivation IS NOT NULL AND DATALENGTH(@databaseName) <> DATALENGTH(@storedDatabase)
        THROW 51041, N''The activation row names another database: this database is a copy, closed only after a re-key.'', 1;

    IF @storedActivation IS NOT NULL AND @databaseName <> @storedDatabase COLLATE Latin1_General_100_BIN2
        THROW 51041, N''The activation row names another database: this database is a copy, closed only after a re-key.'', 1;

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [TransitionId] = @transitionId)
    BEGIN
        DECLARE @recorded bigint = (
            SELECT [GateVersion] FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [TransitionId] = @transitionId AND [Kind] = ''Close'' AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId
              AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL);
        IF @recorded IS NULL
            THROW 51035, N''The transition id is recorded for a different transition.'', 1;

        SET @gateVersion = @recorded;
        RETURN;
    END;

    IF @storedActivation IS NULL
        THROW 51033, N''There is no activation to close.'', 1;

    IF @storedActivation <> @activationId
        THROW 51034, N''The activation is not the one to close.'', 1;

    IF @storedVersion <> @expectedGateVersion
        THROW 51036, N''The gate version is not the expected one.'', 1;

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId)
        THROW 51037, N''The recovery id is already recorded; a recovery closes the gate once.'', 1;

    DECLARE @closed TABLE ([GateVersion] bigint NOT NULL);
    UPDATE [unit].[Activation]
    SET [GateState] = ''Closed'', [GateVersion] = [GateVersion] + 1, [ActiveRecoveryId] = @recoveryId, [RecoveryPhase] = 1,
        [ApprovalId] = NULL, [ApprovalDigest] = NULL
    OUTPUT [inserted].[GateVersion] INTO @closed ([GateVersion])
    WHERE [Singleton] = 1 AND [ActivationId] = @activationId AND [GateVersion] = @expectedGateVersion;

    IF (SELECT COUNT(*) FROM @closed) <> 1
        THROW 51038, N''The close does not read back.'', 1;

    DECLARE @next bigint = @expectedGateVersion + 1;
    INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest])
    VALUES (@transitionId, @next, ''Close'', @recoveryId, @activationId, NULL);

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Activation] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [ActivationId] = @activationId
          AND DATALENGTH([GateState]) = 6 AND [GateState] = ''Closed'' AND [GateVersion] = @next
          AND [ActiveRecoveryId] IS NOT NULL AND [ActiveRecoveryId] = @recoveryId
          AND [RecoveryPhase] IS NOT NULL AND [RecoveryPhase] = 1 AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL
          AND DATALENGTH([DatabaseName]) = DATALENGTH(@storedDatabase) AND [DatabaseName] = @storedDatabase
          AND DATALENGTH([KeyId]) = DATALENGTH(@keyId) AND [KeyId] = @keyId
          AND [PublishedWatermark] = @watermark
          AND (([IncarnationServer] IS NULL AND @server IS NULL)
               OR ([IncarnationServer] IS NOT NULL AND @server IS NOT NULL
                   AND DATALENGTH([IncarnationServer]) = DATALENGTH(@server) AND [IncarnationServer] = @server))
          AND (([IncarnationCreated] IS NULL AND @created IS NULL)
               OR ([IncarnationCreated] IS NOT NULL AND @created IS NOT NULL AND [IncarnationCreated] = @created))
          AND (([RegistryVersion] IS NULL AND @registry IS NULL)
               OR ([RegistryVersion] IS NOT NULL AND @registry IS NOT NULL AND [RegistryVersion] = @registry))
          AND (([PolicyVersion] IS NULL AND @policy IS NULL)
               OR ([PolicyVersion] IS NOT NULL AND @policy IS NOT NULL AND [PolicyVersion] = @policy))
          AND (([TopologyGeneration] IS NULL AND @topology IS NULL)
               OR ([TopologyGeneration] IS NOT NULL AND @topology IS NOT NULL AND [TopologyGeneration] = @topology))
          AND (([SealKeyFloor] IS NULL AND @floor IS NULL)
               OR ([SealKeyFloor] IS NOT NULL AND @floor IS NOT NULL AND [SealKeyFloor] = @floor))
          AND (([PredecessorActivationId] IS NULL AND @predecessor IS NULL)
               OR ([PredecessorActivationId] IS NOT NULL AND @predecessor IS NOT NULL AND [PredecessorActivationId] = @predecessor)))
       OR NOT EXISTS (
        SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
        WHERE [TransitionId] = @transitionId AND [GateVersion] = @next AND [Kind] = ''Close''
          AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL)
        THROW 51038, N''The close does not read back.'', 1;

    SET @gateVersion = @next;
END;
');
