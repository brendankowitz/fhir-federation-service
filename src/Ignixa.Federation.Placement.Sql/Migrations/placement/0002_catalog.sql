-- The placement catalog (vNext A3.3b): assignments, identity rows and create pairs, insert-only except an identity row's
-- state. Keyed ids are the protector's HMACs of the canonical frames (the lock Keyed values), 32 bytes; the catalog
-- re-derives every keyed id from the stored key or name before it trusts a row. Character columns compare exactly
-- (_BIN2).
--   Assignment      one row per placement key: the shard it is assigned to, under a placement epoch and version.
--   Identity        one row per exact (shard alias, type, id): the key it was placed by (as that key's keyed id, so its
--                   key is read from its assignment), the epoch it was placed under, its state (0 Reserved,
--                   1 Committed, 2 Retired, 3 Quarantined) and the admission that reserved it. A row in the reserved
--                   root (ids starting ixfed-, in any case) must be a canonical Reserved sentinel.
--   CreatePair      one row per reserved create: its target, its sentinel and the owner supplied when both were
--                   reserved. A provisional index: a later reserve reads it to tell a complete pair from a half pair;
--                   it never identifies a sentinel's target, and ExpectedOwner is derived and checked at freeze (the
--                   admission binding's frozen sentinel map does both). After a restore, pairs are rebuilt from that
--                   frozen map, never by grouping identity rows with equal owners.
--   CatalogCounter  the committed catalog version base (Singleton = 1). runtime: SELECT only; it advances the counter
--                   through EXECUTE on the catalog advance procedure, added in A3.3c.
CREATE TABLE [placement].[Assignment]
(
    [PlacementKeyId] binary(32) NOT NULL,
    [PlacementKey] varbinary(256) NOT NULL,
    [ShardAlias] varchar(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [PlacementEpoch] bigint NOT NULL,
    [Version] bigint NOT NULL,
    CONSTRAINT [PK_Assignment] PRIMARY KEY CLUSTERED ([PlacementKeyId]),
    CONSTRAINT [CK_Assignment_PlacementKey] CHECK (DATALENGTH([PlacementKey]) BETWEEN 1 AND 256),
    CONSTRAINT [CK_Assignment_ShardAlias] CHECK (LEN([ShardAlias]) >= 1),
    CONSTRAINT [CK_Assignment_PlacementEpoch] CHECK ([PlacementEpoch] >= 1),
    CONSTRAINT [CK_Assignment_Version] CHECK ([Version] >= 1)
);

CREATE TABLE [placement].[Identity]
(
    [IdentityKeyId] binary(32) NOT NULL,
    [ShardAlias] varchar(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [ResourceType] varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [ResourceId] varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [PlacementKeyId] binary(32) NOT NULL,
    [PlacementEpoch] bigint NOT NULL,
    [State] tinyint NOT NULL,
    [ReservationOwner] binary(32) NOT NULL,
    CONSTRAINT [PK_Identity] PRIMARY KEY CLUSTERED ([IdentityKeyId]),
    -- One row per name, whatever key id it was stored under: a row stored under another protector key is refused,
    -- never duplicated, and the owner-resolved lookup of a routed create is a single seek.
    CONSTRAINT [UQ_Identity_Name] UNIQUE ([ShardAlias], [ResourceType], [ResourceId]),
    CONSTRAINT [FK_Identity_Assignment] FOREIGN KEY ([PlacementKeyId]) REFERENCES [placement].[Assignment] ([PlacementKeyId]),
    CONSTRAINT [CK_Identity_Name] CHECK (LEN([ShardAlias]) >= 1 AND LEN([ResourceType]) >= 1 AND LEN([ResourceId]) >= 1),
    CONSTRAINT [CK_Identity_PlacementEpoch] CHECK ([PlacementEpoch] >= 1),
    CONSTRAINT [CK_Identity_State] CHECK ([State] BETWEEN 0 AND 3),
    -- The reserved root, matched case-insensitively, holds only canonical sentinels (ixfed-s- and 32 lowercase hex
    -- characters, compared exactly) in the Reserved state.
    CONSTRAINT [CK_Identity_Root] CHECK (
        LOWER([ResourceId]) NOT LIKE 'ixfed-%'
        OR ([ResourceId] LIKE 'ixfed-s-%' AND DATALENGTH([ResourceId]) = 40 AND SUBSTRING([ResourceId], 9, 32) NOT LIKE '%[^0-9a-f]%' AND [State] = 0))
);

CREATE TABLE [placement].[CreatePair]
(
    [TargetKeyId] binary(32) NOT NULL,
    [SentinelKeyId] binary(32) NOT NULL,
    [ExpectedOwner] binary(32) NOT NULL,
    CONSTRAINT [PK_CreatePair] PRIMARY KEY CLUSTERED ([TargetKeyId]),
    CONSTRAINT [UQ_CreatePair_Sentinel] UNIQUE ([SentinelKeyId]),
    CONSTRAINT [FK_CreatePair_Target] FOREIGN KEY ([TargetKeyId]) REFERENCES [placement].[Identity] ([IdentityKeyId]),
    CONSTRAINT [FK_CreatePair_Sentinel] FOREIGN KEY ([SentinelKeyId]) REFERENCES [placement].[Identity] ([IdentityKeyId]),
    CONSTRAINT [CK_CreatePair_Distinct] CHECK ([TargetKeyId] <> [SentinelKeyId])
);

CREATE TABLE [placement].[CatalogCounter]
(
    [Singleton] tinyint NOT NULL,
    [Value] bigint NOT NULL,
    CONSTRAINT [PK_CatalogCounter] PRIMARY KEY CLUSTERED ([Singleton]),
    CONSTRAINT [CK_CatalogCounter_Singleton] CHECK ([Singleton] = 1),
    CONSTRAINT [CK_CatalogCounter_Value] CHECK ([Value] >= 0)
);

INSERT INTO [placement].[CatalogCounter] ([Singleton], [Value]) VALUES (1, 0);
