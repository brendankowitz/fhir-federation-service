using System.Text;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// Bounded payload for sorted paging (design spec §7.4), independent of the protected envelope.
/// </summary>
/// <remarks>
/// <para>
/// Big-endian v1: version byte <c>0x81</c>, direction byte (0 ascending, 1 descending), page size, stream count, the
/// ordered requests in the unsorted codec's request form, one owner per stream in registry order, then the 32-byte
/// registry version of exactly the participating shards. The high bit of the version byte marks the sorted family, so
/// sorted and unsorted payloads are each an unsupported version to the other codec.
/// </para>
/// <para>
/// An owner is a tag and its shard, then by tag: search (1) the replay count and an optional anchor; cursor (2) the
/// opaque target, redemption byte (0 follow GET, 1 repost), optional anchor, optional unsigned 64-bit fingerprint, power,
/// steps and optional preceding instant; end (3) an optional anchor. A replay is the owner's planned template with the
/// saved count, a cursor's type is the search's, and an anchor's key is the owner's shard and the search's type: the
/// snapshot admits only owners for which that holds. An anchor is an instant and a logical id; an instant is its signed
/// 64-bit clock ticks then its signed 32-bit offset in minutes, so a decoded instant keeps its returned offset and
/// precision. All lengths, counts, power and steps are signed 32-bit integers; strings are byte-length-prefixed strict
/// UTF-8. Option flags are one byte, 0 or 1. No trailing data is allowed.
/// </para>
/// <para>
/// Decode only authenticated snapshot bytes, using the same immutable registry as the executor. The participating
/// shards' registry version must still match, independently of the outer envelope's dependency checks; a mismatch is
/// <see cref="SortedSnapshotOutcome.Gone"/>.
/// </para>
/// </remarks>
internal sealed class SortedSnapshotCodec
{
    private const byte Version = 0x81;
    private const byte Ascending = 0;
    private const byte Descending = 1;
    private const byte AtSearch = 1;
    private const byte AtCursor = 2;
    private const byte AtEnd = 3;
    private const int RegistryVersionBytes = 32;
    private readonly int _byteLimit;
    private readonly ShardRegistry _registry;

