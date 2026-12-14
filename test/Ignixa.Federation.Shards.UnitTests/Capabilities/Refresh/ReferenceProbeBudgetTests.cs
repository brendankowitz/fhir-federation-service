using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// What a reference certification run counts as running out: an exhausted ceiling anywhere in the failure, or the run's
/// own deadline cancelling an exchange. A contract or transport failure stays itself, even once the deadline has passed.
/// </summary>
public sealed class ReferenceProbeBudgetTests
{
    private static readonly ShardId Shard = ShardId.Parse("east");

    [Fact]
    public void AnExhaustedCeiling_IsExhaustion_WhereverItSitsInTheFailure()
    {
        using var elapsed = new CancellationTokenSource();

        ReferenceProbeBudget.IsExhaustion(new FetchBudgetExhaustedException(), elapsed.Token).ShouldBeTrue();
        ReferenceProbeBudget.IsExhaustion(new InvalidOperationException("wrapped", new FetchBudgetExhaustedException()), elapsed.Token).ShouldBeTrue();
    }

    [Fact]
    public void TheDeadlineCancellingAnExchange_IsExhaustion()
    {
        using var elapsed = new CancellationTokenSource();
        elapsed.Cancel();

        ReferenceProbeBudget.IsExhaustion(new OperationCanceledException(elapsed.Token), elapsed.Token).ShouldBeTrue();
    }

    [Fact]
    public void AContractViolation_AfterTheDeadline_IsNotExhaustion()
    {
        using var elapsed = new CancellationTokenSource();
        elapsed.Cancel();

        ReferenceProbeBudget.IsExhaustion(new ShardFailureException(Shard, ShardFailureReason.ContractViolation, null), elapsed.Token).ShouldBeFalse();
        ReferenceProbeBudget.IsExhaustion(new InvalidOperationException("a defect"), elapsed.Token).ShouldBeFalse();
    }

    [Fact]
    public void ACancellationBeforeTheDeadline_IsNotExhaustion()
    {
        using var elapsed = new CancellationTokenSource();

        ReferenceProbeBudget.IsExhaustion(new OperationCanceledException(), elapsed.Token).ShouldBeFalse();
    }
}
