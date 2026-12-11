using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The one transport of a reference certification run: the router's request view charged to the run's
/// <see cref="ReferenceProbeBudget"/>, which also charges every row of every page it returns, including pages the Core
/// resolvers read through it.
/// </summary>
internal sealed class ReferenceProbeClient(RequestShardClient inner, ReferenceProbeBudget budget) : IShardClient
{
    public async Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken) =>
        Charge(await inner.SearchAsync(request, cancellationToken).ConfigureAwait(false));

    public async Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken) =>
        Charge(await inner.ContinueAsync(cursor, cancellationToken).ConfigureAwait(false));

    private ShardPage Charge(ShardPage page)
    {
        budget.ChargeRows(page.Entries.Count);
        return page;
    }
}
