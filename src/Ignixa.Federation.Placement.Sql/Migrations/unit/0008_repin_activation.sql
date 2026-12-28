-- The re-pin procedure (vNext A3.4a-3, design rows 4-6 and section 3, Addendum 17): the recovery identity's way to set
-- the R4 global pins on the activation row, RegistryVersion (the registry's 32-byte digest), PolicyVersion and
-- TopologyGeneration, for the active recovery while the gate is Closed. Every re-pin invalidates the approval (S4.1): it
-- NULLs ApprovalId and ApprovalDigest and adds 1 to GateVersion. It records one GateTransition(Repin) carrying
-- @recoveryId and @activationId, keyed by the caller's @transitionId, with an EvidenceDigest the procedure computes
-- over the request (below), so a retry is matched against exactly the values it carries.
-- It runs inside the caller's transaction and refuses one outside any (51060), with XACT_ABORT, so any refusal or error
-- rolls the whole transaction back, and with ANSI_WARNINGS ON whatever the caller's session set. Its first statement
-- after that check takes exclusive F: a locking read of the singleton row WITH (XLOCK, HOLDLOCK, ROWLOCK), serializable,
-- so it requests RangeX-X, an exclusive lock on the row's key plus its gap, which costs nothing in a one-row table: it
-- waits for every open unit's shared F, every later unit waits behind it, and it holds the key until COMMIT. It takes no
-- K and no C. The same read keeps every column the re-pin does not set. Then, in order:
--   * the database's delayed_durability, read from sys.databases for DB_ID() (visible to every user by metadata
--     visibility), must be DISABLED or ALLOWED: FORCED, or a setting it cannot read, is refused (51061), before any
--     retry is resolved and before any write (#141). Under ALLOWED the caller must commit without
--     DELAYED_DURABILITY = ON, which the C# entry points enforce;
--   * arguments (51062): any NULL; then @registryVersion's byte length, exactly 32 (it is varbinary(max), so nothing is
--     padded or cut at the boundary, as a binary(32) parameter would be); then an all-zero transition, activation or
--     recovery id, an all-zero registry digest, a policy version or topology generation below 1 (Q7: RoutingSnapshot
--     and PlacementPolicy require both positive, and the generation is fixed at 1 today), or a negative expected
--     version. @databaseName is nvarchar(max) and checked by byte length first below;
--   * @databaseName must equal DB_NAME() (51063) and, when the activation row exists, the row's DatabaseName (51064),
--     each by byte length and then under Latin1_General_100_BIN2, before a retry is resolved: a restored copy under
--     another name keeps the row and its transitions and is re-keyed (unit/0007) before anything else. A same-name
--     database on another server is not detected here; reaching the right server is the caller's configuration;
--   * a lost reply: when @transitionId is already recorded, the call returns that transition's GateVersion, changing
--     nothing, only if the recorded row is exactly this call's: Kind 'Repin', RecoveryId = @recoveryId, ActivationId =
--     @activationId and EvidenceDigest equal to this call's digest. Any other recorded row under that id, a changed pin
--     included, is refused (51065). It is never resolved by GateVersion or by the row's current pins (a later re-pin
--     would refuse an authentic retry), and a resolved retry confers no present authority;
--   * a missing activation row (51066), another activation (51067), and an expected GateVersion other than the stored
--     one (51068) are refused;
--   * @recoveryId must be the active recovery at phase 1 (51069): a stale or superseded recovery acts no more. An active
--     recovery implies a Closed gate, since CK_Activation_Open refuses an Open row with one;
--   * raise-only (design section 2: recovery never lowers a value): a policy version or topology generation below the
--     stored one is refused (51070). The registry digest has no order, so any new one is accepted. The first pin, over
--     NULL pins, accepts any values within the bounds above;
--   * no-op (Q8): a new transition whose three pins all equal the stored ones is refused (51071), so every recorded
--     re-pin changes a pin. A matching retry was resolved above, so this never refuses an identical historical retry;
--   * the row is updated, the transition inserted, and both are read back whole with locking reads: the three pins set,
--     every other column as exclusive F read it, text compared byte for byte, a NULL matching only a NULL (51072).
-- The incarnation is not compared (Q9), as unit/0006 does not compare it: F compares it for ordinary units (A3.4a-6).
-- EvidenceDigest is SHA-256 (HASHBYTES('SHA2_256', ...)) over 70 bytes, in this order:
--   bytes  0-25  the domain tag 'ignixa.activation.repin.v1', its 26 ASCII bytes (version 1 of this layout);
--   bytes 26-57  @registryVersion, its 32 bytes as given;
--   bytes 58-61  @policyVersion as CONVERT(binary(4), ...): the int's 4 bytes, big-endian two's complement;
--   bytes 62-69  @topologyGeneration as CONVERT(binary(8), ...): the bigint's 8 bytes, big-endian two's complement.
-- Every field has a fixed width, so the concatenation is unambiguous. A later layout takes a new tag.
-- How a retry (a call whose @transitionId is already recorded) treats each argument:
--   @transitionId         selects the recorded transition; another one is a new call (refused by the compare-and-set
--                         when the version has moved, 51068);
--   @activationId         bound by the recorded transition (ActivationId), else 51065;
--   @recoveryId           bound by the recorded transition (RecoveryId), else 51065;
--   @expectedGateVersion  deliberately not compared: the recorded GateVersion already fixes the outcome, and a retry
--                         after later transitions moved the version must still resolve (S4.3);
--   @databaseName         checked against DB_NAME() (51063) and the row's DatabaseName (51064), before the retry;
--   @registryVersion, @policyVersion, @topologyGeneration
--                         bound by the recorded transition through EvidenceDigest, the digest above, else 51065.
-- Kind ('Repin') is fixed by the procedure and bound the same way.
-- The outcome is the OUTPUT parameter @gateVersion, the new GateVersion on success or the recorded one on a matching
-- retry, NULL until every check has passed; never a result set (a trigger can return one). A caller uses
-- ExecuteNonQuery and ignores any result set. Supported boundary, as for unit/0005: the verified schema has no DML
-- trigger on any [unit] table; the read-backs are defense in depth, not a guarantee against a trigger.
-- The recovery identity holds EXECUTE on this procedure and SELECT on [unit].[Activation], never a write on
-- [unit].[Activation] or [unit].[GateTransition]: it reaches both tables by ownership chaining, which holds while [unit]
-- keeps its one owner (dbo).
EXEC (N'
CREATE PROCEDURE [unit].[RepinActivation]
    @transitionId uniqueidentifier,
    @activationId uniqueidentifier,
    @recoveryId uniqueidentifier,
    @expectedGateVersion bigint,
    @databaseName nvarchar(max),
    @registryVersion varbinary(max),
    @policyVersion int,
    @topologyGeneration bigint,
    @gateVersion bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ANSI_WARNINGS ON;
    SET ROWCOUNT 0;
    SET @gateVersion = NULL;

    IF @@TRANCOUNT = 0
        THROW 51060, N''The activation is re-pinned only inside a transaction.'', 1;

    DECLARE @storedActivation uniqueidentifier = NULL, @storedVersion bigint = NULL, @storedDatabase nvarchar(128) = NULL,
        @state varchar(16) = NULL, @keyId varchar(64) = NULL, @watermark bigint = NULL, @registry binary(32) = NULL,
        @policy int = NULL, @topology bigint = NULL, @floor int = NULL, @activeRecovery uniqueidentifier = NULL,
        @phase tinyint = NULL, @predecessor uniqueidentifier = NULL, @server nvarchar(128) = NULL, @created datetime = NULL;
    SELECT @storedActivation = [ActivationId], @storedVersion = [GateVersion], @storedDatabase = [DatabaseName],
        @state = [GateState], @keyId = [KeyId], @watermark = [PublishedWatermark], @registry = [RegistryVersion],
        @policy = [PolicyVersion], @topology = [TopologyGeneration], @floor = [SealKeyFloor],
        @activeRecovery = [ActiveRecoveryId], @phase = [RecoveryPhase], @predecessor = [PredecessorActivationId],
        @server = [IncarnationServer], @created = [IncarnationCreated]
    FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK)
    WHERE [Singleton] = 1;

    IF NOT EXISTS (SELECT 1 FROM [sys].[databases] WHERE [database_id] = DB_ID() AND [delayed_durability] IN (0, 1))
        THROW 51061, N''The database forces delayed durability, or its setting cannot be read.'', 1;

    IF @transitionId IS NULL OR @activationId IS NULL OR @recoveryId IS NULL OR @expectedGateVersion IS NULL
       OR @databaseName IS NULL OR @registryVersion IS NULL OR @policyVersion IS NULL OR @topologyGeneration IS NULL
        THROW 51062, N''A re-pin needs every argument.'', 1;

    IF DATALENGTH(@registryVersion) <> 32
        THROW 51062, N''A re-pin needs a 32-byte registry version.'', 1;

    IF @transitionId = ''00000000-0000-0000-0000-000000000000''
       OR @activationId = ''00000000-0000-0000-0000-000000000000''
       OR @recoveryId = ''00000000-0000-0000-0000-000000000000''
       OR @registryVersion = 0x0000000000000000000000000000000000000000000000000000000000000000
       OR @policyVersion < 1 OR @topologyGeneration < 1 OR @expectedGateVersion < 0
        THROW 51062, N''A re-pin needs ids and a registry version that are not all zero, pins of at least 1 and a non-negative version.'', 1;

    IF DATALENGTH(@databaseName) <> DATALENGTH(DB_NAME()) OR @databaseName <> DB_NAME() COLLATE Latin1_General_100_BIN2
        THROW 51063, N''The database name is not the name of this database.'', 1;

    IF @storedActivation IS NOT NULL
       AND (DATALENGTH(@databaseName) <> DATALENGTH(@storedDatabase) OR @databaseName <> @storedDatabase COLLATE Latin1_General_100_BIN2)
        THROW 51064, N''The activation row names another database: this database is a copy, re-keyed before it is re-pinned.'', 1;

    DECLARE @digest binary(32) = HASHBYTES(''SHA2_256'',
        CONVERT(varbinary(26), ''ignixa.activation.repin.v1'') + CONVERT(binary(32), @registryVersion)
        + CONVERT(binary(4), @policyVersion) + CONVERT(binary(8), @topologyGeneration));

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [TransitionId] = @transitionId)
    BEGIN
        DECLARE @recorded bigint = (
            SELECT [GateVersion] FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [TransitionId] = @transitionId AND [Kind] = ''Repin'' AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId
              AND [ActivationId] = @activationId AND [EvidenceDigest] IS NOT NULL AND [EvidenceDigest] = @digest);
        IF @recorded IS NULL
            THROW 51065, N''The transition id is recorded for a different transition.'', 1;

        SET @gateVersion = @recorded;
        RETURN;
    END;

    IF @storedActivation IS NULL
        THROW 51066, N''There is no activation to re-pin.'', 1;

    IF @storedActivation <> @activationId
        THROW 51067, N''The activation is not the one to re-pin.'', 1;

    IF @storedVersion <> @expectedGateVersion
        THROW 51068, N''The gate version is not the expected one.'', 1;

    IF NOT (@activeRecovery IS NOT NULL AND @activeRecovery = @recoveryId AND @phase IS NOT NULL AND @phase = 1)
        THROW 51069, N''The recovery is not the active recovery.'', 1;

    IF (@policy IS NOT NULL AND @policyVersion < @policy) OR (@topology IS NOT NULL AND @topologyGeneration < @topology)
        THROW 51070, N''A re-pin never lowers the policy version or the topology generation.'', 1;

    IF @registry IS NOT NULL AND @policy IS NOT NULL AND @topology IS NOT NULL
       AND @registry = CONVERT(binary(32), @registryVersion) AND @policy = @policyVersion AND @topology = @topologyGeneration
        THROW 51071, N''The pins are already these values.'', 1;

    DECLARE @repinned TABLE ([GateVersion] bigint NOT NULL);
    UPDATE [unit].[Activation]
    SET [RegistryVersion] = CONVERT(binary(32), @registryVersion), [PolicyVersion] = @policyVersion,
        [TopologyGeneration] = @topologyGeneration, [GateVersion] = [GateVersion] + 1, [ApprovalId] = NULL, [ApprovalDigest] = NULL
    OUTPUT [inserted].[GateVersion] INTO @repinned ([GateVersion])
    WHERE [Singleton] = 1 AND [ActivationId] = @activationId AND [GateVersion] = @expectedGateVersion
      AND [ActiveRecoveryId] IS NOT NULL AND [ActiveRecoveryId] = @recoveryId;

    IF (SELECT COUNT(*) FROM @repinned) <> 1
        THROW 51072, N''The re-pin does not read back.'', 1;

    DECLARE @next bigint = @expectedGateVersion + 1;
    INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest])
    VALUES (@transitionId, @next, ''Repin'', @recoveryId, @activationId, @digest);

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Activation] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [ActivationId] = @activationId AND [GateVersion] = @next
          AND [RegistryVersion] IS NOT NULL AND [RegistryVersion] = CONVERT(binary(32), @registryVersion)
          AND [PolicyVersion] IS NOT NULL AND [PolicyVersion] = @policyVersion
          AND [TopologyGeneration] IS NOT NULL AND [TopologyGeneration] = @topologyGeneration
          AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL
          AND [ActiveRecoveryId] IS NOT NULL AND [ActiveRecoveryId] = @recoveryId
          AND [RecoveryPhase] IS NOT NULL AND [RecoveryPhase] = 1
          AND DATALENGTH([GateState]) = DATALENGTH(@state) AND [GateState] = @state
          AND DATALENGTH([DatabaseName]) = DATALENGTH(@storedDatabase) AND [DatabaseName] = @storedDatabase
          AND DATALENGTH([KeyId]) = DATALENGTH(@keyId) AND [KeyId] = @keyId
          AND [PublishedWatermark] = @watermark
          AND (([SealKeyFloor] IS NULL AND @floor IS NULL)
               OR ([SealKeyFloor] IS NOT NULL AND @floor IS NOT NULL AND [SealKeyFloor] = @floor))
          AND (([PredecessorActivationId] IS NULL AND @predecessor IS NULL)
               OR ([PredecessorActivationId] IS NOT NULL AND @predecessor IS NOT NULL AND [PredecessorActivationId] = @predecessor))
          AND (([IncarnationServer] IS NULL AND @server IS NULL)
               OR ([IncarnationServer] IS NOT NULL AND @server IS NOT NULL
                   AND DATALENGTH([IncarnationServer]) = DATALENGTH(@server) AND [IncarnationServer] = @server))
          AND (([IncarnationCreated] IS NULL AND @created IS NULL)
               OR ([IncarnationCreated] IS NOT NULL AND @created IS NOT NULL AND [IncarnationCreated] = @created)))
       OR NOT EXISTS (
        SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
        WHERE [TransitionId] = @transitionId AND [GateVersion] = @next AND [Kind] = ''Repin''
          AND [RecoveryId] IS NOT NULL AND [RecoveryId] = @recoveryId AND [ActivationId] = @activationId
          AND [EvidenceDigest] IS NOT NULL AND [EvidenceDigest] = @digest)
        THROW 51072, N''The re-pin does not read back.'', 1;

    SET @gateVersion = @next;
END;
');
