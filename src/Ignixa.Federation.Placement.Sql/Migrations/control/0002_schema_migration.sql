-- The migration history: one row per applied script, inserted in that script's transaction.
-- Sequence orders the rows as they were inserted; AppliedAtUtc is information only, because server clocks can move back.
-- Character columns compare exactly (_BIN2); the checksum is binary.
CREATE TABLE [control].[SchemaMigration]
(
    [Set] varchar(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [Version] int NOT NULL,
    [Name] varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [Sha256] binary(32) NOT NULL,
    [Sequence] bigint IDENTITY(1, 1) NOT NULL,
    [AppliedAtUtc] datetime2(7) NOT NULL,
    CONSTRAINT [PK_SchemaMigration] PRIMARY KEY CLUSTERED ([Set], [Version]),
    CONSTRAINT [CK_SchemaMigration_Version] CHECK ([Version] >= 1)
);
