using System.Security.Cryptography;
using System.Text.Json;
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
/// object identity. The seal holds no time, so every seal of one manifest and one committed range encodes to the same bytes.
/// </remarks>
public sealed class CommitSeal : IEquatable<CommitSeal>
{
    /// <summary>
    /// The most bytes a stored seal may have; <see cref="Decode"/> refuses a longer document before reading it. The
    /// largest legal seal, with <see cref="EvidenceManifest.MaxMembers"/> mutations at 19-digit sequences, is about
    /// 1.2 MB.
    /// </summary>
    public const int MaxSealBytes = 2 * 1024 * 1024;

    /// <summary>Derives the only legal mapping from the verified manifest and committed SQL range.</summary>
    /// <param name="manifest">The verified manifest.</param>
    /// <param name="receipt">The manifest's receipt: its attempt, and the SHA-256 of the manifest's canonical bytes.</param>
    /// <param name="range">The committed SQL range.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="receipt"/> is not the manifest's (another attempt, or not the hash of its canonical bytes), or
    /// <paramref name="range"/> does not cover exactly the manifest's activation and catalog members.
    /// </exception>
    public CommitSeal(EvidenceManifest manifest, ManifestReceipt receipt, VersionRange range)
        : this(ReceiptOf(manifest, receipt), manifest, range)
    {
    }

