-- The bootstrap procedure (vNext A3.4a-2): the recovery identity's only way to create the activation row. It inserts the
-- first [unit].[Activation] row Closed, at GateVersion 1, with the activation id, this database's name, the identity-key
-- lineage, the platform incarnation and nothing else: the pins, the seal key floor, the recovery, the approval and the
-- predecessor stay NULL, so CK_Activation_Open keeps the row Closed and every unit's fence F refuses (503) until A3.4c.
-- Bootstrap never opens the gate (Addendum 10 Q10, S2): the first Open needs A3.4c's genesis record, census and approval.
-- It records one GateTransition(Bootstrap) with a NULL RecoveryId and a NULL EvidenceDigest (no recovery performs it, and
-- it writes no evidence, since it opens nothing), keyed by the caller's @transitionId, chosen before the call is sent.
-- It runs inside the caller's transaction and refuses one outside any (51021), with XACT_ABORT, so any refusal or error
-- rolls the whole transaction back, and with ANSI_WARNINGS ON whatever the caller's session set. Its first statement
-- after that check takes exclusive F: a locking read of the singleton row WITH (XLOCK, HOLDLOCK, ROWLOCK). On an empty
-- table that read requests an exclusive key-range lock (RangeX-X) on the missing key, held until COMMIT, so it waits for
-- any shared lock on that range and a concurrent bootstrap waits at its own first read and then finds the row; two
-- bootstraps never both insert (the primary key would refuse the second anyway). Then, in order:
--   * the database's delayed_durability, read from sys.databases for DB_ID() (visible to every user by metadata
--     visibility), must be DISABLED or ALLOWED: FORCED, or a setting it cannot read, is refused (51029), before any
--     retry is resolved and before any write. A forced delayed durability acknowledges a commit before its log is on
--     disk, so a bootstrap, or a retry's report of one, could be lost after the caller acted on it (#141). Under ALLOWED
--     a transaction can still opt in at its COMMIT; the caller must commit without DELAYED_DURABILITY = ON, which the C#
--     entry points (A3.4a-4, A3.4a-6) enforce, since the procedure cannot see how its transaction will commit;
--   * a NULL or all-zero id, or any other NULL argument, is refused (51022);
--   * @databaseName must equal DB_NAME() exactly, byte for byte (51024): the caller names the database it means to
--     bootstrap, and a database reached by mistake is refused rather than recorded. It is a routing check, so it comes
--     before a retry is resolved: a retry sent to the wrong database fails rather than reporting success;
--   * when the activation row exists, its DatabaseName must equal @databaseName the same way, by byte length and then
--     under Latin1_General_100_BIN2 (51030), also before a retry is resolved: a restored or renamed copy keeps the
--     activation row and its transitions, so a retry on a copy under another name would otherwise report the source's
--     bootstrap as its own. A transition recorded with no activation row is still resolved as a retry: no supported
--     path removes the row, and without one every unit's F refuses, so reporting the recorded outcome opens nothing;
--   * @keyId must be 1 to 64 characters of the alphabet CK_Activation_KeyId allows (A-Z, a-z, 0-9, '.', '_', '-'),
--     checked on the nvarchar argument by its byte length first and then code unit by code unit: UNICODE of each
--     UTF-16 code unit (under Latin1_General_100_BIN2, which is not supplementary-character aware, so a surrogate pair
--     is two code units, both outside the alphabet) must be 65-90, 97-122, 48-57, 45, 46 or 95. Comparing integers does
--     not depend on any collation, unlike a LIKE character class: in #184's first container run the class
--     '%[^A-Za-z0-9._-]%' on an nvarchar operand under Latin1_General_100_BIN2 refused 'federation-identity.1'
--     (KeyIdPatternProbeTests records how each class form behaves). So trailing spaces, look-alike letters, a letter a
--     varchar code page would best-fit to ASCII (an a with a macron becomes a under CP1252) and anything longer are
--     refused (51028) before it is converted to the column's varchar;
--   * a lost reply: when @transitionId is already recorded, the call returns that transition's GateVersion, changing
--     nothing, only if the recorded row is exactly this call's: Kind 'Bootstrap', RecoveryId NULL, the same ActivationId
--     and EvidenceDigest NULL, and, when the activation row exists, its KeyId equal to @keyId byte for byte (length,
--     then value under Latin1_General_100_BIN2). The transition does not record the key id, and KeyId never changes
--     after bootstrap (re-key keeps it), so the row's KeyId is what the recorded bootstrap installed. Any other recorded
--     row under that id, or another key id, is refused (51025). It is never resolved by GateVersion;
--   * a row already present is refused (51023): bootstrap creates the activation once, and an existing one is closed,
--     re-keyed or recovered, never bootstrapped again;
--   * the incarnation is read here, never passed in: IncarnationServer is SERVERPROPERTY('ServerName') and
--     IncarnationCreated is this database's sys.databases.create_date. They are platform observations for refusal only
--     (Addendum 10 C2), so the stored values must be what the platform reports, not what a caller claims; F compares the
--     same two expressions (A3.4a-6). Either one unavailable is refused (51026). @@SERVERNAME is not used: it reads the
--     local sys.servers entry, which can be missing (NULL) or stale after a rename. Reading the current database's row
--     in sys.databases relies on metadata visibility, which lets every user see that row, not on ownership chaining;
--   * the activation row and the transition are inserted, and both are read back whole with locking reads: every
--     column the row was meant to have, the database name, key id and server compared byte for byte, and every column
--     it leaves NULL still NULL (51027 when anything differs).
-- @databaseName and @keyId are nvarchar(max), so no argument is narrowed at the boundary: a fixed length would let SQL
-- Server truncate a longer argument, and under a supplementary-character (_SC) collation it truncates before a surrogate
-- pair, which can drop a trailing emoji and leave a valid value. Each is checked by its byte length first, then by its
-- content, and only then converted.
-- How a retry (a call whose @transitionId is already recorded) treats each argument:
--   @transitionId   bound: it selects the recorded transition (TransitionId);
--   @activationId   bound by the recorded transition (ActivationId), else 51025;
--   @databaseName   checked against DB_NAME() (51024) and the row's DatabaseName (51030), before the retry is resolved;
--   @keyId          checked for its alphabet and length (51028), then against the row's KeyId byte for byte (51025);
--                   not compared when no row exists (no supported path removes it, and F then refuses every unit).
-- Kind ('Bootstrap'), RecoveryId (NULL) and EvidenceDigest (NULL) are fixed by the procedure and bound the same way.
-- The outcome is the OUTPUT parameter @gateVersion, 1 on success or a matching retry, NULL until every check has
-- passed; never a result set (a trigger can return one). A caller uses ExecuteNonQuery and ignores any result set.
-- Supported boundary, as for placement/0004: the verified schema has no DML trigger on any [unit] table (VerifyAsync
-- reports one as drift; #167 is to refuse an enabled one at write activation). The read-backs are defense in depth,
-- not a guarantee against a trigger.
-- The recovery identity holds EXECUTE on this procedure and SELECT on [unit].[Activation], never a write on
-- [unit].[Activation] or [unit].[GateTransition]: it reaches both tables by ownership chaining, which holds while [unit]
-- keeps its one owner (dbo).
EXEC (N'
CREATE PROCEDURE [unit].[BootstrapActivation]
    @transitionId uniqueidentifier,
    @activationId uniqueidentifier,
    @databaseName nvarchar(max),
    @keyId nvarchar(max),
    @gateVersion bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ANSI_WARNINGS ON;
    SET ROWCOUNT 0;
    SET @gateVersion = NULL;

    IF @@TRANCOUNT = 0
        THROW 51021, N''The activation is bootstrapped only inside a transaction.'', 1;

    DECLARE @existing uniqueidentifier = NULL, @storedDatabase nvarchar(128) = NULL, @storedKey varchar(64) = NULL;
    SELECT @existing = [ActivationId], @storedDatabase = [DatabaseName], @storedKey = [KeyId]
    FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK)
    WHERE [Singleton] = 1;

    IF NOT EXISTS (SELECT 1 FROM [sys].[databases] WHERE [database_id] = DB_ID() AND [delayed_durability] IN (0, 1))
        THROW 51029, N''The database forces delayed durability, or its setting cannot be read.'', 1;

    IF @transitionId IS NULL OR @activationId IS NULL OR @databaseName IS NULL OR @keyId IS NULL
       OR @transitionId = ''00000000-0000-0000-0000-000000000000''
       OR @activationId = ''00000000-0000-0000-0000-000000000000''
        THROW 51022, N''A bootstrap needs a transition id and an activation id that are not all zero, a database name and a key id.'', 1;

    IF DATALENGTH(@databaseName) <> DATALENGTH(DB_NAME())
        THROW 51024, N''The database name is not the name of this database.'', 1;

    IF @databaseName <> DB_NAME() COLLATE Latin1_General_100_BIN2
        THROW 51024, N''The database name is not the name of this database.'', 1;

    IF @existing IS NOT NULL
       AND (@storedDatabase IS NULL OR DATALENGTH(@storedDatabase) <> DATALENGTH(@databaseName)
            OR @storedDatabase <> @databaseName COLLATE Latin1_General_100_BIN2)
        THROW 51030, N''The activation row names another database.'', 1;

    IF DATALENGTH(@keyId) < 2 OR DATALENGTH(@keyId) > 128
        THROW 51028, N''The key id is not 1 to 64 characters of A-Z, a-z, 0-9, period, underscore or hyphen.'', 1;

    DECLARE @position int = 1, @code int;
    WHILE @position <= DATALENGTH(@keyId) / 2
    BEGIN
        SET @code = UNICODE(SUBSTRING(@keyId COLLATE Latin1_General_100_BIN2, @position, 1));
        IF @code IS NULL
           OR NOT (@code BETWEEN 65 AND 90 OR @code BETWEEN 97 AND 122 OR @code BETWEEN 48 AND 57 OR @code IN (45, 46, 95))
            THROW 51028, N''The key id is not 1 to 64 characters of A-Z, a-z, 0-9, period, underscore or hyphen.'', 1;
        SET @position = @position + 1;
    END;

    DECLARE @key varchar(64) = CONVERT(varchar(64), @keyId);

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [TransitionId] = @transitionId)
    BEGIN
        DECLARE @recorded bigint = (
            SELECT [GateVersion] FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [TransitionId] = @transitionId AND [Kind] = ''Bootstrap'' AND [RecoveryId] IS NULL
              AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL);
        IF @recorded IS NULL
            THROW 51025, N''The transition id is recorded for a different transition.'', 1;

        IF @existing IS NOT NULL
           AND (DATALENGTH(@storedKey) <> DATALENGTH(@key) OR @storedKey <> @key COLLATE Latin1_General_100_BIN2)
            THROW 51025, N''The transition id is recorded for a bootstrap of another key id.'', 1;

        SET @gateVersion = @recorded;
        RETURN;
    END;

    IF @existing IS NOT NULL
        THROW 51023, N''The activation is already bootstrapped.'', 1;

    DECLARE @server nvarchar(128) = CONVERT(nvarchar(128), SERVERPROPERTY(''ServerName''));
    DECLARE @created datetime = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID());
    IF @server IS NULL OR @created IS NULL
        THROW 51026, N''The platform incarnation could not be observed.'', 1;

    INSERT INTO [unit].[Activation]
        ([Singleton], [ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [GateVersion],
         [IncarnationServer], [IncarnationCreated])
    VALUES (1, @activationId, DB_NAME(), ''Closed'', 0, @key, 1, @server, @created);

    INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest])
    VALUES (@transitionId, 1, ''Bootstrap'', NULL, @activationId, NULL);

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Activation] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [ActivationId] = @activationId
          AND DATALENGTH([DatabaseName]) = DATALENGTH(DB_NAME()) AND [DatabaseName] = DB_NAME() COLLATE Latin1_General_100_BIN2
          AND DATALENGTH([GateState]) = 6 AND [GateState] = ''Closed''
          AND [PublishedWatermark] = 0
          AND DATALENGTH([KeyId]) = DATALENGTH(@key) AND [KeyId] = @key
          AND [GateVersion] = 1
          AND [IncarnationServer] IS NOT NULL AND DATALENGTH([IncarnationServer]) = DATALENGTH(@server) AND [IncarnationServer] = @server
          AND [IncarnationCreated] IS NOT NULL AND [IncarnationCreated] = @created
          AND [RegistryVersion] IS NULL AND [PolicyVersion] IS NULL AND [TopologyGeneration] IS NULL AND [SealKeyFloor] IS NULL
          AND [ActiveRecoveryId] IS NULL AND [RecoveryPhase] IS NULL AND [ApprovalId] IS NULL AND [ApprovalDigest] IS NULL
          AND [PredecessorActivationId] IS NULL)
       OR NOT EXISTS (
        SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
        WHERE [TransitionId] = @transitionId AND [GateVersion] = 1 AND [Kind] = ''Bootstrap'' AND [RecoveryId] IS NULL
          AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL)
        THROW 51027, N''The bootstrap does not read back.'', 1;

    SET @gateVersion = 1;
END;
');
