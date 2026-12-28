using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Evidence.Blob;

/// <summary>
/// The <see cref="IEvidenceWriter"/> over one Azure Blob container: every document is a create-only block blob at its
/// canonical attempt path, adopted on conflict only under the rules the evidence writer contract pins, and never deleted
/// or overwritten.
/// </summary>
/// <remarks>
/// <para>
/// Internal, with no registration extension, configuration section or host reference, so no production host can
/// register or invoke it; only its Azurite test project reaches it. The production erasure profile still blocks
/// production evidence until erasure and key destruction exist (#157).
/// </para>
/// <para>
/// The operator provisions the container and its WORM (immutability) policy. This writer never creates a container and
/// never sets a policy: against a missing container every call fails with the store's own error, and a read never
/// reports a missing container as absent evidence.
/// </para>
/// <para>
/// Every append is a single Put Blob with <c>If-None-Match: *</c>. On a create conflict (409 <c>BlobAlreadyExists</c> or
/// 412) it reads the stored bytes and adopts them only as <see cref="IEvidenceWriter"/> allows: a record when
/// <see cref="EvidenceRecord.CanAdopt"/> permits it for the record those bytes decode to under its own canonical name, a
/// manifest or a seal only when the bytes are identical. Anything else, including bytes that do not decode under the
/// canonical name, is refused with <see cref="PlacementUnavailableException"/> and left exactly as stored. Adoption
/// returns the stored document's receipt, so its original time and bytes are kept.
/// </para>
/// <para>
/// Only a 404 <c>BlobNotFound</c> on a read is absence, and only where the contract allows absence: a missing manifest
/// or seal reads as <see langword="null"/>; a missing record, or a seal whose manifest is missing, throws
/// <see cref="PlacementUnavailableException"/>. Stored bytes that do not verify against their canonical name and hash
/// throw the same way. Every other storage error propagates as the SDK raised it, as does cancellation, which proves
/// nothing about what was written.
/// </para>
/// <para>
/// Transport retries are the <see cref="BlobContainerClient"/>'s own retry policy (the SDK default, or one the caller
/// bounds); this writer adds none. A retried create whose first attempt was stored finds its own bytes and adopts them.
/// Two writers racing on one name end with one stored blob: the loser adopts it when the rules above allow, and is
/// refused otherwise.
/// </para>
/// <para>
/// Thread-safe: it holds only the container client, which is thread-safe, and keeps no state between calls.
/// </para>
/// </remarks>
internal sealed class BlobEvidenceWriter : IEvidenceWriter
{
    private readonly BlobContainerClient _container;

    /// <summary>Initializes a writer over an existing, operator-provisioned container.</summary>
    /// <param name="container">The evidence container. It is used as given: never created, configured or deleted.</param>
    public BlobEvidenceWriter(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        _container = container;
    }

    /// <inheritdoc/>
    public async Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        byte[] bytes = record.Encode();
        EvidenceReceipt candidate = EvidenceReceipt.ForRecord(
            record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(bytes));
        byte[]? existing = await CreateAsync(candidate.BlobName, bytes, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return candidate;
        }

