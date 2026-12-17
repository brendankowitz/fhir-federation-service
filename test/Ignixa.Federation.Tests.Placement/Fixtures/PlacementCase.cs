using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>The observable surface a case exercises and a finding is reported under.</summary>
internal enum Surface
{
    Search,
    Chain,
    Include,
    RevInclude,
    Count,
}

/// <summary>Which live gateway a case runs on: the public membership, or one that wrongly registers the stage.</summary>
internal enum Host
{
    Public,
    Leak,
}

internal enum CountForm
{
    /// <summary>No total is requested; a page must not carry one.</summary>
    None,

    /// <summary><c>_count=0</c> or <c>_summary=count</c>: one page with a total and no entries.</summary>
    CountOnly,

    /// <summary><c>_total=accurate|estimate</c>: an exact total on every page beside the full rows.</summary>
    Total,
}

/// <summary>A match and one resource it includes (forward) or that references it (reverse).</summary>
internal sealed record IncludeEdge(ResourceKey Match, ResourceKey Target);

/// <summary>
/// The pinned authoritative answer: match identities and, for inclusion cases, every edge from a match. Both lists are
/// copied at construction, so a caller that keeps and later mutates its own lists cannot change a validated case.
/// </summary>
internal sealed record ExpectedAnswer
{
    public ExpectedAnswer(IEnumerable<ResourceKey> matches, IEnumerable<IncludeEdge> edges)
    {
        Matches = [.. matches];
        Edges = [.. edges];
    }

    public IReadOnlyList<ResourceKey> Matches { get; }

    public IReadOnlyList<IncludeEdge> Edges { get; }
}

/// <summary>A live request that must be refused with exactly this OperationOutcome status and code, before any shard send.</summary>
internal sealed record RefusalCase(string Id, string Request, int Status, string Code);

/// <summary>
/// One fixed case: a query judged against one snapshot for its whole walk, with an explicitly pinned answer.
/// The surface, count form and page size follow from the query, so they cannot disagree with it.
/// </summary>
internal sealed class PlacementCase
{
    // The stock LimitOptions.DefaultPageSize (src/Ignixa.Federation.Core/Configuration/LimitOptions.cs:7); no fixture host overrides it.
    private const int StockDefaultPageSize = 20;

