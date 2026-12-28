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
/// never sets a policy: against a missing container every call fails, and a read never reports a missing container as
/// absent evidence.
/// </para>
/// <para>
/// Every append is a single Put Blob with <c>If-None-Match: *</c>. When something already holds the name (409
/// <c>BlobAlreadyExists</c> or 412, or a 409 <c>BlobImmutableDueToPolicy</c> or <c>BlobImmutableDueToLegalHold</c>,
/// which a container under an immutability policy or legal hold may return instead) it reads the stored bytes and adopts
/// them only as <see cref="IEvidenceWriter"/> allows: a record when
/// <see cref="EvidenceRecord.CanAdopt"/> permits it for the record those bytes decode to under its own canonical name, a
/// manifest or a seal only when the bytes are identical. Anything else, including bytes that do not decode under the
/// canonical name, is refused with <see cref="PlacementUnavailableException"/> and left exactly as stored; so is a held
/// name with nothing readable at it (404). Adoption returns the stored document's receipt, so its original time and
/// bytes are kept. Which of these codes Azure returns for an occupied name under a policy or hold is unverified until
/// there are Azure test resources; the writer accepts all of them.
/// </para>
/// <para>
/// Only a 404 <c>BlobNotFound</c> on a read is absence, and only where the contract allows absence: a missing manifest
/// or seal reads as <see langword="null"/>; a missing record, or a seal whose manifest is missing, throws
/// <see cref="PlacementUnavailableException"/>. Stored bytes that do not verify against their canonical name and hash
/// throw the same way, and so does a stored blob larger than its document's cap
/// (<see cref="EvidenceRecord.MaxRecordBytes"/>, <see cref="EvidenceManifest.MaxManifestBytes"/>,
/// <see cref="CommitSeal.MaxSealBytes"/>), which is refused from its stated length without its content being read.
/// </para>
/// <para>
/// Every other failure, the store's own errors and timeouts included, leaves as the payload-free
/// <see cref="PlacementUnavailableException"/>, which is what callers catch; the SDK's exceptions, which carry the blob
/// URI, never cross this boundary. Only the caller's own cancellation propagates as
/// <see cref="OperationCanceledException"/>, and once a call has started it proves nothing about what was written. A
/// token already cancelled when the call starts sends nothing: the SDK's pipeline would still hand the request to its
/// transport, so the writer checks the token itself first. A null argument is the caller's error, outside that boundary:
/// it throws <see cref="ArgumentNullException"/> before any task is returned and is never translated.
/// </para>
/// <para>
/// Every method returns its task before doing any work, as <see cref="IEvidenceWriter"/> requires of callers that bound
/// the returned task while they hold locks: it yields first, so encoding, hashing and the SDK's synchronous part,
/// including a transport that blocks, all run after the task is returned.
/// </para>
/// <para>
/// Transport retries are the <see cref="BlobContainerClient"/>'s own retry policy (the SDK default, or one the caller
/// bounds); this writer adds none. A retried create whose first attempt was stored finds its own bytes and adopts them,
/// whichever of the codes above the retry gets.
/// Two writers racing on one name end with one stored blob: the loser adopts it when the rules above allow, and is
/// refused otherwise.
/// </para>
/// <para>
/// Thread-safe: it holds only the container client, which is thread-safe, and keeps no state between calls.
/// </para>
/// </remarks>
internal sealed class BlobEvidenceWriter : IEvidenceWriter
{
    // BlobErrorCode has no member for it.
    private static readonly BlobErrorCode BlobImmutableDueToLegalHold = new("BlobImmutableDueToLegalHold");

    private readonly BlobContainerClient _container;

    /// <summary>Initializes a writer over an existing, operator-provisioned container.</summary>
    /// <param name="container">
    /// The evidence container. It is used as given: never created, configured or deleted. Its client must read from the
    /// primary only, built with no <see cref="BlobClientOptions.GeoRedundantSecondaryUri"/>: a client with a secondary
    /// can answer a retried read from a lagging copy, whose 404 <c>BlobNotFound</c> this writer would take as absent
    /// evidence. The SDK does not expose a client's options, so this writer cannot check it; the host wiring that builds
    /// the client must (#113).
    /// </param>
    public BlobEvidenceWriter(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        _container = container;
    }

