-- Commits the runner's transaction mid-line, past the load-time rule: the table commits without its history row.
CREATE TABLE [demo].[Committed] ([Id] int NOT NULL); COMMIT;
