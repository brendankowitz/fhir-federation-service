using System.Runtime.InteropServices;
using System.Text;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// A write body may hold PHI. It is read into one working buffer that starts small and grows only as the body arrives, the
/// bytes validation sees are that buffer itself (no plaintext copy), and admission clears it on every outcome.
/// </summary>
public sealed class WriteBodyBufferTests
{
    /// <summary>The first read asks for no more than the declared length plus one byte, or 16 KiB when the length is unknown.</summary>
    [Theory]
    [InlineData(10L, 11)]
    [InlineData(0L, 1)]
    [InlineData(null, 16 * 1024)]
    public async Task ABodyRead_StartsSmall(long? declared, int firstRead)
    {
        await using var body = new RecordingStream(new byte[(int)(declared ?? 10)], chunk: 4096);

        (byte[] Buffer, int Length)? read = await QualifiedWrites.ReadBodyAsync(body, declared, TestContext.Current.CancellationToken);

        read.ShouldNotBeNull().Length.ShouldBe((int)(declared ?? 10));
        body.Requests[0].Count.ShouldBeLessThanOrEqualTo(firstRead);
    }

    /// <summary>The read hands back the buffer the stream filled, not a copy, so the caller owns the only plaintext.</summary>
    [Theory]
    [InlineData(100L)]
    [InlineData(null)]
    public async Task ABodyRead_HandsBackTheBufferItFilled_NotACopy(long? declared)
    {
        byte[] content = Encoding.UTF8.GetBytes("""{"resourceType":"Patient","name":[{"family":"Orchid"}]}""".PadRight(100));
        await using var body = new RecordingStream(content, chunk: 30);

        (byte[] Buffer, int Length) read = (await QualifiedWrites.ReadBodyAsync(body, declared, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        body.Requests.ShouldContain(r => ReferenceEquals(r.Array, read.Buffer), "the bytes handed back are the working buffer");
        read.Buffer.AsSpan(0, read.Length).ToArray().ShouldBe(content);
    }

    /// <summary>
    /// A body of unknown length is read whole up to exactly the limit, and one byte past it is refused without reading
    /// further. Every buffer the read let go of is cleared; on a refusal, that is every buffer.
    /// </summary>
    [Theory]
    [InlineData(QualifiedWrites.MaxBodyBytes, true)]
    [InlineData(QualifiedWrites.MaxBodyBytes + 1, false)]
    [InlineData(QualifiedWrites.MaxBodyBytes + 50_000, false)]
    public async Task ABodyOfUnknownLength_IsReadUpToTheLimit_AndReleasedBuffersAreCleared(int length, bool accepted)
    {
        byte[] content = new byte[length];
        content.AsSpan().Fill((byte)'x');
        await using var body = new RecordingStream(content, chunk: 7000);

        (byte[] Buffer, int Length)? read = await QualifiedWrites.ReadBodyAsync(body, declaredLength: null, TestContext.Current.CancellationToken);

        if (accepted)
        {
            read.ShouldNotBeNull().Buffer.AsSpan(0, read.Value.Length).ToArray().ShouldBe(content);
        }
        else
        {
            read.ShouldBeNull();
            body.Position.ShouldBeLessThanOrEqualTo(QualifiedWrites.MaxBodyBytes + 1 + 7000, "the read stops at the limit");
        }

        body.Filled.Where(b => !ReferenceEquals(b, read?.Buffer)).ShouldAllBe(b => IsZero(b), "a released buffer is cleared");
    }

    [Fact]
    public async Task ABodyReadThatIsCancelled_ClearsWhatItRead()
    {
        byte[] content = new byte[40_000];
        content.AsSpan().Fill((byte)'x');
        await using var body = new RecordingStream(content, chunk: 7000, cancelAfterReads: 4);

        await Should.ThrowAsync<OperationCanceledException>(
            () => QualifiedWrites.ReadBodyAsync(body, declaredLength: null, TestContext.Current.CancellationToken));

        body.Filled.Count.ShouldBeGreaterThan(1, "the read had grown its buffer before it was cancelled");
        body.Filled.ShouldAllBe(b => IsZero(b));
    }

    /// <summary>
    /// Whatever admission decides about the body, every buffer the body was read into, including the one validation saw,
    /// is zeroed by the time admission returns.
    /// </summary>
    [Theory]
    [InlineData("admitted", """{"resourceType":"Patient","name":[{"family":"Orchid"}]}""", false, 503)]
    [InlineData("admitted, length declared", """{"resourceType":"Patient","name":[{"family":"Orchid"}]}""", true, 503)]
    [InlineData("another type", """{"resourceType":"Observation","status":"final"}""", false, 400)]
    [InlineData("not JSON", "Orchid, born 1970", true, 400)]
    [InlineData("invalid UTF-8", "\uFFFF", true, 400)]
    public async Task Admission_ZeroesTheBodyBytes_OnEveryOutcome(string name, string json, bool declareLength, int status)
    {
        _ = name;
        byte[] content = json == "\uFFFF"
            ? [.. Encoding.UTF8.GetBytes("""{"resourceType":"Patient","text":{"div":"Orchid"""), 0xFF, .. Encoding.UTF8.GetBytes("\"}}")]
            : Encoding.UTF8.GetBytes(json);
        await using var body = new RecordingStream(content, chunk: 16);

        IResult result = await QualifiedWrites.AdmitBodyAsync(Request(body, declareLength ? content.Length : null), Patient, id: null, TestContext.Current.CancellationToken);

        result.ShouldBeAssignableTo<IStatusCodeHttpResult>().ShouldNotBeNull().StatusCode.ShouldBe(status);
        body.Filled.ShouldNotBeEmpty("the body was read");
        body.Filled.ShouldAllBe(b => IsZero(b), "no plaintext of the body outlives admission");
    }

    [Fact]
    public async Task Admission_ZeroesTheBodyBytes_WhenTheBodyIsTooLarge()
    {
        byte[] content = new byte[QualifiedWrites.MaxBodyBytes + 1];
        content.AsSpan().Fill((byte)'x');
        await using var body = new RecordingStream(content, chunk: 64 * 1024);

        IResult result = await QualifiedWrites.AdmitBodyAsync(Request(body, declared: null), Patient, id: null, TestContext.Current.CancellationToken);

        result.ShouldBeAssignableTo<IStatusCodeHttpResult>().ShouldNotBeNull().StatusCode.ShouldBe(StatusCodes.Status413PayloadTooLarge);
        body.Filled.ShouldAllBe(b => IsZero(b));
    }

    [Fact]
    public async Task Admission_ZeroesTheBodyBytes_WhenCancelled()
    {
        byte[] content = new byte[40_000];
        content.AsSpan().Fill((byte)'x');
        await using var body = new RecordingStream(content, chunk: 7000, cancelAfterReads: 4);

        await Should.ThrowAsync<OperationCanceledException>(
            () => QualifiedWrites.AdmitBodyAsync(Request(body, declared: null), Patient, id: null, TestContext.Current.CancellationToken));

        body.Filled.ShouldAllBe(b => IsZero(b));
    }

    private static ResourceType Patient => ResourceType.TryParse("Patient", out ResourceType? type) ? type : throw new InvalidOperationException();

    private static DefaultHttpContext Request(Stream body, long? declared)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Post;
        http.Request.ContentType = "application/fhir+json";
        http.Request.ContentLength = declared;
        http.Request.Body = body;
        return http;
    }

    private static bool IsZero(byte[] buffer) => !buffer.AsSpan().ContainsAnyExcept((byte)0);

    /// <summary>Serves bytes in chunks and records each buffer the reader offered.</summary>
    private sealed class RecordingStream(byte[] content, int chunk, int cancelAfterReads = int.MaxValue) : Stream
    {
        private int _position;

        public List<ArraySegment<byte>> Requests { get; } = [];

        /// <summary>Gets each distinct buffer the stream wrote into.</summary>
        public List<byte[]> Filled => [.. Requests.Select(r => r.Array!).Distinct()];

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Requests.Count == cancelAfterReads)
            {
                throw new OperationCanceledException();
            }

            MemoryMarshal.TryGetArray<byte>(buffer, out ArraySegment<byte> segment).ShouldBeTrue();
            Requests.Add(segment);
            int count = Math.Min(Math.Min(chunk, buffer.Length), content.Length - _position);
            content.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