    internal SortedSnapshotCodec(int byteLimit, ShardRegistry registry)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        ArgumentNullException.ThrowIfNull(registry);
        _byteLimit = byteLimit;
        _registry = registry;
    }

    internal SortedSnapshotOutcome Encode(SortedContinuationSnapshot snapshot, out byte[]? bytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bytes = null;
        SortedContinuation continuation = snapshot.Continuation;
        if (!InRegistryOrder(continuation.Streams) || ParticipatingVersion(snapshot.Streams) is not { } revision)
        {
            return SortedSnapshotOutcome.Invalid;
        }

        try
        {
            var writer = new SnapshotPayloadWriter(_byteLimit);
            writer.WriteByte(Version);
            writer.WriteByte(continuation.Direction == LastUpdatedSort.Ascending ? Ascending : Descending);
            writer.WriteInt32(continuation.PageSize);
            writer.WriteInt32(snapshot.Streams.Count);
            foreach (ShardSearchRequest stream in snapshot.Streams)
            {
                writer.WriteRequest(stream);
            }

            foreach (SortedStreamContinuation owner in continuation.Streams)
            {
                WriteOwner(writer, owner);
            }

            writer.WriteBytes(revision);
            bytes = writer.ToArray();
            return SortedSnapshotOutcome.Success;
        }
        catch (SnapshotPayloadTooLargeException)
        {
            return SortedSnapshotOutcome.TooLarge;
        }
        catch (EncoderFallbackException)
        {
            // Fallback exceptions carry input characters; expose only the classification.
            return SortedSnapshotOutcome.Invalid;
        }
    }

    internal SortedSnapshotOutcome Decode(ReadOnlySpan<byte> bytes, out SortedContinuationSnapshot? snapshot)
    {
        snapshot = null;
        if (bytes.Length > _byteLimit)
        {
            return SortedSnapshotOutcome.TooLarge;
        }

        if (bytes.IsEmpty)
        {
            return SortedSnapshotOutcome.Invalid;
        }

        if (bytes[0] != Version)
        {
            return SortedSnapshotOutcome.UnsupportedVersion;
        }

        if (bytes.Length <= RegistryVersionBytes)
        {
            return SortedSnapshotOutcome.Invalid;
        }

        try
        {
            var reader = new SnapshotPayloadReader(bytes[1..^RegistryVersionBytes]);
            LastUpdatedSort direction = reader.ReadByte() switch
            {
                Ascending => LastUpdatedSort.Ascending,
                Descending => LastUpdatedSort.Descending,
                _ => throw new FormatException("Unknown sort direction."),
            };
            int pageSize = reader.ReadInt32();
            int streamCount = reader.ReadCount(SnapshotPayloadReader.MinimumRequestBytes);
            if (streamCount == 0)
            {
                return SortedSnapshotOutcome.Invalid;
            }

            var streams = new List<ShardSearchRequest>();
            for (int i = 0; i < streamCount; i++)
            {
                streams.Add(reader.ReadRequest());
            }

            var owners = new List<SortedStreamContinuation>();
            for (int i = 0; i < streamCount; i++)
            {
                owners.Add(ReadOwner(ref reader, streams));
            }

            if (!reader.AtEnd)
            {
                return SortedSnapshotOutcome.Invalid;
            }

            var restored = new SortedContinuationSnapshot(
                streams, new SortedContinuation(streams[0].Type, direction, pageSize, owners));
            if (ParticipatingVersion(restored.Streams) is not { } revision
                || !bytes[^RegistryVersionBytes..].SequenceEqual(revision))
            {
                return SortedSnapshotOutcome.Gone;
            }

            if (!InRegistryOrder(restored.Continuation.Streams))
            {
                return SortedSnapshotOutcome.Invalid;
            }

            snapshot = restored;
            return SortedSnapshotOutcome.Success;
        }
        catch (FormatException)
        {
            return SortedSnapshotOutcome.Invalid;
        }
        catch (ArgumentException)
        {
            // Core constructors own domain validation. Never forward their exception or parameter values.
            return SortedSnapshotOutcome.Invalid;
        }
    }

    /// <summary>
    /// Whether every owner is registered and the owners ascend by registry ordinal, as the executor issues them and
    /// as its plan check requires.
    /// </summary>
    private bool InRegistryOrder(IReadOnlyList<SortedStreamContinuation> owners)
    {
        int previous = -1;
        foreach (SortedStreamContinuation owner in owners)
        {
            if (!_registry.TryGetById(owner.Shard, out ShardDescriptor? descriptor) || descriptor.Ordinal <= previous)
            {
                return false;
            }

            previous = descriptor.Ordinal;
        }

        return true;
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

    private static void WriteOwner(SnapshotPayloadWriter writer, SortedStreamContinuation owner)
    {
        if (owner.Search is { } replay)
        {
            writer.WriteByte(AtSearch);
            writer.WriteText(owner.Shard.Value);
            writer.WriteInt32(replay.PageSize);
            WriteOptionalAnchor(writer, owner.LastEmitted);
        }
        else if (owner.Cursor is { } cursor)
        {
            writer.WriteByte(AtCursor);
            writer.WriteText(owner.Shard.Value);
            writer.WriteText(cursor.Target);
            writer.WriteByte(cursor.Redemption == NextLinkRedemption.FollowGet ? (byte)0 : (byte)1);
            WriteOptionalAnchor(writer, owner.LastEmitted);
            CursorCycleState cycle = owner.CycleState;
            writer.WriteFlag(cycle.SavedFingerprint.HasValue);
            if (cycle.SavedFingerprint is { } fingerprint)
            {
                writer.WriteUInt64(fingerprint);
            }

            writer.WriteInt32(cycle.Power);
            writer.WriteInt32(cycle.Steps);
            writer.WriteFlag(owner.PreviousPageLastUpdated.HasValue);
            if (owner.PreviousPageLastUpdated is { } preceding)
            {
                WriteInstant(writer, preceding);
            }
        }
        else
        {
            writer.WriteByte(AtEnd);
            writer.WriteText(owner.Shard.Value);
            WriteOptionalAnchor(writer, owner.LastEmitted);
        }
    }

    private static SortedStreamContinuation ReadOwner(ref SnapshotPayloadReader reader, List<ShardSearchRequest> streams)
    {
        byte tag = reader.ReadByte();
        var shard = ShardId.Parse(reader.ReadText());
        ShardSearchRequest template = streams.Find(stream => stream.Shard == shard)
            ?? throw new FormatException("Owner without a planned stream.");
        switch (tag)
        {
            case AtSearch:
                int count = reader.ReadInt32();
                var replay = new ShardSearchRequest(shard, template.Type, template.Parameters, count, template.Method);
                return SortedStreamContinuation.AtSearch(replay, ReadOptionalAnchor(ref reader, template));
            case AtCursor:
                string target = reader.ReadText();
                NextLinkRedemption redemption = reader.ReadFlag() ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet;
                SortedAnchor? anchor = ReadOptionalAnchor(ref reader, template);
                ulong? fingerprint = reader.ReadFlag() ? reader.ReadUInt64() : null;
                var cycle = new CursorCycleState(fingerprint, reader.ReadInt32(), reader.ReadInt32());
                DateTimeOffset? preceding = reader.ReadFlag() ? ReadInstant(ref reader) : null;
                return SortedStreamContinuation.AtCursor(
                    new ShardCursor(shard, template.Type, target, redemption), anchor, cycle, preceding);
            case AtEnd:
                return SortedStreamContinuation.AtEnd(shard, ReadOptionalAnchor(ref reader, template));
            default:
                throw new FormatException("Unknown owner shape.");
        }
    }

    private static void WriteOptionalAnchor(SnapshotPayloadWriter writer, SortedAnchor? anchor)
    {
        writer.WriteFlag(anchor is not null);
        if (anchor is not null)
        {
            WriteInstant(writer, anchor.LastUpdated);
            writer.WriteText(anchor.Key.Id.Value);
        }
    }

    private static SortedAnchor? ReadOptionalAnchor(ref SnapshotPayloadReader reader, ShardSearchRequest template) =>
        reader.ReadFlag()
            ? new SortedAnchor(ReadInstant(ref reader), new ResourceKey(template.Shard, template.Type, ResourceId.Parse(reader.ReadText())))
            : null;

    private static void WriteInstant(SnapshotPayloadWriter writer, DateTimeOffset instant)
    {
        writer.WriteInt64(instant.Ticks);
        writer.WriteInt32((int)(instant.Offset.Ticks / TimeSpan.TicksPerMinute));
    }

    // DateTimeOffset rejects ticks, offsets and UTC instants out of range with ArgumentException, classified as invalid.
    private static DateTimeOffset ReadInstant(ref SnapshotPayloadReader reader)
    {
        long ticks = reader.ReadInt64();
        return new DateTimeOffset(ticks, TimeSpan.FromMinutes(reader.ReadInt32()));
    }
}
