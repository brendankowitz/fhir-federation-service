using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The gateway-generated sentinel paired with one create entry. The catalog reserves it with its target as one pair,
/// through <see cref="IPlacementCatalog.ReserveCreateAsync"/>, in one unit under identity-class K on the same shard,
/// keeps it <see cref="IdentityState.Reserved"/> permanently, and never commits it.
/// </summary>
/// <remarks>
/// The catalog's reservation, not the value or its randomness, proves it was never allocated. A catalog-only
/// reservation: it is never the id of a resource written to any backend, though it does appear on the wire, in the
/// create's <c>_id=</c> search criterion.
/// The sentinel's row carries its target's placement key, so a resource-keyed sentinel row carries its target's id (see
/// <see cref="IdentityRecord"/>). A sentinel row alone never identifies its target: a pair is identified only through
/// the admission binding's frozen sentinel map (<see cref="AdmissionBinding.Sentinels"/>), and for a resource key the
/// sentinel's key must also equal the target's.
/// Canonical form only: the sentinel prefix of <see cref="ReservedIdNamespace"/> and 32 lowercase hex digits, so
/// ordinal equality is exact. A sealed record with a private constructor, so every instance is canonical.
/// </remarks>
public sealed record SentinelId
{
    private SentinelId(ResourceId value) => Value = value;

    /// <summary>Gets the reserved id.</summary>
    public ResourceId Value { get; }

    /// <summary>Generates a fresh sentinel from 16 cryptographically random bytes.</summary>
    /// <returns>A new canonical sentinel.</returns>
    public static SentinelId New() => new(ReservedIdNamespace.NewCanonical(ReservedIdNamespace.SentinelPrefix));

    /// <summary>Parses a canonical sentinel id, as read back from a sealed record; refuses any other id.</summary>
    /// <param name="value">The id text.</param>
    /// <param name="sentinel">The sentinel, when <paramref name="value"/> is one in canonical form.</param>
    /// <returns><see langword="true"/> only for the canonical sentinel form, in lowercase.</returns>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out SentinelId? sentinel)
    {
        sentinel = ReservedIdNamespace.IsCanonical(value, ReservedIdNamespace.SentinelPrefix)
            ? new SentinelId(ResourceId.Parse(value))
            : null;
        return sentinel is not null;
    }

    /// <summary>Gets the sentinel's exact identity beside <paramref name="target"/>: same shard and type.</summary>
    /// <param name="target">The create entry's target.</param>
    /// <returns>The sentinel's qualified identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> is <see langword="null"/>.</exception>
    public QualifiedIdentity For(QualifiedIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new QualifiedIdentity(target.ShardAlias, target.Type, Value);
    }

    /// <summary>Returns a redacted description; the id is never formatted.</summary>
    /// <returns>The type name with the value redacted.</returns>
    public override string ToString() => "SentinelId { Value = <redacted> }";
}
