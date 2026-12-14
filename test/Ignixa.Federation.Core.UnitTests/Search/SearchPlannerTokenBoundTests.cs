using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Specification.ValueSets.Normative;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Search.TestSearch;

namespace Ignixa.Federation.Core.UnitTests.Search;

/// <summary>
/// A shard's <see cref="SearchCertification.MaxTokenAlternatives"/> bounds every token OR list it is sent. The planner refuses
/// a caller's token list, and a chain terminal's, that would reach a shard with more alternatives than that shard's bound
/// (<see cref="SearchFailureCode.TooManyAlternatives"/>), before any shard is called; a list at the bound plans, and without
/// a bound any length plans as before. String lists are not token lists.
/// </summary>
public sealed class SearchPlannerTokenBoundTests
{
    public static TheoryData<string, string, int> TokenLists => new()
    {
        { "Observation", "code=a,b,c", 3 },
        { "Patient", "_id=a,b,c", 3 },
        { "Patient", "gender=a,b,c", 3 },
        { "Observation", "subject:Patient.gender=a,b,c", 3 },
        { "Patient", "_has:Observation:subject:code=a,b,c", 3 },
        { "Observation", "_count=1&code=a,b,c", 3 },
    };

    [Theory]
    [MemberData(nameof(TokenLists))]
    public void ATokenListAtTheBound_Plans(string type, string query, int bound) =>
        PlanOk(type, query, Bounded(bound, bound));

    [Theory]
    [MemberData(nameof(TokenLists))]
    public void ATokenListOneOverTheBound_IsRefusedAsTooManyAlternatives(string type, string query, int bound)
    {
        ArgumentNullException.ThrowIfNull(query);
        int ordinal = query.StartsWith("_count", StringComparison.Ordinal) ? 1 : 0;
        SearchFailure failure = ShouldFail(type, query + ",d", SearchFailureCode.TooManyAlternatives, ordinal, Bounded(bound, bound));
        failure.IsNotSupported.ShouldBeTrue();
        failure.Message.ShouldNotContain("a,b");
    }

    [Theory]
    [MemberData(nameof(TokenLists))]
    public void WithoutABound_AnyLengthPlansAsBefore(string type, string query, int bound) =>
        PlanOk(type, query + string.Concat(Enumerable.Repeat(",x", bound + 4)), Bounded(null, null));

    /// <summary>Every shard receives the list, so the smallest shard bound decides, whichever shard has it.</summary>
    [Theory]
    [InlineData(null, 2)]
    [InlineData(2, null)]
    [InlineData(5, 2)]
    public void TheSmallestShardBoundDecides(int? east, int? west)
    {
        PlanOk("Observation", "code=a,b", Bounded(east, west));
        ShouldFail("Observation", "code=a,b,c", SearchFailureCode.TooManyAlternatives, planner: Bounded(east, west));
    }

    [Theory]
    [InlineData("Patient", "name=a,b,c,d")]
    [InlineData("Observation", "subject:Patient.name=a,b,c,d")]
    [InlineData("Patient", "_id=a&_id=b&_id=c&_id=d")]
    public void StringListsAndRepetitionAreNotTokenLists(string type, string query) =>
        PlanOk(type, query, Bounded(1, 1));

    /// <summary>The token bound does not replace the alternatives proof: unproven token OR is still unsupported first.</summary>
    [Fact]
    public void UnprovenTokenAlternativesAreStillUnsupported()
    {
        SearchCertification noTokenOr = Certification(or: [.. AllTypes.Where(t => t != SearchParamType.Token)]);
        ShouldFail("Observation", "code=a,b", SearchFailureCode.UnsupportedAlternatives, planner: Planner(Capabilities(noTokenOr, noTokenOr)));
    }

    /// <summary>Each hop records every shard's bound, so the lists the federation generates for it are held to them.</summary>
    [Theory]
    [InlineData("Observation", "_include=Observation:subject:Patient")]
    [InlineData("Patient", "_has:Observation:subject:code=a")]
    public void APlannedHopCarriesEveryShardsBound(string type, string query)
    {
        QueryPlan plan = PlanOk(type, query, Bounded(3, 4));

        ReferenceHop hop = plan.Occurrences.Single(o => o.Hop is not null).Hop!;
        hop.MaxTokenAlternatives.ShouldBe(new Dictionary<ShardId, int> { [ShardId.Parse("east")] = 3, [ShardId.Parse("west")] = 4 }, ignoreOrder: true);
    }

    private static SearchPlanner Bounded(int? east, int? west) =>
        Planner(Capabilities(Certification(maxTokenAlternatives: east), Certification(maxTokenAlternatives: west)));
}
