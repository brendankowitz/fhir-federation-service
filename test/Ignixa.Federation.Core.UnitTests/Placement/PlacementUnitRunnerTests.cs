using System.Globalization;
using Ignixa.Federation.Core.Evidence;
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
    private static readonly Func<Guid, CancellationToken, Task<AttemptOutcome>> NoSettle = (_, _) => throw new InvalidOperationException("Unexpected settlement.");

    [Fact]
    public async Task Run_ReturnsTheBodyResultFromOneUnitWhenNothingIsDiscovered()
    {
        var catalog = new FakeCatalog();

        int result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) => FinishAsync(unit, unit.Locks.Keys.Count, token), NoSettle, TestContext.Current.CancellationToken);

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
                : FinishAsync(unit, "done", CancellationToken.None);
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

    // A unit over PlacementLockSet.MaxKeys can never be declared, so the widening is a caller error: no restart, no 503.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RefusesAWideningPastTheKeyCap_AsACallerError_WithoutRestart(bool overflowsOnlyInTheRunner)
    {
        var catalog = new FakeCatalog();
        PlacementLockKey[] identities = [.. Enumerable.Range(0, PlacementLockSet.MaxKeys).Select(i => PlacementLockKey.Parse(
            PlacementLockKey.FormatVersion, PlacementLockClass.Identity, i.ToString("x64", CultureInfo.InvariantCulture), Placement.KeyId))];

        // The body's own widening overflows when it is built; one built from another set (exactly at the cap) overflows
        // only when the runner unites it with the set the run holds.
        await Should.ThrowAsync<ArgumentException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (unit, _) => throw (overflowsOnlyInTheRunner
                ? new PlacementLockWideningRequiredException(PlacementLockSet.Create(identities[1..]), identities[..1])
                : new PlacementLockWideningRequiredException(unit.Locks, identities)), NoSettle, TestContext.Current.CancellationToken));

        catalog.Begun.ShouldBe([Initial]);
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
    public async Task Run_OpensEveryKOnlyAttemptWithoutStages()
    {
        var catalog = new FakeCatalog();
        int calls = 0;

        await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            calls++;
            unit.Stages.ShouldBeNull();
            return calls == 1 ? throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger]) : FinishAsync(unit, 0, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        catalog.BegunStages.ShouldBe([null, null]);
    }

    [Fact]
    public async Task Run_CarriesTheUnionOfStagesIntoAWidenedRestartThroughTheStagesOverload()
    {
        var catalog = new FakeCatalog();
        ShardAlias east = ShardAlias.Parse("east"), north = ShardAlias.Parse("north"), west = ShardAlias.Parse("west");
        PlacementControlStages held = PlacementControlStages.ForAuthorization(east).Union(PlacementControlStages.ForAuthorization(north));
        PlacementControlStages required = PlacementControlStages.ForFenceInitiation([east, west]);
        var seen = new List<PlacementControlStages?>();

        string result = await PlacementUnitRunner.RunAsync(catalog, held, Initial, (unit, token) =>
        {
            seen.Add(unit.Stages);
            return seen.Count == 1
                ? throw new PlacementLockWideningRequiredException(unit.Locks, unit.Stages, [Ledger], required)
                : FinishAsync(unit, "done", token);
        }, NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe("done");
        catalog.Begun.ShouldBe([Initial, PlacementLockSet.Create([Ledger, Placement])]);
        catalog.BegunStages.Count.ShouldBe(2);
        catalog.BegunStages[0].ShouldBe(held);

        // M and E on east are strengthened, E on west is added, and E on north, which the widening did not name, is kept.
        PlacementControlStages restart = catalog.BegunStages[1].ShouldNotBeNull();
        restart.Membership.ShouldBe(PlacementStageMode.Exclusive);
        restart.Epochs.Select(e => (e.Shard, e.Mode)).ShouldBe(
            [(east, PlacementStageMode.Exclusive), (north, PlacementStageMode.Shared), (west, PlacementStageMode.Exclusive)]);
        ShouldHoldEveryStageOf(restart, held);
        ShouldHoldEveryStageOf(restart, required);
        seen.ShouldBe([held, restart]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task Run_KeepsTheHeldStagesWhenTheWideningReportsNone()
    {
        var catalog = new FakeCatalog();
        ShardAlias east = ShardAlias.Parse("east"), west = ShardAlias.Parse("west");
        PlacementControlStages held = PlacementControlStages.ForMembershipChange([east]);
        PlacementControlStages required = PlacementControlStages.ForAuthorization(west);
        int calls = 0;

        // The body builds the request without its own stages; the runner still unites with what it held.
        await PlacementUnitRunner.RunAsync(catalog, held, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1
                ? throw new PlacementLockWideningRequiredException(unit.Locks, null, [], required)
                : FinishAsync(unit, 0, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        PlacementControlStages restart = catalog.BegunStages[1].ShouldNotBeNull();
        restart.ShouldBe(held.Union(required));
        ShouldHoldEveryStageOf(restart, held);
        catalog.Begun.ShouldBe([Initial, Initial]);
    }

    [Fact]
    public async Task Run_KeepsTheHeldStagesThroughALockOnlyWidening()
    {
        var catalog = new FakeCatalog();
        PlacementControlStages held = PlacementControlStages.ForAuthorization(ShardAlias.Parse("east"));
        int calls = 0;

        await PlacementUnitRunner.RunAsync(catalog, held, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger]) : FinishAsync(unit, 0, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        catalog.BegunStages.ShouldBe([held, held]);
        catalog.Begun.ShouldBe([Initial, PlacementLockSet.Create([Ledger, Placement])]);
    }

    [Fact]
    public async Task Run_PromotesAKOnlyRunToTheStagesOverloadWhenAWideningRequiresStages()
    {
        var catalog = new FakeCatalog();
        PlacementControlStages required = PlacementControlStages.ForAuthorization(ShardAlias.Parse("east"));
        var seen = new List<PlacementControlStages?>();

        await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            seen.Add(unit.Stages);
            return seen.Count switch
            {
                1 => throw new PlacementLockWideningRequiredException(unit.Locks, unit.Stages, [], required),
                2 => throw new PlacementLockWideningRequiredException(unit.Locks, unit.Stages, [Ledger], null),
                _ => FinishAsync(unit, 0, token),
            };
        }, NoSettle, TestContext.Current.CancellationToken);

        // Once promoted, a run keeps its stages through later restarts.
        catalog.BegunStages.ShouldBe([null, required, required]);
        catalog.Begun.ShouldBe([Initial, Initial, PlacementLockSet.Create([Ledger, Placement])]);
        seen.ShouldBe([null, required, required]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task Run_CarriesTheStagesIntoARestartAfterSettlement()
    {
        var catalog = new FakeCatalog();
        PlacementControlStages stages = PlacementControlStages.ForAuthorization(ShardAlias.Parse("east"));
        int calls = 0;

        await PlacementUnitRunner.RunAsync(catalog, stages, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementSettlementRequiredException(Predecessor) : FinishAsync(unit, 0, token);
        }, (_, _) => Task.FromResult(AttemptOutcome.ProvenRolledBack), TestContext.Current.CancellationToken);

        catalog.BegunStages.ShouldBe([stages, stages]);
        catalog.Begun.ShouldBe([Initial, Initial]);
    }

    [Fact]
    public async Task Run_RefusesNullStagesBeforeBeginning()
    {
        var catalog = new FakeCatalog();

        await Should.ThrowAsync<ArgumentNullException>(() =>
            PlacementUnitRunner.RunAsync(catalog, null!, Initial, (_, _) => Task.FromResult(0), NoSettle, TestContext.Current.CancellationToken));
        catalog.Begun.ShouldBeEmpty();
    }

    [Fact]
    public async Task Run_ReleasesTheUnitBeforeSettlingThePredecessorThenRestartsUnderItsOwnLocks()
    {
        var catalog = new FakeCatalog();
        var settled = new List<Guid>();
        int calls = 0;

        string result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementSettlementRequiredException(Predecessor) : FinishAsync(unit, "done", token);
        }, (attempt, token) =>
        {
            catalog.Units.ShouldAllBe(u => u.Disposed);
            token.ShouldBe(TestContext.Current.CancellationToken);
            settled.Add(attempt);
            return Task.FromResult(AttemptOutcome.CommittedSealed);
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
                (_, _) => { settled++; return Task.FromResult(AttemptOutcome.ProvenRolledBack); }, TestContext.Current.CancellationToken));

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
            }, (_, _) => { settled++; return Task.FromResult(AttemptOutcome.ProvenRolledBack); }, TestContext.Current.CancellationToken));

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
                    return AttemptOutcome.CommittedSealed;
                }, cancelled.Token));

        catalog.Begun.ShouldBe([Initial]);
    }

    [Fact]
    public async Task Run_NeverSettlesWhenCancelledBeforeSettlement()
    {
        var catalog = new FakeCatalog();
        var settle = new SettleProbe();
        using var cancelled = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (_, _) =>
            {
                await cancelled.CancelAsync();
                throw new PlacementSettlementRequiredException(Predecessor);
            }, settle.SettleAsync, cancelled.Token));

        settle.Count.ShouldBe(0);
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Theory]
    [InlineData(AttemptOutcome.CommittedSealed)]
    [InlineData(AttemptOutcome.ProvenRolledBack)]
    public async Task Run_RestartsOnlyAfterASettledPredecessor(AttemptOutcome outcome)
    {
        var catalog = new FakeCatalog();
        int calls = 0;

        string result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementSettlementRequiredException(Predecessor) : FinishAsync(unit, "done", token);
        }, (_, _) => Task.FromResult(outcome), TestContext.Current.CancellationToken);

        result.ShouldBe("done");
        catalog.Begun.ShouldBe([Initial, Initial]);
    }

    [Theory]
    [InlineData(AttemptOutcome.Uncertain)]
    [InlineData(AttemptOutcome.CommittedPending)]
    [InlineData(AttemptOutcome.ExcludedAfterFence)]
    [InlineData((AttemptOutcome)(-1))]
    [InlineData((AttemptOutcome)99)]
    public async Task Run_MapsAnUnsettledOrUndefinedSettlementOutcomeToPayloadFreeUnavailableAtOnce(AttemptOutcome outcome)
    {
        var catalog = new FakeCatalog();
        int settled = 0;

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (_, _) => throw new PlacementSettlementRequiredException(Predecessor),
                (_, _) => { settled++; return Task.FromResult(outcome); }, TestContext.Current.CancellationToken));

        settled.ShouldBe(1);
        catalog.Begun.ShouldBe([Initial]);
        error.InnerException.ShouldBeNull();
        error.Message.ShouldNotContain(outcome.ToString());
    }

    [Fact]
    public async Task Run_NeverSettlesOrRestartsOnceCommitHasStarted()
    {
        var catalog = new FakeCatalog();
        var settle = new SettleProbe();

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, async (unit, token) =>
            {
                await unit.CommitAsync([], token);
                throw new PlacementSettlementRequiredException(Predecessor);
            }, settle.SettleAsync, TestContext.Current.CancellationToken));

        settle.Count.ShouldBe(0);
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
        var settle = new SettleProbe();

        PlacementSettlementRequiredException thrown = await Should.ThrowAsync<PlacementSettlementRequiredException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (unit, token) =>
                bodySignals ? throw new PlacementSettlementRequiredException(Guid.NewGuid()) : FinishAsync(unit, 0, token),
                settle.SettleAsync, TestContext.Current.CancellationToken));

        settle.Count.ShouldBe(0);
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

    [Theory]
    [InlineData(false, PlacementUnitOutcome.NoEffectiveChange)]
    [InlineData(true, PlacementUnitOutcome.CommittedAndSealed)]
    public async Task Run_ReturnsTheResultOnlyForATerminalOutcome(bool staged, PlacementUnitOutcome expected)
    {
        var catalog = new FakeCatalog();
        var settle = new SettleProbe();

        int result = await PlacementUnitRunner.RunAsync(catalog, Initial, async (unit, token) =>
        {
            unit.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
            if (staged)
            {
                ((FakeUnit)unit).Stage();
            }

            await unit.CommitAsync([], token);
            unit.Outcome.ShouldBe(expected);
            return 7;
        }, settle.SettleAsync, TestContext.Current.CancellationToken);

        result.ShouldBe(7);
        settle.Count.ShouldBe(0);
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RefusesAResultFromAUnitThatReturnedWithoutCommitting(bool staged)
    {
        var catalog = new FakeCatalog();
        var settle = new SettleProbe();

        InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(() =>
            PlacementUnitRunner.RunAsync(catalog, Initial, (unit, _) =>
            {
                if (staged)
                {
                    ((FakeUnit)unit).Stage();
                }

                return Task.FromResult(7);
            }, settle.SettleAsync, TestContext.Current.CancellationToken));

        settle.Count.ShouldBe(0);
        error.ShouldNotBeOfType<ObjectDisposedException>();
        error.InnerException.ShouldBeNull();
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_NeverReturnsAResultWhenCommitStartedButTheUnitIsNotSealed()
    {
        var catalog = new FakeCatalog { FailOnCommit = true };
        var settle = new SettleProbe();
        bool swallowed = false;

        InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(() =>
            PlacementUnitRunner.RunAsync(catalog, Initial, async (unit, token) =>
            {
                ((FakeUnit)unit).Stage();
                try
                {
                    await unit.CommitAsync([], token);
                }
                catch (PlacementUnavailableException)
                {
                    swallowed = true;
                }

                unit.CommitStarted.ShouldBeTrue();
                unit.Outcome.ShouldBe(PlacementUnitOutcome.NotFinished);
                return 7;
            }, settle.SettleAsync, TestContext.Current.CancellationToken));

        settle.Count.ShouldBe(0);
        swallowed.ShouldBeTrue();
        error.ShouldNotBeOfType<ObjectDisposedException>();
        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    // A deadlock victim found while the unit opens (taking F or K) holds nothing: the provider rolled back before returning,
    // so the runner opens a fresh unit under the same set.
    [Fact]
    public async Task Run_RestartsADeadlockVictimWhileOpeningUnderTheSameLocks()
    {
        var catalog = new FakeCatalog { DeadlockOnBegin = attempt => attempt == 1 };

        int result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) => FinishAsync(unit, 7, token), NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe(7);
        catalog.Begun.ShouldBe([Initial, Initial]);
        catalog.Units.Count.ShouldBe(1);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    [Fact]
    public async Task Run_RestartsADeadlockVictimFromTheBodyAndRerunsTheWholeBodyInAFreshUnit()
    {
        var catalog = new FakeCatalog();
        var seen = new List<IPlacementUnitOfWork>();

        string result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, _) =>
        {
            seen.Add(unit);
            return seen.Count == 1 ? throw new PlacementDeadlockVictimException() : FinishAsync(unit, "done", CancellationToken.None);
        }, NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe("done");
        catalog.Begun.ShouldBe([Initial, Initial]);
        seen[1].ShouldNotBeSameAs(seen[0]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    // Deadlocks, widening and settlement draw on one budget of three restarts; the fifth attempt is never made.
    [Fact]
    public async Task Run_SharesOneRestartBudgetBetweenDeadlocksWideningAndSettlement()
    {
        var catalog = new FakeCatalog { DeadlockOnBegin = attempt => attempt == 1 };
        var settle = new SettleProbe(AttemptOutcome.ProvenRolledBack);
        int calls = 0;

        PlacementUnavailableException error = await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync<int>(catalog, Initial, (unit, _) =>
            {
                calls++;
                throw calls switch
                {
                    1 => new PlacementLockWideningRequiredException(unit.Locks, [Ledger]),
                    2 => new PlacementSettlementRequiredException(Predecessor),
                    _ => new PlacementDeadlockVictimException(),
                };
            }, settle.SettleAsync, TestContext.Current.CancellationToken));

        catalog.Begun.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        calls.ShouldBe(PlacementUnitRunner.MaxRestarts);
        settle.Count.ShouldBe(1);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        error.InnerException.ShouldBeNull();
    }

    // A deadlock while reopening after a widening restarts under the widened set, never the initial one.
    [Fact]
    public async Task Run_ADeadlockOnTheRestartAfterAWidening_ReopensUnderTheWidenedSet()
    {
        var catalog = new FakeCatalog { DeadlockOnBegin = attempt => attempt == 2 };
        PlacementLockSet widened = PlacementLockSet.Create([Ledger, Placement]);
        int calls = 0;

        int result = await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1
                ? throw new PlacementLockWideningRequiredException(unit.Locks, [Ledger])
                : FinishAsync(unit, unit.Locks.Keys.Count, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        result.ShouldBe(2);
        catalog.Begun.ShouldBe([Initial, widened, widened]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    // A deadlock while reopening after a widening that promoted a K-only run to stages reopens through the stages
    // overload with the widened set and stages, never the initial set or no stages.
    [Fact]
    public async Task Run_ADeadlockOnTheRestartAfterAStagesWidening_ReopensWithTheWidenedSetAndStages()
    {
        var catalog = new FakeCatalog { DeadlockOnBegin = attempt => attempt == 2 };
        PlacementControlStages required = PlacementControlStages.ForAuthorization(ShardAlias.Parse("east"));
        PlacementLockSet widened = PlacementLockSet.Create([Ledger, Placement]);
        var seen = new List<PlacementControlStages?>();

        await PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) =>
        {
            seen.Add(unit.Stages);
            return seen.Count == 1
                ? throw new PlacementLockWideningRequiredException(unit.Locks, unit.Stages, [Ledger], required)
                : FinishAsync(unit, 0, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        catalog.Begun.ShouldBe([Initial, widened, widened]);
        catalog.BegunStages.ShouldBe([null, required, required]);
        seen.ShouldBe([null, required]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    // A deadlock victim in the body of a staged run restarts holding the same stages: a restart never drops one.
    [Fact]
    public async Task Run_RestartsADeadlockVictimFromAStagedBodyWithTheHeldStages()
    {
        var catalog = new FakeCatalog();
        PlacementControlStages stages = PlacementControlStages.ForAuthorization(ShardAlias.Parse("east"));
        int calls = 0;

        await PlacementUnitRunner.RunAsync(catalog, stages, Initial, (unit, token) =>
        {
            calls++;
            return calls == 1 ? throw new PlacementDeadlockVictimException() : FinishAsync(unit, 0, token);
        }, NoSettle, TestContext.Current.CancellationToken);

        catalog.BegunStages.ShouldBe([stages, stages]);
        catalog.Begun.ShouldBe([Initial, Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
        catalog.BegunWhileAnotherUnitWasOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task Run_GivesUpWhenOpeningKeepsDeadlocking()
    {
        var catalog = new FakeCatalog { DeadlockOnBegin = _ => true };

        await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) => FinishAsync(unit, 1, token), NoSettle, TestContext.Current.CancellationToken));

        catalog.Begun.Count.ShouldBe(1 + PlacementUnitRunner.MaxRestarts);
        catalog.Units.ShouldBeEmpty();
    }

    // Once commit has begun COMMIT may have been sent, so a deadlock then is an uncertain outcome for settlement, never a restart.
    [Fact]
    public async Task Run_NeverRestartsADeadlockOnceCommitHasStarted()
    {
        var catalog = new FakeCatalog { DeadlockOnCommit = true };

        await Should.ThrowAsync<PlacementUnavailableException>(() =>
            PlacementUnitRunner.RunAsync(catalog, Initial, (unit, token) => FinishAsync(unit, 1, token), NoSettle, TestContext.Current.CancellationToken));

        catalog.Begun.ShouldBe([Initial]);
        catalog.Units.ShouldAllBe(u => u.Disposed);
    }

    // A body completes its unit through CommitAsync, here with no effective change, before returning its result.
    private static async Task<T> FinishAsync<T>(IPlacementUnitOfWork unit, T result, CancellationToken cancellationToken)
    {
        await unit.CommitAsync([], cancellationToken);
        return result;
    }

    // Asserts that restart holds M and every E of held in at least the held mode: nothing dropped or weakened.
    private static void ShouldHoldEveryStageOf(PlacementControlStages restart, PlacementControlStages held)
    {
        (restart.Membership >= held.Membership).ShouldBeTrue();
        foreach (PlacementEpochStage stage in held.Epochs)
        {
            restart.Epochs.ShouldContain(e => e.Shard == stage.Shard && e.Mode >= stage.Mode);
        }
    }

    // Counts settlement attempts so a test can assert zero after the run, outside the runner's catch block: a
    // failure thrown from inside settlement would be turned into the PlacementUnavailableException some tests expect.
    private sealed class SettleProbe(AttemptOutcome outcome = AttemptOutcome.Uncertain)
    {
        public int Count { get; private set; }

        public Task<AttemptOutcome> SettleAsync(Guid predecessorAttemptId, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(outcome);
        }
    }

    private sealed class FakeCatalog : IPlacementCatalog
    {
        public List<PlacementLockSet> Begun { get; } = [];

        /// <summary>The stages each unit was begun with, in order; <see langword="null"/> for the K-only overload.</summary>
        public List<PlacementControlStages?> BegunStages { get; } = [];

        public List<FakeUnit> Units { get; } = [];

        public bool BegunWhileAnotherUnitWasOpen { get; private set; }

        /// <summary>When set, each unit's <c>CommitAsync</c> marks commit started and then requests this widening.</summary>
        public PlacementLockKey[]? WidenOnCommit { get; init; }

        /// <summary>When set, each unit's <c>DisposeAsync</c> requests this widening after marking itself disposed.</summary>
        public PlacementLockKey[]? WidenOnDispose { get; init; }

        /// <summary>When set, each unit's <c>DisposeAsync</c> signals settlement of this predecessor after marking itself disposed.</summary>
        public Guid? SettleOnDispose { get; init; }

        /// <summary>When set, each unit's <c>CommitAsync</c> marks commit started and then fails with an uncertain outcome.</summary>
        public bool FailOnCommit { get; init; }

        /// <summary>When it returns true for an attempt (1-based), opening that unit reports a deadlock victim and yields no unit.</summary>
        public Func<int, bool>? DeadlockOnBegin { get; init; }

        /// <summary>When set, each unit's <c>CommitAsync</c> marks commit started and then reports a deadlock victim.</summary>
        public bool DeadlockOnCommit { get; init; }

        public Task<IPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken = default) =>
            Open(null, locks, cancellationToken);

        public Task<IPlacementUnitOfWork> BeginAsync(PlacementControlStages stages, PlacementLockSet locks, CancellationToken cancellationToken = default) =>
            Open(stages, locks, cancellationToken);

        private Task<IPlacementUnitOfWork> Open(PlacementControlStages? stages, PlacementLockSet locks, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BegunWhileAnotherUnitWasOpen |= Units.Any(u => !u.Disposed);
            Begun.Add(locks);
            BegunStages.Add(stages);
            if (DeadlockOnBegin?.Invoke(Begun.Count) == true)
            {
                throw new PlacementDeadlockVictimException();
            }

            var unit = new FakeUnit(stages, locks, WidenOnCommit, WidenOnDispose, SettleOnDispose, FailOnCommit, DeadlockOnCommit);
            Units.Add(unit);
            return Task.FromResult<IPlacementUnitOfWork>(unit);
        }

        public Task<IdentityRecord?> FindIdentityAsync(QualifiedIdentity identity, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RoutingSnapshot> ReadAsync(PlacementInput input, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Assignment> ClaimAsync(PlacementKey placementKey, ShardAlias proposedShard, long expectedVersion, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReservedCreate> ReserveCreateAsync(QualifiedIdentity target, SentinelId sentinel, PlacementKey placementKey, long placementEpoch, ReservationOwner reservationOwner, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdentityRecord> TransitionAsync(IdentityRecord expected, IdentityState nextState, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeUnit(PlacementControlStages? stages, PlacementLockSet locks, PlacementLockKey[]? widenOnCommit, PlacementLockKey[]? widenOnDispose, Guid? settleOnDispose, bool failOnCommit, bool deadlockOnCommit = false) : IPlacementUnitOfWork
    {
        private bool _commitStarted;
        private bool _staged;
        private PlacementUnitOutcome _outcome;

        public bool Disposed { get; private set; }

        public Guid ActivationId { get; } = Guid.NewGuid();

        public PlacementLockSet Locks { get; } = locks;

        public PlacementControlStages? Stages { get; } = stages;

        // Like a provider that releases its state on disposal, the phase is unreadable once disposed.
        public bool CommitStarted
        {
            get
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return _commitStarted;
            }
        }

        public PlacementUnitOutcome Outcome
        {
            get
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                return _outcome;
            }
        }

        /// <summary>Stands in for a provisional mutation through the unit: it now has an effective change.</summary>
        public void Stage() => _staged = true;

        public Task CommitAsync(IReadOnlyList<Ignixa.Federation.Core.Evidence.EvidenceDraft> evidence, CancellationToken cancellationToken = default)
        {
            _commitStarted = true;
            if (widenOnCommit is not null)
            {
                throw new PlacementLockWideningRequiredException(Locks, widenOnCommit);
            }

            if (failOnCommit)
            {
                throw new PlacementUnavailableException();
            }

            if (deadlockOnCommit)
            {
                throw new PlacementDeadlockVictimException();
            }

            _outcome = _staged ? PlacementUnitOutcome.CommittedAndSealed : PlacementUnitOutcome.NoEffectiveChange;
            return Task.CompletedTask;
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
