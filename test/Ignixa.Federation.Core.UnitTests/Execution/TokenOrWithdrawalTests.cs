using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Execution.Counts;
using Ignixa.Federation.Core.UnitTests.Execution.Includes;
using Ignixa.Federation.Core.UnitTests.Execution.ReverseChains;
using Ignixa.Federation.Core.UnitTests.Search;
using Ignixa.Specification.ValueSets.Normative;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Execution;

/// <summary>
/// "Token OR proven, unbounded" and "token OR not proven" are different states. A shard that withdraws token OR while keeping
/// a count shape or a reference path is sent no token list of two or more alternatives: a plan certified earlier, under a
/// view that proved token OR, is refused before any count or source call when its own lists say so, and a generated id list
/// after the source reads. A single value is no OR list and is still sent.
/// </summary>
public sealed class TokenOrWithdrawalTests
{
    private const string Shape = "Observation?code=,";

    [Fact]
    public async Task ACountOfAPreviouslyCertifiedThreeArmList_IsRefused_WhenTokenOrIsWithdrawn_WithNoShardCall()
    {
        QueryPlan plan = TestSearch.PlanOk("Observation", "code=a,b,c&_summary=count", TestSearch.Planner(Counted(proven: true)));
        SearchCapabilities current = Counted(proven: false);
        var client = new FakeShardClient();

        await Should.ThrowAsync<ExactCountNotCertifiedException>(() =>
            CountFixture.Executor(client, current).ExecuteAsync(plan, CountFixture.SearchEvery(current), 2, CountFixture.Token));

        client.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACountOfOneValue_IsStillSent_WhenTokenOrIsWithdrawn()
    {
        const string Single = "Observation?code";
        QueryPlan plan = TestSearch.PlanOk("Observation", "code=a&_summary=count", TestSearch.Planner(Counted(proven: true, Single)));
        SearchCapabilities current = Counted(proven: false, Single);
        var client = new FakeShardClient();
        client.Answer(CountFixture.East, 1);
        client.Answer(CountFixture.West, 2);

        (await CountFixture.Executor(client, current).ExecuteAsync(plan, CountFixture.SearchEvery(current), 2, CountFixture.Token)).ShouldBe(3);
    }

    /// <summary>A count given a generated reverse-chain id list of two for a shard that withdrew token OR is refused before any call.</summary>
    [Fact]
    public async Task ACountGivenAGeneratedIdList_IsRefused_WhenTokenOrIsWithdrawn_WithNoShardCall()
    {
        const string IdShape = "Patient?_id=,";
        QueryPlan plan = CountFixture.Plan(Counted(proven: true, IdShape), "Patient", ReverseChainFixture.Has + "=1&_summary=count");
        SearchCapabilities current = Counted(proven: false, IdShape);
        var client = new FakeShardClient();
        ShardCountTarget[] targets =
        [
            ShardCountTarget.Search(CountFixture.East, ShardSearchMethod.Get, new Dictionary<int, string> { [0] = "a,b" }),
            ShardCountTarget.ProvenEmpty(CountFixture.West),
        ];

        await Should.ThrowAsync<ExactCountNotCertifiedException>(() => CountFixture.Executor(client, current).ExecuteAsync(plan, targets, 2, CountFixture.Token));

        client.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReverseChainWithAPreviouslyCertifiedThreeArmTerminal_IsRefused_WhenTokenOrIsWithdrawn_WithNoSourceCall()
    {
        QueryPlan plan = TestSearch.PlanOk("Patient", ReverseChainFixture.Has + "=a,b,c", TestSearch.Planner(Proven(3)));
        var fixture = new ReverseChainFixture { Capabilities = Withdrawn() };

        ReverseChainRefusedException refused = await Should.ThrowAsync<ReverseChainRefusedException>(() => fixture.ResolveAsync(plan));

        refused.Reason.ShouldBe(ReverseChainRefusal.NotCertified);
        fixture.Client.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// A single-value terminal plans and is sent, but the owner's generated id list holds two ids, an OR list the shard no
    /// longer proves: refused after the source reads, before any primary or count request.
    /// </summary>
    [Fact]
    public async Task AGeneratedIdListOfTwo_IsRefusedAfterTheSourceReads_WhenTokenOrIsWithdrawn()
    {
        QueryPlan plan = TestSearch.PlanOk("Patient", ReverseChainFixture.Has + "=a", TestSearch.Planner(Proven(3)));
        var fixture = new ReverseChainFixture { Capabilities = Withdrawn() };
        fixture.Client.OnSearch(CountFixture.East, IncludeFixture.Page(null, IncludeFixture.Obs("o1", "Patient/p1"), IncludeFixture.Obs("o2", "Patient/p2")));
        fixture.Client.OnSearch(CountFixture.West, IncludeFixture.Page(null));

        ReverseChainRefusedException refused = await Should.ThrowAsync<ReverseChainRefusedException>(() => fixture.ResolveAsync(plan));

        refused.Reason.ShouldBe(ReverseChainRefusal.NotCertified);
        fixture.Client.Calls.ShouldAllBe(c => c.Search != null && c.Search.Type.Value == "Observation", "only the source-side sub-queries were sent");
    }

    [Fact]
    public async Task AGeneratedIdListOfOne_IsStillResolved_WhenTokenOrIsWithdrawn()
    {
        QueryPlan plan = TestSearch.PlanOk("Patient", ReverseChainFixture.Has + "=a", TestSearch.Planner(Proven(3)));
        var fixture = new ReverseChainFixture { Capabilities = Withdrawn() };
        fixture.Client.OnSearch(CountFixture.East, IncludeFixture.Page(null, IncludeFixture.Obs("o1", "Patient/p1")));
        fixture.Client.OnSearch(CountFixture.West, IncludeFixture.Page(null));

        (await fixture.ResolveAsync(plan)).Targets.ShouldHaveSingleItem().Replacements[0].ShouldBe("p1");
    }

    private static SearchParamType[] WithoutToken => [.. TestSearch.AllTypes.Where(type => type != SearchParamType.Token)];

    // East and west certifying the count shapes, with token OR (bound 3) or without it.
    private static SearchCapabilities Counted(bool proven, params string[] shapes)
    {
        string[] certified = shapes.Length == 0 ? [Shape] : shapes;
        SearchCertification certification = proven
            ? TestSearch.Certification(exactCountShapes: certified, maxTokenAlternatives: 3)
            : TestSearch.Certification(or: WithoutToken, exactCountShapes: certified);
        return TestSearch.Capabilities(certification, certification);
    }

    private static SearchCapabilities Proven(int bound) =>
        TestSearch.Capabilities(TestSearch.Certification(maxTokenAlternatives: bound), TestSearch.Certification(maxTokenAlternatives: bound));

    // The same reference paths and count shapes, with token OR withdrawn on both shards.
    private static SearchCapabilities Withdrawn() =>
        TestSearch.Capabilities(TestSearch.Certification(or: WithoutToken), TestSearch.Certification(or: WithoutToken));
}
