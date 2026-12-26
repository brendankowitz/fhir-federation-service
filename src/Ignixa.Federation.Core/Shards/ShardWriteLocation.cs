using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Shards;

/// <summary>
/// Normalizes the <c>Location</c> a shard answers a write with against that shard's certified origin (vNext write
/// placement, HTTP contract): the result is always <c>{canonical base}/{type}/{id}</c>, with <c>/_history/{version}</c>
/// when the backend supplied one, so the federation never echoes a backend's own spelling of its address.
/// </summary>
/// <remarks>
/// <para>
/// Accepted: an absolute https URL whose base, canonicalized as the registry does, is the shard's canonical base or one of
/// its link base aliases; a path relative to that base (<c>Patient/p1</c>); or a path relative to its origin
/// (<c>/fhir/Patient/p1</c>), which must then name the base. The type must equal the written type exactly, and the id
/// and version must be valid FHIR ids, never <c>.</c> or <c>..</c>.
/// </para>
/// <para>
/// Rejected, as malformed or foreign: another host, port or base path, http, user information, a query or fragment,
/// dot or empty segments, a backslash, surrounding whitespace, extra segments, another type, and an empty or missing
/// value. A caller must not report a rejected location; how a write with one is answered belongs to dispatch.
/// </para>
/// Pure and thread-safe.
/// </remarks>
public static class ShardWriteLocation
{
    private const string History = "_history";

    private static readonly System.Buffers.SearchValues<char> Rejected = System.Buffers.SearchValues.Create(" \t\r\n\\?#");

    /// <summary>Normalizes a backend <c>Location</c>.</summary>
    /// <param name="shard">The shard the write was sent to.</param>
    /// <param name="type">The written resource type.</param>
    /// <param name="location">The backend's <c>Location</c> or <c>entry.response.location</c>, as received.</param>
    /// <param name="normalized">The canonical location, when accepted.</param>
    /// <returns><see langword="true"/> when the location names a resource of <paramref name="type"/> on the shard.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> or <paramref name="type"/> is <see langword="null"/>.</exception>
    public static bool TryNormalize(ShardDescriptor shard, ResourceType type, string? location, [NotNullWhen(true)] out string? normalized)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(type);
        normalized = null;
        if (string.IsNullOrEmpty(location) || location.AsSpan().IndexOfAny(Rejected) >= 0)
        {
            return false;
        }

        string? absolute = location.Contains("://", StringComparison.Ordinal) ? location
            : location.StartsWith("//", StringComparison.Ordinal) ? null
            : location.StartsWith('/', StringComparison.Ordinal) ? Origin(shard.CanonicalBaseUrl) + location
            : shard.CanonicalBaseUrl + "/" + location;
        if (absolute is null)
        {
            return false;
        }

        string[] segments = absolute.Split('/');

        // "https:", "", the authority, then the path. An empty path segment, such as the one in ".../fhir//Patient/p1", is
        // malformed even where canonicalizing the base would hide it.
        if (segments.AsSpan(Math.Min(3, segments.Length)).Contains(string.Empty))
        {
            return false;
        }

        int tail = segments.Length >= 2 && segments[^2] == History ? 4 : 2;
        // "https:", "", the authority, then at least the type and id.
        if (segments.Length < 3 + tail)
        {
            return false;
        }

        string typeText = segments[^tail];
        string id = segments[^(tail - 1)];
        string? version = tail == 4 ? segments[^1] : null;
        if (typeText != type.Value || !IsId(id) || (version is not null && !IsId(version)))
        {
            return false;
        }

        string baseText = string.Join('/', segments[..^tail]);
        if (ShardBaseUrl.Canonicalize(baseText, out string canonical) is not null
            || !(canonical == shard.CanonicalBaseUrl || shard.CanonicalLinkBaseAliases.Contains(canonical, StringComparer.Ordinal)))
        {
            return false;
        }

        normalized = $"{shard.CanonicalBaseUrl}/{type.Value}/{id}" + (version is null ? string.Empty : $"/{History}/{version}");
        return true;
    }

    // The one rule for a Location id segment: a FHIR id other than "." and "..", which a URL resolves to the parent.
    // Shared with DispatchCorroboration so the two classifiers cannot drift.
    internal static bool IsId(string value) => value is not ("." or "..") && ResourceId.TryParse(value, out _);

    private static string Origin(string canonicalBase)
    {
        int path = canonicalBase.IndexOf('/', "https://".Length, StringComparison.Ordinal);
        return path < 0 ? canonicalBase : canonicalBase[..path];
    }
}
