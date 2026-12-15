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
        try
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
        catch (Exception setup)
        {
            // No caller holds a rig whose constructor threw, so it releases what it had acquired.
            RigStart.ReleaseAfterFailedSetup(setup, Router, _owners, _stop);
            throw;
        }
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
        await UntilAsync(() => Refresher.Current.Shards.Values.All(e => e.Evidence is not null || e.Failure is not null), TestContext.Current.CancellationToken);
    }

    public async Task RefreshAsync()
    {
        var before = Refresher.Current;
        Clock.Advance(UntilTheNextSweep(Clock, _started));
        await UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])), TestContext.Current.CancellationToken);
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

    /// <summary>
    /// How long a rig waits, on the real clock, for something that a healthy run reaches in well under a second over loopback:
    /// a condition, the refresher loop's shutdown, or one owner exchange. It bounds only a run that is already failing, so it
    /// is set far above any loaded runner's worst case; a passing run never waits for it.
    /// </summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Polls <paramref name="ready"/> until it holds, failing with a <see cref="TimeoutException"/> after <see cref="Patience"/>.
    /// The test's cancellation and <paramref name="cancellationToken"/> are observed before every poll; an exception
    /// <paramref name="ready"/> throws propagates at once.
    /// </summary>
    /// <exception cref="TimeoutException">The condition did not hold within <see cref="Patience"/>.</exception>
    /// <exception cref="OperationCanceledException">The test or <paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task UntilAsync(Func<bool> ready, CancellationToken cancellationToken = default)
    {
        using var callers = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, cancellationToken);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(callers.Token);
        guard.CancelAfter(Patience);
        try
        {
            while (true)
            {
                callers.Token.ThrowIfCancellationRequested();
                if (ready())
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), guard.Token);
            }
        }
        catch (OperationCanceledException) when (!callers.IsCancellationRequested)
        {
            throw new TimeoutException($"The rig's condition did not hold within {Patience}.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync();
            if (_refresh is not null)
            {
                await _refresh.WaitAsync(Patience);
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
