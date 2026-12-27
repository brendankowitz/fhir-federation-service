-- Creates a table and a row, then fails: neither may survive.
CREATE TABLE [demo].[Partial] ([Id] int NOT NULL);
INSERT INTO [demo].[Partial] ([Id]) VALUES (1);
SELECT 1 / 0;
