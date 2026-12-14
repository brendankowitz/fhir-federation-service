using Ignixa.Federation.Core.Execution.References;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.References.RevIncludeTraversal;

namespace Ignixa.Federation.Core.UnitTests.Execution.References;

/// <summary>
/// A certificate's <see cref="ReferencePathCertification.MaxReferenceAlternatives"/> bounds every generated source lookup: a
/// list within it is compiled and sent as before, a longer one is too costly before any shard is called, and a page is
/// never split or truncated to fit. Every page, first or continued, compiles its lookups here, so replay is bounded alike.
/// </summary>
public sealed class RevIncludeQueryCompilerAlternativesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // West's keys: one canonical alternative each on west (own) and on east (foreign).
    private static ShardEntry[] WestMatches(int count) => [.. Enumerable.Range(0, count).Select(i => Match(West, $"p{i}"))];

    private static ResourceKey[] WestKeys(int count) => [.. WestMatches(count).Select(m => m.Key)];

    private static IReadOnlyList<ShardSearchRequest> Compile(ShardRegistry registry, int? bound, ResourceKey[] keys, Func<ShardSearchRequest, bool>? fits = null)
    {
        QueryPlan plan = Plan(registry, Observations, maxAlternatives: bound);
        PlannedOccurrence occurrence = plan.Occurrences.Single(o => o.Kind == OccurrenceKind.RevInclude && o.Hop!.Path.Source == Observation);
        return RevIncludeQueryCompiler.Compile(plan, occurrence, keys, [East, West], 1, fits ?? (_ => true));
    }

    private static int Alternatives(ShardSearchRequest request) =>
        Uri.UnescapeDataString(request.Parameters.Single().Value).Split(',').Length;

    [Fact]
    public void Unbounded_CompilesAListOfAnyLength()
    {
        IReadOnlyList<ShardSearchRequest> requests = Compile(Registry(), bound: null, WestKeys(40));

        requests.Select(Alternatives).ShouldBe([40, 40]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ABoundOfN_CompilesAListOfNAlternatives(int bound)
    {
        IReadOnlyList<ShardSearchRequest> requests = Compile(Registry(), bound, WestKeys(bound));

        requests.Select(r => (r.Shard, Alternatives(r))).ShouldBe([(East, bound), (West, bound)]);
    }

    [Fact]
    public void ABoundOfN_RefusesNPlusOneAlternativesAsTooCostly_BeforeMeasuringAnyRequest()
    {
        int measured = 0;

        RevIncludeCompilationException refused = Should.Throw<RevIncludeCompilationException>(
            () => Compile(Registry(), 3, WestKeys(4), _ => ++measured > 0));

        refused.Reason.ShouldBe(RevIncludeCompilationReason.TooCostly);
        refused.Shard.ShouldBe(East);
        measured.ShouldBe(0);
    }

    // East spells its own keys relative and canonical: two keys are four alternatives on east, two on west.
    [Fact]
    public void TheBoundCountsAlternativesAsSent_NotKeys()
    {
        ResourceKey[] keys = [Key(East, Patient, "a"), Key(East, Patient, "b")];

        Compile(Registry(), 4, keys).Select(r => (r.Shard, Alternatives(r))).ShouldBe([(East, 4), (West, 2)]);
        RevIncludeCompilationException refused = Should.Throw<RevIncludeCompilationException>(() => Compile(Registry(), 3, keys));
        refused.Reason.ShouldBe(RevIncludeCompilationReason.TooCostly);
        refused.Shard.ShouldBe(East);
    }

    [Fact]
    public async Task APageWithinTheBound_IsSearchedOnEveryShard()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(null));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludePage page = await Executor(backend.Client, registry)
            .ExecuteAsync(Plan(registry, Observations, maxAlternatives: 3), WestMatches(3), ReadAll, 10, 10, Token);

        page.Includes.ShouldBeEmpty();
        backend.Client.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task APageOverTheBound_IsTooCostly_WithNoShardCall()
    {
        ShardRegistry registry = Registry();
        var backend = new RevIncludeBackend();
        backend.OnSearch(East, Observation, Page(null));
        backend.OnSearch(West, Observation, Page(null));

        RevIncludeCompilationException refused = await Should.ThrowAsync<RevIncludeCompilationException>(Executor(backend.Client, registry)
            .ExecuteAsync(Plan(registry, Observations, maxAlternatives: 3), WestMatches(4), ReadAll, 10, 10, Token));

        refused.Reason.ShouldBe(RevIncludeCompilationReason.TooCostly);
        backend.Client.Calls.ShouldBeEmpty();
    }
}
