CREATE TABLE [demo].[ExactText] ([Id] varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL CONSTRAINT [UQ_ExactText] UNIQUE);
CREATE TABLE [demo].[ExactUnicode] ([Id] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [UQ_ExactUnicode] UNIQUE);
CREATE TABLE [demo].[ExactBytes] ([Id] varbinary(64) NOT NULL CONSTRAINT [UQ_ExactBytes] UNIQUE);
