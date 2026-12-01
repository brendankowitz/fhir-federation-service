using System.Text;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// Bounded payload for primary unsorted paging (design spec §7.4), independent of the protected envelope.
/// </summary>
/// <remarks>
/// Big-endian v2: version byte, original page size, stream count, ordered requests, one continuation, then the
/// 32-byte registry version of exactly the participating shards. The unbound draft v1 is not redeemable.
/// A request is shard, type, sent or template count, method byte, occurrence count, then ordered key/value strings.
/// The continuation tag selects start (shard), search (exact request and anchor), or cursor (shard, type, opaque
/// target, redemption byte, optional anchor, optional unsigned 64-bit fingerprint, power, steps).
/// An anchor is shard, type and logical id. All lengths, counts, power and steps are signed 32-bit integers;
/// strings are byte-length-prefixed strict UTF-8. Option flags are one byte, 0 or 1. No trailing data is allowed.
/// Decode only authenticated snapshot bytes, using the same immutable registry as the executor. The participating
/// shards' registry version must still match, independently of the outer envelope's dependency checks.
/// </remarks>
internal sealed class UnsortedSnapshotCodec
{
    private const byte Version = 2;
    private const byte AtStart = 0;
    private const byte AtSearch = 1;
    private const byte AtCursor = 2;
    private const int RegistryVersionBytes = 32;
    private readonly int _byteLimit;
    private readonly ShardRegistry _registry;

