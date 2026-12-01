using System.Buffers.Binary;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// Big-endian reader over one snapshot payload's body, shared by the snapshot codecs so their common fields keep one
/// wire form. Every malformed field throws <see cref="FormatException"/> without echoing payload content; domain
/// validation is left to the Core constructors, which throw <see cref="ArgumentException"/>.
/// </summary>
internal ref struct SnapshotPayloadReader(ReadOnlySpan<byte> bytes)
{
    /// <summary>
    /// The fewest bytes a request occupies: two nonempty strings, the count, the method byte and the occurrence count.
    /// </summary>
    internal const int MinimumRequestBytes = (4 * sizeof(int)) + sizeof(byte) + 2;

    private const int MinimumOccurrenceBytes = (2 * sizeof(int)) + 1; // Nonempty key, possibly empty value.
    private ReadOnlySpan<byte> _remaining = bytes;

    public readonly bool AtEnd => _remaining.IsEmpty;

    public byte ReadByte() => Take(sizeof(byte))[0];

    public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(Take(sizeof(int)));

    public long ReadInt64() => BinaryPrimitives.ReadInt64BigEndian(Take(sizeof(long)));

    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64BigEndian(Take(sizeof(ulong)));

    public bool ReadFlag() => ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new FormatException("Invalid snapshot flag."),
    };

    /// <summary>
    /// Reads a count that the remaining bytes could hold at <paramref name="minimumItemBytes"/> each, so a forged count
    /// cannot drive work or allocation beyond the payload's own size.
    /// </summary>
    public int ReadCount(int minimumItemBytes)
    {
        int count = ReadInt32();
        return count >= 0 && count <= _remaining.Length / minimumItemBytes
            ? count
            : throw new FormatException("Invalid snapshot count.");
    }

    public string ReadText() => StrictUtf8.TryGetString(Take(ReadInt32()), out string? text)
        ? text
        : throw new FormatException("Invalid snapshot text.");

    /// <summary>Reads a request in the form <see cref="SnapshotPayloadWriter.WriteRequest"/> writes.</summary>
    public ShardSearchRequest ReadRequest()
    {
        var shard = ShardId.Parse(ReadText());
        var type = ResourceType.Parse(ReadText());
        int count = ReadInt32();
        ShardSearchMethod method = ReadFlag() ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get;
        int occurrenceCount = ReadCount(MinimumOccurrenceBytes);
        var occurrences = new List<ParameterOccurrence>();
        for (int i = 0; i < occurrenceCount; i++)
        {
            occurrences.Add(new ParameterOccurrence(ReadText(), ReadText()));
        }

        return new ShardSearchRequest(shard, type, occurrences, count, method);
    }

    private ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)_remaining.Length)
        {
            throw new FormatException("Invalid snapshot length.");
        }

        ReadOnlySpan<byte> field = _remaining[..length];
        _remaining = _remaining[length..];
        return field;
    }
}
