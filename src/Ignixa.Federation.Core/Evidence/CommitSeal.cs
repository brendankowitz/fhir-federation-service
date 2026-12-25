using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Immutable manifest identity and hash of its canonical bytes.</summary>
public sealed record ManifestReceipt(Guid AttemptId, string ContentHash)
{
    /// <summary>Gets the unique frozen attempt.</summary>
    public Guid AttemptId { get; } = EvidenceGuard.Nonempty(AttemptId, nameof(AttemptId));

    /// <summary>Gets the create-only name.</summary>
    public string BlobName => $"attempts/{AttemptId:D}/manifest.json";

    /// <summary>Gets the SHA-256 of the actual manifest.</summary>
    public string ContentHash { get; } = EvidenceGuard.Sha256Hex(ContentHash, nameof(ContentHash));
}

/// <summary>Post-COMMIT binding of one complete manifest to the counter allocation persisted with it.</summary>
public sealed class CommitSeal
{
    /// <summary>Derives the only legal mapping from the verified manifest and committed SQL range.</summary>
    public CommitSeal(EvidenceManifest manifest, ManifestReceipt receipt, VersionRange range)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(range);
        if (manifest.AttemptId != receipt.AttemptId)
        {
            throw new ArgumentException("Receipt belongs to another attempt.", nameof(receipt));
        }

        EvidenceReceipt[] mutations = manifest.Members.Select(m => m.Receipt)
            .Where(r => r.Chain.StartsWith("placement/", StringComparison.Ordinal)).ToArray();
        if (range.ActivationId != manifest.ActivationId || range.Count != mutations.Length)
        {
            throw new ArgumentException("Range must cover exactly this activation's catalog members.", nameof(range));
        }

        Manifest = receipt;
        Range = range;
        Mutations = Array.AsReadOnly(mutations);
    }

    /// <summary>Gets the exact manifest name and hash, including the physical attempt.</summary>
    public ManifestReceipt Manifest { get; }

    /// <summary>Gets the committed activation and interval, empty for ledger-only changes.</summary>
    public VersionRange Range { get; }

    /// <summary>Gets the ordered mapping: version First + i belongs to mutation i.</summary>
    public IReadOnlyList<EvidenceReceipt> Mutations { get; }
}

/// <summary>Verified seal and hash of the actual create-only bytes. Never a send capability.</summary>
public sealed record SealReceipt(CommitSeal Seal, string ContentHash)
{
    /// <summary>Gets the verified seal, including the original activation and mapping.</summary>
    public CommitSeal Seal { get; } = Seal ?? throw new ArgumentNullException(nameof(Seal));

    /// <summary>Gets the sole terminal name.</summary>
    public string BlobName => $"attempts/{Seal.Manifest.AttemptId:D}/seal.json";

    /// <summary>Gets the SHA-256 of the actual seal.</summary>
    public string ContentHash { get; } = EvidenceGuard.Sha256Hex(ContentHash, nameof(ContentHash));
}
