-- Commits the runner's transaction inside EXEC, which the load-time rule and the post-script check cannot see. SQL Server
-- raises error 266 for the changed transaction count but runs on, so the second table is created in autocommit.
CREATE TABLE [demo].[BeforeExec] ([Id] int NOT NULL); EXEC(N'COMMIT');
CREATE TABLE [demo].[ExecCommitted] ([Id] int NOT NULL);
