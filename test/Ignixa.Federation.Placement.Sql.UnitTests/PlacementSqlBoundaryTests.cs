using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SqlClient I/O boundary the catalog and the unit opener share: SqlClient's own failures and a cancellation the
/// caller did not ask for are a payload-free 503; the caller's cancellation stays a cancellation; anything else passes
/// through as itself.
/// </summary>
/// <remarks>
/// A cancellation the caller did not ask for (SqlClient's own command timeout, say) cannot be produced on demand against
/// a real server, so these tests are its coverage.
/// </remarks>
public sealed class PlacementSqlBoundaryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("invalid-operation")]
    [InlineData("disposed")]
    [InlineData("foreign-cancellation")]
    [InlineData("foreign-task-cancellation")]
    public async Task SqlClientsOwnFailure_IsAPayloadFree503(string failure)
    {
        var unavailable = await Should.ThrowAsync<PlacementUnavailableException>(
            () => PlacementSqlBoundary.RunAsync<int>(() => throw Failure(failure), CancellationToken.None));

        unavailable.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData("foreign-cancellation")]
    [InlineData("invalid-operation")]
    public async Task UnderTheCallersCancellation_AnyMappedFailure_IsTheCallersCancellation(string failure)
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => PlacementSqlBoundary.RunAsync<int>(() => throw Failure(failure), cancel.Token));
    }

    [Theory]
    [InlineData("argument")]
    [InlineData("settlement")]
    [InlineData("conflict")]
    public async Task AnyOtherFailure_PassesThroughAsItself(string failure)
    {
        Exception expected = Failure(failure);

        Exception thrown = await Should.ThrowAsync<Exception>(() => PlacementSqlBoundary.RunAsync<int>(() => throw expected, CancellationToken.None));

        thrown.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task ASuccessfulStatement_ReturnsItsResult() =>
        (await PlacementSqlBoundary.RunAsync(() => Task.FromResult(42), Ct)).ShouldBe(42);

    // The overload for I/O that returns nothing (opening a connection, beginning a transaction) keeps the same rule.
    [Theory]
    [InlineData("invalid-operation", false, "unavailable")]
    [InlineData("foreign-cancellation", false, "unavailable")]
    [InlineData("foreign-cancellation", true, "cancelled")]
    [InlineData("settlement", false, "itself")]
    public async Task IOThatReturnsNothing_KeepsTheSameRule(string failure, bool callerCancelled, string outcome)
    {
        using var cancel = new CancellationTokenSource();
        if (callerCancelled)
        {
            await cancel.CancelAsync();
        }

        Exception expected = Failure(failure);

        Exception thrown = await Should.ThrowAsync<Exception>(() => PlacementSqlBoundary.RunAsync(() => throw expected, cancel.Token));

        switch (outcome)
        {
            case "unavailable":
                thrown.ShouldBeOfType<PlacementUnavailableException>().InnerException.ShouldBeNull();
                break;
            case "cancelled":
                thrown.ShouldBeAssignableTo<OperationCanceledException>();
                thrown.ShouldNotBeSameAs(expected);
                break;
            default:
                thrown.ShouldBeSameAs(expected);
                break;
        }
    }

    [Fact]
    public async Task IOThatReturnsNothing_CompletesWhenItDoes()
    {
        bool ran = false;

        await PlacementSqlBoundary.RunAsync(
            () =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            Ct);

        ran.ShouldBeTrue();
    }

    private static Exception Failure(string failure) => failure switch
    {
        "invalid-operation" => new InvalidOperationException("There is already an open DataReader associated with this Connection."),
        "disposed" => new ObjectDisposedException("SqlConnection"),
        "foreign-cancellation" => new OperationCanceledException(),
        "foreign-task-cancellation" => new TaskCanceledException(),
        "argument" => new ArgumentException("refused"),
        "settlement" => new PlacementSettlementRequiredException(Guid.NewGuid()),
        _ => new PlacementConflictException(PlacementRejectReason.Occupied),
    };
}
