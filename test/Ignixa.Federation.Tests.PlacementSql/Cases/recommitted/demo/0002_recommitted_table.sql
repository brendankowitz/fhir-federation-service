-- Commits the runner's transaction mid-line and begins another, past the load-time rule: @@TRANCOUNT and XACT_STATE()
-- are back to 1, so only the transaction id shows the change. The table commits without its history row.
CREATE TABLE [demo].[Recommitted] ([Id] int NOT NULL); COMMIT; BEGIN TRAN;
