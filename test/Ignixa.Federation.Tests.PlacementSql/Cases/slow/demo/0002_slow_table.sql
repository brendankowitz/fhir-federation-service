-- Holds the migration long enough for a second migrator to arrive.
WAITFOR DELAY '00:00:02';
CREATE TABLE [demo].[Slow] ([Id] int NOT NULL);