    private readonly string _selection;
    /// <param name="expectedFindings">The findings a correct judgement of the case's live host reports, in detector order; empty for a positive case.</param>
    /// <param name="companion">The row walk a count-only case is judged with, since a missing row and a leaked one can cancel in a total.</param>
    /// <exception cref="ArgumentException">
    /// The query is outside the resolver grammar or carries an unsupported result control, or the pinned answer
    /// disagrees with <see cref="SeedResolver"/> over the snapshot's live projection.
    /// </exception>
    public PlacementCase(
        string id,
        Host host,
        string query,
        PlacementSnapshot snapshot,
        ExpectedAnswer expected,
        IReadOnlyList<Finding> expectedFindings,
        PlacementCase? companion)
    {
        Id = id;
        Host = host;
        Query = query;
        Snapshot = snapshot;
        Expected = expected;
        ExpectedFindings = [.. expectedFindings];
        Companion = companion;

        string[] parts = query.Split('?', 2);
        var predicate = new List<string>();
        bool countOnly = false;
        bool total = false;
        foreach (string parameter in parts.Length == 2 ? parts[1].Split('&') : [])
        {
            switch (parameter)
            {
                case "_summary=count":
                    countOnly = true;
                    break;
                case "_total=none":
                    break;
                case "_total=accurate" or "_total=estimate":
                    total = true;
                    break;
                case "_count=0":
                    countOnly = true;
                    predicate.Add(parameter);
                    break;
                case var other when other.StartsWith("_summary=", StringComparison.Ordinal) || other.StartsWith("_total=", StringComparison.Ordinal):
                    throw new ArgumentException($"Case '{id}' uses unsupported result control '{other}'.", nameof(query));
                default:
                    predicate.Add(parameter);
                    break;
            }
        }

        // Count-only is one plan whatever its position (spec §7.2): an ordinary _total beside it asks for nothing more.
        CountForm = countOnly ? CountForm.CountOnly : total ? CountForm.Total : CountForm.None;

        // The resolver parses the predicate only; result controls change the shape of the answer, not its members.
        SeedQuery parsed = SeedQuery.Parse(parts[0] + "?" + string.Join("&", predicate));
        ResourceType = parsed.ResourceType;
        PageSize = parsed.Count ?? StockDefaultPageSize;
        RowSurface = parsed.Inclusion == SeedInclusion.Forward ? Surface.Include
            : parsed.Inclusion == SeedInclusion.Reverse ? Surface.RevInclude
            : parsed.Chained ? Surface.Chain
            : Surface.Search;
        Surface = CountForm != CountForm.None ? Surface.Count : RowSurface;

        // The predicate a companion must share: the selection itself, without the paging and result controls.
        _selection = parts[0] + "?" + string.Join("&", predicate.Where(parameter => !parameter.StartsWith("_count=", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        RequirePairing(companion);

        SeedAnswer answer = new SeedResolver(snapshot.AuthoritativeSeeds(), snapshot.Bases, shardLocal: false).Resolve(parsed);
        string[] resolvedMatches = [.. answer.Matches.Select(url => snapshot.Resolve(url)!.ToString()).Order(StringComparer.Ordinal)];
        string[] pinnedMatches = [.. expected.Matches.Select(key => key.ToString()).Order(StringComparer.Ordinal)];
        string[] resolvedEdges =
        [
            .. answer.IncludeRelations
                .SelectMany(relation => relation.Value.Select(target => $"{snapshot.Resolve(relation.Key)} -> {snapshot.Resolve(target)}"))
                .Order(StringComparer.Ordinal),
        ];
        string[] pinnedEdges = [.. expected.Edges.Select(edge => $"{edge.Match} -> {edge.Target}").Order(StringComparer.Ordinal)];
        if (!resolvedMatches.SequenceEqual(pinnedMatches, StringComparer.Ordinal) || !resolvedEdges.SequenceEqual(pinnedEdges, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"Case '{id}' pins matches [{string.Join(", ", pinnedMatches)}] and edges [{string.Join(", ", pinnedEdges)}], "
                + $"but the resolver answers [{string.Join(", ", resolvedMatches)}] and [{string.Join(", ", resolvedEdges)}].",
                nameof(expected));
        }
    }

    public string Id { get; }

    public Host Host { get; }

    /// <summary>Gets the search, relative to the gateway root, exactly as sent.</summary>
    public string Query { get; }

    public PlacementSnapshot Snapshot { get; }

    public ExpectedAnswer Expected { get; }

    public IReadOnlyList<Finding> ExpectedFindings { get; }

    public PlacementCase? Companion { get; }

    /// <summary>Gets the surface the case is reported under: <see cref="Surface.Count"/> whenever a total is requested, otherwise <see cref="RowSurface"/>.</summary>
    public Surface Surface { get; }

    /// <summary>
    /// Gets the surface the rows are judged under, whatever the count form: <see cref="Surface.Include"/> or
    /// <see cref="Surface.RevInclude"/> exactly when the query requests inclusion, so per-page edges are checked on a
    /// total-bearing walk too and an include on any other walk is refused.
    /// </summary>
    public Surface RowSurface { get; }

    public CountForm CountForm { get; }

    public string ResourceType { get; }

    /// <summary>
    /// Gets the effective page size: the requested <c>_count</c>, else the gateway's stock default. Every nonterminal page
    /// carries exactly this many matches and the last at most this many, so a short page cannot pass as a full one.
    /// </summary>
    public int PageSize { get; }

    /// <summary>Gets the path a live run sends with <c>GetAsync</c>.</summary>
    public string Request => "/" + Query;

    /// <summary>Gets the authoritative predicate cardinality a total must equal.</summary>
    public int ExpectedTotal => Expected.Matches.Count;

    // A count-only answer has no rows, so a missing row and a leaked one cancel in its total; only a row walk of the
    // same selection, over the same snapshot on the same host, can expose them.
    private void RequirePairing(PlacementCase? companion)
    {
        if (CountForm != CountForm.CountOnly)
        {
            if (companion is not null)
            {
                throw new ArgumentException($"Case '{Id}' is not count-only, so it pairs with no companion.", nameof(companion));
            }

            return;
        }

        if (companion is null)
        {
            throw new ArgumentException($"Count-only case '{Id}' has no companion row walk.", nameof(companion));
        }

        string? mismatch =
            companion.CountForm != CountForm.None ? "is not a row walk"
            : !ReferenceEquals(companion.Snapshot, Snapshot) ? "runs over another snapshot"
            : companion.Host != Host ? "runs on another host"
            : companion._selection != _selection ? "selects by another predicate"
            : null;
        if (mismatch is not null)
        {
            throw new ArgumentException($"Count-only case '{Id}': companion '{companion.Id}' {mismatch}.", nameof(companion));
        }
    }
}
