-- The re-key lineage in the gate history (vNext A3.4a-3, Copilot on #198, the parent's ruling): a nullable
-- [PredecessorActivationId] on [unit].[GateTransition], set exactly on a Rekey transition to the activation it replaced.
-- Why the history must carry it: the row keeps only its latest predecessor, and an upgraded pre-gate row's first
-- activation has no transition at all (unit/0004 closes an Open row with a MigrationClose but leaves a Closed one without
-- history). After re-keys A -> B -> C only B and C appear as a transition's ActivationId, and the row's predecessor is
-- B, so a re-key C -> A could not see that A was used. With every Rekey recording its predecessor, every activation the
-- database has ever held appears in the history, as some transition's ActivationId or PredecessorActivationId, or is
-- still the row's own; unit/0008's re-key refuses an @activationId found in any of them.
-- CK_GateTransition_Predecessor: PredecessorActivationId IS NOT NULL exactly when Kind = 'Rekey'. It uses only IS NULL
-- and IS NOT NULL besides the Kind comparison (Kind is NOT NULL, so <> is never UNKNOWN), because a CHECK passes when it
-- is UNKNOWN; it names Rekey alone, so A3.4c widens Kind without touching it, as CK_GateTransition_Recovery does.
-- SQL Server pads varchar operands for =, so a padded 'Rekey ' would satisfy it; CK_GateTransition_KindCanonical
-- (unit/0004) already refuses a padded kind.
-- Existing rows: no Rekey transition can exist yet (the re-key procedure is unit/0008, after this script), so every
-- existing row has a NULL predecessor and a kind other than Rekey, and the CHECK is added WITH CHECK, validating them
-- in this script's transaction. The constraint runs through EXEC because this batch compiles before the column exists.
-- The ALTER takes a schema-modification lock on [unit].[GateTransition] until COMMIT; the upgrade drains writers first.
ALTER TABLE [unit].[GateTransition] ADD
    [PredecessorActivationId] uniqueidentifier NULL;

EXEC (N'
ALTER TABLE [unit].[GateTransition] WITH CHECK ADD
    CONSTRAINT [CK_GateTransition_Predecessor] CHECK (
        ([Kind] = ''Rekey'' AND [PredecessorActivationId] IS NOT NULL) OR ([Kind] <> ''Rekey'' AND [PredecessorActivationId] IS NULL));
');
