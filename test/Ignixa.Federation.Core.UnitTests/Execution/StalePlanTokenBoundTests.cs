using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Execution.Counts;
using Ignixa.Federation.Core.UnitTests.Execution.Includes;
using Ignixa.Federation.Core.UnitTests.Execution.ReverseChains;
using Ignixa.Federation.Core.UnitTests.Search;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Execution;

/// <summary>
/// An executor that holds the current capabilities runs a plan the planner built earlier, possibly under a view whose token
/// bound was larger or unset. Every token list the plan sends unchanged, a kept token predicate or a token chain terminal, is
/// therefore held to the current bound of each shard it is sent to, before any call (design spec §7.5).
/// </summary>
public sealed class StalePlanTokenBoundTests
{
    private const string NativeSubject = "Observation.subject:Patient";

    public static TheoryData<string, string, string, string?> CountedTokenLists => new()
    {
        { "Observation", "code=a,b,c&_summary=count", "Observation?code=,", null },
        { "Observation", "subject:Patient.gender=a,b,c&_summary=count", "Observation?subject:Patient.gender=,", NativeSubject },
        { "Patient", "_has:Observation:subject:code=a,b,c&_summary=count", "Patient?_has:Observation:subject:code=,", NativeSubject },
    };

    [Theory]
    [MemberData(nameof(CountedTokenLists))]
    public async Task ACountPlannedWithoutABound_IsTooCostlyUnderTheCurrentBound_WithNoShardCall(string type, string query, string shape, string? passthrough)
    {
        QueryPlan plan = Planned(type, query, shape, passthrough, bound: null);
        SearchCapabilities current = Counted(shape, 2, 2);
        var client = new FakeShardClient();

        await Should.ThrowAsync<FetchBudgetExhaustedException>(() =>
            CountFixture.Executor(client, current).ExecuteAsync(plan, CountFixture.SearchEvery(current), 2, CountFixture.Token));

        client.Calls.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CountedTokenLists))]
    public async Task ACountPlannedWithoutABound_RunsWhenTheCurrentBoundAdmitsIt(string type, string query, string shape, string? passthrough)
    {
        QueryPlan plan = Planned(type, query, shape, passthrough, bound: null);
        SearchCapabilities current = Counted(shape, 3, null);
        var client = new FakeShardClient();
        client.Answer(CountFixture.East, 2);
        client.Answer(CountFixture.West, 1);

        (await CountFixture.Executor(client, current).ExecuteAsync(plan, CountFixture.SearchEvery(current), 2, CountFixture.Token)).ShouldBe(3);
    }

    /// <summary>Only the shards a count is sent to hold it: a proven-empty shard's smaller bound does not refuse it.</summary>
    [Fact]
    public async Task OnlyTheShardsACountIsSentTo_HoldItToTheirBounds()
    {
        const string Shape = "Observation?code=,";
        QueryPlan plan = Planned("Observation", "code=a,b,c&_summary=count", Shape, null, bound: null);
        SearchCapabilities current = Counted(Shape, null, 2);
        var client = new FakeShardClient();
        client.Answer(CountFixture.East, 4);
        ShardCountTarget[] targets =
        [
            ShardCountTarget.Search(CountFixture.East, ShardSearchMethod.Get, CountFixture.NoReplacements),
            ShardCountTarget.ProvenEmpty(CountFixture.West),
        ];

        (await CountFixture.Executor(client, current).ExecuteAsync(plan, targets, 1, CountFixture.Token)).ShouldBe(4);
    }

    public static TheoryData<string> ReverseTokenLists => new()
    {
        ReverseChainFixture.Has + "=a,b,c",
        ReverseChainFixture.Has + "=a&gender=a,b,c",
    };

    /// <summary>
    /// A distributed reverse chain sends its terminal to every source shard and the kept predicates to every owner, so a plan
    /// whose terminal or kept token list is over the current bound is refused before any source-side sub-query is sent.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReverseTokenLists))]
    public async Task AReverseChainPlannedWithoutABound_IsTooCostlyUnderTheCurrentBound_WithNoSourceCall(string query)
    {
        QueryPlan plan = TestSearch.PlanOk("Patient", query, TestSearch.Planner(Bounded(null, null)));
        var fixture = new ReverseChainFixture { Capabilities = Bounded(null, 2) };

        ReverseChainRefusedException refused = await Should.ThrowAsync<ReverseChainRefusedException>(() => fixture.ResolveAsync(plan));

        refused.Reason.ShouldBe(ReverseChainRefusal.TooCostly);
        refused.Path.ShouldBe(TestSearch.ObservationSubjectPatient);
        fixture.Client.Calls.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(ReverseTokenLists))]
    public async Task AReverseChainPlannedWithoutABound_RunsWhenTheCurrentBoundAdmitsIt(string query)
    {
        QueryPlan plan = TestSearch.PlanOk("Patient", query, TestSearch.Planner(Bounded(null, null)));
        var fixture = new ReverseChainFixture { Capabilities = Bounded(3, 3) };
        fixture.Client.OnSearch(CountFixture.East, IncludeFixture.Page(null, IncludeFixture.Obs("o1", "Patient/p1")));
        fixture.Client.OnSearch(CountFixture.West, IncludeFixture.Page(null));

        (await fixture.ResolveAsync(plan)).Targets.ShouldHaveSingleItem().Replacements[0].ShouldBe("p1");
    }

    private static QueryPlan Planned(string type, string query, string shape, string? passthrough, int? bound) =>
        TestSearch.PlanOk(type, query, TestSearch.Planner(Counted(shape, bound, bound), passthrough is null ? [] : [passthrough]));

    private static SearchCapabilities Counted(string shape, int? east, int? west) =>
        TestSearch.Capabilities(
            TestSearch.Certification(exactCountShapes: [shape], maxTokenAlternatives: east),
            TestSearch.Certification(exactCountShapes: [shape], maxTokenAlternatives: west));

    private static SearchCapabilities Bounded(int? east, int? west) =>
        TestSearch.Capabilities(TestSearch.Certification(maxTokenAlternatives: east), TestSearch.Certification(maxTokenAlternatives: west));
}
