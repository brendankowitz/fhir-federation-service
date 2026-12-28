-- The attempt insert procedure (vNext A3.3c-2a): the runtime's only way to insert a [unit].[Attempt] row. A unit calls it
-- once per commit, inside its transaction, as the first statement after its manifest reads back, with its catalog count
-- n derived from that manifest. It inserts the attempt with an empty range (CatalogCount 0, CatalogFirst NULL) and, for
-- n >= 1, allocates the range in the same call through [placement].[AdvanceCatalogCounter] (0003), which takes C (the
-- counter row's update lock, held until COMMIT or rollback). A committed attempt's range is therefore never set later:
-- the runtime holds EXECUTE on this procedure only, with no INSERT on [unit].[Attempt] and no EXECUTE on the advance,
-- and this procedure reaches both by ownership chaining ([placement] and [unit] keep one owner, dbo).
-- It returns the attempt's sequence and its first version in OUTPUT parameters, never as a result set (a trigger on
-- either table can return one), both NULL until every check has passed: @attemptSeq is never NULL on success, and
-- @catalogFirst is NULL exactly when n is 0. A caller uses ExecuteNonQuery, ignores any result set, and treats a NULL
-- @attemptSeq as a failure. The insert is decided by its OUTPUT row, never a row count, and then read back with a locking
-- read in the same batch: the row must be exactly the one asked for, with exactly the allocated range. Anything else
-- THROWs a fixed message, and XACT_ABORT rolls the whole transaction back. It refuses a call outside a transaction
-- (51011), a NULL or negative count (51012), an insert its OUTPUT does not confirm (51013), an allocation with no first
-- version (51014), a row that does not read back (51015), a duplicate attempt id (the primary key, 2627; an id another
-- open transaction inserted waits for it), and every refusal of the advance (51001-51006).
-- Supported boundary: the verified schema has no DML trigger on any table in [unit] or [placement]. On that schema a
-- refused or rolled-back unit consumes no catalog version, and an allocated range follows the counter exactly. ALTER or
-- CONTROL on a table (held by its owner, db_owner, db_ddladmin, or any principal granted either on the table or its
-- schema) is enough to create a DML trigger on it, and neither implies ALTER on these procedures, so the rule is enforced
-- outside them: VerifyAsync reports any trigger as schema drift, a write activation is to refuse an enabled DML trigger
-- (#167), and the runtime must hold no ALTER or CONTROL on any [unit] or [placement] table (its grants give none; #167 is
-- to check that too).
-- The read-backs are defense in depth against some triggers (one that swallows the insert or sets a range on it is
-- refused, 51013, 51015 or the advance's 51004), not a guarantee against all. A trigger that changes the counter during a
-- ledger-only insert, or during the insert before the advance takes its baseline, is undetectable here: catching it would
-- need every ledger-only insert to take C, which is rejected (a ledger-only insert never touches the counter). Should one
-- run, the counter moves past versions no sealed range covers: the contiguous published watermark cannot pass that gap,
-- and recovery stays closed on it (docs/vnext/write-placement.md, "Watermarks and lossy restore").
-- One attempt per unit is the unit's rule, not this procedure's: two calls in one transaction with different ids insert
-- two attempts, each with its own range.
EXEC (N'
CREATE PROCEDURE [placement].[InsertAttempt]
    @attemptId uniqueidentifier,
    @activationId uniqueidentifier,
    @unitBinding binary(32),
    @manifestContentHash binary(32),
    @catalogCount int,
    @attemptSeq bigint OUTPUT,
    @catalogFirst bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET ROWCOUNT 0;
    SET @attemptSeq = NULL;
    SET @catalogFirst = NULL;

    IF @@TRANCOUNT = 0
        THROW 51011, N''An attempt is inserted only inside a transaction.'', 1;

    IF @catalogCount IS NULL OR @catalogCount < 0
        THROW 51012, N''A catalog count is at least 0.'', 1;

    DECLARE @inserted TABLE ([AttemptSeq] bigint NULL);
    INSERT INTO [unit].[Attempt] ([AttemptId], [ActivationId], [UnitBinding], [ManifestContentHash], [CatalogCount], [CatalogFirst])
    OUTPUT [inserted].[AttemptSeq] INTO @inserted ([AttemptSeq])
    VALUES (@attemptId, @activationId, @unitBinding, @manifestContentHash, 0, NULL);

    IF (SELECT COUNT(*) FROM @inserted WHERE [AttemptSeq] IS NOT NULL) <> 1
        THROW 51013, N''The attempt was not inserted.'', 1;

    DECLARE @seq bigint = (SELECT [AttemptSeq] FROM @inserted WHERE [AttemptSeq] IS NOT NULL);
    DECLARE @first bigint = NULL;
    IF @catalogCount > 0
    BEGIN
        EXEC [placement].[AdvanceCatalogCounter] @attemptId = @attemptId, @catalogCount = @catalogCount, @catalogFirst = @first OUTPUT;
        IF @first IS NULL
            THROW 51014, N''The catalog range was not allocated.'', 1;
    END;

    IF NOT EXISTS (
        SELECT 1 FROM [unit].[Attempt] WITH (READCOMMITTEDLOCK)
        WHERE [AttemptId] = @attemptId AND [AttemptSeq] = @seq AND [ActivationId] = @activationId
          AND [UnitBinding] = @unitBinding AND [ManifestContentHash] = @manifestContentHash
          AND [CatalogCount] = @catalogCount
          AND (([CatalogFirst] IS NULL AND @first IS NULL) OR [CatalogFirst] = @first))
        THROW 51015, N''The attempt row does not read back.'', 1;

    SET @attemptSeq = @seq;
    SET @catalogFirst = @first;
END;
');
