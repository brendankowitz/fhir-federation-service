using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The position of one entry in a shard's lineage-register log: its sequence number and the hash of the entry, which
/// covers its predecessor's hash.
/// </summary>
/// <remarks>
/// Positions are compared only by equality. A greater sequence alone proves nothing: an earlier witnessed position
/// counts only if it occurs, with its exact hash, on the authenticated history
/// (<see cref="LineageHistory.Contains(RegisterPosition)"/>), so this type deliberately has no ordering. Constructing a
/// position proves nothing; only <see cref="IBackendLineageAuthority"/> authenticates the chain.
/// </remarks>
public sealed record RegisterPosition
{
    /// <summary>Creates a position value.</summary>
    /// <param name="sequence">The entry's sequence number in the shard's log, from 1 (the shard's establishment).</param>
    /// <param name="entryHash">The SHA-256 hex of the entry, which covers its predecessor's hash.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is below 1.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="entryHash"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="entryHash"/> is not 64 lowercase hex characters.</exception>
    public RegisterPosition(long sequence, string entryHash)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        Sequence = sequence;
        EntryHash = EvidenceGuard.Sha256Hex(entryHash, nameof(entryHash));
    }

    /// <summary>Gets the entry's sequence number in the shard's log, from 1.</summary>
    public long Sequence { get; }

    /// <summary>Gets the SHA-256 hex of the entry, which covers its predecessor's hash.</summary>
    public string EntryHash { get; }
}