    internal UnsortedSnapshotCodec(int byteLimit, ShardRegistry registry)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        ArgumentNullException.ThrowIfNull(registry);
        _byteLimit = byteLimit;
        _registry = registry;
    }

    internal UnsortedSnapshotOutcome Encode(UnsortedContinuationSnapshot snapshot, out byte[]? bytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bytes = null;
        try
        {
            var writer = new SnapshotPayloadWriter(_byteLimit);
            writer.WriteByte(Version);
            writer.WriteInt32(snapshot.PageSize);
            writer.WriteInt32(snapshot.Streams.Count);
            foreach (ShardSearchRequest stream in snapshot.Streams)
            {
                writer.WriteRequest(stream);
            }

            WriteContinuation(writer, snapshot.Continuation);
            if (ParticipatingVersion(snapshot.Streams) is not { } revision)
            {
                return UnsortedSnapshotOutcome.Invalid;
            }

            writer.WriteBytes(revision);
            bytes = writer.ToArray();
            return UnsortedSnapshotOutcome.Success;
        }
        catch (SnapshotPayloadTooLargeException)
        {
            return UnsortedSnapshotOutcome.TooLarge;
        }
        catch (EncoderFallbackException)
        {
            // Fallback exceptions carry input characters; expose only the classification.
            return UnsortedSnapshotOutcome.Invalid;
        }
    }

    internal UnsortedSnapshotOutcome Decode(ReadOnlySpan<byte> bytes, out UnsortedContinuationSnapshot? snapshot)
    {
        snapshot = null;
        if (bytes.Length > _byteLimit)
        {
            return UnsortedSnapshotOutcome.TooLarge;
        }

        if (bytes.IsEmpty)
        {
            return UnsortedSnapshotOutcome.Invalid;
        }

        if (bytes[0] != Version)
        {
            return UnsortedSnapshotOutcome.UnsupportedVersion;
        }

        if (bytes.Length <= RegistryVersionBytes)
        {
            return UnsortedSnapshotOutcome.Invalid;
        }

        try
        {
            var reader = new SnapshotPayloadReader(bytes[1..^RegistryVersionBytes]);
            int pageSize = reader.ReadInt32();
            int streamCount = reader.ReadCount(SnapshotPayloadReader.MinimumRequestBytes);
            if (streamCount == 0)
            {
                return UnsortedSnapshotOutcome.Invalid;
            }

            var streams = new List<ShardSearchRequest>();
            for (int i = 0; i < streamCount; i++)
            {
                streams.Add(reader.ReadRequest());
            }

            UnsortedContinuation continuation = ReadContinuation(ref reader);
            if (!reader.AtEnd)
            {
                return UnsortedSnapshotOutcome.Invalid;
            }

            var restored = new UnsortedContinuationSnapshot(streams, pageSize, continuation);
            if (ParticipatingVersion(restored.Streams) is not { } revision
                || !bytes[^RegistryVersionBytes..].SequenceEqual(revision))
            {
                return UnsortedSnapshotOutcome.Gone;
            }

            snapshot = restored;
            return UnsortedSnapshotOutcome.Success;
        }
        catch (FormatException)
        {
            return UnsortedSnapshotOutcome.Invalid;
        }
        catch (ArgumentException)
        {
            // Core constructors own domain validation. Never forward their exception or parameter values.
            return UnsortedSnapshotOutcome.Invalid;
        }
    }

    private byte[]? ParticipatingVersion(IReadOnlyList<ShardSearchRequest> streams)
    {
        foreach (ShardSearchRequest stream in streams)
        {
            if (!_registry.TryGetById(stream.Shard, out _))
            {
                return null;
            }
        }

        return Convert.FromHexString(_registry.ComputeVersion(streams.Select(stream => stream.Shard)));
    }

    private static void WriteContinuation(SnapshotPayloadWriter writer, UnsortedContinuation continuation)
    {
        if (continuation.Search is { } replay)
        {
            writer.WriteByte(AtSearch);
            writer.WriteRequest(replay);
            WriteAnchor(writer, continuation.LastEmitted!);
        }
        else if (continuation.Cursor is { } cursor)
        {
            writer.WriteByte(AtCursor);
            writer.WriteText(cursor.Shard.Value);
            writer.WriteText(cursor.Type.Value);
            writer.WriteText(cursor.Target);
            writer.WriteByte(cursor.Redemption == NextLinkRedemption.FollowGet ? (byte)0 : (byte)1);
            writer.WriteFlag(continuation.LastEmitted is not null);
            if (continuation.LastEmitted is { } anchor)
            {
                WriteAnchor(writer, anchor);
            }

            CursorCycleState cycle = continuation.CycleState;
            writer.WriteFlag(cycle.SavedFingerprint.HasValue);
            if (cycle.SavedFingerprint is { } fingerprint)
            {
                writer.WriteUInt64(fingerprint);
            }

            writer.WriteInt32(cycle.Power);
            writer.WriteInt32(cycle.Steps);
        }
        else
        {
            writer.WriteByte(AtStart);
            writer.WriteText(continuation.Shard.Value);
        }
    }

    private static UnsortedContinuation ReadContinuation(ref SnapshotPayloadReader reader) => reader.ReadByte() switch
    {
        AtStart => UnsortedContinuation.AtStart(ShardId.Parse(reader.ReadText())),
        AtSearch => UnsortedContinuation.AtSearch(reader.ReadRequest(), ReadAnchor(ref reader)),
        AtCursor => ReadCursor(ref reader),
        _ => throw new FormatException("Unknown continuation shape."),
    };

    private static UnsortedContinuation ReadCursor(ref SnapshotPayloadReader reader)
    {
        var shard = ShardId.Parse(reader.ReadText());
        var type = ResourceType.Parse(reader.ReadText());
        string target = reader.ReadText();
        NextLinkRedemption redemption = reader.ReadFlag() ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet;
        ResourceKey? anchor = reader.ReadFlag() ? ReadAnchor(ref reader) : null;
        ulong? fingerprint = reader.ReadFlag() ? reader.ReadUInt64() : null;
        var cycle = new CursorCycleState(fingerprint, reader.ReadInt32(), reader.ReadInt32());
        return UnsortedContinuation.AtCursor(new ShardCursor(shard, type, target, redemption), anchor, cycle);
    }

    private static void WriteAnchor(SnapshotPayloadWriter writer, ResourceKey anchor)
    {
        writer.WriteText(anchor.Shard.Value);
        writer.WriteText(anchor.Type.Value);
        writer.WriteText(anchor.Id.Value);
    }

    private static ResourceKey ReadAnchor(ref SnapshotPayloadReader reader) =>
        new(ShardId.Parse(reader.ReadText()), ResourceType.Parse(reader.ReadText()), ResourceId.Parse(reader.ReadText()));
}
