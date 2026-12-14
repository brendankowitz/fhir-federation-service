using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution.Chains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Search;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.Chains.ChainScenario;

namespace Ignixa.Federation.Core.UnitTests.Execution.Chains;

/// <summary>
/// A resolver given the current capabilities rechecks, before any witness I/O, every token list a plan made earlier would send:
/// a distributed chain's terminal (its witness sub-query) and every kept predicate (every primary). The registry and the
/// specification are the plan's own, but the token bound has shrunk or token OR has been withdrawn since.
/// </summary>
public sealed class ForwardChainTokenBoundTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("subject:Patient.gender=a,b,c", 0)]
    [InlineData("code=a,b,c&subject:Patient.gender=x", 0)]
    public async Task AListOverTheCurrentBound_IsTooCostly_BeforeAnyWitnessRequest(string query, int ordinal)
    {
        ShardRegistry registry = Registry();
        QueryPlan plan = Planned(registry, query);
        var backend = new ChainBackend(registry);

        ForwardChainResolution result = await Current(backend, registry, Capabilities(registry, maxTokenAlternatives: 2))
            .ResolveAsync(plan, AllReadable, 100, 1_000_000, Token);

        result.ShouldBeOfType<ForwardChainRefusal>().Reason.ShouldBe(ForwardChainRefusalReason.TooManyAlternatives);
        result.ShouldBeOfType<ForwardChainRefusal>().Ordinal.ShouldBe(ordinal);
        backend.Client.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("subject:Patient.gender=a,b,c")]
    [InlineData("code=a,b,c&subject:Patient.gender=x")]
    public async Task AListToAShardThatWithdrewTokenOr_IsNotCertified_BeforeAnyWitnessRequest(string query)
    {
        ShardRegistry registry = Registry();
        QueryPlan plan = Planned(registry, query);
        var backend = new ChainBackend(registry);

        ForwardChainResolution result = await Current(backend, registry, Capabilities(registry, tokenOr: false))
            .ResolveAsync(plan, AllReadable, 100, 1_000_000, Token);

        result.ShouldBeOfType<ForwardChainRefusal>().Reason.ShouldBe(ForwardChainRefusalReason.AlternativesNotCertified);
        backend.Client.Calls.ShouldBeEmpty();
    }

    /// <summary>Within the current bound the plan resolves; a single value is no OR list and passes even without token OR.</summary>
    [Theory]
    [InlineData("subject:Patient.gender=a,b,c", true)]
    [InlineData("subject:Patient.gender=a", false)]
    public async Task AListWithinTheCurrentProof_Resolves(string query, bool tokenOr)
    {
        ShardRegistry registry = Registry();
        QueryPlan plan = Planned(registry, query);
        var client = new FakeShardClient();
        foreach (ShardDescriptor shard in registry.Shards)
        {
            client.OnSearch(shard.Id, (_, _) => Task.FromResult(new ShardPage([], null, null)));
        }

        ForwardChainResolution result = await new ForwardChainResolver(
                client, Capabilities(registry, maxTokenAlternatives: tokenOr ? 3 : null, tokenOr: tokenOr), new LimitOptions(), new TimeoutOptions(), _ => true)
            .ResolveAsync(plan, AllReadable, 100, 1_000_000, Token);

        result.ShouldBeOfType<ForwardChainEmpty>();
        client.Calls.ShouldNotBeEmpty();
    }

    // Planned while every shard proved token OR with a bound of three.
    private static QueryPlan Planned(ShardRegistry registry, string query) =>
        TestSearch.PlanOk("Observation", query, new SearchPlanner(Capabilities(registry, maxTokenAlternatives: 3), new ChainResolutionOptions(), new LimitOptions()));

    private static ForwardChainResolver Current(ChainBackend backend, ShardRegistry registry, SearchCapabilities current)
    {
        current.Registry.ShouldBeSameAs(registry);
        return new ForwardChainResolver(backend.Client, current, new LimitOptions(), new TimeoutOptions(), _ => true);
    }
}
