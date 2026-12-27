-- Creates a procedure that commits and calls it: the build gate does not follow calls. SQL Server raises error 266 for
-- the changed transaction count but runs on, so the table is created in autocommit.
EXEC(N'CREATE PROCEDURE [demo].[CommitIt] AS COMMIT;');
EXEC [demo].[CommitIt];
CREATE TABLE [demo].[ProcCommitted] ([Id] int NOT NULL);
