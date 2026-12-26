-- Releases the migration applock, then creates a table: the runner must not record it without the lock.
EXEC sp_releaseapplock @Resource = N'Ignixa.Federation/migrate', @LockOwner = N'Session', @DbPrincipal = N'db_owner';
CREATE TABLE [demo].[Released] ([Id] int NOT NULL);
