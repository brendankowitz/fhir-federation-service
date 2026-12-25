using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The response content that a success status needs before <see cref="DispatchOutcomeClassifier"/> calls it Applied:
/// the <c>Location</c> of a create, or the per-entry outcomes of a whole transaction. A status alone does not show
/// that the create landed at the reserved identity or that every frozen entry succeeded.
/// </summary>
/// <remarks>
/// Each factory checks its content once, at construction, and keeps only the verdict, never the identity or
/// <c>Location</c> it checked.
/// </remarks>
internal sealed class DispatchCorroboration
{
    private const string HistorySegment = "/_history/";

    private readonly int _frozenEntryCount;
    private readonly DispatchFact?[] _entryOutcomes = [];

    private DispatchCorroboration(bool namesReservedIdentity) => NamesReservedIdentity = namesReservedIdentity;

    private DispatchCorroboration(int frozenEntryCount, DispatchFact?[] entryOutcomes)
    {
        _frozenEntryCount = frozenEntryCount;
        _entryOutcomes = entryOutcomes;
    }

    /// <summary>Corroborates a create response with the <c>Location</c> it returned.</summary>
    /// <param name="reserved">The identity reserved for the create.</param>
    /// <param name="registry">
    /// The registry that gives the reserved shard's canonical base, from which the exact expected full URL is built
    /// with <see cref="ShardRegistry.FullUrl"/>.
    /// </param>
    /// <param name="location">The response <c>Location</c>, or null when the response had none.</param>
    /// <returns>The corroboration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reserved"/> or <paramref name="registry"/> is null.</exception>
    /// <exception cref="ArgumentException">The reserved shard is not in <paramref name="registry"/>.</exception>
    internal static DispatchCorroboration Created(QualifiedIdentity reserved, ShardRegistry registry, string? location)
    {
        ArgumentNullException.ThrowIfNull(reserved);
        ArgumentNullException.ThrowIfNull(registry);
        return new(IsLocationOf(FullUrlOf(reserved, registry), location));
    }

    /// <summary>Corroborates a transaction response with its per-entry outcomes.</summary>
    /// <param name="frozenEntryCount">The number of entries in the frozen transaction that was sent.</param>
    /// <param name="entryOutcomes">
    /// Each response entry classified by <see cref="DispatchOutcomeClassifier"/> for that entry's interaction, in
    /// response order, which FHIR makes one-to-one with the request entries.
    /// </param>
    /// <returns>The corroboration.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frozenEntryCount"/> is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="entryOutcomes"/> is null.</exception>
    internal static DispatchCorroboration Entries(int frozenEntryCount, IReadOnlyList<DispatchFact?> entryOutcomes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frozenEntryCount);
        ArgumentNullException.ThrowIfNull(entryOutcomes);
        return new(frozenEntryCount, [.. entryOutcomes]);
    }

    /// <summary>
    /// Gets whether the <c>Location</c> is the reserved resource's exact full URL, <c>{fullUrl}</c> or
    /// <c>{fullUrl}/_history/{vid}</c> with a non-empty <c>vid</c> holding no <c>/</c>.
    /// </summary>
    internal bool NamesReservedIdentity { get; }

    /// <summary>Gets whether every frozen entry has exactly one Applied outcome.</summary>
    internal bool EveryFrozenEntryApplied =>
        _frozenEntryCount > 0
        && _entryOutcomes.Length == _frozenEntryCount
        && Array.TrueForAll(_entryOutcomes, outcome => outcome == DispatchFact.Applied);

    private static string FullUrlOf(QualifiedIdentity reserved, ShardRegistry registry) =>
        registry.TryGetByAlias(reserved.ShardAlias, out ShardDescriptor? shard)
            ? registry.FullUrl(new ResourceKey(shard.Id, reserved.Type, reserved.Id))
            : throw new ArgumentException("The reserved identity's shard is not in the registry.", nameof(reserved));

    // Exact text comparison, not System.Uri, which normalizes "." and ".." segments (valid FHIR ids), escapes and
    // default ports. Scheme and authority compare case-insensitively, the path ordinally. Anything else fails closed:
    // a relative or prefixed reference, a foreign base, user info, an explicit port, a query or fragment, a trailing
    // slash, an empty or nested version, or a "_history" in another case.
    private static bool IsLocationOf(string fullUrl, string? location)
    {
        if (string.IsNullOrEmpty(location)
            || location.AsSpan().IndexOfAny('?', '#') >= 0
            || !TrySplit(fullUrl, out string expectedOrigin, out string expectedPath)
            || !TrySplit(location, out string origin, out string path)
            || !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(path, expectedPath, StringComparison.Ordinal))
        {
            return true;
        }

        string versioned = expectedPath + HistorySegment;
        return path.Length > versioned.Length
            && path.StartsWith(versioned, StringComparison.Ordinal)
            && path.AsSpan(versioned.Length).IndexOf('/') < 0;
    }

    // Splits "scheme://authority/path" into "scheme://authority" and "/path"; anything else is not absolute.
    private static bool TrySplit(string url, out string origin, out string path)
    {
        int scheme = url.IndexOf("://", StringComparison.Ordinal);
        int slash = scheme <= 0 ? -1 : url.IndexOf('/', scheme + 3, StringComparison.Ordinal);
        if (slash <= scheme + 3)
        {
            origin = path = string.Empty;
            return false;
        }

        origin = url[..slash];
        path = url[slash..];
        return true;
    }
}