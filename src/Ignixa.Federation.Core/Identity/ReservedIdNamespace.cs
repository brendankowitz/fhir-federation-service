using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Ignixa.Federation.Core.Identity;

/// <summary>
/// The permanently reserved resource-id namespace for gateway control identities. A reserved id is never
/// client-addressable and never names a clinical resource.
/// </summary>
/// <remarks>
/// The root is reserved as a whole; sentinels and control markers are its only assigned sub-namespaces, and they are
/// disjoint. Matching ignores case because a backend may fold case. The prefixes are a persisted contract from the
/// first write activation and never change. Enforced today by the qualified write route and by
/// <see cref="Placement.AdmissionBinding"/>; bundle entry ids, gateway id allocation and import must refuse a reserved
/// id when they are built.
/// </remarks>
public static class ReservedIdNamespace
{
    private const int CanonicalBytes = 16;
    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    /// <summary>The reserved root; every control identity starts with it.</summary>
    internal const string Root = "ixfed-";

    /// <summary>The sub-namespace of create sentinels.</summary>
    internal const string SentinelPrefix = "ixfed-s-";

    /// <summary>The sub-namespace of shard lineage markers.</summary>
    internal const string ControlMarkerPrefix = "ixfed-m-";

    /// <summary>Returns whether <paramref name="id"/> is anywhere in the reserved namespace.</summary>
    /// <param name="id">The id to classify.</param>
    /// <returns><see langword="true"/> when <paramref name="id"/> starts with the reserved root, in any letter case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <see langword="null"/>.</exception>
    public static bool IsReserved(ResourceId id) => Starts(id, Root);

    /// <summary>Returns whether <paramref name="id"/> is in the sentinel sub-namespace.</summary>
    /// <param name="id">The id to classify.</param>
    /// <returns><see langword="true"/> when <paramref name="id"/> starts with the sentinel prefix, in any letter case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <see langword="null"/>.</exception>
    public static bool IsSentinel(ResourceId id) => Starts(id, SentinelPrefix);

    /// <summary>Returns whether <paramref name="id"/> is in the control-marker sub-namespace.</summary>
    /// <param name="id">The id to classify.</param>
    /// <returns><see langword="true"/> when <paramref name="id"/> starts with the marker prefix, in any letter case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <see langword="null"/>.</exception>
    public static bool IsControlMarker(ResourceId id) => Starts(id, ControlMarkerPrefix);

    /// <summary>Generates a canonical control id: <paramref name="prefix"/> and 32 lowercase hex digits from 16 random bytes.</summary>
    internal static ResourceId NewCanonical(string prefix) =>
        ResourceId.Parse(prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(CanonicalBytes)));

    /// <summary>Returns whether <paramref name="value"/> is exactly <paramref name="prefix"/> and 32 lowercase hex digits.</summary>
    internal static bool IsCanonical([NotNullWhen(true)] string? value, string prefix) =>
        value is not null
        && value.Length == prefix.Length + (2 * CanonicalBytes)
        && value.StartsWith(prefix, StringComparison.Ordinal)
        && !value.AsSpan(prefix.Length).ContainsAnyExcept(LowerHex);

    private static bool Starts(ResourceId id, string prefix)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
