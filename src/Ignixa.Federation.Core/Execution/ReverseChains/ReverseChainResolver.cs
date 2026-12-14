using System.Collections.Frozen;
using System.Runtime.ExceptionServices;
using Ignixa.FhirPath.Expressions;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Execution.ReverseChains;

/// <summary>Prepares targeted primary searches for depth-one reverse chains (design spec §7.5).</summary>
/// <remarks>
/// Each distributed clause independently witnesses physical target keys. Their intersection supplies the same
/// comma-separated alternatives to every replaced ordinal on an owner: combining identical lists with AND or OR
/// selects the same ids. No join on source-row identities or backend AND of different id lists is needed.
/// The sub-query requests full resources because a hop's FHIRPath need not depend on a single element.
/// Once every clause is witnessed, each generated primary and count request is measured with the host's transport
/// predicate in its selected method on every owning shard, before any of them is sent. One that does not fit refuses
/// the search as too costly; requests are never split, re-encoded, deduplicated or retried. Each owner's <c>_id</c> list
/// is a token OR list, so one longer than that owner's <see cref="SearchCertification.MaxTokenAlternatives"/> refuses the
/// search as too costly too, once the source-side sub-queries have run and before any primary or count request is
/// measured or sent: its length is known only then. Those sub-queries are the ones every distributed clause runs, charged
/// to the same fetch budget and deadlines. The plan's own token lists, each clause's terminal and the kept predicates, are
/// known before any call, so they are held to every registered shard's current bound before the first sub-query.
/// </remarks>
public sealed class ReverseChainResolver
{
    private static readonly TimeSpan MaxSubqueryTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    private readonly IShardClient _client;
    private readonly SearchCapabilities _capabilities;
    private readonly FederatedCountExecutor _counts;
    private readonly Func<ShardSearchRequest, bool> _fitsRequest;
    private readonly ReferenceClassifier _classifier;
    private readonly int _maxChainSourceRows;
    private readonly int _maxChainKeys;
    private readonly int _maxParallelCalls;
    private readonly TimeSpan _subqueryTimeout;

