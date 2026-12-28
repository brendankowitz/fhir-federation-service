using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The one bounded evidence-call helper: only the caller's own cancellation is cancellation, a call cancelled by anything
/// else is 503, and any other failure of the call propagates unchanged for its caller to map.
/// </summary>
public sealed class BoundedEvidenceCallTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACallThatAnswers_ReturnsItsResult()
    {
        (await BoundedEvidenceCall.RunAsync(_ => Task.FromResult(7), Long, Ct)).ShouldBe(7);
    }

    [Fact]
    public async Task ACallThatCancelsItself_Is503()
    {
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => BoundedEvidenceCall.RunAsync(_ => Task.FromCanceled<int>(new CancellationToken(canceled: true)), Long, Ct));
    }

    [Fact]
    public async Task AnyOtherFailure_PropagatesUnchanged()
    {
        var failure = new InvalidOperationException("store");

        (await Should.ThrowAsync<InvalidOperationException>(
            () => BoundedEvidenceCall.RunAsync<int>(_ => Task.FromException<int>(failure), Long, Ct))).ShouldBeSameAs(failure);
    }
}
