using System.Collections.Concurrent;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The one transport of a reference certification run: the router's request view charged to the run's
/// <see cref="ReferenceProbeBudget"/>, which also charges every row of every page it returns, including pages the Core
/// resolvers read through it.
/// </summary>
/// <remarks>
/// Every page must respect the count it was asked for: a first page its request's <c>_count</c>, a continuation the owner's
/// pinned maximum. A larger page breaks the shard's contract before any caller sees it, so no probe can pass on one.
/// </remarks>
internal sealed class ReferenceProbeClient(RequestShardClient inner, ReferenceProbeBudget budget, ShardRegistry registry) : IShardClient
{
    private ConcurrentQueue<ShardEntry>? _recording;

    /// <summary>
    /// Runs <paramref name="read"/> and returns, beside its result, every row of every page this client returned meanwhile,
    /// first pages and continuations alike: the evidence a Core resolver acted on, not a later repeat of its requests.
    /// </summary>
    /// <remarks>One recording at a time; a run's steps are sequential, though a resolver may read pages concurrently.</remarks>
    /// <exception cref="InvalidOperationException">Another recording is running.</exception>
    public async Task<(T Result, IReadOnlyList<ShardEntry> Rows)> RecordAsync<T>(Func<Task<T>> read)
    {
        var rows = new ConcurrentQueue<ShardEntry>();
        if (Interlocked.CompareExchange(ref _recording, rows, null) is not null)
        {
            throw new InvalidOperationException("A recording is already running.");
        }

        try
        {
            T result = await read().ConfigureAwait(false);
            return (result, [.. rows]);
        }
        finally
        {
            Volatile.Write(ref _recording, null);
        }
    }
    public async Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken) =>
        Charge(request.Shard, request.PageSize, await inner.SearchAsync(request, cancellationToken).ConfigureAwait(false));

    public async Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken) =>
        Charge(cursor.Shard, Owner(cursor.Shard).Profile.MaxCount, await inner.ContinueAsync(cursor, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Reads every page of one search, one backend page at a time from the registry-built request, up to
    /// <see cref="ReferenceProbeBudget.MaxRowsPerSearch"/> rows. A row of another shard or type, a repeated row or a repeated
    /// cursor breaks the contract, and is checked before completion or truncation is decided.
    /// </summary>
    /// <param name="request">The first request.</param>
    /// <param name="accept">Sees each row as its page arrives, after the contract checks, so a row it rejects fails the read
    /// before any later page is requested; <see langword="null"/> accepts every row.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The rows, and whether the search ended within the ceiling; <c>false</c> when more pages remain past it.</returns>
    /// <exception cref="ShardFailureException">The shard broke the search contract.</exception>
    public async Task<(List<ShardEntry> Rows, bool Complete)> ReadAllAsync(
        ShardSearchRequest request, Action<ShardEntry>? accept, CancellationToken cancellationToken)
    {
        ShardDescriptor shard = Owner(request.Shard);
        var first = new ShardSearchRequest(request.Shard, request.Type, request.Parameters, Math.Min(request.PageSize, shard.Profile.MaxCount), request.Method);
        var rows = new List<ShardEntry>();
        var keys = new HashSet<ResourceKey>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        ShardPage page = await SearchAsync(first, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            foreach (ShardEntry entry in page.Entries)
            {
                if (entry.Key.Shard != first.Shard || entry.Key.Type != first.Type || !keys.Add(entry.Key))
                {
                    throw new ShardFailureException(shard.Id, ShardFailureReason.ContractViolation, null);
                }

                accept?.Invoke(entry);
                rows.Add(entry);
            }

            if (page.Next is not { } next)
            {
                return (rows, true);
            }

            if (!cursors.Add(next.Target))
            {
                throw new ShardFailureException(shard.Id, ShardFailureReason.ContractViolation, null);
            }

            if (rows.Count >= ReferenceProbeBudget.MaxRowsPerSearch)
            {
                return (rows, false);
            }

            page = await ContinueAsync(next, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every row of one search, which must end within the per-search ceiling.</summary>
    /// <exception cref="FetchBudgetExhaustedException">The search has more rows than the ceiling.</exception>
    public async Task<List<ShardEntry>> ExhaustAsync(ShardSearchRequest request, CancellationToken cancellationToken)
    {
        (List<ShardEntry> rows, bool complete) = await ReadAllAsync(request, accept: null, cancellationToken).ConfigureAwait(false);
        return complete ? rows : throw new FetchBudgetExhaustedException();
    }

    private ShardDescriptor Owner(ShardId shard) =>
        registry.TryGetById(shard, out ShardDescriptor? owner)
            ? owner
            : throw new ArgumentException("The request is for a shard outside the registry.", nameof(shard));

    /// <summary>
    /// The page observer for probes that read <paramref name="shard"/> through their own metered exchange rather than this
    /// client: each page is charged and held to its count exactly as this client's own pages are.
    /// </summary>
    public Action<ShardPage, int> ObserverFor(ShardId shard) => (page, most) => Charge(shard, most, page);

    // The page-size contract is checked before the rows are charged: a page that breaks both is a contract failure, never
    // the run running out of rows.
    private ShardPage Charge(ShardId shard, int ceiling, ShardPage page)
    {
        if (page.Entries.Count > ceiling)
        {
            throw new ShardFailureException(shard, ShardFailureReason.ContractViolation, null);
        }

        budget.ChargeRows(page.Entries.Count);
        if (Volatile.Read(ref _recording) is { } recording)
        {
            foreach (ShardEntry entry in page.Entries)
            {
                recording.Enqueue(entry);
            }
        }

        return page;
    }
}
