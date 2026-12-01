using System.Diagnostics;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Execution.References;

/// <summary>Executes the reverse include searches of one emitted search page (design spec §7.6, §7.8, §8).</summary>
public sealed class RevIncludePageExecutor
{
    private readonly IShardClient _client;
    private readonly ShardRegistry _registry;
    private readonly IFederationSearchSpecification _specification;
    private readonly int _maxParallelFetches;
    private readonly Func<ShardSearchRequest, bool> _fits;

    /// <summary>Initializes a new instance of the <see cref="RevIncludePageExecutor"/> class.</summary>
    /// <param name="client">The client that calls shards.</param>
    /// <param name="registry">The registry every executed plan must have been planned against.</param>
    /// <param name="specification">The search specification for this view.</param>
    /// <param name="maxParallelFetches">The most shard calls one execution runs at once.</param>
    /// <param name="fits">
    /// Trusted, synchronous and free of side effects: whether a completed request, measured exactly as the transport sends it
    /// to its shard of <paramref name="registry"/>, is within that shard's request ceiling.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/>, <paramref name="registry"/> or <paramref name="fits"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxParallelFetches"/> is less than 1.</exception>
    public RevIncludePageExecutor(IShardClient client, ShardRegistry registry, IFederationSearchSpecification specification, int maxParallelFetches, Func<ShardSearchRequest, bool> fits)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(fits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelFetches, 1);
        _client = client;
        _registry = registry;
        _specification = specification;
        _maxParallelFetches = maxParallelFetches;
        _fits = fits;
    }

    /// <summary>
    /// Executes the reverse includes of <paramref name="plan"/> for one emitted page. Every authorized reverse include
    /// searches every shard for sources that reference the page's matches; all its requests are compiled and checked
    /// against their shard's request ceiling before any shard is called. The result is complete or the call fails: no
    /// partial includes are ever returned.
    /// </summary>
    /// <param name="plan">A plan from a planner over this executor's registry.</param>
    /// <param name="emittedMatches">The matches the page emitted, all of the plan's type and on registered shards.</param>
    /// <param name="readableTypes">
    /// The types the caller may read. The plan's type must be one; a reverse include whose source type is not is skipped
    /// and reported as <see cref="RevIncludePage.OmittedUnauthorized"/>.
    /// </param>
    /// <param name="includeLimit">The most distinct resources to include.</param>
    /// <param name="remainingFetches">
    /// The shard calls the request may still start. A first page of every authorized reverse include on every shard is
    /// mandatory, so a cursor is followed only while those calls stay reserved.
    /// </param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The includes, and the shard calls they started.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/>, <paramref name="emittedMatches"/> or <paramref name="readableTypes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="plan"/> was planned against another registry; a match is <see langword="null"/>, of another type or
    /// on an unregistered shard; or a count-only plan has matches.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="includeLimit"/> or <paramref name="remainingFetches"/> is negative.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller may not read the plan's type.</exception>
    /// <exception cref="RevIncludeCompilationException">A reverse include cannot be searched within a shard's certification or request ceiling.</exception>
    /// <exception cref="FetchBudgetExhaustedException">The mandatory first pages, or a cursor still needed, exceed <paramref name="remainingFetches"/>.</exception>
    /// <exception cref="ShardFailureException">A needed shard call failed, timed out or broke the shard contract; the lowest shard ordinal of a batch wins.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<RevIncludePage> ExecuteAsync(
        QueryPlan plan,
        IReadOnlyList<ShardEntry> emittedMatches,
        IReadOnlySet<ResourceType> readableTypes,
        int includeLimit,
        int remainingFetches,
        CancellationToken cancellationToken) =>
        ExecuteAsync(plan, emittedMatches, readableTypes, includeLimit, [], false, remainingFetches, cancellationToken);

    /// <summary>
    /// Executes the reverse includes of <paramref name="plan"/> for one emitted page under a cap the page shares with
    /// includes an earlier stage already kept. It searches exactly as the overload without them does, but those includes
    /// fill part of <paramref name="includeLimit"/>: a reverse include of the same key and version is a duplicate that is
    /// neither returned nor counted, and only a further distinct one proves the shared cap exceeded. Once it is proved,
    /// here or by the earlier stage, no further cursor is followed, while the mandatory first pages are still all sent and
    /// validated. Only when <paramref name="retained"/> is not empty and no room is left, every remaining first page of
    /// every reverse include is sent, validated and checked for a further distinct include before any cursor is followed;
    /// cursors are then followed in order only while none has proved it. With nothing retained, or while room remains,
    /// cursors are followed in order as a reverse-only search does. Filling the cap exactly proves nothing.
    /// </summary>
    /// <param name="plan">A plan from a planner over this executor's registry.</param>
    /// <param name="emittedMatches">The matches the page emitted, all of the plan's type and on registered shards.</param>
    /// <param name="readableTypes">
    /// The types the caller may read. The plan's type must be one; a reverse include whose source type is not is skipped
    /// and reported as <see cref="RevIncludePage.OmittedUnauthorized"/>.
    /// </param>
    /// <param name="includeLimit">The most distinct resources the whole page may include, <paramref name="retained"/> among them.</param>
    /// <param name="retained">
    /// The includes the page already keeps, none of them a match of the page; distinct by key and version, at most
    /// <paramref name="includeLimit"/>. When they fill the cap, any further distinct reverse include proves it exceeded.
    /// </param>
    /// <param name="overflowed">
    /// Whether the earlier stage already met a distinct include beyond the cap, which requires <paramref name="retained"/>
    /// to fill it. Then nothing is included and no cursor is followed, and the result is truncated.
    /// </param>
    /// <param name="remainingFetches">
    /// The shard calls the request may still start. A first page of every authorized reverse include on every shard is
    /// mandatory, so a cursor is followed only while those calls stay reserved.
    /// </param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The includes beyond <paramref name="retained"/>, and the shard calls they started.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="plan"/>, <paramref name="emittedMatches"/>, <paramref name="readableTypes"/> or <paramref name="retained"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="plan"/> was planned against another registry; a match is <see langword="null"/>, of another type or
    /// on an unregistered shard; a count-only plan has matches; a retained include is <see langword="null"/> or a match of
    /// the page; more distinct includes are retained than <paramref name="includeLimit"/>; or <paramref name="overflowed"/>
    /// is set while the retained includes do not fill the cap.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="includeLimit"/> or <paramref name="remainingFetches"/> is negative.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller may not read the plan's type.</exception>
    /// <exception cref="RevIncludeCompilationException">A reverse include cannot be searched within a shard's certification or request ceiling.</exception>
    /// <exception cref="FetchBudgetExhaustedException">The mandatory first pages, or a cursor still needed, exceed <paramref name="remainingFetches"/>.</exception>
    /// <exception cref="ShardFailureException">A needed shard call failed, timed out or broke the shard contract; the lowest shard ordinal of a batch wins.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<RevIncludePage> ExecuteAsync(
        QueryPlan plan,
        IReadOnlyList<ShardEntry> emittedMatches,
        IReadOnlySet<ResourceType> readableTypes,
        int includeLimit,
        IReadOnlyList<ShardEntry> retained,
        bool overflowed,
        int remainingFetches,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(emittedMatches);
        ArgumentNullException.ThrowIfNull(readableTypes);
        ArgumentNullException.ThrowIfNull(retained);
        if (!ReferenceEquals(plan.Registry, _registry) || !ReferenceEquals(plan.Specification, _specification))
        {
            throw new ArgumentException("The plan was not planned against this executor's federation view.", nameof(plan));
        }

        foreach (ShardEntry? match in emittedMatches)
        {
            if (match is null || match.Key.Type != plan.Type || !_registry.TryGetById(match.Key.Shard, out _))
            {
                throw new ArgumentException("Every match must be a resource of the plan's type on a registered shard.", nameof(emittedMatches));
            }
        }

        ArgumentOutOfRangeException.ThrowIfNegative(includeLimit);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingFetches);

        HashSet<ResourceKey> matchKeys = [.. emittedMatches.Select(match => match.Key)];
        HashSet<(ResourceKey Key, string? VersionId)> kept = [];
        foreach (ShardEntry? include in retained)
        {
            if (include is null || matchKeys.Contains(include.Key))
            {
                throw new ArgumentException("Every retained include must be a resource that is not a match of the page.", nameof(retained));
            }

            kept.Add((include.Key, include.VersionId));
        }

        if (kept.Count > includeLimit)
        {
            throw new ArgumentException("The retained includes exceed the include limit.", nameof(retained));
        }

        if (overflowed && kept.Count != includeLimit)
        {
            throw new ArgumentException("An exceeded cap requires the retained includes to fill it.", nameof(overflowed));
        }

        // Generic on purpose: the message must not disclose which type or shard was refused.
        if (!readableTypes.Contains(plan.Type))
        {
            throw new UnauthorizedAccessException("The caller is not authorized for this search.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (plan.PageSize is not { } pageSize)
        {
            return emittedMatches.Count == 0
                ? new RevIncludePage([], false, overflowed, 0)
                : throw new ArgumentException("A count-only plan emits no matches.", nameof(emittedMatches));
        }

        bool omitted = false;
        var authorized = new List<PlannedOccurrence>();
        foreach (PlannedOccurrence occurrence in plan.Occurrences)
        {
            if (occurrence.Kind != OccurrenceKind.RevInclude)
            {
                continue;
            }

            if (readableTypes.Contains(occurrence.Hop!.Path.Source))
            {
                authorized.Add(occurrence);
            }
            else
            {
                omitted = true;
            }
        }

        if (matchKeys.Count == 0 || authorized.Count == 0)
        {
            return new RevIncludePage([], omitted, overflowed, 0);
        }

        if ((long)authorized.Count * _registry.Shards.Count > remainingFetches)
        {
            throw new FetchBudgetExhaustedException(remainingFetches);
        }

        ShardId[] owners = [.. _registry.Shards.Select(shard => shard.Id)];
        var firstPages = new List<IReadOnlyList<FirstPage>>(authorized.Count);
        foreach (PlannedOccurrence occurrence in authorized)
        {
            cancellationToken.ThrowIfCancellationRequested();
            firstPages.Add(
            [
                .. RevIncludeQueryCompiler.Compile(plan, occurrence, matchKeys, owners, pageSize, _fits)
                    .Select(request => new FirstPage(new ShardStream(request, Owner(request.Shard)), request)),
            ]);
        }

        // No speculation: the first-page batches bound the overlap themselves.
        var scheduler = new FetchScheduler(_client, remainingFetches, maxParallelFetches: 1, cancellationToken);
        var traversal = new Traversal(scheduler, matchKeys, kept, includeLimit - kept.Count, overflowed, remainingFetches, firstPages.Sum(pages => pages.Count));
        await using (scheduler)
        {
            try
            {
                foreach (IReadOnlyList<FirstPage> occurrence in firstPages)
                {
                    foreach (FirstPage[] batch in occurrence.Chunk(_maxParallelFetches))
                    {
                        await traversal.RunBatchAsync(batch, cancellationToken);
                    }
                }

                await traversal.FollowDeferredAsync(cancellationToken);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // A failure that raced the caller's cancellation, a contract violation included, yields to it.
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new RevIncludePage(traversal.Includes, omitted, traversal.Truncated, scheduler.Started);
    }

    private ShardDescriptor Owner(ShardId shard) =>
        _registry.TryGetById(shard, out ShardDescriptor? owner)
            ? owner
            : throw new UnreachableException("The compiler addresses only the registry's shards.");

    /// <summary>A compiled first-page request, sent exactly as fitted, and the stream it starts.</summary>
    private sealed record FirstPage(ShardStream Stream, ShardSearchRequest Request);

    /// <summary>
    /// The ordered traversal of one execution: it runs the first-page batches in turn, and collects distinct eligible
    /// includes until one more than the room left beside the retained includes would hold is seen. Used by one caller at a time.
    /// </summary>
    /// <param name="scheduler">The execution's scheduler, which counts every started call.</param>
    /// <param name="emitted">The keys of the page's matches, never included.</param>
    /// <param name="retained">
    /// The includes an earlier stage kept, by key and version: duplicates, neither taken nor counted. When there are any and
    /// no room is left, cursors wait until every first page is taken, so a distinct entry on any of them settles the overflow
    /// without a follow.
    /// </param>
    /// <param name="room">The distinct includes this traversal may still take; zero leaves room for none.</param>
    /// <param name="overflowed">Whether the shared cap is already proved exceeded, so nothing is taken or followed.</param>
    /// <param name="allowance">The shard calls the execution may start in all.</param>
    /// <param name="firstPages">The mandatory first pages, all unstarted.</param>
    private sealed class Traversal(
        FetchScheduler scheduler,
        HashSet<ResourceKey> emitted,
        HashSet<(ResourceKey Key, string? VersionId)> retained,
        int room,
        bool overflowed,
        int allowance,
        int firstPages)
    {
        private static readonly IReadOnlySet<ShardCursor> NoneRedeemed = new HashSet<ShardCursor>();

        private readonly HashSet<(ResourceKey Key, string? VersionId)> _seen = retained;
        private readonly bool _shared = retained.Count != 0;
        private readonly List<ShardEntry> _includes = [];
        private readonly List<DeferredFollow> _deferred = [];
        private int _unstartedFirstPages = firstPages;

        public IReadOnlyList<ShardEntry> Includes => _includes.AsReadOnly();

        /// <summary>Gets a value indicating whether a distinct eligible resource beyond the shared cap was seen, here or by the earlier stage.</summary>
        public bool Truncated { get; private set; } = overflowed;

        /// <summary>
        /// Starts first pages of <paramref name="batch"/> in order until cancelled, joins all started calls, then validates in
        /// ordinal order before taking any entry. Once truncated, first pages are still searched and validated, as they are
        /// mandatory, but neither taken nor followed.
        /// </summary>
        public async Task RunBatchAsync(FirstPage[] batch, CancellationToken cancellationToken)
        {
            var searches = new List<Task<ShardPage>>(batch.Length);
            foreach (FirstPage first in batch)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                searches.Add(scheduler.SearchAsync(first.Request));
            }

            _unstartedFirstPages -= searches.Count;
            await ((Task)Task.WhenAll(searches)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();

            var pages = new ShardPage[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                pages[i] = await searches[i];
                batch[i].Stream.Validate(pages[i], NoneRedeemed);
            }

            for (int i = 0; i < batch.Length && !Truncated; i++)
            {
                await DrainAsync(batch[i].Stream, pages[i], [], deferWhenFull: true, cancellationToken);
            }
        }

        /// <summary>
        /// Follows, in stream order, the cursors deferred while every first page was taken, until the includes are truncated.
        /// Call once, after the last first-page batch.
        /// </summary>
        public async Task FollowDeferredAsync(CancellationToken cancellationToken)
        {
            foreach (DeferredFollow deferred in _deferred)
            {
                if (Truncated)
                {
                    return;
                }

                ShardPage page = await FollowAsync(deferred.Stream, deferred.Next, deferred.Redeemed, cancellationToken);
                await DrainAsync(deferred.Stream, page, deferred.Redeemed, deferWhenFull: false, cancellationToken);
            }
        }

        /// <summary>
        /// Takes a validated page and follows its cursors until the stream ends or the includes are truncated. With
        /// <paramref name="deferWhenFull"/>, a shared cap with no room left defers the next cursor instead: nothing more can
        /// be taken, so only truncation is still open, and any remaining first page, mandatory anyway, may settle it.
        /// A reverse-only execution, with nothing retained, keeps its ordered call sequence; while room remains a follow
        /// can change what is kept, so it is not deferred.
        /// </summary>
        /// <param name="stream">The stream <paramref name="page"/> belongs to.</param>
        /// <param name="page">The stream's latest validated page.</param>
        /// <param name="redeemed">The stream's cursors redeemed so far.</param>
        /// <param name="deferWhenFull">Whether first pages remain to be taken, so a follow with no room left can wait.</param>
        /// <param name="cancellationToken">The caller's token.</param>
        private async Task DrainAsync(
            ShardStream stream, ShardPage page, HashSet<ShardCursor> redeemed, bool deferWhenFull, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Take(page);
                if (Truncated || page.Next is not { } next)
                {
                    return;
                }

                if (deferWhenFull && _shared && _includes.Count == room)
                {
                    // Room never grows again, so every later stream defers too and the list stays in stream order.
                    _deferred.Add(new DeferredFollow(stream, next, redeemed));
                    return;
                }

                page = await FollowAsync(stream, next, redeemed, cancellationToken);
            }
        }

        /// <summary>
        /// Redeems <paramref name="next"/> and validates its response. The cursor is remembered before its response is
        /// validated, so a replayed cursor is a contract violation.
        /// </summary>
        private async Task<ShardPage> FollowAsync(ShardStream stream, ShardCursor next, HashSet<ShardCursor> redeemed, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A follow that would leave a mandatory first page unaffordable cannot lead to a result: fail unsent.
            if ((long)scheduler.Started + _unstartedFirstPages + 1 > allowance)
            {
                throw new FetchBudgetExhaustedException(allowance);
            }

            redeemed.Add(next);
            ShardPage page = await scheduler.ContinueAsync(next);
            stream.Validate(page, redeemed);
            return page;
        }

        /// <summary>
        /// Adds each distinct entry by key and version, a page match or a retained include excepted, while there is room.
        /// The first copy wins. A distinct entry with no room left proves truncation.
        /// </summary>
        private void Take(ShardPage page)
        {
            foreach (ShardEntry entry in page.Entries)
            {
                if (!IsNew(entry))
                {
                    continue;
                }

                if (_includes.Count == room)
                {
                    Truncated = true;
                    return;
                }

                _seen.Add((entry.Key, entry.VersionId));
                _includes.Add(entry);
            }
        }

        private bool IsNew(ShardEntry entry) => !emitted.Contains(entry.Key) && !_seen.Contains((entry.Key, entry.VersionId));

        /// <summary>A stream's next cursor, not yet redeemed, and the cursors it already redeemed; never a page payload.</summary>
        private sealed record DeferredFollow(ShardStream Stream, ShardCursor Next, HashSet<ShardCursor> Redeemed);
    }
}
