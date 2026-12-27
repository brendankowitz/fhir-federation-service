namespace Ignixa.Federation.Core.Evidence;

/// <summary>The format version of every durable evidence document.</summary>
/// <remarks>
/// <para>
/// The member record (<see cref="EvidenceRecord"/>, addressed by <see cref="EvidenceReceipt"/>), the manifest
/// (<see cref="EvidenceManifest"/>, addressed by <see cref="ManifestReceipt"/>), the seal (<see cref="CommitSeal"/>),
/// the dispatch outcome record (<c>DispatchEvidence</c>) and the permit consumption record each carry a top-level
/// <c>formatVersion</c> inside the canonical bytes their content hash covers, so the version cannot be changed without
/// changing the hash.
/// </para>
/// <para>
/// Writers emit <see cref="Version"/>. Readers dispatch on the persisted value before decoding anything else and pass
/// it to <see cref="EnsureReadable"/>. A later format is added beside this one as a new version; this build never
/// reinterprets a document under a version it does not know. Once version 1 is frozen, version 1 documents stay
/// readable after a later version ships, and any change to their shape ships as version 2. Keyed identifiers and digest
/// domains are versioned separately, through
/// <see cref="Placement.PlacementLockKey.FormatVersion"/> and their <c>/v1</c> purpose domains.
/// </para>
/// <para>
/// A ledger <see cref="EvidenceTransitions.ClaimFacts"/> record, and no other, carries one more top-level member,
/// <c>"protectedPayload": {"keyVersion": n, "ciphertext": "base64"}</c>, written by
/// <see cref="ProtectedPayload.WriteTo"/>: the two members in that order, the key version as a positive integer and the
/// ciphertext as padded standard base64 with no escapes. It is never written as null. The record's content hash is the
/// SHA-256 of its canonical bytes, as for every record, so it covers both the ciphertext and the key version; there is
/// no separate payload hash in the record. The <see cref="EvidenceTransitions.Claimed"/> record's
/// <c>claimFactsHash</c> is the SHA-256 of the ciphertext bytes alone (<see cref="ProtectedPayload.ComputeCiphertextHash"/>).
/// </para>
/// <para>
/// Version 1 is NOT FROZEN. The owner's pending decision on erasure of protected claim facts (crypto-shredding the
/// key version or deleting the blob) may change this envelope's shape before version 1 is frozen. Until then no
/// production evidence is written (dispatch is disabled and no shard is write-activated), so a change to version 1's
/// shape breaks no stored document. After the freeze, any shape change ships as version 2.
/// </para>
/// </remarks>
public static class EvidenceFormat
{
    /// <summary>The evidence document format version this build writes.</summary>
    public const int Version = 1;

    /// <summary>Checks that a persisted evidence document is in a format this build reads.</summary>
    /// <param name="formatVersion">The persisted <c>formatVersion</c>.</param>
    /// <exception cref="ArgumentException">The version is not one this build reads.</exception>
    public static void EnsureReadable(int formatVersion)
    {
        if (formatVersion != Version)
        {
            throw new ArgumentException("Unknown evidence format version.", nameof(formatVersion));
        }
    }
}