    /// <inheritdoc/>
    public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return FailClosedAsync(
            async () =>
            {
                byte[] bytes = record.Encode();
                EvidenceReceipt candidate = EvidenceReceipt.ForRecord(
                    record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(bytes));
                byte[]? existing = await CreateAsync(candidate.BlobName, bytes, EvidenceRecord.MaxRecordBytes, cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    return candidate;
                }

                // The stored bytes verify under the canonical name and their own hash, or they are not this path's record.
                var stored = new EvidenceReceipt(candidate.BlobName, Hash(existing));
                EvidenceRecord storedRecord = Decoded(() => EvidenceRecord.Decode(existing, stored));
                return EvidenceRecord.CanAdopt(storedRecord, record) ? stored : throw new PlacementUnavailableException();
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return FailClosedAsync(
            async () =>
            {
                byte[] bytes = manifest.Encode();
                var candidate = new ManifestReceipt(manifest.AttemptId, Hash(bytes));
                byte[]? existing = await CreateAsync(candidate.BlobName, bytes, EvidenceManifest.MaxManifestBytes, cancellationToken).ConfigureAwait(false);
                return existing is null || existing.AsSpan().SequenceEqual(bytes) ? candidate : throw new PlacementUnavailableException();
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
        FailClosedAsync<(EvidenceManifest, ManifestReceipt)?>(
            async () =>
            {
                byte[]? bytes = await ReadAsync(ManifestName(attemptId), EvidenceManifest.MaxManifestBytes, cancellationToken).ConfigureAwait(false);
                if (bytes is null)
                {
                    return null;
                }

                var receipt = new ManifestReceipt(attemptId, Hash(bytes));
                return (Decoded(() => EvidenceManifest.Decode(bytes, receipt)), receipt);
            },
            cancellationToken);

    /// <inheritdoc/>
    public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return FailClosedAsync(
            async () =>
            {
                byte[] bytes = await ReadAsync(receipt.BlobName, EvidenceRecord.MaxRecordBytes, cancellationToken).ConfigureAwait(false)
                    ?? throw new PlacementUnavailableException();

                // The decoder checks the bytes against the receipt: their hash, and the attempt and position its name holds.
                return Decoded(() => EvidenceRecord.Decode(bytes, receipt));
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The caller has already read the seal's manifest back and verified it; this writer does not re-read it.</remarks>
    public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seal);
        return FailClosedAsync(
            async () =>
            {
                byte[] bytes = seal.Encode();
                var receipt = new SealReceipt(seal, Hash(bytes));
                byte[]? existing = await CreateAsync(receipt.BlobName, bytes, CommitSeal.MaxSealBytes, cancellationToken).ConfigureAwait(false);

                // A seal holds no time: the same decision encodes to the same bytes, whose hash is the stored seal's.
                return existing is null || existing.AsSpan().SequenceEqual(bytes) ? receipt : throw new PlacementUnavailableException();
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
        FailClosedAsync<SealReceipt?>(
            async () =>
            {
                byte[]? sealBytes = await ReadAsync(SealName(attemptId), CommitSeal.MaxSealBytes, cancellationToken).ConfigureAwait(false);
                if (sealBytes is null)
                {
                    return null;
                }

                // A seal without its manifest is invalid evidence, never absence. The manifest verifies under the hash of
                // its own stored bytes, and the seal decodes only when it is the one seal that manifest derives.
                byte[] manifestBytes = await ReadAsync(ManifestName(attemptId), EvidenceManifest.MaxManifestBytes, cancellationToken).ConfigureAwait(false)
                    ?? throw new PlacementUnavailableException();
                var named = new ManifestReceipt(attemptId, Hash(manifestBytes));
                EvidenceManifest manifest = Decoded(() => EvidenceManifest.Decode(manifestBytes, named));
                CommitSeal seal = Decoded(() => CommitSeal.Decode(sealBytes, manifest, named));
                return new SealReceipt(seal, Hash(sealBytes));
            },
            cancellationToken);

    // Core names manifests and seals only through receipts, which need a content hash; a read by attempt has none yet. The
    // contract suite's append-then-read tests pin these to ManifestReceipt.BlobName and SealReceipt.BlobName.
    private static string ManifestName(Guid attemptId) => $"attempts/{attemptId:D}/manifest.json";

    private static string SealName(Guid attemptId) => $"attempts/{attemptId:D}/seal.json";

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // The writer boundary, as the IEvidenceWriter contract and its callers (which catch only the payload-free 503) require:
    // the caller's own cancellation first, whatever failed; then an existing 503 passes through and anything else, the
    // SDK's RequestFailedException (which carries the blob URI), its exhausted-retry AggregateException, its own timeout
    // or cancellation, or a stream read failure, becomes one. It yields before any work, so the caller gets its task back
    // at once: IEvidenceWriter's callers bound only the returned task, and hold locks while they wait on it. A token
    // already cancelled stops it before the SDK, whose pipeline sends a request whatever the token's state.
    private static async Task<T> FailClosedAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is PlacementUnavailableException)
            {
                throw;
            }

            throw new PlacementUnavailableException();
        }
    }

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

    // Something holds the name. Under an immutability policy or legal hold a create on an occupied name may get one of the
    // immutability codes rather than BlobAlreadyExists; the read-back decides either way, and a 404 there is refused.
    private static bool IsNameHeld(RequestFailedException failure) =>
        failure.Status == 412
        || (failure.Status == 409
            && (failure.ErrorCode == BlobErrorCode.BlobAlreadyExists
                || failure.ErrorCode == BlobErrorCode.BlobImmutableDueToPolicy
                || failure.ErrorCode == BlobImmutableDueToLegalHold));

    /// <summary>
    /// Creates the blob with <paramref name="bytes"/> if nothing is at <paramref name="name"/>, in one conditional Put Blob.
    /// </summary>
    /// <returns><see langword="null"/> when this call created it, otherwise the bytes already stored there.</returns>
    /// <exception cref="PlacementUnavailableException">
    /// The create conflicted, yet nothing could be read at the name, or what is stored there is over
    /// <paramref name="maxBytes"/>.
    /// </exception>
    private async Task<byte[]?> CreateAsync(string name, byte[] bytes, int maxBytes, CancellationToken cancellationToken)
    {
        BlockBlobClient blob = _container.GetBlockBlobClient(name);
        var options = new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } };
        try
        {
            using var content = new MemoryStream(bytes, writable: false);
            await blob.UploadAsync(content, options, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (RequestFailedException failure) when (IsNameHeld(failure))
        {
            // Something holds the name: read it and let the caller adopt or refuse it. It is never overwritten.
        }

        return await ReadAsync(name, maxBytes, cancellationToken).ConfigureAwait(false) ?? throw new PlacementUnavailableException();
    }

    /// <summary>The bytes stored at <paramref name="name"/>, or <see langword="null"/> when the store definitively has no such blob.</summary>
    /// <param name="name">The blob name.</param>
    /// <param name="maxBytes">The document's encoded-size cap, which its decoder enforces too.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="PlacementUnavailableException">The stored blob is longer than <paramref name="maxBytes"/>.</exception>
    /// <remarks>
    /// A blob over the cap is refused from its stated length and its body abandoned unread, and a read never takes more than
    /// the stated length, so a stored blob of any size costs at most <paramref name="maxBytes"/> bytes read and buffered.
    /// </remarks>
    private async Task<byte[]?> ReadAsync(string name, int maxBytes, CancellationToken cancellationToken)
    {
        BlobDownloadStreamingResult download;
        try
        {
            download = (await _container.GetBlobClient(name).DownloadStreamingAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (RequestFailedException failure) when (IsBlobNotFound(failure))
        {
            return null;
        }

        using (download)
        {
            long length = download.Details.ContentLength;
            if (length > maxBytes)
            {
                throw new PlacementUnavailableException();
            }

            byte[] bytes = new byte[length];
            await download.Content.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }
    }
}
