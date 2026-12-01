using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Search;

/// <summary>Lends the registry-bound HTTP transport with one inbound search's budget.</summary>
/// <remarks>The host owns the router; each returned view borrows its pools and breakers without owning their lifetime.</remarks>
internal sealed class HttpShardClientFactory(MultiShardHttpClient router) : IShardClientFactory
{
    public bool FitsSearchRequest(ShardSearchRequest request) => router.FitsSearchRequest(request);

    public IShardClient CreateClient(SearchCapabilities view, RequestBudget budget)
    {
        // Ids (and even registry hashes) can coincide across registries. Require every exact descriptor before lending
        // an id-routed view, so the request cannot silently execute against another registry's transports.
        foreach (ShardDescriptor shard in view.Registry.Shards)
        {
            router.GetClient(shard);
        }

        return router.ForRequest(new RequestBudgetTransferMeter(budget));
    }
}
