using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>Reads blobs straight from the store, bypassing the writer, so tests see exactly what is stored.</summary>
internal static class RawBlobs
{
    /// <summary>The bytes stored at <paramref name="blobName"/>, or <see langword="null"/> when no such blob exists.</summary>
    public static async Task<byte[]?> ReadAsync(BlobContainerClient container, string blobName)
    {
        try
        {
            Response<BlobDownloadResult> download = await container.GetBlobClient(blobName).DownloadContentAsync(TestContext.Current.CancellationToken);
            return download.Value.Content.ToArray();
        }
        catch (RequestFailedException failure) when (failure.Status == 404 && failure.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    /// <summary>The ETag of the blob at <paramref name="blobName"/>, which changes on any write to it.</summary>
    public static async Task<ETag> ETagAsync(BlobContainerClient container, string blobName) =>
        (await container.GetBlobClient(blobName).GetPropertiesAsync(cancellationToken: TestContext.Current.CancellationToken)).Value.ETag;

    /// <summary>The names of every blob in <paramref name="container"/>.</summary>
    public static async Task<List<string>> NamesAsync(BlobContainerClient container)
    {
        var names = new List<string>();
        await foreach (BlobItem blob in container.GetBlobsAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            names.Add(blob.Name);
        }

        return names;
    }
}