    // The receipt is already the manifest's (ReceiptOf), so a seal never names a manifest it was not derived from.
    private CommitSeal(ManifestReceipt receipt, EvidenceManifest manifest, VersionRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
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
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> or <paramref name="receipt"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="receipt"/> is not the manifest's: another attempt, or not the hash of its canonical bytes. Checked
    /// first, whatever the range.
    /// </exception>
    public static CommitSeal? FromCommitted(EvidenceManifest manifest, ManifestReceipt receipt, int catalogCount, long? catalogFirst)
    {
        // Checked once; both seals below are built on the verified receipt, so the manifest is hashed once.
        ManifestReceipt verified = ReceiptOf(manifest, receipt);
        int n = manifest.CatalogMutations.Count;
        if (catalogCount != n)
        {
            return null;
        }

        if (n == 0)
        {
            return catalogFirst is null ? new CommitSeal(verified, manifest, VersionRange.Empty(manifest.ActivationId)) : null;
        }

        // The range's last version must not overflow: Last = First + n - 1.
        if (catalogFirst is not { } first || first < 1 || first > long.MaxValue - (n - 1))
        {
            return null;
        }

        return new CommitSeal(verified, manifest, new VersionRange(manifest.ActivationId, first, n));
    }

    /// <summary>Gets the exact manifest name and hash, including the physical attempt.</summary>
    public ManifestReceipt Manifest { get; }

    /// <summary>Gets the committed activation and interval, empty for ledger-only changes.</summary>
    public VersionRange Range { get; }

    /// <summary>Gets the ordered mapping: version First + i belongs to mutation i.</summary>
    public IReadOnlyList<EvidenceReceipt> Mutations { get; }

    /// <summary>
    /// Decodes stored seal bytes of the attempt whose verified manifest is <paramref name="manifest"/>, accepting only
    /// the canonical bytes of the one seal that manifest and the stored range derive.
    /// </summary>
    /// <remarks>
    /// First, outside the byte checks, the receipt must be the manifest's: its attempt and the SHA-256 of its canonical
    /// bytes; a mismatched pair is an argument error. Then, in order: the length is at most
    /// <see cref="MaxSealBytes"/>; every byte is printable ASCII, 0x20 to 0x7E (<see cref="EvidenceFormat"/>); each
    /// member is read by its expected name at its expected position, unescaped, with at most <see cref="EvidenceManifest.MaxMembers"/> mutations; the format
    /// version is one this build reads; the seal is rebuilt through the constructor from the manifest, the receipt and
    /// the stored range, so the range must belong to the manifest's activation and count its catalog members; and the
    /// rebuilt seal's encoding equals the stored bytes. Every other stored member (the attempt, the activation, the
    /// manifest name and hash, and each mutation) is derived, so that last comparison requires each to equal its derived
    /// value. The caller hashes the stored bytes for <see cref="SealReceipt"/>; the seal carries no hash of itself.
    /// </remarks>
    /// <param name="utf8">The stored bytes.</param>
    /// <param name="manifest">The manifest decoded under <paramref name="receipt"/>.</param>
    /// <param name="receipt">The manifest's receipt.</param>
    /// <returns>The seal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> or <paramref name="receipt"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="receipt"/> is not the manifest's: another attempt, or not the hash of its canonical bytes. The
    /// two arguments disagree, which says nothing about the stored bytes.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// The bytes are not the canonical, in-bounds seal of that manifest. The message is fixed and there is no inner
    /// exception.
    /// </exception>
    public static CommitSeal Decode(ReadOnlySpan<byte> utf8, EvidenceManifest manifest, ManifestReceipt receipt)
    {
        ManifestReceipt verified = ReceiptOf(manifest, receipt);
        try
        {
            CanonicalJson.Expect(utf8.Length <= MaxSealBytes);
            CanonicalJson.ExpectPrintableAscii(utf8);

            Utf8JsonReader reader = CanonicalJson.Reader(utf8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "formatVersion"u8);
            EvidenceFormat.EnsureReadable(checked((int)CanonicalJson.Int64(ref reader)));
            CanonicalJson.Property(ref reader, "attemptId"u8);
            CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "activationId"u8);
            Guid activationId = CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "manifest"u8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "name"u8);
            CanonicalJson.String(ref reader);
            CanonicalJson.Property(ref reader, "contentHash"u8);
            CanonicalJson.String(ref reader);
            CanonicalJson.EndObject(ref reader);

            CanonicalJson.Property(ref reader, "range"u8);
            CanonicalJson.StartObject(ref reader);
            long? first = CanonicalJson.TryProperty(ref reader, "first"u8) ? CanonicalJson.Int64(ref reader) : null;
            CanonicalJson.Property(ref reader, "count"u8);
            int count = checked((int)CanonicalJson.Int64(ref reader));
            CanonicalJson.EndObject(ref reader);
            VersionRange range = first is long start
                ? new VersionRange(activationId, start, count)
                : VersionRange.Empty(activationId);

            CanonicalJson.Property(ref reader, "mutations"u8);
            CanonicalJson.StartArray(ref reader);
            int mutations = 0;
            while (!CanonicalJson.TryEndArray(ref reader))
            {
                CanonicalJson.Expect(mutations++ < EvidenceManifest.MaxMembers);
                CanonicalJson.String(ref reader);
            }

            CanonicalJson.EndObject(ref reader);
            CanonicalJson.End(ref reader);

            var seal = new CommitSeal(verified, manifest, range);
            CanonicalJson.Expect(seal.Encode().AsSpan().SequenceEqual(utf8));
            return seal;
        }
        catch (Exception failure) when (CanonicalJson.IsDecodeFailure(failure))
        {
            throw CanonicalJson.Malformed();
        }
    }

    /// <summary>Encodes the seal as its canonical bytes, whose SHA-256 is its <see cref="SealReceipt.ContentHash"/>.</summary>
    /// <remarks>
    /// The members, in this order: <c>formatVersion</c>, <c>attemptId</c>, <c>activationId</c>, <c>manifest</c> (its
    /// <c>name</c> and <c>contentHash</c>), <c>range</c> (<c>first</c>, omitted when the range is empty, then
    /// <c>count</c>) and <c>mutations</c> (each mutation's blob name, in version order). There is no time, so two seals
    /// of one attempt are byte-identical. The text rules are <see cref="EvidenceFormat"/>'s; version 1 is a stable
    /// candidate, changed only by an explicit design ruling with updated vectors and an impact assessment.
    /// </remarks>
    /// <returns>The canonical bytes, owned by the caller.</returns>
    public byte[] Encode()
    {
        var writer = new CanonicalJson.Writer();
        writer.StartObject();
        writer.Property("formatVersion"u8);
        writer.Int64(EvidenceFormat.Version);
        writer.Property("attemptId"u8);
        writer.Guid(Manifest.AttemptId);
        writer.Property("activationId"u8);
        writer.Guid(Range.ActivationId);
        writer.Property("manifest"u8);
        writer.StartObject();
        writer.Property("name"u8);
        writer.String(Manifest.BlobName);
        writer.Property("contentHash"u8);
        writer.String(Manifest.ContentHash);
        writer.EndObject();

        writer.Property("range"u8);
        writer.StartObject();
        if (Range.First is long first)
        {
            writer.Property("first"u8);
            writer.Int64(first);
        }

        writer.Property("count"u8);
        writer.Int64(Range.Count);
        writer.EndObject();

        writer.Property("mutations"u8);
        writer.StartArray();
        foreach (EvidenceReceipt mutation in Mutations)
        {
            writer.String(mutation.BlobName);
        }

        writer.EndArray();
        writer.EndObject();
        return writer.ToArray();
    }

    /// <summary>Determines whether another seal has the same manifest receipt, range and ordered mutations.</summary>
    /// <param name="other">The seal to compare.</param>
    /// <returns><see langword="true"/> when every component is equal and the mutations are in the same order.</returns>
    public bool Equals(CommitSeal? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Manifest == other.Manifest && Range == other.Range && Mutations.SequenceEqual(other.Mutations)));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as CommitSeal);

    // The receipt of exactly this manifest: its attempt, and the SHA-256 of its canonical bytes. Costs one encode.
    private static ManifestReceipt ReceiptOf(EvidenceManifest manifest, ManifestReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(receipt);
        if (manifest.AttemptId != receipt.AttemptId)
        {
            throw new ArgumentException("Receipt belongs to another attempt.", nameof(receipt));
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(manifest.Encode())), receipt.ContentHash, StringComparison.Ordinal))
        {
            throw new ArgumentException("Receipt is not the hash of this manifest's canonical bytes.", nameof(receipt));
        }

        return receipt;
    }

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
