-- The catalog advance procedure (vNext A3.3c-1): the only way the runtime advances [placement].[CatalogCounter]. A unit
-- calls it once, inside its transaction, in its final batch after the manifest is read back: it takes C (the counter row's
-- update lock, held until COMMIT), advances the counter by the unit's catalog count n and sets the attempt's one-shot
-- range (CatalogCount = n, CatalogFirst = the counter's old value + 1), returning that first version as its only result.
-- Each step must change exactly one row, decided by OUTPUT into a table variable, never by a row count, so neither NOCOUNT
-- nor ROWCOUNT can mislead it. OUTPUT is not proof of a write (an INSTEAD OF trigger that swallows the update still lets
-- it report the row), so each step is then read back with a locking read in the same batch: the counter must hold its old
-- value + n, and the attempt exactly this range. Anything else THROWs a fixed message, and XACT_ABORT rolls the whole
-- transaction back, the counter included, so a refused or rolled-back unit consumes no catalog version. It refuses a call
-- outside a transaction, n < 1, a missing counter row, an attempt that is missing or whose range is already set, and
-- either read-back that differs.
-- The runtime is granted EXECUTE only, never UPDATE on the counter or on the attempt's range: the procedure reaches both
-- by ownership chaining, which holds only while [placement] and [unit] keep one owner (dbo, as their first scripts create
-- them). Never change either schema's owner.
EXEC (N'
CREATE PROCEDURE [placement].[AdvanceCatalogCounter]
    @attemptId uniqueidentifier,
    @catalogCount int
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
    IF NOT EXISTS (
        SELECT 1 FROM [placement].[CatalogCounter] WITH (READCOMMITTEDLOCK, ROWLOCK)
        WHERE [Singleton] = 1 AND [Value] = @first - 1 + @catalogCount)
        THROW 51005, N''The catalog counter did not advance.'', 1;

    DECLARE @range TABLE ([AttemptId] uniqueidentifier NOT NULL);
    UPDATE [unit].[Attempt]
    SET [CatalogCount] = @catalogCount, [CatalogFirst] = @first
    OUTPUT [inserted].[AttemptId] INTO @range ([AttemptId])
    WHERE [AttemptId] = @attemptId AND [CatalogCount] = 0 AND [CatalogFirst] IS NULL;

    IF (SELECT COUNT(*) FROM @range) <> 1
        THROW 51004, N''The attempt is missing or its catalog range is already set.'', 1;

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Attempt] WITH (READCOMMITTEDLOCK, ROWLOCK)
        WHERE [AttemptId] = @attemptId AND [CatalogCount] = @catalogCount AND [CatalogFirst] = @first)
        THROW 51006, N''The catalog range of the attempt was not set.'', 1;

    SELECT @first AS [CatalogFirst];
END;
');
