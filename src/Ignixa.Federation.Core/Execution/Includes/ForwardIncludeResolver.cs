using System.Diagnostics;
using Ignixa.FhirPath.Expressions;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Execution.Includes;

/// <summary>
/// Resolves one page's forward includes (design spec §7.6): reads each planned include's references from the page's
/// matches, routes them to their owning shards, and fetches each shard's targets of one type with one <c>_id</c> search.
/// </summary>
/// <remarks>
/// <para>
/// Only the emitted matches are read, so a reference in lookahead the page did not emit is never fetched. Targets are
/// identified by shard, type and id; the same relative id from two shards is two targets. Target groups are fetched one at
/// a time, in the order their first reference was found (match order, then include order, then expression order), and
/// each keeps its backend's page and entry order.
/// </para>
/// <para>
/// A target whose shard, type and id is a match on the page is never requested, so a match is never repeated as an
/// include, even when a read would return a newer version; a page whose only targets are matches makes no call. A backend
/// row for a match key is therefore an unrequested row and breaks the shard contract. Other included resources are
/// emitted once per resource key and version. The page's includes stop at the limit: only a further distinct, validated
/// resource proves the limit was exceeded and adds <see cref="IncludeOutcomeKind.Truncated"/>. A versioned reference,
/// including one to a match, adds <see cref="IncludeOutcomeKind.VersionedReference"/>; a fetched target is read at its
/// current version. Shard faults, contract violations and budget exhaustion fail the call; they are never outcomes.
/// </para>
/// <para>
/// A group's <c>_id</c> list is a token OR list, so it is held to its owner's
/// <see cref="SearchCertification.MaxTokenAlternatives"/> as the hop recorded it (<see cref="ReferenceHop.MaxTokenAlternatives"/>):
/// a group of more ids is fetched as consecutive lists of at most that many, in discovery order (design spec §7.6). The
/// ids are distinct and <c>_id</c> matches by identity, so the lists select disjoint resources: fully drained, they hold
/// exactly the resources one list would. They are emitted in list order and then each backend's order, which need not be
/// the order one unsplit search returns, so under overflow the retained includes are the first in that order. Each list is
/// its own initial request with its own <c>next</c> chain, followed to its end before the next list is sent. No federation
/// continuation carries include state (includes are recomputed for every page), so splitting needs no cursor change.
/// </para>
/// <para>
/// Each reached list must fit one initial request. The host checks the final GET request-target or POST body, including
/// the clamped page size, before the resolver sends it.
/// </para>
/// <para>The resolver is stateless between calls and safe to share.</para>
/// </remarks>
public sealed class ForwardIncludeResolver
{
    private readonly IShardClient _client;
    private readonly ShardRegistry _registry;
    private readonly ReferenceClassifier _classifier;
    private readonly int _maxIncludesPerPage;
    private readonly IFederationSearchSpecification _specification;
    private readonly Func<ShardSearchRequest, bool> _fits;

