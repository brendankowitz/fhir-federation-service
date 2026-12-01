using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Budgets;

/// <summary>Charges the request-wide budget at the transport's physical send and consumed-chunk boundaries.</summary>
/// <remarks>Borrowed for one request; thread safety and stop classification belong to the budget.</remarks>
internal sealed class RequestBudgetTransferMeter(RequestBudget budget) : IShardTransferMeter
{
    public void RecordSend(ShardId shard) => budget.BeforeBackendCall();

    public void RecordResponseBytes(ShardId shard, int count) => budget.OnResponseBytesConsumed(count);
}
