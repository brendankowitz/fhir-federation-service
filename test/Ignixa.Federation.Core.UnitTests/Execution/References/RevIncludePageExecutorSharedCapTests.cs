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

    // With no room left, the east first page holds only the retained o1 and a cursor, but the west first page, sent and
    // validated in the same batch or the next one, holds a further distinct o9. That settles the overflow, so the cursor is
    // neither followed nor, when only the mandatory calls fit, too costly, however many calls run at once.
    [Theory]
    [InlineData(1, 2)]
    [InlineData(1, 3)]
    [InlineData(2, 2)]
    [InlineData(2, 3)]
    public async Task WithNoRoomLeftAWitnessOnALaterFirstPageSettlesTheOverflowWithoutAFollow(int parallelism, int remainingFetches)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, remainingFetches, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // The witness is on another include's first page: the Observation streams hold only the retained o1 and a cursor, and
    // the west Encounter first page holds a further distinct e9. Every first page is mandatory, so it settles the overflow
    // before the optional cursor is followed, whether the Encounter pages run in the next batch or after both Observation ones.
    [Theory]
    [InlineData(1, 4)]
    [InlineData(1, 5)]
    [InlineData(2, 4)]
    [InlineData(2, 5)]
    public async Task WithNoRoomLeftAWitnessOnAnotherIncludesFirstPageSettlesTheOverflowWithoutAFollow(int parallelism, int remainingFetches)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null));
        backend.OnSearch(West, Observation, Page(null));
        backend.OnSearch(East, Encounter, Page(null));
        backend.OnSearch(West, Encounter, Page(null, Entry(West, Encounter, "e9")));

        RevIncludePage page = await Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Both), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, remainingFetches, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(4);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // The room fills on the east first page itself, so the west witness settles the overflow and the east cursor is not
    // followed.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARoomFilledOnAFirstPageLetsALaterWitnessSettleTheOverflowWithoutAFollow(int parallelism)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o2")));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1")], false, 2, Token);

        page.Rendered().ShouldBe(["east/Observation/o2/1/"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(2);
    }

    // Room remains after the east first page, so its cursor is followed at once; the page it leads to fills the room and
    // has a further cursor. From then on nothing more can be kept, so that cursor waits for the west first page, whose o9
    // settles the overflow: it is never followed, and the mandatory west page is still affordable.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARoomFilledByAFollowLetsALaterWitnessSettleTheOverflowBeforeTheNextFollow(int parallelism)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        ShardCursor third = Cursor(registry, East, Observation, "3");
        backend.OnSearch(East, Observation, Page(second));
        backend.OnContinue(second, Page(third, Entry(East, Observation, "o2")));
        backend.OnContinue(third, Page(null));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1")], false, 3, Token);

        page.Rendered().ShouldBe(["east/Observation/o2/1/"]);
        page.Truncated.ShouldBeTrue();
        page.Fetches.ShouldBe(3);
        backend.Client.Calls.Where(call => call.Cursor != null).Select(call => call.Cursor).ShouldBe([second]);
    }

    // The cursors a stream redeemed while room remained stay its history when a later cursor is deferred: east redeems
    // cursor A at once, A's page fills the room and yields B, which waits for the west first page (only an emitted match,
    // no witness). B's page then offers A again, a replay: a contract violation, with A not redeemed a second time.
    [Fact]
    public async Task ADeferredFollowKeepsTheCursorsItsStreamRedeemedWhileRoomRemained()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor a = Cursor(registry, East, Organization, "a");
        ShardCursor b = Cursor(registry, East, Organization, "b");
        backend.OnSearch(East, Organization, Page(a));
        backend.OnContinue(a, Page(b, Entry(East, Organization, "o2")));
        backend.OnContinue(b, Page(a));
        backend.OnSearch(West, Organization, Page(null, Entry(West, Organization, "w-parent")));

        ShardFailureException thrown = await Should.ThrowAsync<ShardFailureException>(Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, "_revinclude=Organization:partof", "Organization"),
            [Match(East, "parent", Organization), Match(West, "w-parent", Organization)],
            ReadAll,
            2,
            [Entry(East, Organization, "r1")],
            false,
            10,
            Token));

        thrown.Shard.ShouldBe(East);
        thrown.Reason.ShouldBe(ShardFailureReason.ContractViolation);
        IReadOnlyList<FakeCall> calls = backend.Client.Calls;
        calls.Select(call => call.Search?.Shard.Value ?? "cursor").ShouldBe(["east", "cursor", "west", "cursor"]);
        calls.Where(call => call.Cursor != null).Select(call => call.Cursor).ShouldBe([a, b]);
    }

    // No later first page holds a further distinct include (each holds a retained one), so the cursors still decide. They
    // are followed once every first page is checked, in stream order: what east's leads to decides whether west's is needed.
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task WithNoRoomLeftTheCursorsAreFollowedInOrderOnceNoFirstPageSettlesTheOverflow(int parallelism, bool eastLeadsToAFurtherOne)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor east = Cursor(registry, East, Observation, "2");
        ShardCursor west = Cursor(registry, West, Observation, "2");
        backend.OnSearch(East, Observation, Page(east, Entry(East, Observation, "o1")));
        backend.OnContinue(east, eastLeadsToAFurtherOne ? Page(null, Entry(East, Observation, "o3")) : Page(null, Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(west, Entry(West, Observation, "w1")));
        backend.OnContinue(west, Page(null));
        backend.OnSearch(East, Encounter, Page(null));
        backend.OnSearch(West, Encounter, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Both), [Match(East, "a")], ReadAll, 2, [Entry(East, Observation, "o1"), Entry(West, Observation, "w1")], false, 10, Token);

        page.Includes.ShouldBeEmpty();
        page.Truncated.ShouldBe(eastLeadsToAFurtherOne);
        IReadOnlyList<FakeCall> calls = backend.Client.Calls;
        calls.Take(4).ShouldAllBe(call => call.Search != null);
        calls.Skip(4).Select(call => call.Cursor).ShouldBe(eastLeadsToAFurtherOne ? [east] : [east, west]);
        page.Fetches.ShouldBe(calls.Count);
    }

    // The cursor is still needed, but only the mandatory calls fit: every first page of every include is sent and checked
    // first, and then the follow is too costly, unsent.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WithNoRoomLeftANeededCursorTheBudgetCannotAffordIsTooCostlyAfterEveryFirstPage(int parallelism)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(Cursor(registry, East, Observation, "2"), Entry(East, Observation, "o1")));
        backend.OnSearch(West, Observation, Page(null));
        backend.OnSearch(East, Encounter, Page(null));
        backend.OnSearch(West, Encounter, Page(null));

        await Should.ThrowAsync<FetchBudgetExhaustedException>(Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Both), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, 4, Token));

        backend.Client.Calls.Count.ShouldBe(4);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
    }

    // A later first page that breaks the shard contract fails the page, though the earlier east page settled nothing and
    // its cursor could be afforded: the cursor waited for the mandatory pages and is never followed.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WithNoRoomLeftAMalformedLaterFirstPageStillFailsBeforeAnyFollow(int parallelism)
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null));
        backend.OnSearch(West, Observation, Page(null));
        backend.OnSearch(East, Encounter, Page(null));
        backend.OnSearch(West, Encounter, Page(null, Entry(East, Encounter, "e2")));

        ShardFailureException thrown = await Should.ThrowAsync<ShardFailureException>(Executor(backend.Client, registry, parallelism).ExecuteAsync(
            Plan(registry, Both), [Match(East, "a")], ReadAll, 1, [Entry(East, Observation, "o1")], false, 10, Token));

        thrown.Shard.ShouldBe(West);
        thrown.Reason.ShouldBe(ShardFailureReason.ContractViolation);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null);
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

    // One call at a time, a lone reverse stage drains each stream before the next first page is sent, as ever.
    [Fact]
    public async Task NothingRetainedSeriallyFollowsTheFilledRoomsCursorBeforeTheNextFirstPage()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        ShardCursor second = Cursor(registry, East, Observation, "2");
        backend.OnSearch(East, Observation, Page(second, Entry(East, Observation, "o1")));
        backend.OnContinue(second, Page(null));
        backend.OnSearch(West, Observation, Page(null, Entry(West, Observation, "o9")));

        RevIncludePage page = await Executor(backend.Client, registry).ExecuteAsync(
            Plan(registry, Observations), [Match(East, "a")], ReadAll, 1, 3, Token);

        page.Rendered().ShouldBe(["east/Observation/o1/1/"]);
        page.Truncated.ShouldBeTrue();
        backend.Client.Calls.Select(call => call.Search?.Shard.Value ?? "cursor").ShouldBe(["east", "cursor", "west"]);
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
