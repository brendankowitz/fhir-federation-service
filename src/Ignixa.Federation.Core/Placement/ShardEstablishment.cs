using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A request to establish a shard's lineage at generation 1, under the federation's existing genesis. Adding a shard
/// is distinct from genesis.
/// </summary>
/// <remarks>
/// <para>
/// The lineage token is supplied by the caller, freshly and securely generated (cryptographically random), never
/// derived. The register claims the alias, the stable shard id and the token before establishing, so none is ever
/// reused: an alias stays bound to its shard id for good, a token is never issued twice anywhere in the federation, and
/// a renamed shard is a new shard with a new lineage.
/// </para>
/// <para>
/// The establishment evidence must show independently authorized first use: verified absence of any prior history
/// for the shard and a fenced census. Missing stores, empty replacements or uncertain continuity never permit a
/// re-establishment; register loss suspends writes and never triggers an automatic one. Constructing a request proves
/// nothing.
/// </para>
/// </remarks>
public sealed record ShardEstablishment
{
    /// <summary>Creates an establishment request.</summary>
    /// <param name="shard">The shard alias to establish.</param>
    /// <param name="shardId">The stable shard id the alias is bound to.</param>
    /// <param name="lineageToken">A fresh, securely generated lineage token.</param>
    /// <param name="establishmentEvidenceHash">The SHA-256 hex of the sealed establishment evidence.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The token is empty or the hash is not 64 lowercase hex characters.</exception>
    public ShardEstablishment(ShardAlias shard, ShardId shardId, Guid lineageToken, string establishmentEvidenceHash)
    {
        ArgumentNullException.ThrowIfNull(shardId);
        Lineage = new BackendLineage(shard, lineageToken, 1);
        ShardId = shardId;
        EstablishmentEvidenceHash = EvidenceGuard.Sha256Hex(establishmentEvidenceHash, nameof(establishmentEvidenceHash));
    }

    /// <summary>Gets the lineage the establishment issues: the shard, the token and generation 1.</summary>
    public BackendLineage Lineage { get; }

    /// <summary>Gets the stable shard id the alias is bound to.</summary>
    public ShardId ShardId { get; }

    /// <summary>Gets the SHA-256 hex of the sealed establishment evidence.</summary>
    public string EstablishmentEvidenceHash { get; }
}
