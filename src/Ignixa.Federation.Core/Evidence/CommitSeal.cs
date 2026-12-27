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
/// <remarks>
/// Equality is structural: the manifest receipt, the range and the ordered mutation receipts. A seal decoded from
/// storage equals the seal built from the same manifest and range, so adoption and settlement compare content, not
/// object identity.
/// </remarks>
public sealed class CommitSeal : IEquatable<CommitSeal>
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

        if (range.ActivationId != manifest.ActivationId || range.Count != manifest.CatalogMutations.Count)
        {
            throw new ArgumentException("Range must cover exactly this activation's catalog members.", nameof(range));
        }

        Manifest = receipt;
        Range = range;
        Mutations = manifest.CatalogMutations;
    }

    /// <summary>
    /// Builds the seal a committed attempt's SQL range allows: the range must cover exactly the manifest's catalog
    /// members (<see cref="EvidenceManifest.CatalogMutations"/>, n), so <paramref name="catalogCount"/> is n and
    /// <paramref name="catalogFirst"/> at least 1 for n &gt;= 1, and 0 with no first for a ledger-only unit.
    /// </summary>
    /// <param name="manifest">The verified manifest.</param>
    /// <param name="receipt">Its receipt.</param>
    /// <param name="catalogCount">The attempt row's committed catalog count.</param>
    /// <param name="catalogFirst">The attempt row's committed first catalog version, if any.</param>
    /// <returns>The seal, or <see langword="null"/> when the committed range does not cover exactly the catalog members.</returns>
    /// <exception cref="ArgumentException">The receipt belongs to another attempt.</exception>
    public static CommitSeal? FromCommitted(EvidenceManifest manifest, ManifestReceipt receipt, int catalogCount, long? catalogFirst)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        int n = manifest.CatalogMutations.Count;
        if (catalogCount != n)
        {
            return null;
        }

        if (n == 0)
        {
            return catalogFirst is null ? new CommitSeal(manifest, receipt, VersionRange.Empty(manifest.ActivationId)) : null;
        }

        // The range's last version must not overflow: Last = First + n - 1.
        if (catalogFirst is not { } first || first < 1 || first > long.MaxValue - (n - 1))
        {
            return null;
        }

        return new CommitSeal(manifest, receipt, new VersionRange(manifest.ActivationId, first, n));
    }

    /// <summary>Gets the exact manifest name and hash, including the physical attempt.</summary>
    public ManifestReceipt Manifest { get; }

    /// <summary>Gets the committed activation and interval, empty for ledger-only changes.</summary>
    public VersionRange Range { get; }

    /// <summary>Gets the ordered mapping: version First + i belongs to mutation i.</summary>
    public IReadOnlyList<EvidenceReceipt> Mutations { get; }

    /// <summary>Determines whether another seal has the same manifest receipt, range and ordered mutations.</summary>
    /// <param name="other">The seal to compare.</param>
    /// <returns><see langword="true"/> when every component is equal and the mutations are in the same order.</returns>
    public bool Equals(CommitSeal? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Manifest == other.Manifest && Range == other.Range && Mutations.SequenceEqual(other.Mutations)));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as CommitSeal);

    /// <summary>Returns a hash code consistent with <see cref="Equals(CommitSeal)"/>.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Manifest);
        hash.Add(Range);
        foreach (EvidenceReceipt mutation in Mutations)
        {
            hash.Add(mutation);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Verified seal and hash of the actual create-only bytes. Never a send capability.</summary>
/// <remarks>Equality is structural through <see cref="CommitSeal"/> and the content hash.</remarks>
public sealed record SealReceipt(CommitSeal Seal, string ContentHash)
{
    /// <summary>Gets the verified seal, including the original activation and mapping.</summary>
    public CommitSeal Seal { get; } = Seal ?? throw new ArgumentNullException(nameof(Seal));

    /// <summary>Gets the sole terminal name.</summary>
    public string BlobName => $"attempts/{Seal.Manifest.AttemptId:D}/seal.json";

    /// <summary>Gets the SHA-256 of the actual seal.</summary>
    public string ContentHash { get; } = EvidenceGuard.Sha256Hex(ContentHash, nameof(ContentHash));
}
