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
/// Evidence format v1 has two stabilization milestones and one compatibility freeze (Astra Addendum 13). Part 1
/// establishes the stable outer-format candidate. Part 2 completes the protected ClaimFacts plaintext layouts and their
/// recovery semantics. Neither milestone alone establishes an immutable compatibility promise. Until both have passed and
/// the final freeze is explicitly recorded, v1 may change only by an explicit design ruling accompanied by an impact
/// assessment, updated canonical vectors and passing compatibility and recovery tests. No production evidence may be
/// written before the final freeze. After the final freeze, an incompatible change requires a new format version.
/// </para>
/// <para>
/// Part 1 covers the canonical segmented protected envelope, evidence records, manifests, commit seals, receipt grammar,
/// hash domains, adoption rules, supported transition vocabulary (<see cref="EvidenceTransitions"/>), structural
/// sequence rules and encoded size and count limits. The manifest binds ordered members, receipts, predecessors,
/// dependencies and affected keys; only the post-COMMIT seal binds the committed catalog range and ordered mutation
/// mapping. No precommit document carries a final catalog watermark. The full contract text, Part 2's requirements
/// (census and import placement tags 2 and 3 included) and the final freeze are in docs/vnext/write-placement.md.
/// </para>
/// <para>
/// The owner's pending decision on erasure of protected claim facts (crypto-shredding of key segments only; evidence
/// blobs are WORM, so deleting them is not an erasure mechanism) is outside the freeze: the payload is segmented so it
/// fits without a shape change, and an unsupported payload profile, scope or version fails closed.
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
