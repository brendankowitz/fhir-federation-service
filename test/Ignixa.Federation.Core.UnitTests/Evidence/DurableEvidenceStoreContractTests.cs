using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>Runs the <see cref="EvidenceWriterContract"/> over the in-memory <see cref="DurableEvidenceStore"/>.</summary>
public sealed class DurableEvidenceStoreContractTests : EvidenceWriterContract
{
    private readonly DurableEvidenceStore _store = new();

    /// <inheritdoc/>
    protected override IEvidenceWriter CreateWriter() => _store;

    /// <inheritdoc/>
    protected override Task OverwriteAsync(string blobName, byte[] bytes)
    {
        _store.Overwrite(blobName, bytes);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    protected override Task<byte[]?> ReadRawAsync(string blobName) => Task.FromResult(_store.ReadRaw(blobName));
}
