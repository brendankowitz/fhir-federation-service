using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The reserved identity of a shard's lineage marker. Written only by fenced provisioning or recovery; never a
/// clinical resource.
/// </summary>
/// <remarks>
/// <para>
/// Canonical form only: the control-marker prefix of <see cref="ReservedIdNamespace"/> and 32 lowercase hex digits,
/// disjoint from every <see cref="SentinelId"/>. A sealed record with a private constructor, so every instance is
/// canonical.
/// </para>
/// <para>
/// Obligation, enforced later: provisioning records the marker in the lineage register before writing it to the
/// backend, so a crash in between cannot leave an unregistered marker on the backend. The reserved-id activation
/// check, when built, exempts only a marker the register holds for the shard, current or retired, with the same type
/// and canonical id by ordinal comparison; any other reserved id on the shard refuses activation.
/// </para>
/// </remarks>
public sealed record ControlMarkerId
{
    private ControlMarkerId(ResourceId value) => Value = value;

    /// <summary>Gets the reserved id.</summary>
    public ResourceId Value { get; }

    /// <summary>Generates a fresh marker id from 16 cryptographically random bytes.</summary>
    /// <returns>A new canonical marker id.</returns>
    public static ControlMarkerId New() => new(ReservedIdNamespace.NewCanonical(ReservedIdNamespace.ControlMarkerPrefix));

    /// <summary>Parses a canonical marker id, as read back from a sealed record; refuses any other id.</summary>
    /// <param name="value">The id text.</param>
    /// <param name="marker">The marker id, when <paramref name="value"/> is one in canonical form.</param>
    /// <returns><see langword="true"/> only for the canonical marker form, in lowercase.</returns>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out ControlMarkerId? marker)
    {
        marker = ReservedIdNamespace.IsCanonical(value, ReservedIdNamespace.ControlMarkerPrefix)
            ? new ControlMarkerId(ResourceId.Parse(value))
            : null;
        return marker is not null;
    }

    /// <summary>Gets the marker's exact identity on <paramref name="shard"/> as <paramref name="type"/>.</summary>
    /// <param name="shard">The shard whose lineage the marker witnesses.</param>
    /// <param name="type">The resource type the marker is stored as.</param>
    /// <returns>The marker's qualified identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> or <paramref name="type"/> is <see langword="null"/>.</exception>
    public QualifiedIdentity For(ShardAlias shard, ResourceType type) => new(shard, type, Value);

    /// <summary>Returns a redacted description; the id is never formatted.</summary>
    /// <returns>The type name with the value redacted.</returns>
    public override string ToString() => "ControlMarkerId { Value = <redacted> }";
}