    /// <summary>Initializes a new instance of the <see cref="ForwardIncludeResolver"/> class.</summary>
    /// <param name="client">The client that calls shards.</param>
    /// <param name="registry">The registry that routes references and holds each shard's backend profile.</param>
    /// <param name="maxIncludesPerPage">The most included resources one page holds.</param>
    /// <param name="specification">The federation view's search specification and schema.</param>
    /// <param name="fits">The host's side-effect-free size check for the exact initial request and its method.</param>
    /// <exception cref="ArgumentNullException">A required dependency is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxIncludesPerPage"/> is less than 1.</exception>
    public ForwardIncludeResolver(IShardClient client, ShardRegistry registry, int maxIncludesPerPage,
        IFederationSearchSpecification specification, Func<ShardSearchRequest, bool> fits)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(fits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIncludesPerPage, 1);
        _client = client;
        _registry = registry;
        _classifier = new ReferenceClassifier(registry);
        _maxIncludesPerPage = maxIncludesPerPage;
        _specification = specification;
        _fits = fits;
    }

    /// <summary>Resolves the forward includes of one page.</summary>
    /// <param name="matches">The page's emitted matches, in emission order.</param>
    /// <param name="forwardIncludes">The plan's forward includes, in query order.</param>
    /// <param name="authorizedTypes">
    /// The types the caller may read. An include whose target type is not here is reported as
    /// <see cref="IncludeOutcomeKind.UnauthorizedType"/> and never evaluated.
    /// </param>
    /// <param name="fetchBudget">
    /// The most shard calls the includes may start, each initial search and each <c>next</c> follow. Zero is valid when no
    /// call is needed.
    /// </param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The included resources, the outcomes to report and the calls started.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="matches"/>, <paramref name="forwardIncludes"/> or <paramref name="authorizedTypes"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="matches"/> holds <see langword="null"/>, or <paramref name="forwardIncludes"/> holds an occurrence that
    /// is not a planned forward include from this view. Thrown before any shard call.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fetchBudget"/> is negative.</exception>
    /// <exception cref="ShardFailureException">
    /// A match is not a valid resource of its key's type (its body cannot be read wherever the expression reads it, or a
    /// <c>Reference.reference</c> the expression returns that is not a single JSON string), or a target shard failed,
    /// timed out or broke the shard contract: a row it was not asked for, a duplicate on one page, or a <c>next</c> chain
    /// that repeats or cycles.
    /// </exception>
    /// <exception cref="FetchBudgetExhaustedException">The includes need a shard call beyond <paramref name="fetchBudget"/>.</exception>
    /// <exception cref="ForwardIncludeRequestTooLargeException">A reached group's initial request does not fit; no partial result is returned.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<IncludeResult> ResolveAsync(
        IReadOnlyList<ShardEntry> matches,
        IReadOnlyList<PlannedOccurrence> forwardIncludes,
        IReadOnlySet<ResourceType> authorizedTypes,
        int fetchBudget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(authorizedTypes);
        ArgumentOutOfRangeException.ThrowIfNegative(fetchBudget);
        ReferenceHop[] hops = HopsOf(forwardIncludes);
        if (matches.Any(match => match is null))
        {
            throw new ArgumentException("Matches must not contain null.", nameof(matches));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var outcomes = new List<IncludeOutcome>();
        var authorized = new List<ReferenceHop>(hops.Length);
        foreach (ReferenceHop hop in hops)
        {
            if (authorizedTypes.Contains(hop.Path.Target))
            {
                authorized.Add(hop);
            }
            else
            {
                Report(outcomes, IncludeOutcomeKind.UnauthorizedType, hop.Path);
            }
        }

        List<TargetGroup> groups = Discover(matches, authorized, outcomes, cancellationToken);

        var includes = new List<ShardEntry>();
        bool truncated = false;
        var scheduler = new FetchScheduler(_client, fetchBudget, 1, cancellationToken);
        await using (scheduler)
        {
            // Matches are never requested, so this only dedupes includes: one key may recur across a group's backend pages.
            var emitted = new HashSet<(ResourceKey, string?)>();
            foreach (TargetGroup group in groups)
            {
                if (await FetchAsync(group, includes, emitted, scheduler, cancellationToken))
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (truncated)
        {
            Report(outcomes, IncludeOutcomeKind.Truncated, null);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Read after the join, like the page executor, so the count is final.
        return new IncludeResult(includes.AsReadOnly(), outcomes.AsReadOnly(), scheduler.Started);
    }

    private ReferenceHop[] HopsOf(IReadOnlyList<PlannedOccurrence> forwardIncludes)
    {
        ArgumentNullException.ThrowIfNull(forwardIncludes);
        var hops = new ReferenceHop[forwardIncludes.Count];
        for (int i = 0; i < hops.Length; i++)
        {
            hops[i] = forwardIncludes[i] is { Kind: OccurrenceKind.Include, Hop: { } hop } occurrence
                && ReferenceEquals(occurrence.Specification, _specification)
                ? hop
                : throw new ArgumentException("Every occurrence must be a planned forward include from this view.", nameof(forwardIncludes));
        }

        return hops;
    }

    private static void Report(List<IncludeOutcome> outcomes, IncludeOutcomeKind kind, ReferencePath? path)
    {
        if (!outcomes.Exists(outcome => outcome.Kind == kind && outcome.Path == path))
        {
            outcomes.Add(new IncludeOutcome(kind, path));
        }
    }

    /// <summary>
    /// Reads every authorized include's references from the matches of its source type and groups the routable ones of
    /// its target type by owning shard and type, in first-discovery order, each target once. A target that is itself a
    /// match is left out, so a group exists only when it has a target to request. Each include's expression is parsed
    /// once, not once per match.
    /// </summary>
    private List<TargetGroup> Discover(
        IReadOnlyList<ShardEntry> matches,
        List<ReferenceHop> hops,
        List<IncludeOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        var parsed = new (ReferenceHop Hop, Expression Expression)[hops.Count];
        for (int i = 0; i < parsed.Length; i++)
        {
            parsed[i] = (hops[i], IncludeReferenceExtractor.ParseExpression(hops[i]));
        }

        var matchKeys = new HashSet<ResourceKey>(matches.Select(match => match.Key));
        var groups = new List<TargetGroup>();
        var byTarget = new Dictionary<(ShardId, ResourceType), TargetGroup>();
        foreach (ShardEntry match in matches)
        {
            foreach ((ReferenceHop hop, Expression expression) in parsed)
            {
                if (match.Key.Type != hop.Path.Source)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                foreach (string literal in IncludeReferenceExtractor.Extract(match, expression, _specification.Schema))
                {
                    ReferenceClassification classification = _classifier.Classify(match.Key.Shard, literal);
                    if (classification is not { Kind: ReferenceKind.Relative or ReferenceKind.KnownAbsolute, Target: { } target }
                        || target.Type != hop.Path.Target)
                    {
                        continue;
                    }

                    if (classification.Version is not null)
                    {
                        Report(outcomes, IncludeOutcomeKind.VersionedReference, hop.Path);
                    }

                    // A match is the current resource of its key on this page (spec §4.1, §7.6), whatever a read returns now.
                    if (matchKeys.Contains(target))
                    {
                        continue;
                    }

                    if (!byTarget.TryGetValue((target.Shard, target.Type), out TargetGroup? group))
                    {
                        group = new TargetGroup(target.Shard, target.Type);
                        byTarget.Add((target.Shard, target.Type), group);
                        groups.Add(group);
                    }

                    if (hop.MaxTokenAlternatives.TryGetValue(target.Shard, out int bound))
                    {
                        group.Bound(bound);
                    }

                    group.Add(target.Id);
                }
            }
        }

        return groups;
    }

    /// <summary>
    /// Fetches one group's targets into <paramref name="includes"/>, list by list, each following <c>next</c> until the
    /// backend is exhausted or a distinct resource beyond the limit proves overflow; no later list is measured or sent then.
    /// </summary>
    /// <returns><see langword="true"/> when the page's includes overflowed.</returns>
    private async Task<bool> FetchAsync(
        TargetGroup group,
        List<ShardEntry> includes,
        HashSet<(ResourceKey, string?)> emitted,
        FetchScheduler scheduler,
        CancellationToken cancellationToken)
    {
        ShardDescriptor descriptor = _registry.TryGetById(group.Shard, out ShardDescriptor? found)
            ? found
            : throw new UnreachableException("The classifier routes only to registered shards.");
        foreach (ResourceId[] list in group.Lists())
        {
            if (await FetchListAsync(group, descriptor, list, includes, emitted, scheduler, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Fetches one <c>_id</c> list of a group into <paramref name="includes"/>.</summary>
    /// <returns><see langword="true"/> when the page's includes overflowed.</returns>
    private async Task<bool> FetchListAsync(
        TargetGroup group,
        ShardDescriptor descriptor,
        ResourceId[] list,
        List<ShardEntry> includes,
        HashSet<(ResourceKey, string?)> emitted,
        FetchScheduler scheduler,
        CancellationToken cancellationToken)
    {
        ShardSearchMethod method = descriptor.Profile.SupportsPostSearch ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get;
        var template = new ShardSearchRequest(
            group.Shard,
            group.Type,
            [new ParameterOccurrence("_id", string.Join(',', list))],
            list.Length,
            method);
        var stream = new ShardStream(template, descriptor);
        var requested = new HashSet<ResourceId>(list);

        // One more than the free slots, so a full answer can prove overflow; long, because the limit may be int.MaxValue.
        int wanted = (int)Math.Min(list.Length, (long)_maxIncludesPerPage - includes.Count + 1);
        ShardSearchRequest first = stream.FirstPage(wanted);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_fits(first))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ForwardIncludeRequestTooLargeException();
        }

        var redeemed = new HashSet<ShardCursor>();
        CursorCycleState cycle = CursorCycleState.Initial;
        ShardCursor? cursor = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ShardPage page = cursor is null ? await scheduler.SearchAsync(first) : await scheduler.ContinueAsync(cursor);

            // Validate the whole page before acting on any of it, so a bad row after the overflow witness still fails. A row
            // for a match was never requested, so it fails here too.
            stream.Validate(page, redeemed);
            if (!page.Entries.All(entry => requested.Contains(entry.Key.Id)))
            {
                throw new ShardFailureException(group.Shard, ShardFailureReason.ContractViolation, null);
            }

            foreach (ShardEntry entry in page.Entries)
            {
                if (!emitted.Add((entry.Key, entry.VersionId)))
                {
                    continue;
                }

                if (includes.Count == _maxIncludesPerPage)
                {
                    return true;
                }

                includes.Add(entry);
            }

            if (page.Next is null)
            {
                return false;
            }

            cycle = stream.Follow(cycle, page.Next);
            redeemed.Add(page.Next);
            cursor = page.Next;
        }
    }

    /// <summary>The distinct targets of one shard and type, in first-discovery order, and the owner's token bound.</summary>
    private sealed class TargetGroup(ShardId shard, ResourceType type)
    {
        private readonly List<ResourceId> _ids = [];
        private readonly HashSet<ResourceId> _requested = [];
        private int? _bound;

        public ShardId Shard { get; } = shard;

        public ResourceType Type { get; } = type;

        public void Add(ResourceId id)
        {
            if (_requested.Add(id))
            {
                _ids.Add(id);
            }
        }

        /// <summary>Records a token bound the owner certified; every hop records the same view's bound, and the smallest holds.</summary>
        public void Bound(int bound) => _bound = _bound is { } current ? Math.Min(current, bound) : bound;

        /// <summary>Gets the targets as consecutive <c>_id</c> lists of at most the bound, in discovery order; one list without a bound.</summary>
        public IEnumerable<ResourceId[]> Lists() => _ids.Chunk(_bound ?? _ids.Count);
    }
}
