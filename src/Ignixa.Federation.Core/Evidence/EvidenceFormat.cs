namespace Ignixa.Federation.Core.Evidence;

/// <summary>The format version of every durable evidence document, and the version 1 text rules.</summary>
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
/// The text rules of the record, manifest and seal: each is canonical JSON in UTF-8 with no byte order mark, every
/// byte printable ASCII (0x20 to 0x7E), and no insignificant whitespace, escapes or nulls. Members
/// appear in the one fixed order each document defines, and an optional member is omitted, never written as null.
/// Integers are plain decimal digits, GUIDs use the lowercase <c>D</c> form and times are UTC with seven fractional
/// digits (<c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>). Every string is printable ASCII without <c>"</c> or <c>\</c>, so it
/// is written byte for byte. A decoder refuses any byte outside printable ASCII before reading, and accepts the stored
/// bytes only when they equal the canonical re-encoding of the document it read.
/// </para>
/// <para>
/// A ledger <see cref="EvidenceTransitions.ClaimFacts"/> record, and no other, carries one more top-level member,
/// <c>"protectedPayload"</c>, written by <see cref="ProtectedPayload.WriteTo"/>: an array of segments, each
/// <c>{"scope": s, "keyId": k, "keyVersion": n, "ciphertext": "base64"}</c> with the members in that order, the key
/// version as a positive integer and the ciphertext as padded standard base64 with no escapes. This build writes and
/// reads exactly one segment, scope and key ID <c>service</c>; a well-formed payload with any other segment profile is
/// refused as unsupported, never ignored (addendum 11, T1). It is never written as null. The record's content hash is
/// the SHA-256 of its canonical bytes, as for every record, so it covers the whole payload; there is no separate payload
/// hash in the record. The <see cref="EvidenceTransitions.Claimed"/> record's <c>claimFactsHash</c> is the SHA-256 of
/// the canonical payload bytes (<see cref="ProtectedPayload.ComputePayloadHash"/>), so it binds every segment's
/// scope, key ID, key version and ciphertext.
/// </para>
/// <para>
/// Version 1 is NOT FROZEN. The owner's pending decision on erasure of protected claim facts (crypto-shredding of key
/// segments only; evidence blobs are WORM, so deleting them is not an erasure mechanism) may change this envelope's
/// shape before version 1 is frozen. Until then no production evidence is written (dispatch is disabled and no shard is
/// write-activated), so a change to version 1's shape breaks no stored document. After the freeze, any shape change
/// ships as version 2.
/// </para>
/// <para>
/// The format completes in two parts (#169). The outer format (envelope, record, manifest, seal and the closed
/// transition set of <see cref="EvidenceTransitions"/>, <see cref="EvidenceTransitions.Registered"/> and
/// <see cref="EvidenceTransitions.Administered"/> included) becomes a stable candidate after #164 PR1 (#172), #169
/// and the evidence-only unit rebuild (PR2). The protected claim-facts plaintext layout, its census and import
/// placement tags 2 and 3 included, has its own version discriminator and completes only once those codecs exist and
/// the unit rebuild rebuilds them. The two parts harden together in one final freeze, before any production evidence
/// may be written. Until both parts have passed and the final freeze is explicitly recorded, version 1 may change
/// only by an explicit design ruling accompanied by an impact assessment, updated canonical vectors and passing
/// compatibility and recovery tests.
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
