-- Commits the runner's transaction mid-line, begins another and changes database: the database differs, but the
-- transaction id shows the runner's ended, so the table is committed without its history row, not rolled back.
CREATE TABLE [demo].[RecommittedSwitched] ([Id] int NOT NULL); COMMIT; BEGIN TRAN; USE [master];
