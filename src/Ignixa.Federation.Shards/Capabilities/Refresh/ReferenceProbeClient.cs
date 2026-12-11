using Ignixa.Federation.Core.Execution;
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
    public async Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken) =>
        Charge(request.Shard, request.PageSize, await inner.SearchAsync(request, cancellationToken).ConfigureAwait(false));

    public async Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken)
    {
        int ceiling = registry.TryGetById(cursor.Shard, out ShardDescriptor? shard)
            ? shard.Profile.MaxCount
            : throw new ArgumentException("The cursor is for a shard outside the registry.", nameof(cursor));
        return Charge(cursor.Shard, ceiling, await inner.ContinueAsync(cursor, cancellationToken).ConfigureAwait(false));
    }

    private ShardPage Charge(ShardId shard, int ceiling, ShardPage page)
    {
        budget.ChargeRows(page.Entries.Count);
        return page.Entries.Count <= ceiling
            ? page
            : throw new ShardFailureException(shard, ShardFailureReason.ContractViolation, null);
    }
}
