-- The re-key procedure (vNext A3.4a-3, design row 3, Addendum 17): the recovery identity's way to move a restored or
-- copied placement database to a fresh, externally authorized activation under its fresh database name. A10 C2: actual or
-- suspected placement loss needs a fresh activation and an isolated fresh database name before reopening, so re-key runs
-- in the copy, never in the source. It replaces the row's ActivationId with @activationId and records the old one as
-- PredecessorActivationId, writes DB_NAME() as DatabaseName and the incarnation observed here, and leaves the gate Closed
-- with @recoveryId active at phase 1, the approval cleared and GateVersion + 1, in one statement, from an Open or Closed
-- source row (a restored copy can hold Open). It keeps KeyId, PublishedWatermark, the pins and SealKeyFloor (recovery
-- inputs that re-pin, the floor raise and reconciliation replace later; Q1, Q3), and records one GateTransition(Rekey)
-- keyed by the caller's @transitionId, carrying the new activation (Q6), the replaced activation as its
-- PredecessorActivationId (unit/0007, so the history keeps the whole lineage) and @authorizationDigest as its
-- EvidenceDigest.
-- @authorizationDigest is the SHA-256 of the external authorization document, which binds the old database, the
-- predecessor activation, the fresh database, the new activation, the recovery id, the transition id and the stable
-- federation identity. This procedure does not authenticate it: recording a digest proves no authorization. A3.4c
-- authenticates the document and checks those bindings against the recorded transition (Addendum 17 section 1).
-- It runs inside the caller's transaction and refuses one outside any (51042), with XACT_ABORT, so any refusal or error
-- rolls the whole transaction back, and with ANSI_WARNINGS ON whatever the caller's session set. Its first statement
-- after that check takes exclusive F: a locking read of the singleton row WITH (XLOCK, HOLDLOCK, ROWLOCK), serializable,
-- so it requests RangeX-X, an exclusive lock on the row's key plus its gap, which costs nothing in a one-row table: it
-- waits for every open unit's shared F, every later unit waits behind it, and it holds the key until COMMIT. It takes no
-- K and no C. The same read keeps every column the re-key does not set. Then, in order:
--   * the database's delayed_durability, read from sys.databases for DB_ID() (visible to every user by metadata
--     visibility), must be DISABLED or ALLOWED: FORCED, or a setting it cannot read, is refused (51043), before any
--     retry is resolved and before any write (#141). Under ALLOWED the caller must commit without
--     DELAYED_DURABILITY = ON, which the C# entry points enforce;
--   * arguments (51044): any NULL; then the byte lengths, @authorizationDigest exactly 32 bytes and each name 1 to 128
--     characters (DATALENGTH 2 to 256), before any content is compared; then an all-zero transition, recovery,
--     predecessor or activation id or an all-zero digest, @activationId equal to @predecessorActivationId, or a negative
--     expected version. The names are nvarchar(max) and the digest varbinary(max), so nothing is narrowed or padded at
--     the boundary;
--   * @databaseName must equal DB_NAME(), by byte length and then under Latin1_General_100_BIN2 (51045);
--   * freshness: @expectedOldDatabaseName must not equal @databaseName under Latin1_General_100_CI_AI, so a case-only,
--     accent-only or padding-only difference is not fresh (51046; Q4, Addendum 17 section 3). It is a conservative
--     restriction on the name, not a proof of physical isolation;
--   * a missing activation row is refused (51047);
--   * the authorized pair (51048): the row must be either (a) the source, ActivationId = @predecessorActivationId and
--     DatabaseName = @expectedOldDatabaseName by byte length and then BIN2, or (b) this re-key's result, ActivationId =
--     @activationId, PredecessorActivationId = @predecessorActivationId and DatabaseName = @databaseName the same way.
--     Both halves of (a) are required, so two copies restored from different sources are never mixed up. State (b)
--     exists only so a lost reply can resolve: after the re-key the row no longer names the old database. This check
--     runs before the retry, so in state (b) a retry carrying another @expectedOldDatabaseName still resolves; that is
--     accepted because the authorization document names the old database and only its digest binds it here;
--   * a lost reply: when @transitionId is already recorded, the call returns that transition's GateVersion, changing
--     nothing, only if the recorded row is exactly this call's: Kind 'Rekey', RecoveryId = @recoveryId, ActivationId =
--     @activationId, PredecessorActivationId = @predecessorActivationId and EvidenceDigest = @authorizationDigest. Any
--     other recorded row under that id is refused (51049).
--     It is never resolved by GateVersion, and a resolved retry confers no present authority. A row in state (b) whose
--     transition is not this call's is refused (51048): the result state is reachable only through that transition;
--   * the expected GateVersion must equal the stored one (51050);
--   * @activationId must be fresh (51051): not the row's ActivationId or PredecessorActivationId, and not the
--     ActivationId or PredecessorActivationId of any recorded transition. Every activation the database has held is in
--     one of those (unit/0007), the first one of an upgraded pre-gate row included, so an activation id never returns;
--   * the recovery: @recoveryId continues the active recovery when it is the row's ActiveRecoveryId; otherwise it must
--     be fresh, recorded in no transition (51053), and then replaces whatever recovery is active (Q2 (b), Addendum 17
--     section 2). The restored history establishes freshness locally only; before the replacement fixes its cut or
--     exercises superseding external authority, it must establish the exclusion and drain of S4.2 and Addendum 16, and
--     A3.4c establishes freshness against independent recovery history. 51052 is not used;
--   * the incarnation is observed here, never passed in, exactly as unit/0005 does: IncarnationServer is
--     SERVERPROPERTY('ServerName') and IncarnationCreated this database's sys.databases.create_date. Either unavailable
--     is refused (51054). The copy carries its source's values, and F compares the stored values with these same two
--     expressions (A3.4a-6), so keeping the source's would refuse the re-keyed database for good;
--   * the row is updated, the transition inserted, and both are read back whole with locking reads: every column set,
--     every column kept, text compared byte for byte, a NULL matching only a NULL (51055 when anything differs).
-- Limits: the incarnation decides nothing here, and a same-name database on another server is not this procedure's to
-- detect: reaching the right server is the caller's configuration.
-- How a retry (a call whose @transitionId is already recorded) treats each argument; after a successful re-key the row
-- is in state (b), and the pair check (51048) runs first:
--   @transitionId             selects the recorded transition; another one is a new call, refused in state (b)
--                             (51048), whose result is reachable only through its own transition;
--   @recoveryId               bound by the recorded transition (RecoveryId), else 51049;
--   @predecessorActivationId  checked against the row's PredecessorActivationId in state (b) (51048), and bound by the
--                             recorded transition (PredecessorActivationId, 51049);
--   @activationId             checked against the row's ActivationId in state (b) (51048), and bound by the recorded
--                             transition (ActivationId, 51049);
--   @expectedGateVersion      deliberately not compared: the recorded GateVersion already fixes the outcome, and a retry
--                             after later transitions moved the version must still resolve (S4.3);
--   @expectedOldDatabaseName  checked for freshness against @databaseName (51046), otherwise deliberately not compared:
--                             in state (b) the row names this database, and only @authorizationDigest binds the old name
--                             (the document names it);
--   @databaseName             checked against DB_NAME() (51045) and, in state (b), the row's DatabaseName (51048);
--   @authorizationDigest      bound by the recorded transition (EvidenceDigest), else 51049.
-- Kind ('Rekey') is fixed by the procedure and bound the same way.
-- The outcome is the OUTPUT parameter @gateVersion, the new GateVersion on success or the recorded one on a matching
-- retry, NULL until every check has passed; never a result set (a trigger can return one). A caller uses
-- ExecuteNonQuery and ignores any result set. Supported boundary, as for unit/0005: the verified schema has no DML
-- trigger on any [unit] table; the read-backs are defense in depth, not a guarantee against a trigger.
-- The recovery identity holds EXECUTE on this procedure and SELECT on [unit].[Activation], never a write on
-- [unit].[Activation] or [unit].[GateTransition]: it reaches both tables by ownership chaining, which holds while [unit]
-- keeps its one owner (dbo).
EXEC (N'
CREATE PROCEDURE [unit].[RekeyActivation]
    @transitionId uniqueidentifier,
    @recoveryId uniqueidentifier,
    @predecessorActivationId uniqueidentifier,
    @activationId uniqueidentifier,
    @expectedGateVersion bigint,
    @expectedOldDatabaseName nvarchar(max),
    @databaseName nvarchar(max),
    @authorizationDigest varbinary(max),
    @gateVersion bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ANSI_WARNINGS ON;
    SET ROWCOUNT 0;
    SET @gateVersion = NULL;

    IF @@TRANCOUNT = 0
        THROW 51042, N''The activation is re-keyed only inside a transaction.'', 1;

    DECLARE @storedActivation uniqueidentifier = NULL, @storedVersion bigint = NULL, @storedDatabase nvarchar(128) = NULL,
        @keyId varchar(64) = NULL, @watermark bigint = NULL, @registry binary(32) = NULL, @policy int = NULL,
        @topology bigint = NULL, @floor int = NULL, @activeRecovery uniqueidentifier = NULL,
        @storedPredecessor uniqueidentifier = NULL;
    SELECT @storedActivation = [ActivationId], @storedVersion = [GateVersion], @storedDatabase = [DatabaseName],
        @keyId = [KeyId], @watermark = [PublishedWatermark], @registry = [RegistryVersion], @policy = [PolicyVersion],
        @topology = [TopologyGeneration], @floor = [SealKeyFloor], @activeRecovery = [ActiveRecoveryId],
        @storedPredecessor = [PredecessorActivationId]
    FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK)
    WHERE [Singleton] = 1;

    IF NOT EXISTS (SELECT 1 FROM [sys].[databases] WHERE [database_id] = DB_ID() AND [delayed_durability] IN (0, 1))
        THROW 51043, N''The database forces delayed durability, or its setting cannot be read.'', 1;

    IF @transitionId IS NULL OR @recoveryId IS NULL OR @predecessorActivationId IS NULL OR @activationId IS NULL
       OR @expectedGateVersion IS NULL OR @expectedOldDatabaseName IS NULL OR @databaseName IS NULL OR @authorizationDigest IS NULL
        THROW 51044, N''A re-key needs every argument.'', 1;

    IF DATALENGTH(@authorizationDigest) <> 32
       OR DATALENGTH(@expectedOldDatabaseName) < 2 OR DATALENGTH(@expectedOldDatabaseName) > 256
       OR DATALENGTH(@databaseName) < 2 OR DATALENGTH(@databaseName) > 256
        THROW 51044, N''A re-key needs a 32-byte authorization digest and database names of 1 to 128 characters.'', 1;

    IF @transitionId = ''00000000-0000-0000-0000-000000000000''
       OR @recoveryId = ''00000000-0000-0000-0000-000000000000''
       OR @predecessorActivationId = ''00000000-0000-0000-0000-000000000000''
       OR @activationId = ''00000000-0000-0000-0000-000000000000''
       OR @authorizationDigest = 0x0000000000000000000000000000000000000000000000000000000000000000
       OR @activationId = @predecessorActivationId
       OR @expectedGateVersion < 0
        THROW 51044, N''A re-key needs ids and a digest that are not all zero, a new activation id and a non-negative version.'', 1;

    IF DATALENGTH(@databaseName) <> DATALENGTH(DB_NAME()) OR @databaseName <> DB_NAME() COLLATE Latin1_General_100_BIN2
        THROW 51045, N''The database name is not the name of this database.'', 1;

    IF @expectedOldDatabaseName = @databaseName COLLATE Latin1_General_100_CI_AI
        THROW 51046, N''The database name is not fresh: it equals the old name ignoring case, accents and trailing spaces.'', 1;

    IF @storedActivation IS NULL
        THROW 51047, N''There is no activation to re-key.'', 1;

    DECLARE @isSource bit = CASE
        WHEN @storedActivation = @predecessorActivationId
            AND DATALENGTH(@storedDatabase) = DATALENGTH(@expectedOldDatabaseName)
            AND @storedDatabase = @expectedOldDatabaseName COLLATE Latin1_General_100_BIN2
        THEN 1 ELSE 0 END;
    DECLARE @isResult bit = CASE
        WHEN @storedActivation = @activationId
            AND @storedPredecessor IS NOT NULL AND @storedPredecessor = @predecessorActivationId
            AND DATALENGTH(@storedDatabase) = DATALENGTH(@databaseName)
            AND @storedDatabase = @databaseName COLLATE Latin1_General_100_BIN2
        THEN 1 ELSE 0 END;
    IF @isSource = 0 AND @isResult = 0
        THROW 51048, N''The activation row is neither the authorized source nor this re-key''''s result.'', 1;

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [TransitionId] = @transitionId)
    BEGIN
        DECLARE @recorded bigint = (
            SELECT [GateVersion] FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [TransitionId] = @transitionId AND [Kind] = ''Rekey'' AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId
              AND [ActivationId] = @activationId
              AND [PredecessorActivationId] IS NOT NULL AND [PredecessorActivationId] = @predecessorActivationId
              AND [EvidenceDigest] IS NOT NULL AND [EvidenceDigest] = @authorizationDigest);
        IF @recorded IS NULL
            THROW 51049, N''The transition id is recorded for a different transition.'', 1;

        SET @gateVersion = @recorded;
        RETURN;
    END;

    IF @isSource = 0
        THROW 51048, N''The activation row is neither the authorized source nor this re-key''''s result.'', 1;

    IF @storedVersion <> @expectedGateVersion
        THROW 51050, N''The gate version is not the expected one.'', 1;

    IF @storedActivation = @activationId
       OR (@storedPredecessor IS NOT NULL AND @storedPredecessor = @activationId)
       OR EXISTS (
            SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [ActivationId] = @activationId
               OR ([PredecessorActivationId] IS NOT NULL AND [PredecessorActivationId] = @activationId))
        THROW 51051, N''The activation id has been used before.'', 1;

    IF NOT (@activeRecovery IS NOT NULL AND @activeRecovery = @recoveryId)
       AND EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId)
        THROW 51053, N''The recovery id is recorded but not active: only a fresh recovery id replaces the active recovery.'', 1;

    DECLARE @server nvarchar(128) = CONVERT(nvarchar(128), SERVERPROPERTY(''ServerName''));
    DECLARE @created datetime = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID());
    IF @server IS NULL OR @created IS NULL
        THROW 51054, N''The platform incarnation could not be observed.'', 1;

    DECLARE @rekeyed TABLE ([GateVersion] bigint NOT NULL);
    UPDATE [unit].[Activation]
    SET [ActivationId] = @activationId, [PredecessorActivationId] = @predecessorActivationId, [DatabaseName] = DB_NAME(),
        [GateState] = ''Closed'', [GateVersion] = [GateVersion] + 1, [ActiveRecoveryId] = @recoveryId, [RecoveryPhase] = 1,
        [ApprovalId] = NULL, [ApprovalDigest] = NULL, [IncarnationServer] = @server, [IncarnationCreated] = @created
    OUTPUT [inserted].[GateVersion] INTO @rekeyed ([GateVersion])
    WHERE [Singleton] = 1 AND [ActivationId] = @predecessorActivationId AND [GateVersion] = @expectedGateVersion;

    IF (SELECT COUNT(*) FROM @rekeyed) <> 1
        THROW 51055, N''The re-key does not read back.'', 1;

    DECLARE @next bigint = @expectedGateVersion + 1;
    INSERT INTO [unit].[GateTransition]
        ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest], [PredecessorActivationId])
    VALUES (@transitionId, @next, ''Rekey'', @recoveryId, @activationId, @authorizationDigest, @predecessorActivationId);

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Activation] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [ActivationId] = @activationId
          AND [PredecessorActivationId] IS NOT NULL AND [PredecessorActivationId] = @predecessorActivationId
          AND DATALENGTH([DatabaseName]) = DATALENGTH(DB_NAME()) AND [DatabaseName] = DB_NAME() COLLATE Latin1_General_100_BIN2
          AND DATALENGTH([GateState]) = 6 AND [GateState] = ''Closed'' AND [GateVersion] = @next
          AND [ActiveRecoveryId] IS NOT NULL AND [ActiveRecoveryId] = @recoveryId
          AND [RecoveryPhase] IS NOT NULL AND [RecoveryPhase] = 1 AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL
          AND [IncarnationServer] IS NOT NULL AND DATALENGTH([IncarnationServer]) = DATALENGTH(@server) AND [IncarnationServer] = @server
          AND [IncarnationCreated] IS NOT NULL AND [IncarnationCreated] = @created
          AND DATALENGTH([KeyId]) = DATALENGTH(@keyId) AND [KeyId] = @keyId
          AND [PublishedWatermark] = @watermark
          AND (([RegistryVersion] IS NULL AND @registry IS NULL)
               OR ([RegistryVersion] IS NOT NULL AND @registry IS NOT NULL AND [RegistryVersion] = @registry))
          AND (([PolicyVersion] IS NULL AND @policy IS NULL)
               OR ([PolicyVersion] IS NOT NULL AND @policy IS NOT NULL AND [PolicyVersion] = @policy))
          AND (([TopologyGeneration] IS NULL AND @topology IS NULL)
               OR ([TopologyGeneration] IS NOT NULL AND @topology IS NOT NULL AND [TopologyGeneration] = @topology))
          AND (([SealKeyFloor] IS NULL AND @floor IS NULL)
               OR ([SealKeyFloor] IS NOT NULL AND @floor IS NOT NULL AND [SealKeyFloor] = @floor)))
       OR NOT EXISTS (
        SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
        WHERE [TransitionId] = @transitionId AND [GateVersion] = @next AND [Kind] = ''Rekey''
          AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId AND [ActivationId] = @activationId
          AND [PredecessorActivationId] IS NOT NULL AND [PredecessorActivationId] = @predecessorActivationId
          AND [EvidenceDigest] IS NOT NULL AND [EvidenceDigest] = @authorizationDigest)
        THROW 51055, N''The re-key does not read back.'', 1;

    SET @gateVersion = @next;
END;
');
