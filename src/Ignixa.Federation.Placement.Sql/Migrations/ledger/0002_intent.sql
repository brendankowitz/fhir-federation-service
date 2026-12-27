-- The mutation ledger (vNext V4), A3.1: one Intent row per ledger key L and its frozen operation identities.
-- No raw Idempotency-Key, caller, resource id or body is stored. Keys and identities are binary; character columns
-- compare exactly (_BIN2).
--   LedgerKey        L = ProtectLedgerLookup(ledger frame), 32 bytes.
--   State            the dispatch ledger transition.
--   AdmissionId      the fresh admission ID; unique across the ledger.
--   Target*          the pinned target shard alias, routing generation and placement epoch.
--   FactsKeyVersion  the replay key version the facts were sealed under.
--   Facts            the replay facts, sealed (authenticated encryption bound to L, the target and the key version).
--   RowVersion       changes with every update, for compare-and-set transitions.
CREATE TABLE [ledger].[Intent]
(
    [LedgerKey] binary(32) NOT NULL,
    [State] varchar(16) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [AdmissionId] uniqueidentifier NOT NULL,
    [TargetShardAlias] varchar(32) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    [TargetGeneration] bigint NOT NULL,
    [TargetEpoch] bigint NOT NULL,
    [FactsKeyVersion] int NOT NULL,
    [Facts] varbinary(max) NOT NULL,
    [RowVersion] rowversion NOT NULL,
    CONSTRAINT [PK_Intent] PRIMARY KEY CLUSTERED ([LedgerKey]),
    CONSTRAINT [UQ_Intent_AdmissionId] UNIQUE ([AdmissionId]),
    CONSTRAINT [CK_Intent_State] CHECK ([State] IN ('Claimed', 'Dispatched', 'Unknown', 'Completed', 'Resolved')),
    CONSTRAINT [CK_Intent_Target] CHECK ([TargetGeneration] > 0 AND [TargetEpoch] > 0 AND LEN([TargetShardAlias]) >= 1),
    CONSTRAINT [CK_Intent_FactsKeyVersion] CHECK ([FactsKeyVersion] > 0),
    CONSTRAINT [CK_Intent_Facts] CHECK (DATALENGTH([Facts]) BETWEEN 1 AND 1048576)
);

-- The cross-key barrier: the operation identity set frozen at admission, one row per exact identity, as its keyed
-- operation identity key (the identity lock's Keyed value), never the identity's text. Indexed by identity for a single
-- seek for any owner of an identity.
CREATE TABLE [ledger].[OperationIdentity]
(
    [LedgerKey] binary(32) NOT NULL,
    [AdmissionId] uniqueidentifier NOT NULL,
    [IdentityKey] binary(32) NOT NULL,
    CONSTRAINT [PK_OperationIdentity] PRIMARY KEY CLUSTERED ([LedgerKey], [IdentityKey]),
    CONSTRAINT [FK_OperationIdentity_Intent] FOREIGN KEY ([LedgerKey]) REFERENCES [ledger].[Intent] ([LedgerKey])
);

CREATE INDEX [IX_OperationIdentity_IdentityKey] ON [ledger].[OperationIdentity] ([IdentityKey]) INCLUDE ([AdmissionId]);