        // The stored bytes verify under the canonical name and their own hash, or they are not this path's record.
        var stored = new EvidenceReceipt(candidate.BlobName, Hash(existing));
        EvidenceRecord storedRecord = Decoded(() => EvidenceRecord.Decode(existing, stored));
        return EvidenceRecord.CanAdopt(storedRecord, record) ? stored : throw new PlacementUnavailableException();
    }

    /// <inheritdoc/>
    public async Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        byte[] bytes = manifest.Encode();
        var candidate = new ManifestReceipt(manifest.AttemptId, Hash(bytes));
        byte[]? existing = await CreateAsync(candidate.BlobName, bytes, cancellationToken).ConfigureAwait(false);
        return existing is null || existing.AsSpan().SequenceEqual(bytes) ? candidate : throw new PlacementUnavailableException();
    }

    /// <inheritdoc/>
    public async Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        byte[]? bytes = await ReadAsync(ManifestName(attemptId), cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        var receipt = new ManifestReceipt(attemptId, Hash(bytes));
        return (Decoded(() => EvidenceManifest.Decode(bytes, receipt)), receipt);
    }

    /// <inheritdoc/>
    public async Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        byte[] bytes = await ReadAsync(receipt.BlobName, cancellationToken).ConfigureAwait(false)
            ?? throw new PlacementUnavailableException();

        // The decoder checks the bytes against the receipt: their hash, and the attempt and position its name holds.
        return Decoded(() => EvidenceRecord.Decode(bytes, receipt));
    }

    /// <inheritdoc/>
    /// <remarks>The caller has already read the seal's manifest back and verified it; this writer does not re-read it.</remarks>
    public async Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seal);
        byte[] bytes = seal.Encode();
        var receipt = new SealReceipt(seal, Hash(bytes));
        byte[]? existing = await CreateAsync(receipt.BlobName, bytes, cancellationToken).ConfigureAwait(false);

        // A seal holds no time: the same decision encodes to the same bytes, whose hash is the stored seal's.
        return existing is null || existing.AsSpan().SequenceEqual(bytes) ? receipt : throw new PlacementUnavailableException();
    }

    /// <inheritdoc/>
    public async Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        byte[]? sealBytes = await ReadAsync(SealName(attemptId), cancellationToken).ConfigureAwait(false);
        if (sealBytes is null)
        {
            return null;
        }

        // A seal without its manifest is invalid evidence, never absence. The manifest verifies under the hash of its own
        // stored bytes, and the seal decodes only when it is the one seal that manifest derives.
        byte[] manifestBytes = await ReadAsync(ManifestName(attemptId), cancellationToken).ConfigureAwait(false)
            ?? throw new PlacementUnavailableException();
        var named = new ManifestReceipt(attemptId, Hash(manifestBytes));
        EvidenceManifest manifest = Decoded(() => EvidenceManifest.Decode(manifestBytes, named));
        CommitSeal seal = Decoded(() => CommitSeal.Decode(sealBytes, manifest, named));
        return new SealReceipt(seal, Hash(sealBytes));
    }

    // Core names manifests and seals only through receipts, which need a content hash; a read by attempt has none yet. The
    // contract suite's append-then-read tests pin these to ManifestReceipt.BlobName and SealReceipt.BlobName.
    private static string ManifestName(Guid attemptId) => $"attempts/{attemptId:D}/manifest.json";

    private static string SealName(Guid attemptId) => $"attempts/{attemptId:D}/seal.json";

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Stored bytes that do not decode under their canonical name are invalid evidence, which fails closed, never as absence.
    private static T Decoded<T>(Func<T> decode)
    {
        try
        {
            return decode();
        }
        catch (InvalidDataException)
        {
            throw new PlacementUnavailableException();
        }
    }

    // Only a missing container is a 404 besides a missing blob, and it is the operator's fault, never absent evidence.
    private static bool IsBlobNotFound(RequestFailedException failure) =>
        failure.Status == 404 && failure.ErrorCode == BlobErrorCode.BlobNotFound;

    private static bool IsCreateConflict(RequestFailedException failure) =>
        failure.Status == 412 || (failure.Status == 409 && failure.ErrorCode == BlobErrorCode.BlobAlreadyExists);

    /// <summary>
    /// Creates the blob with <paramref name="bytes"/> if nothing is at <paramref name="name"/>, in one conditional Put Blob.
    /// </summary>
    /// <returns><see langword="null"/> when this call created it, otherwise the bytes already stored there.</returns>
    /// <exception cref="PlacementUnavailableException">The create conflicted, yet nothing could be read at the name.</exception>
    private async Task<byte[]?> CreateAsync(string name, byte[] bytes, CancellationToken cancellationToken)
    {
        BlockBlobClient blob = _container.GetBlockBlobClient(name);
        var options = new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } };
        try
        {
            using var content = new MemoryStream(bytes, writable: false);
            await blob.UploadAsync(content, options, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (RequestFailedException failure) when (IsCreateConflict(failure))
        {
            // Something holds the name: read it and let the caller adopt or refuse it. It is never overwritten.
        }

        return await ReadAsync(name, cancellationToken).ConfigureAwait(false) ?? throw new PlacementUnavailableException();
    }

    /// <summary>The bytes stored at <paramref name="name"/>, or <see langword="null"/> when the store definitively has no such blob.</summary>
    private async Task<byte[]?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            Response<BlobDownloadResult> download = await _container.GetBlobClient(name).DownloadContentAsync(cancellationToken).ConfigureAwait(false);
            return download.Value.Content.ToArray();
        }
        catch (RequestFailedException failure) when (IsBlobNotFound(failure))
        {
            return null;
        }
    }
}
