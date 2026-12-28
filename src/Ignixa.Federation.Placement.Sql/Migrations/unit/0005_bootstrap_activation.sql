-- The bootstrap procedure (vNext A3.4a-2): the recovery identity's only way to create the activation row. It inserts the
-- first [unit].[Activation] row Closed, at GateVersion 1, with the activation id, this database's name, the identity-key
-- lineage, the platform incarnation and nothing else: the pins, the seal key floor, the recovery and the approval stay
-- NULL, so CK_Activation_Open keeps the row Closed and every unit's fence F refuses (503) until A3.4c. Bootstrap never
-- opens the gate (Addendum 10 Q10, S2): the first Open needs A3.4c's genesis record, census and approval. It records one
-- GateTransition(Bootstrap) with a NULL RecoveryId and a NULL EvidenceDigest (no recovery performs it, and it writes no
-- evidence, since it opens nothing), keyed by the caller's @transitionId, chosen before the call is sent.
-- It runs inside the caller's transaction and refuses one outside any (51021), with XACT_ABORT, so any refusal or error
-- rolls the whole transaction back. Its first statement after that check takes exclusive F: a locking read of the
-- singleton row WITH (XLOCK, HOLDLOCK, ROWLOCK). On an empty table that read takes an exclusive key-range lock on the
-- missing key, held until COMMIT, so a concurrent bootstrap waits at its own first read and then finds the row; two
-- bootstraps never both insert (the primary key would refuse the second anyway).
-- Then, in order:
--   * a NULL argument is refused (51022);
--   * a lost reply: when @transitionId is already recorded, the call returns that transition's GateVersion, changing
--     nothing, only if the recorded row is exactly this call's: Kind 'Bootstrap', RecoveryId NULL, the same ActivationId
--     and EvidenceDigest NULL. Any other recorded row under that id is refused (51025). It is never resolved by
--     GateVersion;
--   * a row already present is refused (51023): bootstrap creates the activation once, and an existing one is closed,
--     re-keyed or recovered, never bootstrapped again;
--   * @databaseName must equal DB_NAME() exactly, byte for byte (51024): the caller names the database it means to
--     bootstrap, and a database reached by mistake is refused rather than recorded;
--   * the incarnation is read here, never passed in: IncarnationServer is SERVERPROPERTY('ServerName') and
--     IncarnationCreated is this database's sys.databases.create_date. They are platform observations for refusal only
--     (Addendum 10 C2), so the stored values must be what the platform reports, not what a caller claims; F compares the
--     same two expressions (A3.4a-6). Either one unavailable is refused (51026). @@SERVERNAME is not used: it reads the
--     local sys.servers entry, which can be missing (NULL) or stale after a rename;
--   * the activation row and the transition are inserted, and both are read back with locking reads (51027 when either
--     differs); KeyId's format is CK_Activation_KeyId's to refuse (547).
-- @databaseName and @keyId are declared one character longer than any valid value, so SQL Server's silent truncation of a
-- longer argument cannot turn it into a valid one: it stays too long, and is refused.
-- The outcome is the OUTPUT parameter @gateVersion, 1 on success or a matching retry, NULL until every check has
-- passed; never a result set (a trigger can return one). A caller uses ExecuteNonQuery and ignores any result set.
-- Supported boundary, as for placement/0004: the verified schema has no DML trigger on any [unit] table (VerifyAsync
-- reports one as drift; #167 is to refuse an enabled one at write activation). The read-backs are defense in depth,
-- not a guarantee against a trigger.
-- The recovery identity holds EXECUTE on this procedure only, never INSERT on [unit].[Activation] or
-- [unit].[GateTransition]: it reaches both by ownership chaining, which holds while [unit] keeps its one owner (dbo).
EXEC (N'
CREATE PROCEDURE [unit].[BootstrapActivation]
    @transitionId uniqueidentifier,
    @activationId uniqueidentifier,
    @databaseName nvarchar(129),
    @keyId varchar(65),
    @gateVersion bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ROWCOUNT 0;
    SET @gateVersion = NULL;

    IF @@TRANCOUNT = 0
        THROW 51021, N''The activation is bootstrapped only inside a transaction.'', 1;

    DECLARE @existing uniqueidentifier = NULL;
    SELECT @existing = [ActivationId]
    FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK)
    WHERE [Singleton] = 1;

    IF @transitionId IS NULL OR @activationId IS NULL OR @databaseName IS NULL OR @keyId IS NULL
        THROW 51022, N''A bootstrap needs a transition id, an activation id, a database name and a key id.'', 1;

    IF EXISTS (SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK) WHERE [TransitionId] = @transitionId)
    BEGIN
        DECLARE @recorded bigint = (
            SELECT [GateVersion] FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
            WHERE [TransitionId] = @transitionId AND [Kind] = ''Bootstrap'' AND [RecoveryId] IS NULL
              AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL);
        IF @recorded IS NULL
            THROW 51025, N''The transition id is recorded for a different transition.'', 1;

        SET @gateVersion = @recorded;
        RETURN;
    END;

    IF @existing IS NOT NULL
        THROW 51023, N''The activation is already bootstrapped.'', 1;

    IF DATALENGTH(@databaseName) <> DATALENGTH(DB_NAME()) OR @databaseName <> DB_NAME() COLLATE Latin1_General_100_BIN2
        THROW 51024, N''The database name is not the name of this database.'', 1;

    DECLARE @server nvarchar(128) = CONVERT(nvarchar(128), SERVERPROPERTY(''ServerName''));
    DECLARE @created datetime = (SELECT [create_date] FROM [sys].[databases] WHERE [database_id] = DB_ID());
    IF @server IS NULL OR @created IS NULL
        THROW 51026, N''The platform incarnation could not be observed.'', 1;

    INSERT INTO [unit].[Activation]
        ([Singleton], [ActivationId], [DatabaseName], [GateState], [PublishedWatermark], [KeyId], [GateVersion],
         [IncarnationServer], [IncarnationCreated])
    VALUES (1, @activationId, DB_NAME(), ''Closed'', 0, @keyId, 1, @server, @created);

    INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest])
    VALUES (@transitionId, 1, ''Bootstrap'', NULL, @activationId, NULL);

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Activation] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [ActivationId] = @activationId AND [GateState] = ''Closed'' AND [GateVersion] = 1
          AND [ActiveRecoveryId] IS NULL AND [ApprovalId] IS NULL)
       OR NOT EXISTS (
        SELECT 1 FROM [unit].[GateTransition] WITH (READCOMMITTEDLOCK)
        WHERE [TransitionId] = @transitionId AND [GateVersion] = 1 AND [Kind] = ''Bootstrap'' AND [RecoveryId] IS NULL
          AND [ActivationId] = @activationId AND [EvidenceDigest] IS NULL)
        THROW 51027, N''The bootstrap does not read back.'', 1;

    SET @gateVersion = 1;
END;
');
