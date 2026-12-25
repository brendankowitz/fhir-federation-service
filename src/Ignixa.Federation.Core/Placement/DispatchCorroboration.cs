namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The response content that a success status needs before <see cref="DispatchOutcomeClassifier"/> calls it Applied:
/// the <c>Location</c> of a create, or the per-entry outcomes of a whole transaction. A status alone does not show
/// that the create landed at the reserved identity or that every frozen entry succeeded.
/// </summary>
internal sealed class DispatchCorroboration
{
    private readonly QualifiedIdentity? _reserved;
    private readonly string? _location;
    private readonly int _frozenEntryCount;
    private readonly DispatchFact?[] _entryOutcomes = [];

    private DispatchCorroboration(QualifiedIdentity reserved, string? location)
    {
        _reserved = reserved;
        _location = location;
    }

    private DispatchCorroboration(int frozenEntryCount, DispatchFact?[] entryOutcomes)
    {
        _frozenEntryCount = frozenEntryCount;
        _entryOutcomes = entryOutcomes;
    }

    /// <summary>Corroborates a create response with the <c>Location</c> it returned.</summary>
    /// <param name="reserved">The identity reserved for the create.</param>
    /// <param name="location">The response <c>Location</c>, or null when the response had none.</param>
    /// <returns>The corroboration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reserved"/> is null.</exception>
    internal static DispatchCorroboration Created(QualifiedIdentity reserved, string? location) =>
        new(reserved ?? throw new ArgumentNullException(nameof(reserved)), location);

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
    /// Gets whether the <c>Location</c> path names the reserved type and id, as <c>…/{type}/{id}</c> or
    /// <c>…/{type}/{id}/_history/{vid}</c>, compared ordinally. The shard and base URL are checked by the unit.
    /// </summary>
    internal bool NamesReservedIdentity
    {
        get
        {
            if (_reserved is null || string.IsNullOrEmpty(_location))
            {
                return false;
            }

            string[] segments = PathOf(_location).Split('/');
            int idIndex = segments.Length >= 4 && segments[^2] == "_history" ? segments.Length - 3 : segments.Length - 1;
            return idIndex >= 1
                && string.Equals(segments[idIndex - 1], _reserved.Type.Value, StringComparison.Ordinal)
                && string.Equals(segments[idIndex], _reserved.Id.Value, StringComparison.Ordinal);
        }
    }

    /// <summary>Gets whether every frozen entry has exactly one Applied outcome.</summary>
    internal bool EveryFrozenEntryApplied =>
        _frozenEntryCount > 0
        && _entryOutcomes.Length == _frozenEntryCount
        && Array.TrueForAll(_entryOutcomes, outcome => outcome == DispatchFact.Applied);

    // Not System.Uri: it normalizes "." and ".." segments, which are valid FHIR ids.
    private static string PathOf(string location)
    {
        int end = location.IndexOfAny(['?', '#']);
        string withoutQuery = end < 0 ? location : location[..end];
        int scheme = withoutQuery.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return withoutQuery;
        }

        int authority = scheme + 3;
        int path = withoutQuery.AsSpan(authority).IndexOf('/');
        return path < 0 ? string.Empty : withoutQuery[(authority + path)..];
    }
}
