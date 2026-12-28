-- The catalog advance procedure (vNext A3.3c-1): the only way the runtime advances [placement].[CatalogCounter] or changes
-- an attempt's catalog range. A unit calls it once, inside its transaction, in its final batch after the manifest is read
-- back: it takes C (the counter row's update lock, held until COMMIT), advances the counter by the unit's catalog count n
-- and sets the attempt's one-shot range (CatalogCount = n, CatalogFirst = the counter's old value + 1), returning that
-- first version in the OUTPUT parameter @catalogFirst, set only after both read-backs pass, and never as a result set: a
-- trigger on either table can return a result set, which a caller reading the first result would take for the
-- allocation. A caller uses ExecuteNonQuery, reads @catalogFirst, treats NULL as a failure, and ignores any result set.
-- Each step must change exactly one row, decided by OUTPUT into a table variable, never
-- by a row count, so neither NOCOUNT nor ROWCOUNT can mislead it. OUTPUT is not proof of a write (an INSTEAD OF trigger
-- that swallows the update still lets it report the row), and a trigger on the attempt could move the counter after the
-- counter's own step, so both postconditions are read back after both writes, with locking reads in the same batch: the
-- counter must hold its old value + n, and the attempt exactly this range. Anything else THROWs a fixed message, and
-- XACT_ABORT rolls the whole transaction back, the counter included, so a refused or rolled-back unit consumes no catalog
-- version. It refuses a call outside a transaction, n < 1, a missing counter row, an attempt that is missing, already has
-- a range or is sealed, and either read-back that differs.
-- Limit: "one-shot" means a range of 0 and NULL on an attempt with no Seal row. A committed but not yet sealed ledger-only
-- attempt has exactly that state, and cannot be told apart from a fresh one without more state, so a wrong attempt id
-- could still give one a range before its settlement reads it (that settlement then finds a range that does not cover
-- its manifest and leaves it Uncertain). The procedure is serialized against settlement: settlement holds an update
-- lock on the attempt row from its read of the range through its seal insert, so an advance waits for it, and the seal
-- check after the update, which runs only once the row is granted, then refuses the sealed attempt (51004). The check in
-- the update's WHERE clause alone is not enough: it does not depend on the row, so it may be evaluated before the
-- update waits.
-- The runtime is granted EXECUTE only, never UPDATE on the counter or on the attempt's range: the procedure reaches both
-- by ownership chaining, which holds only while [placement] and [unit] keep one owner (dbo, as their first scripts create
-- them). Never change either schema's owner. The runtime's INSERT on [unit].[Attempt] can still insert an attempt with a
-- nonempty range without advancing the counter; an insert procedure that fixes 0 and NULL (A3.3c-2) must replace that
-- grant before the catalog commit refusal lifts.
EXEC (N'
CREATE PROCEDURE [placement].[AdvanceCatalogCounter]
    @attemptId uniqueidentifier,
    @catalogCount int,
    @catalogFirst bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ROWCOUNT 0;

    IF @@TRANCOUNT = 0
        THROW 51001, N''The catalog counter advances only inside a transaction.'', 1;

    IF @catalogCount IS NULL OR @catalogCount < 1
        THROW 51002, N''A catalog range needs a count of at least 1.'', 1;

    DECLARE @counter TABLE ([Before] bigint NOT NULL);
    UPDATE [placement].[CatalogCounter]
    SET [Value] = [Value] + @catalogCount
    OUTPUT [deleted].[Value] INTO @counter ([Before])
    WHERE [Singleton] = 1;

    IF (SELECT COUNT(*) FROM @counter) <> 1
        THROW 51003, N''The catalog counter row is missing.'', 1;

    DECLARE @first bigint = (SELECT [Before] + 1 FROM @counter);

    DECLARE @range TABLE ([AttemptId] uniqueidentifier NOT NULL);
    UPDATE [unit].[Attempt]
    SET [CatalogCount] = @catalogCount, [CatalogFirst] = @first
    OUTPUT [inserted].[AttemptId] INTO @range ([AttemptId])
    WHERE [AttemptId] = @attemptId AND [CatalogCount] = 0 AND [CatalogFirst] IS NULL
      AND NOT EXISTS (SELECT 1 FROM [unit].[Seal] WITH (READCOMMITTEDLOCK) WHERE [AttemptId] = @attemptId);

    IF (SELECT COUNT(*) FROM @range) <> 1
        THROW 51004, N''The attempt is missing, sealed, or its catalog range is already set.'', 1;

    IF EXISTS (SELECT 1 FROM [unit].[Seal] WITH (READCOMMITTEDLOCK) WHERE [AttemptId] = @attemptId)
        THROW 51004, N''The attempt is missing, sealed, or its catalog range is already set.'', 1;

    IF NOT EXISTS (
        SELECT 1 FROM [placement].[CatalogCounter] WITH (READCOMMITTEDLOCK)
        WHERE [Singleton] = 1 AND [Value] = @first - 1 + @catalogCount)
        THROW 51005, N''The catalog counter did not advance.'', 1;

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Attempt] WITH (READCOMMITTEDLOCK)
        WHERE [AttemptId] = @attemptId AND [CatalogCount] = @catalogCount AND [CatalogFirst] = @first)
        THROW 51006, N''The catalog range of the attempt was not set.'', 1;

    SET @catalogFirst = @first;
END;
');
