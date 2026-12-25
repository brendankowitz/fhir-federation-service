using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>The restart contract of <see cref="PlacementUnitRunner"/>, against a pure fake catalog rather than SQL.</summary>
public sealed class PlacementUnitRunnerTests
{
    private static readonly PlacementLockKey Ledger = PlacementKeyProtectorTests.Parse(PlacementLockClass.Ledger, '1');
    private static readonly PlacementLockKey Placement = PlacementKeyProtectorTests.Parse(PlacementLockClass.Placement, '2');
    private static readonly PlacementLockSet Initial = PlacementLockSet.Create([Placement]);
    private static readonly Guid Predecessor = Guid.NewGuid();

    // Settlement must not happen in tests that never ask for it; the runner maps this failure to 503.
    private static readonly Func<Guid, CancellationToken, Task> NoSettle = (_, _) => throw new InvalidOperationException("Unexpected settlement.");

    [Fact]
    public async Task Run_ReturnsTheBodyResultFromOneUnitWhenNothingIsDiscovered()
    {
        var catalog = new FakeCatalog();

        int result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, _) => Task.FromResult(unit.Locks.Keys.Count), NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe(1);
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_RestartsWithTheUnionAndRerunsTheWholeBodyInAFreshUnit()
    {
        var catalog = new FakeCatalog();
        var seen = new List<IPlacementUnitOfWork>();

        string result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, _) =>
        {
            seen.Add(unit);
            return seen.Count == 1
                ? throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger])
                : Task.FromResult("done");
        }, NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe("done");
        catalog.Begun.ShouldBe([Initial, PlacementLockSet.Create([Ledger, Placement])]);
        seen.Count.ShouldBe(2);
        seen[1].ShouldNotBeSameAs(seen[0]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task Run_GivesUpAfterThreeRestartsWithPayloadFreeUnavailable()
    {
        var catalog = new FakeCatalog();
        int calls = 0;

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (unit, _) =>
            {
                calls++;
                PlacementLockKey discovered = PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, (char)('a' + calls));
                throw new PlacementLockWideningRequiredException(unit.Locks, [discovered]);
            }, NoSettle, TestContext.Current.CancellationToken));

        PlacementUnitRunner.MaxRestarts.ShouldBe(3);
        calls.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        catalog.Begun.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        catalog.Begun[^1].Keys.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task Run_SendsAWideningFromInsideCommitToSettlementNotRestart()
    {
        var catalog = new FakeCatalog { WidenOnCommit = [Ledger] };

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (unit, token) =>
            {
                await unit.CommitAsync([], token);
                return 0;
            }, NoSettle, TestContext.Current.CancellationToken));

        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        error.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_NeverRestartsOnAWideningThrownByDisposal(bool bodyWidens)
    {
        PlacementLockKey disposalKey = PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, 'd');
        var catalog = new FakeCatalog { WidenOnDispose = [disposalKey] };

        PlacementLockWideningRequiredException thrown = await Should.ThrowAsync<PlacementLockWideningRequiredException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (unit, token) =>
            {
                if (bodyWidens)
                {
                    throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger]);
                }

                await unit.CommitAsync([], token);
                return 0;
            }, NoSettle, TestContext.Current.CancellationToken));

        thrown.Required.Keys.ShouldContain(disposalKey);
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_PropagatesAnyOtherFailureWithoutRestart()
    {
        var catalog = new FakeCatalog();
        var failure = new PlacementConflictException(PlacementRejectReason.Occupied);

        PlacementConflictException thrown = await Should.ThrowAsync<PlacementConflictException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) => throw failure, NoSettle, TestContext.Current.CancellationToken));

        thrown.ShouldBeSameAs(failure);
        catalog.Begun.Count.ShouldBe(1);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_PropagatesAnAsynchronousBodyFailureAndDisposes()
    {
        var catalog = new FakeCatalog();

        await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (_, _) =>
            {
                await Task.Yield();
                throw new PlacementUnavailableException();
            }, NoSettle, TestContext.Current.CancellationToken));

        catalog.Begun.Count.ShouldBe(1);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_HonoursCancellationBeforeBeginAndBeforeRestart()
    {
        var catalog = new FakeCatalog();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            PlacementUnitRunner.RunAsync(catalog, Initial, (_, _) => Task.FromResult(0), NoSettle, cancelled.Token));
        catalog.Begun.ShouldBeEmpty();

        using var during = new CancellationTokenSource();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (unit, token) =>
            {
                token.ShouldBe(during.Token);
                await during.CancelAsync();
                throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger]);
            }, NoSettle, during.Token));
        catalog.Begun.Count.ShouldBe(1);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_RefusesNulls()
    {
        var catalog = new FakeCatalog();
        Func<IPlacementUnitOfWork, CancellationToken, Task<int>> body = (_, _) => Task.FromResult(0);

        await Should.ThrowAsync<ArgumentNullException>(() => PlacementUnitRunner.RunAsync(null!, Initial, body, NoSettle, TestContext.Current.CancellationToken));
        await Should.ThrowAsync<ArgumentNullException>(() => PlacementUnitRunner.RunAsync(catalog, null!, body, NoSettle, TestContext.Current.CancellationToken));
        await Should.ThrowAsync<ArgumentNullException>(() => PlacementUnitRunner.RunAsync<int>(catalog, Initial, null!, NoSettle, TestContext.Current.CancellationToken));
        await Should.ThrowAsync<ArgumentNullException>(() => PlacementUnitRunner.RunAsync(catalog, Initial, body, null!, TestContext.Current.CancellationToken));
        catalog.Begun.ShouldBeEmpty();
    }

    [Fact]
    public async Task Run_ReleasesTheUnitBeforeSettlingThePredecessorThenRestartsUnderItsOwnLocks()
    {
        var catalog = new FakeCatalog();
        var settled = new List<Guid>();
        int calls = 0;

        string result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, _) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementSettlementRequiredException(Predecessor) : Task.FromResult("done");
        }, (attempt, token) =>
        {
            catalog.Units.ShouldAllBe(u => u.Disposed);
            token.ShouldBe(TestContext.Current.CancellationToken);
            settled.Add(attempt);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        result.ShouldBe("done");
        settled.ShouldBe([Predecessor]);
        catalog.Begun.ShouldBe([Initial, Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task Run_GivesUpWithUnavailableWhenTheSamePredecessorStaysPendingPastTheBudget()
    {
        var catalog = new FakeCatalog();
        int settled = 0;

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) => throw new PlacementSettlementRequiredException(Predecessor),
                (_, _) => { settled++; return Task.CompletedTask; }, TestContext.Current.CancellationToken));

        settled.ShouldBe(PlacementUnitRunner.MaxRestarts);
        catalog.Begun.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        catalog.Begun.ShouldAllBe(locks => locks == Initial);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task Run_SharesOneRestartBudgetBetweenWideningAndSettlement()
    {
        var catalog = new FakeCatalog();
        int calls = 0;
        int settled = 0;

        await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (unit, _) =>
            {
                calls++;
                return calls % 2 == 1
                    ? throw new PlacementSettlementRequiredException(Predecessor)
                    : throw new PlacementLockWideningRequiredException(unit.Locks, [PlacementKeyProtectorTests.Parse(PlacementLockClass.Identity, (char)('a' + calls))]);
            }, (_, _) => { settled++; return Task.CompletedTask; }, TestContext.Current.CancellationToken));

        calls.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        settled.ShouldBe(2);
        catalog.Begun.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
    }

    [Fact]
    public async Task Run_MapsAFailedOrUncertainSettlementToPayloadFreeUnavailable()
    {
        foreach (Exception failure in new Exception[] { new InvalidOperationException("settlement failed"), new PlacementUnavailableException() })
        {
            var catalog = new FakeCatalog();

            PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
                PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) => throw new PlacementSettlementRequiredException(Predecessor),
                    (_, _) => throw failure, TestContext.Current.CancellationToken));

            error.ShouldNotBeSameAs(failure);
            error.InnerException.ShouldBeNull();
            catalog.Begun.ShouldBe([Initial]);
        }
    }

    [Fact]
    public async Task Run_PropagatesCancellationDuringSettlement()
    {
        var catalog = new FakeCatalog();
        using var cancelled = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) => throw new PlacementSettlementRequiredException(Predecessor),
                async (_, token) =>
                {
                    await cancelled.CancelAsync();
                    token.ThrowIfCancellationRequested();
                }, cancelled.Token));

        catalog.Begun.ShouldBe([Initial]);
    }

    [Fact]
    public async Task Run_NeverSettlesOrRestartsOnceCommitHasStarted()
    {
        var catalog = new FakeCatalog();

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (unit, token) =>
            {
                await unit.CommitAsync([], token);
                throw new PlacementSettlementRequiredException(Predecessor);
            }, NoSettleAsserting, TestContext.Current.CancellationToken));

        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        error.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_NeverSettlesOnASettlementSignalThrownByDisposal(bool bodySignals)
    {
        var catalog = new FakeCatalog { SettleOnDispose = Predecessor };

        PlacementSettlementRequiredException thrown = await Should.ThrowAsync<PlacementSettlementRequiredException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) =>
                bodySignals ? throw new PlacementSettlementRequiredException(Guid.NewGuid()) : Task.FromResult(0),
                NoSettleAsserting, TestContext.Current.CancellationToken));

        thrown.PredecessorAttemptId.ShouldBe(Predecessor);
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public void SettlementSignal_CarriesOnlyThePredecessorAttempt()
    {
        var signal = new PlacementSettlementRequiredException(Predecessor);

        signal.PredecessorAttemptId.ShouldBe(Predecessor);
        signal.InnerException.ShouldBeNull();
        signal.Message.ShouldNotContain(Predecessor.ToString());
        Should.Throw<ArgumentException>(() => new PlacementSettlementRequiredException(Guid.Empty));
    }

    // Fails the test directly instead of letting the runner turn the failure into a 503.
    private static readonly Func<Guid, CancellationToken, Task> NoSettleAsserting = (_, _) =>
    {
        Assert.Fail("Settlement must not be attempted.");
        return Task.CompletedTask;
    };

    private sealed class FakeCatalog : IPlacementCatalog
    {
        public List<PlacementLockSet> Begun { get; } = [];

        public List<FakeUnit> Units { get; } = [];

        public bool BegunWhileAnotherUnitWasOpen { get; private set; }

        /// <summary>When set, each unit's <c>CommitAsync</c> marks commit started and then requests this widening.</summary>
        public PlacementLockKey[]? WidenOnCommit { get; init; }

        /// <summary>When set, each unit's <c>DisposeAsync</c> requests this widening after marking itself disposed.</summary>
        public PlacementLockKey[]? WidenOnDispose { get; init; }

        /// <summary>When set, each unit's <c>DisposeAsync</c> signals settlement of this predecessor after marking itself disposed.</summary>
        public Guid? SettleOnDispose { get; init; }

        public Task<IPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BegunWhileAnotherUnitWasOpen |= Units.Any(u => !u.Disposed);
            Begun.Add(locks);
            var unit = new FakeUnit(locks, WidenOnCommit, WidenOnDispose, SettleOnDispose);
            Units.Add(unit);
            return Task.FromResult<IPlacementUnitOfWork>(unit);
        }

        public Task<IdentityRecord?> FindIdentityAsync(QualifiedIdentity identity, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RoutingSnapshot> ReadAsync(PlacementInput input, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Assignment> ClaimAsync(PlacementKey placementKey, ShardAlias proposedShard, long expectedVersion, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> ReserveIdentityAsync(QualifiedIdentity identity, PlacementKey placementKey, ReservationOwner reservationOwner, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> TransitionAsync(IdentityRecord expected, IdentityState nextState, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeUnit(PlacementLockSet locks, PlacementLockKey[]? widenOnCommit, PlacementLockKey[]? widenOnDispose, Guid? settleOnDispose) : IPlacementUnitOfWork
    {
        private bool _commitStarted;

        public bool Disposed { get; private set; }

        public Guid ActivationId { get; } = Guid.NewGuid();

        public PlacementLockSet Locks { get; } = locks;

        // Like a provider that releases its state on disposal, the phase is unreadable once disposed.
        public bool CommitStarted
        {
            get
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return _commitStarted;
            }
        }

        public Task CommitAsync(IReadOnlyList<Ignixa.Federation.Core.Evidence.EvidenceDraft> evidence, CancellationToken cancellationToken = default)
        {
            _commitStarted = true;
            return widenOnCommit is null
                ? Task.CompletedTask
                : throw new PlacementLockWideningRequiredException(Locks, widenOnCommit);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            if (settleOnDispose is Guid predecessor)
            {
                throw new PlacementSettlementRequiredException(predecessor);
            }

            return widenOnDispose is null
                ? ValueTask.CompletedTask
                : throw new PlacementLockWideningRequiredException(Locks, widenOnDispose);
        }
    }
}
