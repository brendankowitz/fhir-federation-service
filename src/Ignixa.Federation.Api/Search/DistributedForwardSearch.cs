using System.Diagnostics;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Chains;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Search;

/// <summary>Binds the configured host's forward-chain strategy to Core resolution and witness-free replay.</summary>
internal sealed class DistributedForwardSearch : IDistributedForwardSearch
{
    /// <inheritdoc />
    public async Task<(IReadOnlyList<ShardSearchRequest> Streams, int RemainingFetches)?> ResolveAsync(
        QueryPlan plan,
        SearchCapabilities capabilities,
        IReadOnlySet<ResourceType> readableTypes,
        IShardClient client,
        LimitOptions limits,
        TimeoutOptions timeouts,
        Func<ShardSearchRequest, bool> fits,
        int fetchAllowance,
        long payloadByteAllowance,
        CancellationToken cancellationToken)
    {
        var resolver = new ForwardChainResolver(client, capabilities, limits, timeouts, fits);
        ForwardChainResolution resolution = await resolver.ResolveAsync(
            plan, readableTypes, fetchAllowance, payloadByteAllowance, cancellationToken);

        return resolution switch
        {
            ForwardChainReady ready => (ready.Streams, ready.RemainingFetchBudget),
            ForwardChainEmpty empty => ([], empty.RemainingFetchBudget),
            ForwardChainRefusal
            {
                Reason: ForwardChainRefusalReason.TooManyKeys or ForwardChainRefusalReason.PayloadBudgetExceeded or ForwardChainRefusalReason.RequestTooLarge
                    or ForwardChainRefusalReason.TooManyAlternatives,
            } => throw new FetchBudgetExhaustedException("The distributed forward chain exceeded a work limit."),
            ForwardChainRefusal => null,
            _ => throw new UnreachableException(),
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<ShardSearchRequest>? Rebuild(
        QueryPlan plan,
        SearchCapabilities capabilities,
        IReadOnlyList<ShardSearchRequest> savedStreams,
        int maxChainKeys,
        Func<ShardSearchRequest, bool> fits) =>
        ForwardChainReplay.TryRebuild(plan, savedStreams, maxChainKeys, fits, out var streams) ? streams : null;
}
