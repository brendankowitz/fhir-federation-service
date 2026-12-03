using System.Buffers.Binary;
using System.Text;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// Big-endian writer for one snapshot payload, shared by the snapshot codecs so their common fields keep one wire form.
/// Never allocates or writes past the byte limit: any field that would exceed it throws
/// <see cref="SnapshotPayloadTooLargeException"/>, and text with a lone surrogate throws
/// <see cref="EncoderFallbackException"/>.
/// </summary>
internal sealed class SnapshotPayloadWriter(int byteLimit)
{
    private static readonly UTF8Encoding Encoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private byte[] _buffer = [];
    private int _written;

    public byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();

    public void WriteByte(byte value) => Reserve(sizeof(byte))[0] = value;

    public void WriteBytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Reserve(bytes.Length));

    public void WriteFlag(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteInt32(int value) => BinaryPrimitives.WriteInt32BigEndian(Reserve(sizeof(int)), value);

    public void WriteInt64(long value) => BinaryPrimitives.WriteInt64BigEndian(Reserve(sizeof(long)), value);

    public void WriteUInt64(ulong value) => BinaryPrimitives.WriteUInt64BigEndian(Reserve(sizeof(ulong)), value);

    public void WriteText(string value)
    {
        // Even surrogate pairs need at least one UTF-8 byte per UTF-16 code unit. Reject by this lower
        // bound before scanning, then reserve the exact byte count before encoding into the buffer.
        if (value.Length > byteLimit - _written - sizeof(int))
        {
            throw new SnapshotPayloadTooLargeException();
        }

        int length;
        try
        {
            length = Encoding.GetByteCount(value);
        }
        catch (ArgumentException exception) when (exception is not EncoderFallbackException)
        {
            // A UTF-8 byte count that overflows Int32 cannot fit any configured payload budget.
            throw new SnapshotPayloadTooLargeException();
        }

        WriteInt32(length);
        Encoding.GetBytes(value.AsSpan(), Reserve(length));
    }

    /// <summary>
    /// Writes shard, type, sent or template count, method byte (0 GET, 1 POST), occurrence count, then the ordered
    /// key/value strings.
    /// </summary>
    public void WriteRequest(ShardSearchRequest request)
    {
        WriteText(request.Shard.Value);
        WriteText(request.Type.Value);
        WriteInt32(request.PageSize);
        WriteByte(request.Method == ShardSearchMethod.Get ? (byte)0 : (byte)1);
        WriteInt32(request.Parameters.Count);
        foreach (ParameterOccurrence occurrence in request.Parameters)
        {
            WriteText(occurrence.Key);
            WriteText(occurrence.Value);
        }
    }

    private Span<byte> Reserve(int length)
    {
        if (length > byteLimit - _written)
        {
            throw new SnapshotPayloadTooLargeException();
        }

        int used = _written + length;
        if (used > _buffer.Length)
        {
            int grown = _buffer.Length + Math.Min(_buffer.Length, byteLimit - _buffer.Length);
            Array.Resize(ref _buffer, Math.Max(used, Math.Max(grown, Math.Min(byteLimit, 256))));
        }

        Span<byte> field = _buffer.AsSpan(_written, length);
        _written = used;
        return field;
    }
}
