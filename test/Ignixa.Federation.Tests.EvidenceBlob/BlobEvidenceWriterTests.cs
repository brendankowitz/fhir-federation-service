using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Evidence.Blob;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceWriterFixtures;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>
/// What only real Blob storage can show beyond the writer contract: two writers racing on one name end with one blob, a
/// refused append writes nothing (the blob's ETag is unchanged), an oversized blob is refused, and the writer never
/// creates its container and lets no store error through except as <see cref="PlacementUnavailableException"/>.
/// </summary>
/// <remarks>
/// Each race starts both appends before awaiting either, on two writers over two container clients, so both reach the
/// store as independent conditional creates; which one wins is not fixed, so the assertions hold for either winner.
/// </remarks>
public sealed class BlobEvidenceWriterTests(AzuriteBlobStorage azurite) : IAsyncLifetime
{
    private BlobContainerClient? _container;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private BlobContainerClient Container => _container ?? throw new InvalidOperationException("The test container was not created.");

    public async ValueTask InitializeAsync() => _container = await azurite.CreateContainerAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task TwoWritersRacingTheSameRecord_StoreOneBlob_AndBothGetItsReceipt()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);

        EvidenceReceipt[] receipts = await Task.WhenAll(
            Writer().AppendAsync(record, Ct), OtherWriter().AppendAsync(record, Ct));

        receipts[1].ShouldBe(receipts[0]);
        (await RawBlobs.NamesAsync(Container)).ShouldBe([receipts[0].BlobName]);
        (await RawBlobs.ReadAsync(Container, receipts[0].BlobName)).ShouldBe(record.Encode());
    }

    // The same decision at two times encodes to different bytes; the loser adopts the winner's record, time and receipt.
    [Fact]
    public async Task TwoWritersRacingTheSameDecisionAtDifferentTimes_BothGetTheStoredReceipt()
    {
        EvidenceRecord early = Record(DateTimeOffset.UnixEpoch);
        EvidenceRecord late = Record(DateTimeOffset.UnixEpoch.AddMinutes(5));

        EvidenceReceipt[] receipts = await Task.WhenAll(
            Writer().AppendAsync(early, Ct), OtherWriter().AppendAsync(late, Ct));

        receipts[1].ShouldBe(receipts[0]);
        receipts[0].ShouldBeOneOf(ReceiptFor(early), ReceiptFor(late));
        (await RawBlobs.NamesAsync(Container)).ShouldBe([receipts[0].BlobName]);
        Hash((await RawBlobs.ReadAsync(Container, receipts[0].BlobName)).ShouldNotBeNull()).ShouldBe(receipts[0].ContentHash);
    }

    [Fact]
    public async Task TwoWritersRacingDifferentRecords_StoreTheWinner_AndRefuseTheLoser()
    {
        EvidenceRecord first = Record(DateTimeOffset.UnixEpoch);
        EvidenceRecord second = Record(DateTimeOffset.UnixEpoch, epoch: 9);

        (EvidenceReceipt receipt, EvidenceRecord winner) = await OneWinsAsync(
            (Writer().AppendAsync(first, Ct), first), (OtherWriter().AppendAsync(second, Ct), second));

        (await RawBlobs.NamesAsync(Container)).ShouldBe([receipt.BlobName]);
        (await RawBlobs.ReadAsync(Container, receipt.BlobName)).ShouldBe(winner.Encode());
        (await Writer().ReadRecordAsync(receipt, Ct)).ShouldBe(winner);
    }

    [Fact]
    public async Task TwoWritersRacingTheSameManifest_StoreOneBlob_AndBothGetItsReceipt()
    {
        EvidenceManifest manifest = await ManifestAsync(Writer(), Ct);
        List<string> members = await RawBlobs.NamesAsync(Container);

        ManifestReceipt[] receipts = await Task.WhenAll(
            Writer().AppendManifestAsync(manifest, Ct), OtherWriter().AppendManifestAsync(manifest, Ct));

        receipts[1].ShouldBe(receipts[0]);
        (await RawBlobs.NamesAsync(Container)).ShouldBe([.. members, receipts[0].BlobName], ignoreOrder: true);
        (await RawBlobs.ReadAsync(Container, receipts[0].BlobName)).ShouldBe(manifest.Encode());
    }

    [Fact]
    public async Task TwoWritersRacingDifferentManifests_StoreTheWinner_AndRefuseTheLoser()
    {
        EvidenceManifest manifest = await ManifestAsync(Writer(), Ct);
        var other = new EvidenceManifest(
            Attempt, Activation, manifest.UnitBinding, manifest.Members, [LockKey, OtherLockKey], manifest.Dependencies);

        (ManifestReceipt receipt, EvidenceManifest winner) = await OneWinsAsync(
            (Writer().AppendManifestAsync(manifest, Ct), manifest), (OtherWriter().AppendManifestAsync(other, Ct), other));

        (await RawBlobs.ReadAsync(Container, receipt.BlobName)).ShouldBe(winner.Encode());
        var stored = (await Writer().GetManifestAsync(Attempt, Ct)).ShouldNotBeNull();
        stored.Receipt.ShouldBe(receipt);
    }

    [Fact]
    public async Task TwoWritersRacingTheSameSeal_StoreOneBlob_AndBothGetItsReceipt()
    {
        (CommitSeal seal, _) = await CatalogSealsAsync();

        SealReceipt[] receipts = await Task.WhenAll(
            Writer().AppendSealAsync(seal, Ct), OtherWriter().AppendSealAsync(seal, Ct));

        receipts[1].ShouldBe(receipts[0]);
        (await RawBlobs.ReadAsync(Container, receipts[0].BlobName)).ShouldBe(seal.Encode());
        (await Writer().VerifySealAsync(Attempt, Ct)).ShouldBe(receipts[0]);
    }

    [Fact]
    public async Task TwoWritersRacingDifferentSeals_StoreTheWinner_AndRefuseTheLoser()
    {
        (CommitSeal seal, CommitSeal otherSeal) = await CatalogSealsAsync();

        (SealReceipt receipt, CommitSeal winner) = await OneWinsAsync(
            (Writer().AppendSealAsync(seal, Ct), seal), (OtherWriter().AppendSealAsync(otherSeal, Ct), otherSeal));

        (await RawBlobs.ReadAsync(Container, receipt.BlobName)).ShouldBe(winner.Encode());
        (await Writer().VerifySealAsync(Attempt, Ct)).ShouldBe(receipt);
    }

    // The contract shows the bytes survive; the unchanged ETag shows the refused append wrote nothing at all, not even
    // the same bytes again.
    [Fact]
    public async Task ARefusedAppend_LeavesTheStoredBlobUnwritten()
    {
        BlobEvidenceWriter writer = Writer();
        EvidenceRecord original = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);
        ETag etag = await RawBlobs.ETagAsync(Container, receipt.BlobName);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(Record(DateTimeOffset.UnixEpoch, epoch: 9), Ct));

        (await RawBlobs.ETagAsync(Container, receipt.BlobName)).ShouldBe(etag);
        (await RawBlobs.ReadAsync(Container, receipt.BlobName)).ShouldBe(original.Encode());
    }

    [Fact]
    public async Task CorruptBytesAtTheCanonicalName_AreRefused_AndNeverOverwritten()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        string blobName = ReceiptFor(record).BlobName;
        byte[] corrupt = [0x7b, 0x00, 0xff];
        await Container.GetBlobClient(blobName).UploadAsync(BinaryData.FromBytes(corrupt), Ct);
        ETag etag = await RawBlobs.ETagAsync(Container, blobName);

        await Should.ThrowAsync<PlacementUnavailableException>(() => Writer().AppendAsync(record, Ct));

        (await RawBlobs.ETagAsync(Container, blobName)).ShouldBe(etag);
        (await RawBlobs.ReadAsync(Container, blobName)).ShouldBe(corrupt);
    }

    // Each document's decoder caps its size; the writer refuses a larger stored blob from its length, whether it meets it
    // on a conflict or a read, and leaves it as stored. Through the interface the refusal looks like any undecodable
    // blob; what the cap adds, that its content is never read, is not observable here.
    [Fact]
    public async Task AnOversizedBlobAtTheCanonicalName_IsRefused_AndLeftUnchanged()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = ReceiptFor(record);
        byte[] oversized = new byte[EvidenceRecord.MaxRecordBytes + 1];
        oversized.AsSpan().Fill((byte)' ');
        await Container.GetBlobClient(receipt.BlobName).UploadAsync(BinaryData.FromBytes(oversized), Ct);
        ETag etag = await RawBlobs.ETagAsync(Container, receipt.BlobName);

        await Should.ThrowAsync<PlacementUnavailableException>(() => Writer().AppendAsync(record, Ct));
        await Should.ThrowAsync<PlacementUnavailableException>(() => Writer().ReadRecordAsync(receipt, Ct));

        (await RawBlobs.ETagAsync(Container, receipt.BlobName)).ShouldBe(etag);
        (await RawBlobs.ReadAsync(Container, receipt.BlobName)).ShouldBe(oversized);
    }

    // The operator provisions the container; a writer over a missing one fails every append, as the payload-free 503 its
    // callers catch rather than the SDK's error, and never creates it.
    [Fact]
    public async Task OverAMissingContainer_EveryAppendFails_AndTheContainerIsNeverCreated()
    {
        BlobContainerClient missing = azurite.ContainerClient($"missing{Guid.NewGuid():N}");
        var writer = new BlobEvidenceWriter(missing);
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceManifest manifest = UnstoredManifest(record);
        var seal = new CommitSeal(manifest, new ManifestReceipt(Attempt, Hash(manifest.Encode())), VersionRange.Empty(Activation));

        await ShouldFailForTheMissingContainerAsync(() => writer.AppendAsync(record, Ct));
        await ShouldFailForTheMissingContainerAsync(() => writer.AppendManifestAsync(manifest, Ct));
        await ShouldFailForTheMissingContainerAsync(() => writer.AppendSealAsync(seal, Ct));

        (await missing.ExistsAsync(Ct)).Value.ShouldBeFalse();
    }

    // A missing container is the operator's fault, never absent evidence: every read fails, and none returns null for it.
    [Fact]
    public async Task OverAMissingContainer_EveryReadFails_AndNeverReadsAsAbsent()
    {
        BlobContainerClient missing = azurite.ContainerClient($"missing{Guid.NewGuid():N}");
        var writer = new BlobEvidenceWriter(missing);

        await ShouldFailForTheMissingContainerAsync(() => writer.GetManifestAsync(Attempt, Ct));
        await ShouldFailForTheMissingContainerAsync(() => writer.VerifySealAsync(Attempt, Ct));
        await ShouldFailForTheMissingContainerAsync(() => writer.ReadRecordAsync(ReceiptFor(Record(DateTimeOffset.UnixEpoch)), Ct));

        (await missing.ExistsAsync(Ct)).Value.ShouldBeFalse();
    }

    // The writer translates the store's 404 ContainerNotFound to the payload-free 503: no inner exception, so neither the
    // SDK's error nor the blob URI it carries reaches the caller.
    private static async Task ShouldFailForTheMissingContainerAsync(Func<Task> call)
    {
        PlacementUnavailableException failure = await Should.ThrowAsync<PlacementUnavailableException>(call);
        failure.InnerException.ShouldBeNull();
    }

    // Exactly one of two racing appends succeeds and the other is refused; returns the winner's receipt and document.
    // Any failure other than a refusal propagates.
    private static async Task<(TReceipt Receipt, TDocument Winner)> OneWinsAsync<TReceipt, TDocument>(
        (Task<TReceipt> Append, TDocument Document) first, (Task<TReceipt> Append, TDocument Document) second)
    {
        bool[] refused = await Task.WhenAll(IsRefusedAsync(first.Append), IsRefusedAsync(second.Append));

        refused.Count(isRefused => isRefused).ShouldBe(1);
        (Task<TReceipt> Append, TDocument Document) winner = refused[0] ? second : first;
        return (await winner.Append, winner.Document);
    }

    private static async Task<bool> IsRefusedAsync<TReceipt>(Task<TReceipt> append)
    {
        try
        {
            await append;
            return false;
        }
        catch (PlacementUnavailableException)
        {
            return true;
        }
    }

    // A manifest over a record that was never appended: the writer checks no member exists, so it needs none.
    private static EvidenceManifest UnstoredManifest(EvidenceRecord record) =>
        new(Attempt, Activation, new string('a', 64), [new ManifestMember(ReceiptFor(record), predecessor: null)], [LockKey], []);

    private static EvidenceReceipt ReceiptFor(EvidenceRecord record) =>
        EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(record.Encode()));

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // A catalog manifest, appended and read back as the seal precondition requires, and two seals of it that differ only
    // in the first version they commit.
    private async Task<(CommitSeal Seal, CommitSeal OtherSeal)> CatalogSealsAsync()
    {
        BlobEvidenceWriter writer = Writer();
        await writer.AppendManifestAsync(await CatalogManifestAsync(writer, Ct), Ct);
        var stored = (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull();
        return (new CommitSeal(stored.Manifest, stored.Receipt, new VersionRange(Activation, 10, 2)),
            new CommitSeal(stored.Manifest, stored.Receipt, new VersionRange(Activation, 20, 2)));
    }

    private BlobEvidenceWriter Writer() => new(Container);

    // A second writer over its own client to the same container, as a second process would have.
    private BlobEvidenceWriter OtherWriter() => new(azurite.ContainerClient(Container.Name));
}
