using Azure;
using Azure.Storage.Blobs;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.UnitTests.Evidence;
using Ignixa.Federation.Evidence.Blob;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>Runs the <see cref="EvidenceWriterContract"/> over <see cref="BlobEvidenceWriter"/> against Azurite.</summary>
public sealed class BlobEvidenceWriterContractTests(AzuriteBlobStorage azurite) : EvidenceWriterContract, IAsyncLifetime
{
    private BlobContainerClient? _container;

    private BlobContainerClient Container => _container ?? throw new InvalidOperationException("The test container was not created.");

    public async ValueTask InitializeAsync() => _container = await azurite.CreateContainerAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc/>
    protected override IEvidenceWriter CreateWriter() => new BlobEvidenceWriter(Container);

    /// <inheritdoc/>
    protected override async Task OverwriteAsync(string blobName, byte[] bytes) =>
        await Container.GetBlobClient(blobName).UploadAsync(BinaryData.FromBytes(bytes), overwrite: true, TestContext.Current.CancellationToken);

    /// <inheritdoc/>
    protected override Task<byte[]?> ReadRawAsync(string blobName) => RawBlobs.ReadAsync(Container, blobName);
}
