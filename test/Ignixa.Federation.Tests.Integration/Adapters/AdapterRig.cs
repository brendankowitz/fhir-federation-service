using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>Real transport, discovery and probes over two synthetic TLS owners; nothing is added to the OS trust store.</summary>
internal sealed class AdapterRig : IAsyncDisposable
{
    private readonly PrototypeOwners _owners = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _refresh;
    private DateTimeOffset _started;

    public AdapterRig(ShardRequestLimits? limits = null, TimeSpan? callTimeout = null, ShardRegistry? registry = null)
    {
        Registry = registry ?? CreateRegistry();
        Router = PrototypeOwners.CreateRouter(
            Registry, Credentials, callTimeout ?? TimeSpan.FromSeconds(10), 1L << 20, limits ?? new ShardRequestLimits(8192, 8192));
        Refresher = new ShardCapabilityRefresher(
            Registry,
            async (shard, token) =>
            {
                var evidence = await Router.GetClient(shard).GetCapabilitiesAsync(token);
                if (AfterFetch is { } afterFetch)
                {
                    await afterFetch(shard, token);
                }

                return evidence;
            },
            Clock,
            TestSpecifications.R4);
    }

    public static ResourceType Patient { get; } = ResourceType.Parse("Patient");

    public LoopbackFhirServer East => _owners.East;
    public LoopbackFhirServer West => _owners.West;
    public SyntheticCredentials Credentials { get; } = new();
    public ManualTimeProvider Clock { get; } = new();
    public ShardRegistry Registry { get; }
    public MultiShardHttpClient Router { get; }
    public ShardCapabilityRefresher Refresher { get; }
    public Func<ShardDescriptor, CancellationToken, Task>? AfterFetch { get; set; }
    public Func<LoopbackFhirServer, RecordedRequest, ScriptedResponse?>? Override
    {
        get => _owners.Override;
        set => _owners.Override = value;
    }

    public ShardRegistry CreateRegistry() => ShardRegistry.Create(_owners.ShardOptions(), PrototypeBackendCatalog.Profiles);

    public async Task StartAsync()
    {
        _started = Clock.GetUtcNow();
        _refresh = Refresher.RunAsync(_stop.Token);
        await UntilAsync(() => Refresher.Current.Shards.Values.All(e => e.Evidence is not null || e.Failure is not null));
    }

    public async Task RefreshAsync()
    {
        var before = Refresher.Current;
        Clock.Advance(UntilTheNextSweep(Clock, _started));
        await UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])));
    }

    /// <summary>
    /// How far the clock is from the refresher's next ten-minute sweep, counted from when its loop started: a refresh moves
    /// the clock only that far, so a run in flight sees no more time pass than the refresh needs.
    /// </summary>
    public static TimeSpan UntilTheNextSweep(TimeProvider clock, DateTimeOffset started)
    {
        TimeSpan interval = TimeSpan.FromMinutes(10);
        return interval - TimeSpan.FromTicks((clock.GetUtcNow() - started).Ticks % interval.Ticks);
    }

    public static RequestBudget Budget(int calls = 40, long bytes = 1 << 20, CancellationToken token = default) =>
        new(new LimitOptions { BackendCallsPerShard = calls, MaxResponseBytes = bytes },
            new TimeoutOptions { Request = TimeSpan.FromSeconds(30) }, 1, TimeProvider.System, token);

    public ResourceKey Key(int owner = 0) => new(Registry.Shards[owner].Id, Patient, ResourceId.Parse("p1"));

    public ShardSearchRequest Search(int owner = 0) =>
        new(Registry.Shards[owner].Id, Patient, [], 1, ShardSearchMethod.Get);

    public static async Task UntilAsync(Func<bool> ready)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        while (!ready())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), guard.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync();
            if (_refresh is not null)
            {
                await _refresh.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            _stop.Dispose();
            Router.Dispose();
            await _owners.DisposeAsync();
        }
    }
}
