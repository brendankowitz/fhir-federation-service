using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard backend's lineage: a token and generation issued by an external register held outside the restored data.
/// It is never derived from database identity, creation time or any platform id; those are evidence only.
/// </summary>
/// <remarks>
/// <para>
/// "Lineage generation" is unrelated to <see cref="Target.Generation"/>. A backend-dependent proof is accepted only if
/// the lineage it was observed under equals both the dispatch's frozen lineage and the register's current one,
/// compared by equality; consumers fail closed on any mismatch. Only <see cref="IBackendLineageAuthority"/> makes a
/// lineage authoritative; constructing one proves nothing.
/// </para>
/// <para>
/// A superseded lineage (<see cref="IsSupersededBy"/>, a later generation exists) is a different thing from a
/// superseded <see cref="LineageRecovery"/> (a newer recovery replaced it before it reopened).
/// </para>
/// </remarks>
public sealed record BackendLineage
{
    /// <summary>Creates a lineage value.</summary>
    /// <param name="shard">The shard whose backend this lineage names.</param>
    /// <param name="lineageToken">The register's token for the shard's lineage.</param>
    /// <param name="generation">The register's generation within that lineage, from 1.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="lineageToken"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="generation"/> is below 1.</exception>
    public BackendLineage(ShardAlias shard, Guid lineageToken, long generation)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 1);
        Shard = shard;
        LineageToken = EvidenceGuard.Nonempty(lineageToken, nameof(lineageToken));
        Generation = generation;
    }

    /// <summary>Gets the shard whose backend this lineage names.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets the register's token for the shard's lineage.</summary>
    public Guid LineageToken { get; }

    /// <summary>Gets the register's generation within that lineage; each recovery advances it by one.</summary>
    public long Generation { get; }

    /// <summary>Returns whether <paramref name="other"/> is a later generation of this lineage.</summary>
    /// <param name="other">The lineage to compare with.</param>
    /// <returns><see langword="true"/> when <paramref name="other"/> has a higher generation.</returns>
    /// <remarks>
    /// Orders generations for the register and recovery. It is never a test for accepting a proof: a proof needs
    /// equality with the dispatch's frozen lineage and the register's current one, and "not superseded" is not enough.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Another shard or token: the two are incomparable.</exception>
    public bool IsSupersededBy(BackendLineage other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.Shard == Shard && other.LineageToken == LineageToken
            ? other.Generation > Generation
            : throw new ArgumentException("Lineages of another shard or token are incomparable.", nameof(other));
    }
}
