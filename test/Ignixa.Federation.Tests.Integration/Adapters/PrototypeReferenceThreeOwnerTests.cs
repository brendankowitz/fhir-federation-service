using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// Three owners, where witness absence for one pair must settle the Patient-only fallback whatever another pair's coding
/// index would cost, in any registry order.
/// </summary>
public sealed class PrototypeReferenceThreeOwnerTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    /// <summary>
    /// East and west form a viable pair whose coding index exceeds the budget; north shares no Patient id with either. The
    /// collected inventories already prove north's pairs absent, so the Patient view is admitted in either registry order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairWithoutASharedPatient_SettlesThePatientView_BeforeAnyCodingIndexIsBuilt(bool northFirst)
    {
        await using var owners = new PrototypeOwners();
        await using var north = new LoopbackFhirServer();
        var world = new ReferenceWitnessWorld(owners.East, owners.West).Seed();
        world.East.AddObservation("e-many", null, [.. Enumerable.Range(0, 300).Select(i => $"c-many-{i}")]);
        owners.Override = world.Answer;
        var third = new WitnessOwner("north", north, countWithSummary: true) { MetadataFixture = "east" };
        third.AddPatient("np1", "North", "Una");
        third.AddPatient("np2", "Nash", "Vi");
        third.AddPatient("np3", "Nye", "Wes");
        third.AddObservation("n-rel", "Patient/np1", "c-n-rel");
        north.Router = request => third.Answer(request, beforeHead: null)?.KeepingAlive();

        ShardOptions[] eastWest = [.. owners.ShardOptions()];
        ShardOptions northOptions = new()
        {
            Id = "north",
            Alias = "n3x9",
            BaseUrl = north.BaseUrl,
            Profile = PrototypeBackendCatalog.Profiles[0].Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
        };
        ShardOptions[] options = northFirst ? [northOptions, .. eastWest] : [.. eastWest, northOptions];
        ShardRegistry registry = ShardRegistry.Create(options, PrototypeBackendCatalog.Profiles);
        using MultiShardHttpClient router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192));
        var refresher = new ShardCapabilityRefresher(
            registry, (shard, token) => router.GetClient(shard).GetCapabilitiesAsync(token), new ManualTimeProvider(), TestSpecifications.R4);
        using var stop = new CancellationTokenSource();
        Task run = refresher.RunAsync(stop.Token);
        try
        {
            await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(e => e.Evidence is not null));

            PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(router, refresher, TestContext.Current.CancellationToken)).ShouldNotBeNull();

            admission.ReadableResourceTypes.ShouldBe([Patient]);
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Every pair holds a complete witness set, but east declares both include forms, west only the typed one and north only
    /// the untyped one, so the common view plans no include. The refusal names the conflicting pair, west and north, not the
    /// compatible first witness pair.
    /// </summary>
    [Fact]
    public async Task AViewThatCannotPlan_NamesTheTwoOwnersWhoseIncludeDeclarationsConflict()
    {
        await using var owners = new PrototypeOwners();
        await using var north = new LoopbackFhirServer();
        using var logs = new CapturedLogs();
        var world = new ReferenceWitnessWorld(owners.East, owners.West);
        owners.Override = world.Answer;
        var third = new WitnessOwner("north", north, countWithSummary: true) { MetadataFixture = "east", AdvertisesOnlyUntypedInclude = true };
        north.Router = request => third.Answer(request, beforeHead: null)?.KeepingAlive();
        WitnessOwner[] all = [world.East, world.West, third];
        foreach (WitnessOwner owner in all)
        {
            owner.AddPatient(ReferenceWitnessWorld.SharedId, ReferenceWitnessWorld.SharedFamily, "Ana");
            owner.AddPatient($"{owner.Name}-p2", "Birch", "Cy");
            owner.AddPatient($"{owner.Name}-p3", "Cedar", "Di");
            owner.AddObservation($"{owner.Name}-rel", $"Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-rel");
            owner.AddObservation($"{owner.Name}-own", $"{owner.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-own");
            foreach (WitnessOwner other in all.Where(other => other != owner))
            {
                owner.AddObservation($"{owner.Name}-for-{other.Name}", $"{other.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-for-{other.Name}");
            }

            owner.AddObservation($"{owner.Name}-ctl", $"Patient/{owner.Name}-p2", $"c-{owner.Name}-ctl");
        }

        ShardOptions northOptions = new()
        {
            Id = "north",
            Alias = "n3x9",
            BaseUrl = north.BaseUrl,
            Profile = PrototypeBackendCatalog.Profiles[0].Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
        };
        ShardRegistry registry = ShardRegistry.Create([.. owners.ShardOptions(), northOptions], PrototypeBackendCatalog.Profiles);
        using MultiShardHttpClient router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192));
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
            .AddSingleton<TimeProvider>(new ManualTimeProvider())
            .AddLogging(logging => logging.AddProvider(logs))
            .AddShardCapabilityRefresh((_, shard) => router.GetClient(shard))
            .BuildServiceProvider();
        ShardCapabilityRefresher refresher = services.GetRequiredService<ShardCapabilityRefresher>();
        using var stop = new CancellationTokenSource();
        Task run = refresher.RunAsync(stop.Token);
        try
        {
            await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(e => e.Evidence is not null));

            (await PrototypeBackendCatalog.TryAdmitAsync(router, refresher, TestContext.Current.CancellationToken)).ShouldBeNull();

            string logged = string.Join(Environment.NewLine, logs.Entries.Select(e => e.Message));
            (string Category, LogLevel Level, string Message) refused = logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logged);
            refused.Message.ShouldContain("probe ViewPlanning failed on shard west (p5w8) against shard north (n3x9)");
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }
}
