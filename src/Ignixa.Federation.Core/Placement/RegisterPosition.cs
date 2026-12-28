using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The position of one entry in a shard's lineage-register log: its sequence number and the hash of the entry, which
/// covers its predecessor's hash.
/// </summary>
/// <remarks>
/// <para>
/// A shard's log holds only its establishment, markers and recoveries. A completed recovery adds eight entries:
/// six steps, a restore binding and a marker registration. The whole history is read as one list, so the register
/// refuses to append past <see cref="MaxSequence"/>. The bound may be raised later but never lowered: existing
/// positions must remain readable.
/// </para>
/// <para>
/// Positions are compared only by equality. A greater sequence alone proves nothing: an earlier witnessed position
/// counts only if it occurs, with its exact hash, on the authenticated history
/// (<see cref="LineageHistory.Contains(RegisterPosition)"/>), so this type deliberately has no ordering. Constructing a
/// position proves nothing; only <see cref="IBackendLineageAuthority"/> authenticates the chain.
/// </para>
/// </remarks>
public sealed record RegisterPosition
{
    /// <summary>The last sequence the register may append to a shard's log.</summary>
    public const long MaxSequence = 1_000_000;

    // Closed, Excluded, the restore binding and GenerationAdvanced, even if the recovery never reopens.
    internal const int EntriesPerAdvance = 4;

    /// <summary>Creates a position value.</summary>
    /// <param name="sequence">The entry's sequence number in the shard's log, from 1 (the shard's establishment).</param>
    /// <param name="entryHash">The SHA-256 hex of the entry, which covers its predecessor's hash.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is outside 1 to <see cref="MaxSequence"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="entryHash"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="entryHash"/> is not 64 lowercase hex characters.</exception>
    public RegisterPosition(long sequence, string entryHash)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sequence, MaxSequence);
        Sequence = sequence;
        EntryHash = EvidenceGuard.Sha256Hex(entryHash, nameof(entryHash));
    }

    /// <summary>Gets the entry's sequence number in the shard's log, from 1.</summary>
    public long Sequence { get; }

    /// <summary>Gets the SHA-256 hex of the entry, which covers its predecessor's hash.</summary>
    public string EntryHash { get; }

    // Count whole advances in the available space: multiplying the generation can overflow even a long.
    internal bool HasRoomFor(long generation, long firstGenerationMinimum) =>
        Sequence >= firstGenerationMinimum && generation - 1 <= (Sequence - firstGenerationMinimum) / EntriesPerAdvance;
}
