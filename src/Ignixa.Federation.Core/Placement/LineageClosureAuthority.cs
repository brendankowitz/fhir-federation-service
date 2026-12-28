using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The single-use, recovery-bound authority a register closure must present: it lets the register record exactly one
/// shard's <see cref="LineageRecoveryStep.Closed"/> for exactly one recovery, once (Addendum 16 §6).
/// </summary>
/// <remarks>
/// <para>
/// The register consumes the authority atomically with recording the closure. Single use is keyed by shard and
/// <see cref="AuthorityId"/>: one recovery that covers several shards may close each of them with the same authority
/// id, one authority value per shard, and <see cref="AuthorityId"/> may equal <see cref="RecoveryId"/>. The register
/// refuses a second use on the same shard for a new closure. An identical replay of a recorded closure with the
/// same authority returns the original receipt and consumes nothing, even after revocation or supersession.
/// Historical closure evidence alone, including the sealed evidence the closure step carries, never authorizes a
/// new register mutation.
/// </para>
/// <para>
/// The authority is interlocked against SQL reopening and supersession. Before SQL approval or a supersession
/// completes, the outstanding register-mutation requests of the preceding authority are revoked and drained, or an
/// equivalent durable interlock is established, so a closure request delayed past either transition cannot mutate the
/// register. No SQL lock spans that external operation. Revocation happens at the credential level, outside
/// <see cref="IBackendLineageAuthority"/>, which has no member for it: the holder's register-mutation rights are
/// removed, then its outstanding requests are drained. The register refuses a new closure that presents a consumed,
/// revoked or unauthenticated authority. Constructing an authority proves nothing; the register verifies the grant
/// evidence it carries.
/// </para>
/// </remarks>
public sealed record LineageClosureAuthority
{
    /// <summary>Creates a closure-authority value.</summary>
    /// <param name="shard">The one shard whose closure it authorizes.</param>
    /// <param name="recoveryId">The one recovery, SQL's active recovery id, it is bound to.</param>
    /// <param name="authorityId">The authority's own identifier, consumed once on <paramref name="shard"/>.</param>
    /// <param name="grantEvidenceHash">The SHA-256 hex of the sealed evidence of the grant.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An id is empty or the hash is not 64 lowercase hex characters.</exception>
    public LineageClosureAuthority(ShardAlias shard, Guid recoveryId, Guid authorityId, string grantEvidenceHash)
    {
        ArgumentNullException.ThrowIfNull(shard);
        Shard = shard;
        RecoveryId = EvidenceGuard.Nonempty(recoveryId, nameof(recoveryId));
        AuthorityId = EvidenceGuard.Nonempty(authorityId, nameof(authorityId));
        GrantEvidenceHash = EvidenceGuard.Sha256Hex(grantEvidenceHash, nameof(grantEvidenceHash));
    }

    /// <summary>Gets the one shard whose closure it authorizes.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets the one recovery it is bound to.</summary>
    public Guid RecoveryId { get; }

    /// <summary>Gets the authority's own identifier, consumed once per shard.</summary>
    public Guid AuthorityId { get; }

    /// <summary>Gets the SHA-256 hex of the sealed evidence of the grant.</summary>
    public string GrantEvidenceHash { get; }

    /// <summary>
    /// Returns whether this authority names <paramref name="recovery"/>'s closure: the same shard and recovery id, at
    /// <see cref="LineageRecoveryStep.Closed"/>. A shape check that grants nothing.
    /// </summary>
    /// <param name="recovery">The closure request.</param>
    /// <returns><see langword="true"/> when the authority is bound to that shard, recovery and step.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="recovery"/> is <see langword="null"/>.</exception>
    public bool Names(LineageRecovery recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        return recovery.Step == LineageRecoveryStep.Closed && recovery.From.Shard == Shard && recovery.RecoveryId == RecoveryId;
    }
}
