using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The one failure mapping of the placement SQL paths (#151, Copilot JagkR and Jagkf): the caller's own cancellation
/// propagates, any other cancellation and SqlClient's own failures are a payload-free 503 (or the caller's cancellation,
/// when its token is cancelled), and anything else passes through unchanged, a doomed unit's error included.
/// </summary>
public sealed class PlacementSqlFailuresTests
{
    private static readonly Lazy<Task<SqlException>> RefusedOpen = new(async () =>
    {
        // Nothing listens on port 1: the open fails at once, with a real SqlException.
        await using var connection = new SqlConnection("Server=tcp:127.0.0.1,1;Database=unused;Connect Timeout=5;ConnectRetryCount=0;Encrypt=false");
        return await Should.ThrowAsync<SqlException>(() => connection.OpenAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public void TheCallersOwnCancellation_Propagates()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var cancelled = new OperationCanceledException(caller.Token);

        PlacementSqlFailures.Translate(cancelled, caller.Token).ShouldBeSameAs(cancelled);
    }

    [Fact]
    public void ACancellationThatIsNotTheCallers_Is503()
    {
        PlacementSqlFailures.Translate(new OperationCanceledException(new CancellationToken(canceled: true)), CancellationToken.None)
            .ShouldBeOfType<PlacementUnavailableException>();
        PlacementSqlFailures.Translate(new TaskCanceledException(), CancellationToken.None).ShouldBeOfType<PlacementUnavailableException>();
    }

    [Fact]
    public async Task ASqlException_Is503_OrTheCallersCancellation()
    {
        SqlException sql = await RefusedOpen.Value;
        using var caller = new CancellationTokenSource();

        PlacementSqlFailures.Translate(sql, caller.Token).ShouldBeOfType<PlacementUnavailableException>();
        await caller.CancelAsync();
        PlacementSqlFailures.Translate(sql, caller.Token).ShouldBeAssignableTo<OperationCanceledException>()!.CancellationToken.ShouldBe(caller.Token);
    }

    [Fact]
    public void AnInvalidOperationExceptionSqlClientRaised_Is503_OrTheCallersCancellation()
    {
        InvalidOperationException fromSqlClient = Should.Throw<InvalidOperationException>(() =>
        {
            using var command = new SqlCommand("SELECT 1;");
            command.ExecuteNonQuery();
        });
        using var caller = new CancellationTokenSource();

        PlacementSqlFailures.Translate(fromSqlClient, caller.Token).ShouldBeOfType<PlacementUnavailableException>();
        caller.Cancel();
        PlacementSqlFailures.Translate(fromSqlClient, caller.Token).ShouldBeAssignableTo<OperationCanceledException>();
    }

    // A doomed unit's InvalidOperationException, raised by this code, stays distinguishable from SqlClient's.
    [Fact]
    public void AnythingElse_PassesThroughUnchanged()
    {
        InvalidOperationException doomed = Should.Throw<InvalidOperationException>(() => throw new InvalidOperationException("The placement unit is no longer usable."));
        var argument = new ArgumentException("caller");
        var unavailable = new PlacementUnavailableException();

        PlacementSqlFailures.Translate(doomed, CancellationToken.None).ShouldBeSameAs(doomed);
        PlacementSqlFailures.Translate(argument, CancellationToken.None).ShouldBeSameAs(argument);
        PlacementSqlFailures.Translate(unavailable, CancellationToken.None).ShouldBeSameAs(unavailable);
    }
}
