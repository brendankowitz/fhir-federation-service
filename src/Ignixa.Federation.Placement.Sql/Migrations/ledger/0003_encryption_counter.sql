-- The replay-fact encryption counter (vNext A3.3b, key custody section 2): one row per replay key version, counting every
-- encryption before it happens. A process reserves a block with one autocommitted UPDATE ... OUTPUT that never takes
-- Reserved past 2^28 (268435456), outside every placement unit and lock; Reserved never decreases.
--   KeyVersion  the replay key version, as in [ledger].[Intent].[FactsKeyVersion].
--   Reserved    encryptions reserved under that version so far, including blocks lost to crashes or uncertain outcomes.
-- The runtime may only read the row and update Reserved. An operator provisions each version's row, at 0, before the
-- version becomes current; a missing row refuses sealing (503).
CREATE TABLE [ledger].[EncryptionCounter]
(
    [KeyVersion] int NOT NULL,
    [Reserved] bigint NOT NULL,
    CONSTRAINT [PK_EncryptionCounter] PRIMARY KEY CLUSTERED ([KeyVersion]),
    CONSTRAINT [CK_EncryptionCounter_KeyVersion] CHECK ([KeyVersion] >= 1),
    CONSTRAINT [CK_EncryptionCounter_Reserved] CHECK ([Reserved] BETWEEN 0 AND 268435456)
);
