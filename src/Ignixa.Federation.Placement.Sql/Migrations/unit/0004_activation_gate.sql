-- The activation gate (vNext A3.4a): the columns, history and publication row that make [unit].[Activation] a fenced
-- state machine, and the explicit close of an activation an upgrade finds Open. A migrated database stays Closed until
-- A3.4c's evidenced reopen; nothing in A3.4a writes Open.
-- New [unit].[Activation] columns, NULL on an existing row except GateVersion:
--   GateVersion              +1 on every gate transition and every change that invalidates the approval. NOT NULL with
--                            DEFAULT 0, the one departure from adding every column nullable: every later transition
--                            compares and sets it, and a NULL there would compare UNKNOWN, so an existing row starts at 0.
--   RegistryVersion, PolicyVersion, TopologyGeneration   the global pins.
--   SealKeyFloor             the lowest replay key version that may seal.
--   ActiveRecoveryId, RecoveryPhase   the recovery holding the gate closed; every recovery batch validates both. Phase 1,
--                            a recovery's closed gate, is A3.4a's only phase; A3.4c widens the CHECK in its own script.
--   ApprovalId, ApprovalDigest   the single live approval, NULLed by every invalidating change. Only A3.4c approves.
--   PredecessorActivationId  the re-key lineage.
--   IncarnationServer, IncarnationCreated   the platform observations recorded with the row, for refusal only; they never
--                            prove continuity. IncarnationCreated is datetime, the type of sys.databases.create_date.
-- PublishedWatermark (0002) becomes the reconciled prefix, which only recovery sets, under exclusive F.
-- CK_Activation_Open: GateState is 'Closed', or every pin, the floor, both incarnation columns and the approval are
-- present and no recovery is active. Besides the GateState comparison (GateState is NOT NULL) it uses only IS NULL and
-- IS NOT NULL, because a CHECK passes when it is UNKNOWN. So no write of 'Open', buggy or not, succeeds without a live
-- approval, and no A3.4a procedure sets one.
-- [unit].[GateTransition]: insert-only, one row per transition, keyed by the TransitionId the actor chooses before it
-- sends anything, with GateVersion unique. A lost reply is resolved by an exact match on TransitionId, Kind, RecoveryId,
-- ActivationId and EvidenceDigest, a NULL matching only a NULL, never by GateVersion alone. Kind lists A3.4a's
-- transitions only; A3.4c widens it in its own script.
-- [unit].[Publication]: the published watermark, a singleton only the publisher updates. It is created empty; A3.4c's
-- reopen writes its row.
-- The close. The first ALTER takes a schema-modification lock on [unit].[Activation], held until COMMIT, which excludes
-- every reader, shared F included; the upgrade drains writers first, so it waits for none. An Open row becomes Closed,
-- with GateVersion + 1 (so 1) and one MigrationClose transition carrying the activation, no recovery and no evidence. A
-- row already Closed is left as it is: no GateVersion change and no transition, since its gate does not move. An empty
-- table gets no row and no transition; the activation is bootstrapped Closed later (A3.4a). The close and the CHECK run
-- through EXEC because this batch compiles before the new columns exist, and the CHECK is added WITH CHECK after the
-- close, so it validates the row the close left, in the same transaction as this script's history row.
ALTER TABLE [unit].[Activation] ADD
    [GateVersion] bigint NOT NULL CONSTRAINT [DF_Activation_GateVersion] DEFAULT (0)
        CONSTRAINT [CK_Activation_GateVersion] CHECK ([GateVersion] >= 0),
    [RegistryVersion] binary(32) NULL,
    [PolicyVersion] int NULL,
    [TopologyGeneration] bigint NULL,
    [SealKeyFloor] int NULL CONSTRAINT [CK_Activation_SealKeyFloor] CHECK ([SealKeyFloor] >= 1),
    [ActiveRecoveryId] uniqueidentifier NULL,
    [RecoveryPhase] tinyint NULL CONSTRAINT [CK_Activation_RecoveryPhase] CHECK ([RecoveryPhase] IN (1)),
    [ApprovalId] uniqueidentifier NULL,
    [ApprovalDigest] binary(32) NULL,
    [PredecessorActivationId] uniqueidentifier NULL,
    [IncarnationServer] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [IncarnationCreated] datetime NULL;

CREATE TABLE [unit].[GateTransition]
(
    [TransitionId] uniqueidentifier NOT NULL,
    [GateVersion] bigint NOT NULL,
    [Kind] varchar(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [RecoveryId] uniqueidentifier NULL,
    [ActivationId] uniqueidentifier NOT NULL,
    [EvidenceDigest] binary(32) NULL,
    CONSTRAINT [PK_GateTransition] PRIMARY KEY CLUSTERED ([TransitionId]),
    CONSTRAINT [UQ_GateTransition_GateVersion] UNIQUE ([GateVersion]),
    CONSTRAINT [CK_GateTransition_GateVersion] CHECK ([GateVersion] >= 1),
    CONSTRAINT [CK_GateTransition_Kind] CHECK ([Kind] IN ('MigrationClose', 'Bootstrap', 'Close', 'Rekey', 'Repin', 'RaiseSealKeyFloor', 'RaiseCatalogCounter'))
);

CREATE TABLE [unit].[Publication]
(
    [Singleton] tinyint NOT NULL CONSTRAINT [DF_Publication_Singleton] DEFAULT (1),
    [ActivationId] uniqueidentifier NOT NULL,
    [Watermark] bigint NOT NULL,
    CONSTRAINT [PK_Publication] PRIMARY KEY CLUSTERED ([Singleton]),
    CONSTRAINT [CK_Publication_Singleton] CHECK ([Singleton] = 1),
    CONSTRAINT [CK_Publication_Watermark] CHECK ([Watermark] >= 0)
);

EXEC (N'
DECLARE @closed TABLE ([ActivationId] uniqueidentifier NOT NULL, [GateVersion] bigint NOT NULL);
UPDATE [unit].[Activation]
SET [GateState] = ''Closed'', [GateVersion] = [GateVersion] + 1
OUTPUT [inserted].[ActivationId], [inserted].[GateVersion] INTO @closed ([ActivationId], [GateVersion])
WHERE [GateState] <> ''Closed'';
INSERT INTO [unit].[GateTransition] ([TransitionId], [GateVersion], [Kind], [RecoveryId], [ActivationId], [EvidenceDigest])
SELECT NEWID(), [GateVersion], ''MigrationClose'', NULL, [ActivationId], NULL FROM @closed;
');

EXEC (N'
ALTER TABLE [unit].[Activation] WITH CHECK ADD CONSTRAINT [CK_Activation_Open] CHECK (
    [GateState] = ''Closed''
    OR ([RegistryVersion] IS NOT NULL AND [PolicyVersion] IS NOT NULL AND [TopologyGeneration] IS NOT NULL
        AND [SealKeyFloor] IS NOT NULL AND [IncarnationServer] IS NOT NULL AND [IncarnationCreated] IS NOT NULL
        AND [ApprovalId] IS NOT NULL AND [ApprovalDigest] IS NOT NULL AND [ActiveRecoveryId] IS NULL));
');
