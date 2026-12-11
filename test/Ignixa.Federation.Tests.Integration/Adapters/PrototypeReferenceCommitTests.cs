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
        ExhaustTheBudgetOnWest(rig.World);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2)", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
        rig.World.West.Server.Requests.Count(r => r.Target.Contains("Observation", StringComparison.Ordinal)).ShouldBeGreaterThan(40, "west's inventory ran into the budget");
    }

    /// <summary>
    /// East holds every inexpensive witness but only one distinct code, and west's inventory exhausts the byte budget: east's
    /// completed inventory already rules out the code pair, so the Patient view is kept without another request.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedAfterAnotherOwnerProvedCodeAbsence_StillFallsBackToThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync();
        List<StoredObservation> east = rig.World.East.Observations;
        for (int i = 0; i < east.Count; i++)
        {
            east[i] = east[i] with { Codes = ["c-one"] };
        }

        ExhaustTheBudgetOnWest(rig.World);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2) has no complete witness set against shard west (p5w8); missing distinct-codes", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// East's completed inventory holds a complete witness set, and west's inventory exhausts the byte budget: nothing read
    /// settles absence, so the host stays cold and the warning names the exhausted owner and its peer.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedWithNoAbsenceProven_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync();
        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
    }

    /// <summary>
    /// East's inventory is row-capped and its read rows carry one code; west then exhausts the byte budget. East's unread tail
    /// could still hold a qualifying code pair, so nothing proves absence: cold, naming the exhausted owner, not Patient-only.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedByOnePeer_DoesNotLetAnotherOwnersTruncatedInventoryProveCodeAbsence()
    {
        await using var rig = await LoggedRig.StartAsync();
        List<StoredObservation> east = rig.World.East.Observations;
        for (int i = 0; i < east.Count; i++)
        {
            east[i] = east[i] with { Codes = ["c-one"] };
        }

        for (int i = 0; i < 70; i++)
        {
            rig.World.East.AddObservation($"e-fill-{i:00}", null, "c-one");
        }

        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
    }

    /// <summary>
    /// East holds the shared Patient and another, y, with witnesses only for y; west's Patient inventory is row-capped before
    /// y, and west then exhausts the byte budget. East's missing witness for the shared Patient does not rule the pair out:
    /// west's unread Patient tail could hold y. Cold, naming the exhausted owner, not Patient-only.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedByAPeerWithATruncatedPatientInventory_DoesNotRuleThePairOut()
    {
        await using var rig = await LoggedRig.StartAsync();
        WitnessOwner east = rig.World.East;
        WitnessOwner west = rig.World.West;
        east.Observations.RemoveAll(o => o.Id == "e-rel");
        east.AddPatient("y", "Yew", "Zed");
        east.AddObservation("e-y-rel", "Patient/y", "c-e-y-rel");
        east.AddObservation("e-y-own", $"{east.BaseUrl}/Patient/y", "c-e-y-own");
        east.AddObservation("e-y-for", $"{west.BaseUrl}/Patient/y", "c-e-y-for");
        for (int i = 0; i < 70; i++)
        {
            west.AddPatient($"wf-{i:00}", "Filler", "Fay");
        }

        west.AddPatient("y", "Yew", "Ida");
        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
    }

    /// <summary>
    /// West's first Observation cannot be decoded and its inventory then exhausts the byte budget: the row is checked as it
    /// arrives, so the contract failure refuses the run rather than being discarded with the unfinished read.
    /// </summary>
    [Fact]
    public async Task AnUndecodableRowReadBeforeTheBudgetRunsOut_IsAContractFailure()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.West.Observations.Insert(0, new StoredObservation("w-bad", null, ["c-w-bad"], "2026-01-01T00:00:01Z") { RawSubject = "\"\\uD800\"" });
        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Inventory failed on shard west (p5w8)");
    }

    /// <summary>
    /// East declares only the untyped include and west only the typed one: each passes alone, but the common view plans no
    /// include. With complete live witnesses that is a refusal naming the pair and step, never a silent Patient-only view.
    /// </summary>
    [Fact]
    public async Task MixedIncludeDeclarations_WithCompleteWitnesses_RefuseNamingThePairAndStep()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.AdvertisesOnlyUntypedInclude = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe ViewPlanning failed on shard east (k7q2) against shard west (p5w8)");
        refused.Message.ShouldNotContain("127.0.0.1");
    }

    /// <summary>Mixed include declarations without a complete witness set are still absence: the Patient view, logged.</summary>
    [Fact]
    public async Task MixedIncludeDeclarations_WithoutCompleteWitnesses_KeepThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AdvertisesOnlyUntypedInclude = true;
            world.West.Observations.RemoveAll(o => o.Id == "w-for");
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard west (p5w8) has no complete witness set against shard east (k7q2); missing foreign-absolute", customMessage: logs);
    }

    /// <summary>
    /// East's wire limit admits every single-key request it receives but not the lookup naming both owners' Patients, so the
    /// revinclude compiler refuses east's request before anything is sent: the warning blames east, not the last owner queried.
    /// </summary>
    [Fact]
    public async Task ARevIncludeLookupThatDoesNotFitOneOwner_BlamesThatOwner()
    {
        int limit;
        await using (LoggedRig measured = await LoggedRig.StartAsync())
        {
            (await PrototypeBackendCatalog.TryAdmitAsync(measured.Router, measured.Refresher, Ct)).ShouldNotBeNull();
            RecordedRequest[] east = [.. measured.Owners.East.Requests];
            int bothKeys = Array.FindIndex(east, r => r.Target.Contains("subject=", StringComparison.Ordinal)
                && (r.Target.Contains(',', StringComparison.Ordinal) || r.Target.Contains("%2C", StringComparison.OrdinalIgnoreCase)));
            bothKeys.ShouldBeGreaterThan(0);
            int before = east[..bothKeys].Max(r => r.Target.Length);
            int needed = east[bothKeys].Target.Length;
            (needed - before).ShouldBeGreaterThan(16, "the two-key lookup is clearly longer than anything east received before it");
            limit = before + ((needed - before) / 2);
        }

        await using var rig = await LoggedRig.StartAsync(limits: new Dictionary<string, ShardRequestLimits> { ["east"] = new(limit, 8192) });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe ReferenceLookup failed on shard east (k7q2) against shard west (p5w8)");
        refused.Message.ShouldNotContain("subject=");
        refused.Message.ShouldNotContain("127.0.0.1");
    }

    // West's Observation inventory outgrows the run's byte budget: about 36 MB in 600 KB pages against 32 MiB.
    private static void ExhaustTheBudgetOnWest(ReferenceWitnessWorld world)
    {
        string padding = new('x', 600_000);
        for (int i = 0; i < 60; i++)
        {
            world.West.Observations.Add(new StoredObservation($"pad-{i:00}", null, ["c-pad"], "2026-01-01T10:00:00Z") { Padding = padding });
        }
    }

    private sealed class LoggedRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ServiceProvider _services;
        private readonly SendCounter _meter = new();
        private readonly Task _run;

        private LoggedRig(Action<ReferenceWitnessWorld>? arrange, IReadOnlyDictionary<string, ShardRequestLimits>? limits)
        {
            World = new ReferenceWitnessWorld(Owners.East, Owners.West).Seed();
            arrange?.Invoke(World);
            Owners.Override = World.Answer;
            ShardRegistry registry = ShardRegistry.Create(Owners.ShardOptions(), PrototypeBackendCatalog.Profiles);
            Router = PrototypeOwners.CreateRouter(
                registry, new SyntheticCredentials(), TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192), _meter, limits);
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

        public static async Task<LoggedRig> StartAsync(
            Action<ReferenceWitnessWorld>? arrange = null, IReadOnlyDictionary<string, ShardRequestLimits>? limits = null)
        {
            var rig = new LoggedRig(arrange, limits);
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
