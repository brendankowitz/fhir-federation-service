namespace Ignixa.Federation.Api.Search;

/// <summary>
/// Passes a response body to the server in slices of at most <see cref="SliceBytes"/>, each awaited, so a slow reader's
/// backpressure reaches the handler. Kestrel accepts one large write whole, so without this a response is handed over at
/// once and its handler (and the caller's admission permits) finishes while the bytes are still waiting for the client.
/// An awaited write completes when the server accepts it, not when the client reads it, so the last bytes (up to
/// Kestrel's response buffer plus the socket send buffer) can still be in transit after the handler finishes.
/// </summary>
internal sealed class SlicedResponseStream(Stream inner) : Stream
{
    /// <summary>The largest single write passed to the server.</summary>
    public const int SliceBytes = 64 * 1024;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Advance by the slice actually written, so a buffer near int.MaxValue cannot overflow an offset.
        while (!buffer.IsEmpty)
        {
            ReadOnlyMemory<byte> slice = buffer[..Math.Min(SliceBytes, buffer.Length)];
            await inner.WriteAsync(slice, cancellationToken).ConfigureAwait(false);
            buffer = buffer[slice.Length..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override void Flush() => throw new NotSupportedException("Synchronous response writes are not allowed.");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Synchronous response writes are not allowed.");

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}