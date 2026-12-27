-- Creates a procedure that commits and calls it. The build gate would refuse the call (fixtures are not gated), so this
-- stands in for a committing procedure from outside the migrations. SQL Server raises error 266 for the changed
-- transaction count but runs on, so the table is created in autocommit.
EXEC(N'CREATE PROCEDURE [demo].[CommitIt] AS COMMIT;');
EXEC [demo].[CommitIt];
CREATE TABLE [demo].[ProcCommitted] ([Id] int NOT NULL);
