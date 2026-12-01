using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.References;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.References.RevIncludeTraversal;

namespace Ignixa.Federation.Core.UnitTests.Execution.References;

/// <summary>
/// How <see cref="RevIncludePageExecutor"/> shares the page's include cap with includes an earlier stage retained: a retained
/// duplicate is not counted, only a further distinct include proves overflow, and once overflow is proved no cursor is
/// followed while every mandatory first page is still sent and validated.
/// </summary>
public sealed class RevIncludePageExecutorSharedCapTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // o1 is retained, so its copy is neither returned nor counted. One slot is left: o2 takes it, the cursor is still
    // followed, and o3 proves the shared cap exceeded.
    [Fact]
    public async Task ARetainedIncludeIsNeitherReturnedNorCounted()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1", "1", "again"), Entry(East, Observation, "o2", "1", "two")));
        backend.OnContinue(second, Page(null, Entry(East, Observation, "o3")));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1", "1", "kept")], false, 10, Token);

        page.Rendered().ShouldBe(["east/Observation/o2/1/two"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(3);
    }

    // With the retained includes filling the cap, a first page holding a further distinct include proves overflow at once:
    // its cursor is not followed, and the other first page is still sent.
    [Fact]
    public async Task WithNoRoomLeftADistinctIncludeProvesOverflowAndNoCursorIsFollowed()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o2")));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, 2, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // With no room left, the east first page holds only the retained o1 and a cursor, but the west first page of the same
    // batch, already sent and validated, holds a further distinct o9. That settles the overflow, so the cursor is neither
    // followed nor, when only the mandatory calls fit, too costly.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task WithNoRoomLeftAWitnessLaterInTheBatchSettlesTheOverflowWithoutAFollow(int remainingFetches)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, maxParallelFetches: 2).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, remainingFetches, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // The room fills on the east first page itself, so the west witness of the same batch settles the overflow and the east
    // cursor is not followed.
    [Fact]
    public async Task ARoomFilledWithinTheBatchLetsALaterWitnessSettleTheOverflowWithoutAFollow()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o2")));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, maxParallelFetches: 2).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1")], false, 2, Token);

        page.Rendered().ShouldBe(["east/Observation/o2/1/"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
    }

    // While room remains the cursor comes first: what it leads to is kept before the later first page of the batch, though
    // that page alone already holds more distinct includes than the room.
    [Fact]
    public async Task WhileRoomRemainsTheEarlierCursorIsFollowedBeforeALaterFirstPageIsTaken()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second));
        backend.OnContinue(second, Page(null, Entry(East, Observation, "o5")));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9"), Entry(West, Observation, "o8")));

        RevIncludePage page = await Executor(backend.Client, registry, maxParallelFetches: 2).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1")], false, 3, Token);

        page.Rendered().ShouldBe(["east/Observation/o5/1/"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(3);
    }

    // Without a shared cap the batch is drained in order exactly as before: the filled room's cursor is still followed
    // before the later first page proves the overflow.
    [Fact]
    public async Task NothingRetainedStillFollowsTheFilledRoomsCursorBeforeALaterWitness()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, maxParallelFetches: 2).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, 3, Token);

        page.Rendered().ShouldBe(["east/Observation/o1/1/"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(3);
        backend.Client.Calls.Count(call => call.Cursor != null).ShouldBe(1);
    }

    // Filling the cap exactly proves nothing: a first page of retained duplicates is followed to learn whether a further
    // distinct include exists, and none does.
    [Fact]
    public async Task WithNoRoomLeftOnlyDuplicatesAreFollowedAndAnExactFillIsNotTruncated()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null, Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, 3, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeFalse();
        page.Fetches.ShouldBe(3);
        backend.Client.Calls.Count(call => call.Cursor != null).ShouldBe(1);
    }

    // Without the further distinct include a duplicate-only first page still needs its cursor, so a follow the budget cannot
    // afford is too costly, as a lone reverse stage would be.
    [Fact]
    public async Task WithNoRoomLeftADuplicateOnlyFirstPageStillNeedsItsCursor()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(null));

        await Should.ThrowAsync<FetchBudgetExhaustedException>(Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, 2, Token));

        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // An earlier stage already proved overflow: nothing is included and no cursor followed, though the budget allows it,
    // but every first page of every occurrence is sent and validated, so a broken one still fails the page.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOverflowedCapFollowsNothingButStillSendsAndValidatesEveryFirstPage(bool broken)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));
        backend.OnSearch(East, Encounter, Page(null, Entry(East, Encounter, "e1")));
        backend.OnSearch(West, Encounter, broken ? Page(null, Entry(East, Encounter, "e2")) : Page(Cursor(registry, West, Encounter, "2")));

        Task<RevIncludePage> execution = Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Both), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], true, 10, Token);

        if (broken)
        {
            ShardFailureException thrown = await Should.ThrowAsync<ShardFailureException>(execution);
            thrown.Shard.ShouldBe(West);
            thrown.Reason.ShouldBe(ShardFailureReason.ContractViolation);
        }
        else
        {
            RevIncludePage page = await execution;
            page.Includes.ShouldBeEmpty();
            page.Truncated.ShouldBeTrue();
            page.Fetches.ShouldBe(4);
        }

        backend.Client.Calls.Count.ShouldBe(4);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    [Fact]
    public async Task AnOverflowedCapStillNeedsTheMandatoryFirstPagesToFit()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();

        await Should.ThrowAsync<FetchBudgetExhaustedException>(Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 0, [], true, 1, Token));

        backend.Client.Calls.ShouldBeEmpty();
    }

    // Nothing to search still reports the overflow the earlier stage proved.
    [Fact]
    public async Task AnOverflowedCapWithNothingToSearchIsStillTruncated()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [], ReadAll, 1, [Entry(East, Observation, "o1")], true, 0, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(0);
        backend.Client.Calls.ShouldBeEmpty();
    }

    // Nothing retained and nothing overflowed is the overload without them, call for call.
    [Fact]
    public async Task NothingRetainedIsTheExecutionWithoutASharedCap()
    {
        ShardRegistry registry = Registry();
        RevIncludeBackend Script()
        {
            var backend = new RevIncludeBackend();
            ShardCursor second = Cursor(registry, East, Observation, "2");
            backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
            backend.OnContinue(second, Page(null, Entry(East, Observation, "o2"), Entry(East, Observation, "o3")));
            backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o4")));
            return backend;
        }

        RevIncludeBackend plain = Script();
        RevIncludeBackend shared = Script();
        QueryPlan plan = Plan(registry, Observations);

        RevIncludePage alone = await Executor(plain.Client, registry).ExecuteAsync(plan, [Match(East, "a")], ReadAll, 2, 10, Token);
        RevIncludePage none = await Executor(shared.Client, registry).ExecuteAsync(plan, [Match(East, "a")], ReadAll, 2, [], false, 10, Token);

        none.Rendered().ShouldBe(alone.Rendered());
        none.Includes.Count.ShouldBe(2);
        (none.Truncated, none.Fetches).ShouldBe((alone.Truncated, alone.Fetches));
        shared.Client.Calls.Count.ShouldBe(plain.Client.Calls.Count);
        none.Truncated.ShouldBeTrue();
    }

    [Fact]
    public async Task RetainedIncludesAreRequired()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();

        await Should.ThrowAsync<ArgumentNullException>(Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, null!, false, 10, Token));

        backend.Client.Calls.ShouldBeEmpty();
    }

    public static TheoryData<string> InvalidSharedCaps => ["null", "match", "overfull", "unfilledOverflow"];

    [Theory]
    [MemberData(nameof(InvalidSharedCaps))]
    public async Task RefusesASharedCapItsRetainedIncludesCannotHaveLeftBeforeAnyWork(string invalid)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardEntry?[] retained = invalid switch
        {
            "null" => [null],
            "match" => [Match(East, "a")],
            "overfull" => [Entry(East, Observation, "o1"), Entry(East, Observation, "o1", "2")],
            _ => [Entry(East, Observation, "o1")],
        };
        bool overflowed = invalid == "unfilledOverflow";

        await Should.ThrowAsync<ArgumentException>(Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, invalid == "unfilledOverflow" ? 2 : 1, retained!, overflowed, 10, Token));

        backend.Client.Calls.ShouldBeEmpty();
    }

    // Copies of one retained identity count once, so they fill a cap of one exactly.
    [Fact]
    public async Task ARepeatedRetainedIncludeCountsOnce()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(null));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1"), Entry(East, Observation, "o1")], true, 10, Token);

        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
    }
}
