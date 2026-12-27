-- Commits the runner's transaction mid-line and begins two more: @@TRANCOUNT is 2, as for a nested BEGIN, but the
-- transaction id shows the runner's ended, so the table is committed without its history row, not rolled back.
CREATE TABLE [demo].[RecommittedTwice] ([Id] int NOT NULL); COMMIT; BEGIN TRAN; BEGIN TRAN;
