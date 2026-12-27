-- Opens a nested transaction mid-line, past the load-time rule; the post-script check must refuse it.
CREATE TABLE [demo].[Nested] ([Id] int NOT NULL); BEGIN TRANSACTION;
