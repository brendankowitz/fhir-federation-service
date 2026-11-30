using System.Reflection;
using System.Security.Cryptography.X509Certificates;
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
    private readonly CancellationTokenSource _stop = new();
    private Task? _refresh;

    public AdapterRig(ShardRequestLimits? limits = null, TimeSpan? callTimeout = null, ShardRegistry? registry = null)
    {
        Registry = registry ?? CreateRegistry();
        // Shards exposes leaf trust only to its own tests. Reuse that existing seam, not a new production hook.
        ConstructorInfo constructor = typeof(MultiShardHttpClient).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(ShardRegistry), typeof(IShardCredentialProvider), typeof(TimeSpan), typeof(long),
                typeof(IReadOnlyDictionary<ShardId, ShardRequestLimits>), typeof(IShardTransferMeter), typeof(X509Certificate2)])!;
        Router = (MultiShardHttpClient)constructor.Invoke(
            [Registry, Credentials, callTimeout ?? TimeSpan.FromSeconds(10), 1L << 20,
                Registry.Shards.ToDictionary(s => s.Id, _ => limits ?? new ShardRequestLimits(8192, 8192)),
                null, LoopbackCertificate.Trust]);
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
        East.Router = request => Answer(East, "east", request);
        West.Router = request => Answer(West, "west", request);
    }

    public static ResourceType Patient { get; } = ResourceType.Parse("Patient");

    public LoopbackFhirServer East { get; } = new();
    public LoopbackFhirServer West { get; } = new();
    public SyntheticCredentials Credentials { get; } = new();
    public ManualTimeProvider Clock { get; } = new();
    public ShardRegistry Registry { get; }
    public MultiShardHttpClient Router { get; }
    public ShardCapabilityRefresher Refresher { get; }
    public Func<ShardDescriptor, CancellationToken, Task>? AfterFetch { get; set; }
    public Func<LoopbackFhirServer, RecordedRequest, ScriptedResponse?>? Override { get; set; }

    public ShardRegistry CreateRegistry() =>
        ShardRegistry.Create(
            [Options("east", "k7q2", East, 0), Options("west", "p5w8", West, 1)],
            PrototypeBackendCatalog.Profiles);

    public async Task StartAsync()
    {
        _refresh = Refresher.RunAsync(_stop.Token);
        await UntilAsync(() => Refresher.Current.Shards.Values.All(e => e.Evidence is not null || e.Failure is not null));
    }

    public async Task RefreshAsync()
    {
        var before = Refresher.Current;
        Clock.Advance(TimeSpan.FromMinutes(10));
        await UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])));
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
            await East.DisposeAsync();
            await West.DisposeAsync();
        }
    }

    private ScriptedResponse? Answer(LoopbackFhirServer server, string owner, RecordedRequest request)
    {
        if (Override?.Invoke(server, request) is { } response)
        {
            return response;
        }

        return request.Target switch
        {
            "/fhir/metadata" => ScriptedResponse.Json(Metadata(owner)),
            "/fhir/Patient?_count=1" => ScriptedResponse.Json(Searchsets.Page(server.BaseUrl + "/Patient?_count=1")),
            "/fhir/Patient?ignixa-strict-probe=1&_count=1" => ScriptedResponse.Status(400),
            "/fhir/Patient?_sort=_lastUpdated&_count=1" => ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + "/Patient?_sort=_lastUpdated&_count=1",
                server.BaseUrl + "/Patient?ct=next",
                null, Searchsets.Entry(Searchsets.Patient("a1", lastUpdated: "2026-01-01T00:00:00Z")))),
            "/fhir/Patient?ct=next" => ScriptedResponse.Json(Searchsets.Page(
                null, null, null, Searchsets.Entry(Searchsets.Patient("b1", lastUpdated: "2026-01-02T00:00:00Z")))),
            "/fhir/Patient/p1" => ScriptedResponse.Json(Searchsets.Patient("p1")),
            _ => null,
        };
    }

    private static string Metadata(string owner)
    {
        using Stream stream = typeof(AdapterRig).Assembly.GetManifestResourceStream($"Prototype.{owner}-metadata.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static ShardOptions Options(string id, string alias, LoopbackFhirServer server, int profile) =>
        new()
        {
            Id = id,
            Alias = alias,
            BaseUrl = server.BaseUrl,
            Profile = PrototypeBackendCatalog.Profiles[profile].Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
        };
}
