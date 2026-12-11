using System.Collections.Concurrent;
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
/// The witnessed admission as the composed refresher reports it: its log comes from the registration, the router carries its
/// own meter, and a commit that the publication lock declines is reported rather than silent.
/// </summary>
public sealed class PrototypeReferenceCommitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Evidence replaced after admission returned but before installation is refused under the publication lock; a witnessed
    /// admission then logs the stale owner, sanitized, and the install never runs.
    /// </summary>
    [Fact]
    public async Task EvidenceReplacedBetweenReturnAndCommit_IsDeclined_AndLogged()
    {
        await using var rig = await LoggedRig.StartAsync();
        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();
        admission.ReadableResourceTypes.Length.ShouldBe(2, "the witnessed view");

        await rig.RefreshAsync();
        int installed = 0;

        admission.TryCommitIfCurrent(() => installed++).ShouldBeFalse();

        installed.ShouldBe(0);
        (string Category, LogLevel Level, string Message) declined = rig.Logs.Entries.Where(e => e.Message.Contains("EvidenceReplaced", StringComparison.Ordinal)).ShouldHaveSingleItem();
        declined.Level.ShouldBe(LogLevel.Warning);
        declined.Message.ShouldContain("probe EvidenceReplaced failed on shard east (k7q2) against shard west (p5w8)");
        declined.Message.ShouldNotContain("127.0.0.1");
    }

    /// <summary>Evidence replaced while the witness probes run refuses the admission, and the warning names the witness pair.</summary>
    [Fact]
    public async Task EvidenceReplacedDuringTheProbes_IsLoggedWithTheWitnessPair()
    {
        await using var rig = await LoggedRig.StartAsync();
        int triggered = 0;
        rig.World.BeforeHead = (_, request) => request.Target.Contains("subject=", StringComparison.Ordinal) && Interlocked.Exchange(ref triggered, 1) == 0
            ? _ => rig.RefreshAsync()
            : null;

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        (string Category, LogLevel Level, string Message) replaced = rig.Logs.Entries.Where(e => e.Message.Contains("EvidenceReplaced", StringComparison.Ordinal)).ShouldHaveSingleItem();
        replaced.Level.ShouldBe(LogLevel.Warning);
        replaced.Message.ShouldContain("probe EvidenceReplaced failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>Every reference-certification exchange goes through the run's own meter, never the router's.</summary>
    [Fact]
    public async Task EveryReferenceExchange_IsChargedToTheRunNotTheRouter()
    {
        await using var rig = await LoggedRig.StartAsync();

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull().ReadableResourceTypes.Length.ShouldBe(2);

        // The router's own meter sees only the metadata fetch and the five Patient-view probe exchanges per shard.
        rig.RouterSends.ShouldBe(new Dictionary<string, int> { ["east"] = 6, ["west"] = 6 }, ignoreOrder: true);
        rig.Owners.East.Requests.Count.ShouldBeGreaterThan(6);
    }

    /// <summary>
    /// The run's byte budget runs out while reading west's Observation inventory, but east's, read first, already proved the
    /// witness set absent: the Patient view with the absence logged, not a budget refusal.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedAfterAnotherOwnerProvedAbsence_StillFallsBackToThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.Observations.RemoveAll(o => o.Id == "e-rel");
        string padding = new('x', 600_000);
        for (int i = 0; i < 60; i++)
        {
            rig.World.West.Observations.Add(new StoredObservation($"pad-{i:00}", null, ["c-pad"], "2026-01-01T10:00:00Z") { Padding = padding });
        }

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2)", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
        rig.World.West.Server.Requests.Count(r => r.Target.Contains("Observation", StringComparison.Ordinal)).ShouldBeGreaterThan(40, "west's inventory ran into the budget");
    }

    private sealed class LoggedRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ServiceProvider _services;
        private readonly SendCounter _meter = new();
        private readonly Task _run;

        private LoggedRig()
        {
            World = new ReferenceWitnessWorld(Owners.East, Owners.West).Seed();
            Owners.Override = World.Answer;
            ShardRegistry registry = ShardRegistry.Create(Owners.ShardOptions(), PrototypeBackendCatalog.Profiles);
            Router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192), _meter);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
                .AddSingleton<TimeProvider>(Clock)
                .AddLogging(logging => logging.AddProvider(Logs))
                .AddShardCapabilityRefresh((_, shard) => Router.GetClient(shard))
                .BuildServiceProvider();
            Refresher = _services.GetRequiredService<ShardCapabilityRefresher>();
            _run = Refresher.RunAsync(_stop.Token);
        }

        public PrototypeOwners Owners { get; } = new();

        public ReferenceWitnessWorld World { get; }

        public ManualTimeProvider Clock { get; } = new();

        public CapturedLogs Logs { get; } = new();

        public MultiShardHttpClient Router { get; }

        public ShardCapabilityRefresher Refresher { get; }

        public IReadOnlyDictionary<string, int> RouterSends => _meter.Sends.ToDictionary(p => p.Key.Value, p => p.Value);

        public static async Task<LoggedRig> StartAsync()
        {
            var rig = new LoggedRig();
            await AdapterRig.UntilAsync(() => rig.Refresher.Current.Shards.Values.All(e => e.Evidence is not null));
            return rig;
        }

        public async Task RefreshAsync()
        {
            ShardCapabilitySnapshot before = Refresher.Current;
            Clock.Advance(TimeSpan.FromMinutes(10));
            await AdapterRig.UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                await _run.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                _stop.Dispose();
                await _services.DisposeAsync();
                Router.Dispose();
                Logs.Dispose();
                await Owners.DisposeAsync();
            }
        }
    }

    private sealed class SendCounter : IShardTransferMeter
    {
        public ConcurrentDictionary<ShardId, int> Sends { get; } = new();

        public void RecordSend(ShardId shard) => Sends.AddOrUpdate(shard, 1, (_, count) => count + 1);

        public void RecordResponseBytes(ShardId shard, int count)
        {
        }
    }
}
