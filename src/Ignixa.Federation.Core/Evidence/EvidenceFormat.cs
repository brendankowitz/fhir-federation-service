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
/// reinterprets a document under a version it does not know, and version 1 documents stay readable after a later
/// version ships. Keyed identifiers and digest domains are versioned separately, through
/// <see cref="Placement.PlacementLockKey.FormatVersion"/> and their <c>/v1</c> purpose domains.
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
