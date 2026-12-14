using Ignixa.Federation.Core.Execution.Chains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.Chains.ChainScenario;

namespace Ignixa.Federation.Core.UnitTests.Execution.Chains;

/// <summary>
/// A certificate's <see cref="ReferencePathCertification.MaxReferenceAlternatives"/> bounds every distributed forward
/// primary, on initial resolution and on replay alike: a list within it is built as before, a longer one is refused as too
/// large before any primary is sent, and the witness list is never split or truncated.
/// </summary>
public sealed class ForwardChainAlternativesTests
{
    private const string Chain = "subject:Patient.name=Orchid";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Three west witnesses: three canonical alternatives on east (foreign) and on west (own).
    private static ChainBackend ThreeWestWitnesses(ShardRegistry registry) =>
        new ChainBackend(registry).Patient(West, "w1", "Orchid").Patient(West, "w2", "Orchid").Patient(West, "w3", "Orchid");

    private static int Alternatives(ShardSearchRequest request) => ChainBackend.Alternatives(request.Decoded("subject")).Count;

    [Fact]
    public async Task Unbounded_BuildsEveryWitnessIntoTheList()
    {
        ShardRegistry registry = Registry();
        ChainBackend backend = new ChainBackend(registry);
        for (int i = 0; i < 40; i++)
        {
            backend.Patient(West, $"w{i}", "Orchid");
        }

        var ready = (ForwardChainReady)await Resolver(backend.Client, registry).ResolveAsync(Plan(registry, Chain), Token);

        ready.Streams.Select(Alternatives).ShouldBe([40, 40]);
    }

    [Fact]
    public async Task ABoundOfN_BuildsAListOfNAlternatives()
    {
        ShardRegistry registry = Registry();

        var ready = (ForwardChainReady)await Resolver(ThreeWestWitnesses(registry).Client, registry).ResolveAsync(Plan(registry, 3, Chain), Token);

        ready.Streams.Select(s => (s.Shard, Alternatives(s))).ShouldBe([(East, 3), (West, 3)]);
    }

    [Fact]
    public async Task ABoundOfN_RefusesNPlusOneAlternativesAsTooLarge_BeforeAnyPrimaryIsSent()
    {
        ShardRegistry registry = Registry();
        ChainBackend backend = ThreeWestWitnesses(registry);

        ForwardChainResolution resolution = await Resolver(backend.Client, registry).ResolveAsync(Plan(registry, 2, Chain), Token);

        resolution.ShouldBeOfType<ForwardChainRefusal>().Reason.ShouldBe(ForwardChainRefusalReason.RequestTooLarge);
        backend.Client.Calls.ShouldAllBe(call => call.Search != null && call.Search.Type == Patient, "only the witness searches were sent");
    }

    // West spells east's keys canonical and by east's alias: one east witness is two alternatives on west.
    [Fact]
    public async Task TheBoundCountsAlternativesAsSent_NotKeys()
    {
        ShardRegistry registry = Registry();
        ChainBackend backend = new ChainBackend(registry).Patient(East, "e1", "Orchid");

        var ready = (ForwardChainReady)await Resolver(backend.Client, registry).ResolveAsync(Plan(registry, 2, Chain), Token);
        ForwardChainResolution refused = await Resolver(backend.Client, registry).ResolveAsync(Plan(registry, 1, Chain), Token);

        ready.Streams.Select(s => (s.Shard, Alternatives(s))).ShouldBe([(East, 1), (West, 2)]);
        refused.ShouldBeOfType<ForwardChainRefusal>().Reason.ShouldBe(ForwardChainRefusalReason.RequestTooLarge);
    }

    [Fact]
    public async Task Replay_RebuildsAListWithinTheBound_AndRefusesOneOverIt()
    {
        ShardRegistry registry = Registry();
        var ready = (ForwardChainReady)await Resolver(ThreeWestWitnesses(registry).Client, registry).ResolveAsync(Plan(registry, 3, Chain), Token);

        ForwardChainReplay.TryRebuild(Plan(registry, 3, Chain), ready.Streams, 1000, _ => true, out IReadOnlyList<ShardSearchRequest>? within).ShouldBeTrue();
        ForwardChainReplay.TryRebuild(Plan(registry, 2, Chain), ready.Streams, 1000, _ => true, out IReadOnlyList<ShardSearchRequest>? over).ShouldBeFalse();

        within.ShouldNotBeNull().Select(Alternatives).ShouldBe([3, 3]);
        over.ShouldBeNull();
    }
}
