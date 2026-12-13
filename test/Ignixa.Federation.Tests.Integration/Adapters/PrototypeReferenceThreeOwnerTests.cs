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
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r => r.North.AdvertisesOnlyUntypedInclude = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken)).ShouldBeNull();

        rig.SingleWarning().ShouldContain("probe ViewPlanning failed on shard west (p5w8) against shard north (n3x9)");
    }

    /// <summary>
    /// Three owners each holding the shared Patient and an absolute reference to every other owner's: every physical source,
    /// a third owner included, is verified for every pair's lookups, and the reference view is admitted.
    /// </summary>
    [Fact]
    public async Task ThreeOwnersWithCompleteWitnesses_AdmitTheReferenceView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(2, rig.AllLogs());
    }

    /// <summary>
    /// Negative control: north answers every lookup with an own-side alternative in full, but drops the later arm when every
    /// alternative names another owner's Patient. Only the lookup the served revinclude sends north for east's and west's
    /// colliding Patients exposes it, so that lookup is verified on north too, and the host stays cold.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerThatDropsAnAllForeignArm_LeavesTheHostCold()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r => r.North.DropsLaterArmsWhenAllForeign = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken)).ShouldBeNull(rig.AllLogs());

        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard north (n3x9) against shard east (k7q2)");
    }

    /// <summary>
    /// Negative control: north answers every list in full unless it names Patients under three different bases, its own and
    /// both other owners'. A served revinclude page with one Patient from each owner sends north exactly such a list, so every
    /// source is verified with one, and the host stays cold.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerThatDropsAnArmOnlyAcrossThreeBases_LeavesTheHostCold()
    {
        // Each owner's shared Patient has its own family name, so no other probe happens to send a list across three bases.
        string[] families = ["Alder", "Beech", "Cherry"];
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r =>
        {
            WitnessOwner[] owners = [r.World.East, r.World.West, r.North];
            for (int i = 0; i < owners.Length; i++)
            {
                owners[i].Patients[0] = owners[i].Patients[0] with { Family = families[i] };
            }

            r.North.DropsAnArmAcrossThreeBases = true;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard north (n3x9) against shard east (k7q2)", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// North stores no reference to west's shared Patient, so the lookup the served revinclude sends north for east's and
    /// west's colliding Patients has no distinguishable expected row for one arm: the witness set is incomplete, and the
    /// Patient view is kept with the missing third-party witness named.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerWithoutAReferenceToOneArm_KeepsThePatientView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r => r.North.Observations.RemoveAll(o => o.Id == "north-for-west"));

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(1, rig.AllLogs());
        rig.AllLogs().ShouldContain("shard north (n3x9) has no complete witness set against shard west (p5w8); missing third-party-foreign-absolute");
    }

    /// <summary>East, west and north (an Ignixa-profile store) in registry order, each seeded with a complete witness set against both others.</summary>
    private sealed class ThreeOwnerRig : IAsyncDisposable
    {
        private readonly LoopbackFhirServer _north = new();
        private readonly CancellationTokenSource _stop = new();
        private ServiceProvider? _services;
        private MultiShardHttpClient? _router;
        private Task? _run;

        private ThreeOwnerRig()
        {
            World = new ReferenceWitnessWorld(Owners.East, Owners.West);
            Owners.Override = World.Answer;
            North = new WitnessOwner("north", _north, countWithSummary: true) { MetadataFixture = "east" };
            _north.Router = request => North.Answer(request, beforeHead: null)?.KeepingAlive();
            WitnessOwner[] all = [World.East, World.West, North];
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

                // A third own Patient and another Patient of each other owner, so every source has lists of three to verify.
                owner.AddObservation($"{owner.Name}-own3", $"Patient/{owner.Name}-p3", $"c-{owner.Name}-own3");
                foreach (WitnessOwner other in all.Where(other => other != owner))
                {
                    owner.AddObservation($"{owner.Name}-for-{other.Name}-p2", $"{other.BaseUrl}/Patient/{other.Name}-p2", $"c-{owner.Name}-for-{other.Name}-p2");
                }
            }
        }

        public PrototypeOwners Owners { get; } = new();

        public ReferenceWitnessWorld World { get; }

        public WitnessOwner North { get; }

        public CapturedLogs Logs { get; } = new();

        public MultiShardHttpClient Router => _router!;

        public ShardCapabilityRefresher Refresher { get; private set; } = null!;

        public static async Task<ThreeOwnerRig> StartAsync(Action<ThreeOwnerRig>? arrange = null)
        {
            var rig = new ThreeOwnerRig();
            arrange?.Invoke(rig);
            ShardOptions northOptions = new()
            {
                Id = "north",
                Alias = "n3x9",
                BaseUrl = rig._north.BaseUrl,
                Profile = PrototypeBackendCatalog.Profiles[0].Name,
                Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
            };
            ShardRegistry registry = ShardRegistry.Create([.. rig.Owners.ShardOptions(), northOptions], PrototypeBackendCatalog.Profiles);
            rig._router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192));
            rig._services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
                .AddSingleton<TimeProvider>(new ManualTimeProvider())
                .AddLogging(logging => logging.AddProvider(rig.Logs))
                .AddShardCapabilityRefresh((_, shard) => rig.Router.GetClient(shard))
                .BuildServiceProvider();
            rig.Refresher = rig._services.GetRequiredService<ShardCapabilityRefresher>();
            rig._run = rig.Refresher.RunAsync(rig._stop.Token);
            await AdapterRig.UntilAsync(() => rig.Refresher.Current.Shards.Values.All(e => e.Evidence is not null));
            return rig;
        }

        public string AllLogs() => string.Join(Environment.NewLine, Logs.Entries.Select(e => e.Message));

        public string SingleWarning() => Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(AllLogs()).Message;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                if (_run is not null)
                {
                    await _run.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                _stop.Dispose();
                if (_services is not null)
                {
                    await _services.DisposeAsync();
                }

                _router?.Dispose();
                Logs.Dispose();
                await _north.DisposeAsync();
                await Owners.DisposeAsync();
            }
        }
    }
}
