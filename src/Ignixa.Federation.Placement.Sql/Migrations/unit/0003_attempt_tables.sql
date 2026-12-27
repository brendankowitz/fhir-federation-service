-- The unit of work's commit bookkeeping (vNext A3.3a), shared by the ledger and the catalog: insert-only, except the
-- chain head's compare-and-set columns. No raw or reversible identifier is stored; keys are binary, and the blob names
-- of receipts are derived (EvidenceReceipt.ForRecord), never stored.
--   Attempt            one row per committed attempt; its existence means SQL committed. AttemptSeq is assigned after
--                      K is held and orders attempts per key only: gaps are normal and it is not a global order.
--                      CatalogCount/CatalogFirst are the catalog version range (0/NULL for ledger-only units).
--   Receipt            one row per evidence record of an attempt, in manifest order; one record per chain position.
--   ChainHead          the latest record of each chain: genesis is inserted at Sequence 1, later records advance it by
--                      a compare-and-set on (Sequence, ContentHash) setting Sequence + 1, ContentHash and AttemptId.
--   PendingMembership  one row per key of the attempt's frozen lock set; a key's latest attempt (highest AttemptSeq) is
--                      unsettled while it has no Seal row.
--   Seal               the settled marker: the attempt's verified seal.json content hash, beside the manifest hash it
--                      seals. Its composite foreign key on (AttemptId, ManifestContentHash) means a seal row can never
--                      exist for a manifest other than the attempt's; whether ContentHash is the right seal is checked by
--                      settlement against the evidence store, never by SQL and never by a unit opening.
-- Stream: 0 = Placement, 1 = Ledger. KeyClass: 1 = Ledger, 2 = Placement, 3 = Identity, 4 = EvidenceHead.
CREATE TABLE [unit].[Attempt]
(
    [AttemptId] uniqueidentifier NOT NULL,
    [AttemptSeq] bigint IDENTITY(1, 1) NOT NULL,
    [ActivationId] uniqueidentifier NOT NULL,
    [UnitBinding] binary(32) NOT NULL,
    [ManifestContentHash] binary(32) NOT NULL,
    [CatalogCount] int NOT NULL,
    [CatalogFirst] bigint NULL,
    CONSTRAINT [PK_Attempt] PRIMARY KEY CLUSTERED ([AttemptId]),
    CONSTRAINT [UQ_Attempt_AttemptSeq] UNIQUE ([AttemptSeq]),
    CONSTRAINT [UQ_Attempt_AttemptId_AttemptSeq] UNIQUE ([AttemptId], [AttemptSeq]),
    CONSTRAINT [UQ_Attempt_AttemptId_Manifest] UNIQUE ([AttemptId], [ManifestContentHash]),
    -- Both sides test CatalogFirst's nullness explicitly: a CHECK passes when it is UNKNOWN, and NULL >= 1 is UNKNOWN.
    CONSTRAINT [CK_Attempt_Catalog] CHECK (([CatalogCount] = 0 AND [CatalogFirst] IS NULL) OR ([CatalogCount] > 0 AND [CatalogFirst] IS NOT NULL AND [CatalogFirst] >= 1))
);

CREATE TABLE [unit].[Receipt]
(
    [AttemptId] uniqueidentifier NOT NULL,
    [Ordinal] int NOT NULL,
    [Stream] tinyint NOT NULL,
    [RecordKey] binary(32) NOT NULL,
    [Sequence] bigint NOT NULL,
    [ContentHash] binary(32) NOT NULL,
    CONSTRAINT [PK_Receipt] PRIMARY KEY CLUSTERED ([AttemptId], [Ordinal]),
    CONSTRAINT [UQ_Receipt_Position] UNIQUE ([Stream], [RecordKey], [Sequence]),
    CONSTRAINT [FK_Receipt_Attempt] FOREIGN KEY ([AttemptId]) REFERENCES [unit].[Attempt] ([AttemptId]),
    CONSTRAINT [CK_Receipt_Ordinal] CHECK ([Ordinal] >= 0),
    CONSTRAINT [CK_Receipt_Stream] CHECK ([Stream] IN (0, 1)),
    CONSTRAINT [CK_Receipt_Sequence] CHECK ([Sequence] >= 1)
);

CREATE TABLE [unit].[ChainHead]
(
    [Stream] tinyint NOT NULL,
    [RecordKey] binary(32) NOT NULL,
    [Sequence] bigint NOT NULL,
    [ContentHash] binary(32) NOT NULL,
    [AttemptId] uniqueidentifier NOT NULL,
    CONSTRAINT [PK_ChainHead] PRIMARY KEY CLUSTERED ([Stream], [RecordKey]),
    CONSTRAINT [FK_ChainHead_Attempt] FOREIGN KEY ([AttemptId]) REFERENCES [unit].[Attempt] ([AttemptId]),
    CONSTRAINT [CK_ChainHead_Stream] CHECK ([Stream] IN (0, 1)),
    CONSTRAINT [CK_ChainHead_Sequence] CHECK ([Sequence] >= 1)
);

CREATE TABLE [unit].[PendingMembership]
(
    [KeyClass] tinyint NOT NULL,
    [Keyed] binary(32) NOT NULL,
    [AttemptSeq] bigint NOT NULL,
    [AttemptId] uniqueidentifier NOT NULL,
    CONSTRAINT [PK_PendingMembership] PRIMARY KEY CLUSTERED ([KeyClass], [Keyed], [AttemptSeq]),
    CONSTRAINT [FK_PendingMembership_Attempt] FOREIGN KEY ([AttemptId], [AttemptSeq]) REFERENCES [unit].[Attempt] ([AttemptId], [AttemptSeq]),
    CONSTRAINT [CK_PendingMembership_KeyClass] CHECK ([KeyClass] BETWEEN 1 AND 4)
);

CREATE INDEX [IX_PendingMembership_AttemptId] ON [unit].[PendingMembership] ([AttemptId]);

CREATE TABLE [unit].[Seal]
(
    [AttemptId] uniqueidentifier NOT NULL,
    [ManifestContentHash] binary(32) NOT NULL,
    [ContentHash] binary(32) NOT NULL,
    CONSTRAINT [PK_Seal] PRIMARY KEY CLUSTERED ([AttemptId]),
    CONSTRAINT [FK_Seal_Attempt_Manifest] FOREIGN KEY ([AttemptId], [ManifestContentHash]) REFERENCES [unit].[Attempt] ([AttemptId], [ManifestContentHash])
);
