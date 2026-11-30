using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Reads;

/// <summary>Adapts an owning shard's checked HTTP read to the host's read result contract.</summary>
/// <remarks>Shared across requests; the host owns the router and each request owns its budget.</remarks>
internal sealed class HttpShardReadBinding(MultiShardHttpClient router) : IShardReadBinding
{
    public async ValueTask<ShardReadResult> ReadAsync(
        ShardRegistry registry, ResourceKey key, RequestBudget budget, CancellationToken cancellationToken)
    {
        if (!registry.TryGetById(key.Shard, out ShardDescriptor? owner))
        {
            throw new ArgumentException("The owning shard is not registered.", nameof(key));
        }

        // Bind the descriptor, not just its id, before the router performs its owner-only read.
        router.GetClient(owner);
        try
        {
            Shards.Http.ShardReadResult read = await router.ForRequest(new RequestBudgetTransferMeter(budget))
                .ReadAsync(key, cancellationToken);
            // The transport checked the resource identity and owns these exact bytes. The host derives Content-Location
            // from this same registry and key; a read does not need extracted version or sort metadata.
            return ShardReadResult.Found(new ShardEntry(key, versionId: null, lastUpdated: null, read.Resource.Span));
        }
        catch (ShardCallException failure)
        {
            // Do not carry the transport exception into the host contract: even its sanitized message carries a backend
            // status. Only the owner's identity and the typed outcome cross this boundary.
            return failure.Failure switch
            {
                ShardCallFailure.ResourceNotFound => ShardReadResult.NotFound,
                ShardCallFailure.ResourceGone => ShardReadResult.Gone,
                ShardCallFailure.CircuitOpen => throw new ShardReadCircuitOpenException(key.Shard),
                ShardCallFailure.Timeout => throw new ShardFailureException(key.Shard, ShardFailureReason.Timeout, innerException: null),
                ShardCallFailure.MalformedResponse => throw new ShardFailureException(key.Shard, ShardFailureReason.ContractViolation, innerException: null),
                _ => throw new ShardFailureException(key.Shard, ShardFailureReason.Failed, innerException: null),
            };
        }
        catch (ShardCredentialException failure)
        {
            // Request stops take precedence over credential outages. Retain only the owner and failure kind.
            budget.Checkpoint();
            throw new ShardFailureException(key.Shard,
                failure.Failure == ShardCredentialFailure.TimedOut ? ShardFailureReason.Timeout : ShardFailureReason.Failed,
                innerException: null);
        }
        catch (OperationCanceledException)
        {
            // A linked transport token may mean caller cancellation or the request deadline, not backend failure.
            budget.Checkpoint();
            throw;
        }
    }
}
