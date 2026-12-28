using System.Net;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Evidence.Blob;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceWriterFixtures;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>
/// What the store's replies alone decide, scripted on <see cref="StubBlobService"/> with no store behind it: a create
/// refused for immutability is resolved by reading the name back, the writer returns its task before the transport
/// answers, an oversized blob is refused without its body being read, a truncated body fails closed, and the caller's own
/// cancellation, before or during a call, leaves as cancellation.
/// </summary>
/// <remarks>These need no Azurite, but run in its assembly, whose fixture starts it for the whole run.</remarks>
public sealed class BlobEvidenceWriterTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A retried create whose first reply was lost meets its own bytes; under a policy or hold the 409 for that can carry
    // an immutability code rather than BlobAlreadyExists, and the writer still adopts them.
    [Theory]
    [InlineData("BlobImmutableDueToPolicy")]
    [InlineData("BlobImmutableDueToLegalHold")]
    public async Task AnImmutabilityConflict_OverTheSameBytes_AdoptsThem(string errorCode)
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = ReceiptFor(record);
        using StubBlobService store = HeldName(errorCode, () => StubBlobService.Blob(record.Encode()));

        (await new BlobEvidenceWriter(store.Container).AppendAsync(record, Ct)).ShouldBe(receipt);

        store.Requests.ShouldBe([$"PUT {receipt.BlobName}", $"GET {receipt.BlobName}"]);
    }

    [Theory]
    [InlineData("BlobImmutableDueToPolicy")]
    [InlineData("BlobImmutableDueToLegalHold")]
    public async Task AnImmutabilityConflict_OverADifferentRecord_IsRefused(string errorCode)
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = ReceiptFor(record);
        using StubBlobService store = HeldName(errorCode, () => StubBlobService.Blob(Record(DateTimeOffset.UnixEpoch, epoch: 9).Encode()));

        await Should.ThrowAsync<PlacementUnavailableException>(() => new BlobEvidenceWriter(store.Container).AppendAsync(record, Ct));

        store.Requests.ShouldBe([$"PUT {receipt.BlobName}", $"GET {receipt.BlobName}"]);
    }

    [Theory]
    [InlineData("BlobImmutableDueToPolicy")]
    [InlineData("BlobImmutableDueToLegalHold")]
    public async Task AnImmutabilityConflict_OverNothing_IsRefused(string errorCode)
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = ReceiptFor(record);
        using StubBlobService store = HeldName(errorCode, () => StubBlobService.Error(HttpStatusCode.NotFound, "BlobNotFound"));

        await Should.ThrowAsync<PlacementUnavailableException>(() => new BlobEvidenceWriter(store.Container).AppendAsync(record, Ct));

        store.Requests.ShouldBe([$"PUT {receipt.BlobName}", $"GET {receipt.BlobName}"]);
    }

    // IEvidenceWriter's callers bound only the returned task, and hold locks while they wait on it, so a transport that
    // blocks must block after the task is returned. A timer releases the transport if the append never returns, so this
    // fails rather than hangs.
    [Fact]
    public async Task AnAppend_ReturnsItsTask_BeforeABlockingTransportAnswers()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        using var reached = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        using var store = new StubBlobService((_, _) =>
        {
            reached.Set();
            answer.Wait();
            return StubBlobService.Created();
        });
        Task<EvidenceReceipt> append;

        using (new Timer(_ => answer.Set(), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan))
        {
            append = new BlobEvidenceWriter(store.Container).AppendAsync(record, Ct);
            bool returnedBeforeTheAnswer = !answer.IsSet;

            returnedBeforeTheAnswer.ShouldBeTrue();
            reached.Wait(TimeSpan.FromSeconds(10), Ct).ShouldBeTrue();
            append.IsCompleted.ShouldBeFalse();
            answer.Set();
        }

        (await append).ShouldBe(ReceiptFor(record));
    }

    // The Azurite test shows an oversized blob is refused; only here can the body be watched, to show it is never read.
    [Fact]
    public async Task AnOversizedBlob_IsRefusedFromItsStatedLength_WithoutReadingItsBody()
    {
        EvidenceReceipt receipt = ReceiptFor(Record(DateTimeOffset.UnixEpoch));
        using var body = new CountingStream();
        using var store = new StubBlobService((_, _) => StubBlobService.Blob(body, EvidenceRecord.MaxRecordBytes + 1L));

        await Should.ThrowAsync<PlacementUnavailableException>(() => new BlobEvidenceWriter(store.Container).ReadRecordAsync(receipt, Ct));

        body.Reads.ShouldBe(0);
        store.Requests.ShouldBe([$"GET {receipt.BlobName}"]);
    }

    // A body shorter than its stated length is refused without its content, by the short read or, failing that, by
    // decode: the 503 carries nothing that was read. It does not show which of the two refused it.
    [Fact]
    public async Task ATruncatedBody_IsRefused_WithoutItsContent()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = ReceiptFor(record);
        byte[] encoded = record.Encode();
        using var store = new StubBlobService(
            (_, _) => StubBlobService.Blob(new MemoryStream(encoded[..(encoded.Length / 2)], writable: false), encoded.Length));

        PlacementUnavailableException failure = await Should.ThrowAsync<PlacementUnavailableException>(
            () => new BlobEvidenceWriter(store.Container).ReadRecordAsync(receipt, Ct));

        failure.Message.ShouldBe(new PlacementUnavailableException().Message);
        failure.Data.Count.ShouldBe(0);
        failure.InnerException.ShouldBeNull();
        store.Requests.ShouldBe([$"GET {receipt.BlobName}"]);
    }

    // The caller's own cancellation leaves as cancellation, never as the 503 every other failure becomes. An append
    // cancelled before it starts sends nothing, so it creates nothing.
    [Fact]
    public async Task AnAppend_WithACancelledToken_IsCancelled_AndSendsNothing()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        using var store = new StubBlobService((_, _) => StubBlobService.Created());

        OperationCanceledException failure = await Should.ThrowAsync<OperationCanceledException>(
            () => new BlobEvidenceWriter(store.Container).AppendAsync(Record(DateTimeOffset.UnixEpoch), caller.Token));

        failure.CancellationToken.ShouldBe(caller.Token);
        store.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARead_WithACancelledToken_IsCancelled()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        using var store = new StubBlobService((_, _) => StubBlobService.Blob(record.Encode()));

        OperationCanceledException failure = await Should.ThrowAsync<OperationCanceledException>(
            () => new BlobEvidenceWriter(store.Container).ReadRecordAsync(ReceiptFor(record), caller.Token));

        failure.CancellationToken.ShouldBe(caller.Token);
    }

    // Cancelled while the transport holds the request: the transport gives up on the token the caller's cancels, and the
    // append leaves as the caller's cancellation, not as the transport's failure.
    [Fact]
    public async Task AnAppend_CancelledInFlight_IsCancelled()
    {
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var store = new StubBlobService((_, _, token) =>
        {
            caller.Cancel();
            token.ThrowIfCancellationRequested();
            return StubBlobService.Created();
        });

        OperationCanceledException failure = await Should.ThrowAsync<OperationCanceledException>(
            () => new BlobEvidenceWriter(store.Container).AppendAsync(record, caller.Token));

        failure.CancellationToken.ShouldBe(caller.Token);
        store.Requests.ShouldBe([$"PUT {ReceiptFor(record).BlobName}"]);
    }

    // Every append is refused with errorCode, and every read of the name answers with stored.
    private static StubBlobService HeldName(string errorCode, Func<HttpResponseMessage> stored) =>
        new((method, _) => method == HttpMethod.Put ? StubBlobService.Error(HttpStatusCode.Conflict, errorCode) : stored());

    private static EvidenceReceipt ReceiptFor(EvidenceRecord record) =>
        EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(record.Encode()));

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // An endless body of spaces that counts every read of it.
    private sealed class CountingStream : Stream
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _reads);
            buffer.AsSpan(offset, count).Fill((byte)' ');
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