    /// <summary>Initializes a new instance of the <see cref="ReverseChainResolver"/> class.</summary>
    /// <param name="client">The client that searches source shards and follows their continuations.</param>
    /// <param name="capabilities">The current path certifications and the registry used to route references.</param>
    /// <param name="counts">The count executor whose exact count requests are measured when the search counts.</param>
    /// <param name="fitsRequest">
    /// The host's side-effect-free transport predicate: whether one request, in its own method, fits its shard's
    /// request limits. It returns <see langword="false"/> only for size; exceptions it throws propagate unchanged.
    /// </param>
    /// <param name="maxChainKeys">The most distinct physical target keys one distributed clause may witness across all shards.</param>
    /// <param name="maxChainSourceRows">The most source entries one distributed clause may scan across all shards and pages.</param>
    /// <param name="maxParallelCalls">The most shard calls one resolution may have in flight at once.</param>
    /// <param name="subqueryTimeout">The deadline for one distributed clause's fan-out, including continuations.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/>, <paramref name="capabilities"/>, <paramref name="counts"/> or <paramref name="fitsRequest"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxChainKeys"/>, <paramref name="maxChainSourceRows"/>, <paramref name="maxParallelCalls"/>
    /// or <paramref name="subqueryTimeout"/> is not positive, or the timeout exceeds the timer maximum of 4,294,967,294 milliseconds.
    /// </exception>
    public ReverseChainResolver(IShardClient client, SearchCapabilities capabilities, FederatedCountExecutor counts, Func<ShardSearchRequest, bool> fitsRequest, int maxChainKeys, int maxChainSourceRows, int maxParallelCalls, TimeSpan subqueryTimeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(fitsRequest);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChainKeys);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChainSourceRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxParallelCalls);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(subqueryTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(subqueryTimeout, MaxSubqueryTimeout);
        _client = client;
        _capabilities = capabilities;
        _counts = counts;
        _fitsRequest = fitsRequest;
        _classifier = new ReferenceClassifier(capabilities.Registry);
        _maxChainSourceRows = maxChainSourceRows;
        _maxChainKeys = maxChainKeys;
        _maxParallelCalls = maxParallelCalls;
        _subqueryTimeout = subqueryTimeout;
    }

    /// <summary>Resolves reverse chains without issuing any primary search.</summary>
    /// <param name="plan">The planned search. Only distributed reverse chains may require replacements.</param>
    /// <param name="authorizedTypes">The types the caller may read; both ends of every reverse-chain path must be authorized.</param>
    /// <param name="fetchBudget">
    /// The most backend calls this resolution may start across all clauses and shards, counting each initial search
    /// and each continuation. Zero is sufficient when no distributed clause needs a call.
    /// </param>
    /// <param name="cancellationToken">Cancels the resolution. Caller cancellation takes precedence over a shard failure.</param>
    /// <returns>
    /// The prepared primary targets in registry order and the number of sub-query calls spent. Empty targets mean
    /// no shard can match: return an empty result without a primary search.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> or <paramref name="authorizedTypes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fetchBudget"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="plan"/> requires a distributed forward-chain replacement.</exception>
    /// <exception cref="ReverseChainRefusedException">
    /// <see cref="ReverseChainRefusal.UnauthorizedType"/>: the caller cannot read a source or target type;
    /// <see cref="ReverseChainRefusal.NotCertified"/>: the operation is no longer certified on exactly the planned shards, or a token list of two or more values would go to a shard that no longer proves token alternatives (a terminal or kept list before any call, a generated id list after the source-side sub-queries);
    /// <see cref="ReverseChainRefusal.TooCostly"/>: a token list the plan sends, a distributed clause's terminal or a kept
    /// predicate or chain, has more alternatives than a registered shard's current token bound, refused before any call; or a
    /// distributed clause exceeded its source-row or distinct-key limit, an
    /// owner's generated <c>_id</c> list has more alternatives than its token bound, or a generated primary or count request
    /// does not fit an owning shard in its selected method. Every source-side sub-query has been sent by then; no primary or
    /// count request has.
    /// </exception>
    /// <exception cref="FetchBudgetExhaustedException">Another sub-query call would exceed <paramref name="fetchBudget"/>.</exception>
    /// <exception cref="ShardFailureException">A participating shard failed, timed out, or broke its search contract.</exception>
    /// <exception cref="TimeoutException">The sub-query deadline expired without a failure attributable to a shard.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ReverseChainResolution> ResolveAsync(QueryPlan plan, IReadOnlySet<ResourceType> authorizedTypes, int fetchBudget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(authorizedTypes);
        if (!ReferenceEquals(plan.Specification, _capabilities.Specification))
        {
            throw new ArgumentException("The plan was made against another federation view.", nameof(plan));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(fetchBudget);
        cancellationToken.ThrowIfCancellationRequested();
        Admit(plan, authorizedTypes);
        AdmitTokenLists(plan);
        var budget = new CallBudget(fetchBudget);
        var distributed = plan.Occurrences.Where(o => o.Action == OccurrenceAction.Replace).ToArray();
        List<ResourceKey>? candidates = null;
        foreach (PlannedOccurrence occurrence in distributed)
        {
            ReferenceHop hop = occurrence.Hop!;
            var keys = await WitnessesAsync(hop, budget, cancellationToken);
            candidates = candidates is null ? keys : [.. candidates.Intersect(keys)];
            if (candidates.Count == 0)
            {
                return new ReverseChainResolution([], budget.Calls);
            }
        }

        var targets = new List<ReverseChainTarget>(_capabilities.Registry.Shards.Count);
        var owners = new List<ShardDescriptor>(_capabilities.Registry.Shards.Count);
        foreach (ShardDescriptor shard in _capabilities.Registry.Shards)
        {
            IReadOnlyDictionary<int, string> replacements = FrozenDictionary<int, string>.Empty;
            if (candidates is not null)
            {
                ResourceKey[] owned = [.. candidates.Where(k => k.Shard == shard.Id)];
                if (owned.Length == 0)
                {
                    continue;
                }

                // The same list replaces every distributed clause on this owner; it is never split or truncated. Only an owner
                // that still proves token alternatives, within its bound, is sent a list of two or more ids.
                if (!_capabilities.AdmitsTokenList(shard.Id, owned.Length))
                {
                    throw new ReverseChainRefusedException(distributed[0].Hop!.Path, TokenListRefusal(shard.Id));
                }

                string ids = string.Join(',', owned.Select(k => k.Id));

                replacements = distributed.ToFrozenDictionary(o => o.Occurrence.Ordinal, _ => ids);
            }

            targets.Add(new ReverseChainTarget(plan, shard, replacements));
            owners.Add(shard);
        }

        if (candidates is not null)
        {
            AdmitTransport(plan, distributed[0].Hop!.Path, owners, targets);
        }

        return new ReverseChainResolution(targets.AsReadOnly(), budget.Calls);
    }

    /// <summary>
    /// Measures every generated request the search will send: the primary page unless the plan only counts, and the
    /// count when it is the result or a requested total. The largest primary page an owner is sent is the one its stream
    /// builds for the whole <see cref="QueryPlan.PageSize"/>, capped by that owner's <see cref="BackendProfile.MaxCount"/>.
    /// </summary>
    private void AdmitTransport(QueryPlan plan, ReferencePath path, List<ShardDescriptor> owners, List<ReverseChainTarget> targets)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            ReverseChainTarget target = targets[i];
            bool fits = (plan.PageSize is not { } pageSize
                    || _fitsRequest(new ShardStream(target.Request(pageSize), owners[i]).FirstPage(pageSize)))
                && (!(plan.CountOnly || plan.IncludeTotal)
                    || _fitsRequest(_counts.CountRequest(plan, target.Shard, target.Replacements, target.Method)));
            if (!fits)
            {
                throw new ReverseChainRefusedException(path, ReverseChainRefusal.TooCostly);
            }
        }
    }

    private async Task<List<ResourceKey>> WitnessesAsync(ReferenceHop hop, CallBudget budget, CancellationToken caller)
    {
        var expression = IncludeReferenceExtractor.ParseExpression(hop);
        var witnesses = new ReverseChainWitnesses(hop.Path, _maxChainSourceRows, _maxChainKeys);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller);
        stop.CancelAfter(_subqueryTimeout);
        using var gate = new SemaphoreSlim(_maxParallelCalls);
        Exception? firstFailure = null;
        Task all = Task.WhenAll(_capabilities.Registry.Shards.Select(ScanAsync));
        await all.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        caller.ThrowIfCancellationRequested();
        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Throw(firstFailure);
        }

        if (!all.IsCompletedSuccessfully && stop.IsCancellationRequested)
        {
            // The fan-out missed its deadline, but no slot holder reported a failure. Do not invent a shard alias.
            throw new TimeoutException("The reverse-chain sub-query exceeded its deadline.");
        }

        await all;
        return witnesses.OrderedKeys();

        async Task ScanAsync(ShardDescriptor shard)
        {
            // Cancellation while waiting is not evidence that this shard timed out.
            await gate.WaitAsync(stop.Token);
            try
            {
                await ReadShardAsync(shard, hop, expression, witnesses, budget, stop.Token);
            }
            catch (Exception exception)
            {
                Exception failure = exception switch
                {
                    ShardFailureException or FetchBudgetExhaustedException or ReverseChainRefusedException => exception,
                    OperationCanceledException => new ShardFailureException(shard.Id, ShardFailureReason.Timeout, exception),
                    _ => new ShardFailureException(shard.Id, ShardFailureReason.Failed, exception),
                };
                if (Interlocked.CompareExchange(ref firstFailure, failure, null) is null)
                {
                    // Stop before releasing this slot. A throwing client callback must not mask the original failure.
                    await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                throw;
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private async Task ReadShardAsync(
        ShardDescriptor shard, ReferenceHop hop, Expression expression, ReverseChainWitnesses witnesses, CallBudget budget, CancellationToken token)
    {
        int wanted = (int)Math.Min(int.MaxValue, (long)_maxChainSourceRows + 1);
        var template = new ShardSearchRequest(shard.Id, hop.Path.Source, [hop.Terminal!], wanted, ReverseChainTarget.MethodFor(shard));
        var stream = new ShardStream(template, shard);
        var redeemed = new HashSet<ShardCursor>();
        CursorCycleState cycle = CursorCycleState.Initial;
        ShardCursor? cursor = null;
        long position = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            budget.Reserve();
            ShardPage page = cursor is null
                ? await _client.SearchAsync(stream.FirstPage(wanted), token)
                : await _client.ContinueAsync(cursor, token);
            token.ThrowIfCancellationRequested();
            stream.Validate(page, redeemed);
            witnesses.ChargeRows(page.Entries.Count);
            foreach (ShardEntry entry in page.Entries)
            {
                token.ThrowIfCancellationRequested();
                foreach (string literal in IncludeReferenceExtractor.Extract(entry, expression, _capabilities.Specification.Schema))
                {
                    if (_classifier.Classify(entry.Key.Shard, literal) is { Kind: ReferenceKind.Relative or ReferenceKind.KnownAbsolute, Target: { } key }
                        && key.Type == hop.Path.Target)
                    {
                        witnesses.Record(key, shard.Ordinal, position++);
                    }
                }
            }

            // Observe a deadline delivered during the last extraction while this scan still holds its slot.
            token.ThrowIfCancellationRequested();
            cursor = page.Next;
            if (cursor is not null)
            {
                cycle = stream.Follow(cycle, cursor);
                redeemed.Add(cursor);
            }
        }
        while (cursor is not null);
    }

    private sealed class CallBudget(int limit)
    {
        private long _reserved;

        public int Calls => checked((int)_reserved);

        public void Reserve()
        {
            if (Interlocked.Increment(ref _reserved) > limit)
            {
                throw new FetchBudgetExhaustedException(limit);
            }
        }
    }

    /// <summary>
    /// Refuses, before any call, a plan that would send a token list a shard does not admit (<see cref="SearchCapabilities.AdmitsTokenList"/>):
    /// over its current bound, or to a shard that no longer proves token alternatives. The plan may have been made under
    /// another view, so its token lists are rechecked here rather than trusted: a distributed clause's terminal goes to every
    /// source shard, and the kept predicates go to owners not yet known, so every registered shard must admit both.
    /// </summary>
    /// <exception cref="ReverseChainRefusedException">
    /// <see cref="ReverseChainRefusal.NotCertified"/> when a shard no longer proves token alternatives;
    /// <see cref="ReverseChainRefusal.TooCostly"/> when a list is over a shard's bound.
    /// </exception>
    /// <exception cref="ArgumentException">A token list is not admitted in a plan without a reverse chain, which no planner of this view makes.</exception>
    private void AdmitTokenLists(QueryPlan plan)
    {
        foreach (PlannedOccurrence occurrence in plan.Occurrences)
        {
            if (occurrence.TokenAlternatives == 0
                || occurrence.Action == OccurrenceAction.Remove
                || _capabilities.Registry.Shards.FirstOrDefault(shard => !_capabilities.AdmitsTokenList(shard.Id, occurrence.TokenAlternatives)) is not { } refusing)
            {
                continue;
            }

            ReferencePath path = occurrence is { Kind: OccurrenceKind.ReverseChain, Hop: { } hop }
                ? hop.Path
                : plan.Occurrences.FirstOrDefault(o => o.Kind == OccurrenceKind.ReverseChain)?.Hop?.Path
                    ?? throw new ArgumentException("The plan was made against another federation view.", nameof(plan));
            throw new ReverseChainRefusedException(path, TokenListRefusal(refusing.Id));
        }
    }

    // Why a shard does not admit a token list: it no longer proves token alternatives at all, or the list is over its bound.
    private ReverseChainRefusal TokenListRefusal(ShardId shard) =>
        _capabilities.ProvesTokenAlternatives(shard) ? ReverseChainRefusal.TooCostly : ReverseChainRefusal.NotCertified;

    private void Admit(QueryPlan plan, IReadOnlySet<ResourceType> authorizedTypes)
    {
        foreach (PlannedOccurrence occurrence in plan.Occurrences)
        {
            if (occurrence.Kind != OccurrenceKind.ReverseChain)
            {
                if (occurrence.Action == OccurrenceAction.Replace)
                {
                    throw new ArgumentException("Only distributed reverse-chain replacements are supported.", nameof(plan));
                }

                continue;
            }

            ReferenceHop hop = occurrence.Hop!;
            if (!authorizedTypes.Contains(hop.Path.Source) || !authorizedTypes.Contains(hop.Path.Target))
            {
                throw new ReverseChainRefusedException(hop.Path, ReverseChainRefusal.UnauthorizedType);
            }

            var operation = occurrence.Action == OccurrenceAction.Replace
                ? ReferencePathOperations.DistributedReverse
                : ReferencePathOperations.NativeReverse;
            if (_capabilities.CertifiedPath(hop.Path, operation) is not { } current
                || current.Count != hop.Certifications.Count || !current.Keys.All(hop.Certifications.ContainsKey))
            {
                throw new ReverseChainRefusedException(hop.Path, ReverseChainRefusal.NotCertified);
            }
        }
    }
}
