-- The activation row: at most one per database (Singleton = 1). The placement unit of work owns every runtime read and
-- write of it (A3.2); A3.1 creates it only.
--   ActivationId        the activation this database serves; every committed record carries it.
--   DatabaseName        the database the activation was made in, checked against DB_NAME() under the activation fence.
--   GateState           whether units may open: Closed until activation completes, then Open.
--   PublishedWatermark  the highest catalog version published to readers; never decreases.
--   KeyId               the lineage ID of the one stable federation identity key; startup refuses a different KeyId.
-- Character columns compare exactly (_BIN2).
CREATE TABLE [unit].[Activation]
(
    [Singleton] tinyint NOT NULL CONSTRAINT [DF_Activation_Singleton] DEFAULT (1),
    [ActivationId] uniqueidentifier NOT NULL,
    [DatabaseName] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [GateState] varchar(16) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [PublishedWatermark] bigint NOT NULL,
    [KeyId] varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    CONSTRAINT [PK_Activation] PRIMARY KEY CLUSTERED ([Singleton]),
    CONSTRAINT [CK_Activation_Singleton] CHECK ([Singleton] = 1),
    CONSTRAINT [CK_Activation_GateState] CHECK ([GateState] IN ('Closed', 'Open')),
    CONSTRAINT [CK_Activation_PublishedWatermark] CHECK ([PublishedWatermark] >= 0),
    CONSTRAINT [CK_Activation_KeyId] CHECK (LEN([KeyId]) BETWEEN 1 AND 64 AND [KeyId] NOT LIKE '%[^A-Za-z0-9._-]%')
);
