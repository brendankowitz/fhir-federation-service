using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Catalog;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The catalog's I/O boundary: SqlClient's own failures and a cancellation the caller did not ask for are a
/// payload-free 503; the caller's cancellation stays a cancellation; anything else passes through as itself.
/// </summary>
/// <remarks>
/// A cancellation the caller did not ask for (SqlClient's own command timeout, say) cannot be produced on demand against
/// a real server, so these tests are its coverage.
/// </remarks>
public sealed class CatalogStoreBoundaryTests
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
            () => SqlPlacementCatalog.StoreAsync<int>(() => throw Failure(failure), CancellationToken.None));

        unavailable.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData("foreign-cancellation")]
    [InlineData("invalid-operation")]
    public async Task UnderTheCallersCancellation_AnyMappedFailure_IsTheCallersCancellation(string failure)
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => SqlPlacementCatalog.StoreAsync<int>(() => throw Failure(failure), cancel.Token));
    }

    [Theory]
    [InlineData("argument")]
    [InlineData("settlement")]
    [InlineData("conflict")]
    public async Task AnyOtherFailure_PassesThroughAsItself(string failure)
    {
        Exception expected = Failure(failure);

        Exception thrown = await Should.ThrowAsync<Exception>(() => SqlPlacementCatalog.StoreAsync<int>(() => throw expected, CancellationToken.None));

        thrown.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task ASuccessfulStatement_ReturnsItsResult() =>
        (await SqlPlacementCatalog.StoreAsync(() => Task.FromResult(42), Ct)).ShouldBe(42);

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
