using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A suspension of one shard's mutation authority: why it was suspended, the sealed evidence that showed it, and when.
/// </summary>
/// <remarks>
/// <para>
/// The scope is the whole shard, never one identity. While a suspension holds, the shard authorizes no dispatch and
/// accepts no backend-dependent proof. Barriers and reservations are kept, an <c>Unknown</c> outcome stays
/// <c>Unknown</c>, and a holder whose dispatch is still <c>NotSent</c> stays admissible, because that proof does not
/// depend on the backend. Only an audited operator action lifts a suspension; nothing lifts it on its own.
/// </para>
/// <para>
/// This is the contract only: nothing stores or reads a suspension yet, so constructing one suspends nothing. It names
/// no identity, so it carries nothing the redaction rules protect. Instances are immutable; record equality compares
/// every field.
/// </para>
/// </remarks>
public sealed record MutationSuspension
{
    /// <summary>Creates a mutation suspension.</summary>
    /// <param name="shard">The suspended shard.</param>
    /// <param name="reason">Why the shard is suspended.</param>
    /// <param name="evidenceHash">The 64-character lowercase hex SHA-256 of the sealed evidence that showed it.</param>
    /// <param name="suspendedAt">When the shard was suspended; stored as UTC.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> or <paramref name="evidenceHash"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="reason"/> is not a defined <see cref="SuspensionReason"/>, or <paramref name="evidenceHash"/> is
    /// not 64 lowercase hex characters.
    /// </exception>
    public MutationSuspension(ShardAlias shard, SuspensionReason reason, string evidenceHash, DateTimeOffset suspendedAt)
    {
        ArgumentNullException.ThrowIfNull(shard);
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentException("Must be a defined suspension reason.", nameof(reason));
        }

        Shard = shard;
        Reason = reason;
        EvidenceHash = EvidenceGuard.Sha256Hex(evidenceHash, nameof(evidenceHash));
        SuspendedAt = suspendedAt.ToUniversalTime();
    }

    /// <summary>Gets the suspended shard.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets why the shard is suspended.</summary>
    public SuspensionReason Reason { get; }

    /// <summary>Gets the 64-character lowercase hex SHA-256 of the sealed evidence that showed the reason.</summary>
    public string EvidenceHash { get; }

    /// <summary>Gets when the shard was suspended, in UTC.</summary>
    public DateTimeOffset SuspendedAt { get; }
}
