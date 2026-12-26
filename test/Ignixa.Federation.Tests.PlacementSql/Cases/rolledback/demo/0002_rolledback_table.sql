-- Rolls back the runner's transaction mid-line, past the load-time rule: the table created after it autocommits.
CREATE TABLE [demo].[Discarded] ([Id] int NOT NULL); ROLLBACK; CREATE TABLE [demo].[Orphan] ([Id] int NOT NULL);
