using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Shards.UnitTests.Probes;
using Ignixa.Specification.ValueSets.Normative;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// One loopback shard, its real client, and a <see cref="ShardCapabilityRefresher"/> whose fetch is that client's real
/// metadata exchange (unless a test supplies another), driven by a manual clock. Admission, probes and refreshes all
/// travel over the same scripted wire, so a test observes only what a shard would see.
/// </summary>
internal sealed class AdmissionRig : IAsyncDisposable
{
    public const string ProductName = "SyntheticFhir";
    public const string Version = "1.2.3";

    private readonly CancellationTokenSource _stop = new();
    private Task? _run;

    private AdmissionRig(ShardHarness shard, ProbeRoutes routes, ShardCapabilityFetch? fetch, IFederationSearchSpecification specification)
    {
        Shard = shard;
        Routes = routes;
        Refresher = new ShardCapabilityRefresher(
            shard.Registry,
            fetch ?? ((_, cancellationToken) => shard.Client.GetCapabilitiesAsync(cancellationToken)),
            Time,
            specification);
    }

    public static ResourceType Patient => ShardHarness.Patient;

    public static SoftwareIdentityPolicy Policy => SoftwareIdentityPolicy.Exact(ProductName, Version);

    public ShardHarness Shard { get; }

    public ProbeRoutes Routes { get; }

    public ManualTimeProvider Time { get; } = new();

    public ShardCapabilityRefresher Refresher { get; }

    public SearchCertification Certification { get; } = new(
        new Dictionary<SearchParamType, IReadOnlyCollection<string>>(), [], [], [], []);

    /// <summary>The wire exchanges the server received, metadata fetches included.</summary>
    public IEnumerable<string> Wires => Shard.Server.Requests.Select(ProbeScript.Wire);

    public ShardCapabilityEvidence? Evidence => Refresher.Current.Shards[Shard.Shard.Id].Evidence;

    /// <summary>An advertisement of <paramref name="type"/> search, reporting the given software version (none when <see langword="null"/>).</summary>
    public static ScriptedResponse Advertise(string type = "Patient", string? version = Version) => ScriptedResponse.Json(Statement(type, version));

    /// <summary>The statement <see cref="Advertise"/> answers with.</summary>
    public static string Statement(string type = "Patient", string? version = Version) =>
        CapabilityJson.ServerStatement(
            CapabilityJson.Arr(CapabilityJson.SearchableResource(type)),
            extraRoot: version is null ? "" : $$""","software":{"name":"{{ProductName}}","version":"{{version}}"}""");

    /// <summary>A fetch that answers every shard with <paramref name="evidence"/> and sends nothing.</summary>
    public static ShardCapabilityFetch Returning(ShardCapabilityEvidence evidence) =>
        (_, _) => Task.FromResult(evidence);

    /// <summary>Gets whether <see cref="DisposeAsync"/> has completed: the refresh loop stopped and the shard closed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Gets the refresh loop, once started.</summary>
    public Task? Run => _run;

    /// <summary>Starts the rig and returns once the refresher's first fetch has been published, as evidence or a failure.</summary>
    public static Task<AdmissionRig> StartAsync(
        BackendProfile? profile = null,
        ScriptedResponse? advertisement = null,
        Func<ShardHarness, ShardCapabilityFetch>? fetch = null,
        IFederationSearchSpecification? specification = null) =>
        StartCoreAsync(profile, advertisement, fetch, specification, null, CancellationToken.None);

    /// <summary>As the other overload; <paramref name="created"/> sees the rig before its refresh loop starts.</summary>
    public static Task<AdmissionRig> StartAsync(
        Action<AdmissionRig>? created, CancellationToken cancellationToken, Func<ShardHarness, ShardCapabilityFetch>? fetch = null) =>
        StartCoreAsync(null, null, fetch, null, created, cancellationToken);

    private static async Task<AdmissionRig> StartCoreAsync(
        BackendProfile? profile,
        ScriptedResponse? advertisement,
        Func<ShardHarness, ShardCapabilityFetch>? fetch,
        IFederationSearchSpecification? specification,
        Action<AdmissionRig>? created,
        CancellationToken cancellationToken)
    {
        ShardHarness shard = ShardHarness.Start(profile);
        IAsyncDisposable owned = shard;
        try
        {
            var routes = new ProbeRoutes(shard.Server) { Advertisement = advertisement ?? Advertise() };
            var rig = new AdmissionRig(shard, routes, fetch?.Invoke(shard), specification ?? TestSpecifications.R4);
            owned = rig;
            created?.Invoke(rig);
            rig._run = rig.Refresher.RunAsync(rig._stop.Token);
            await Watchdog.EventuallyAsync(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return RigStart.Published(rig.Refresher, rig._run, failuresCount: true);
                },
                "the first capability fetch to be published");
            return rig;
        }
        catch (Exception startup)
        {
            // The caller gets the rig only from a start that succeeded, so a failed start gives back what it started: the rig
            // once it exists, and before that the shard it opened.
            await RigStart.DisposeAfterFailedStartAsync(owned, startup);
            throw;
        }
    }

    /// <summary>Runs one more refresh sweep and returns once its result is published.</summary>
    public async Task RefreshAsync()
    {
        ShardCapabilitySnapshot before = Refresher.Current;
        Time.Advance(TimeSpan.FromMinutes(10));
        await Watchdog.EventuallyAsync(() => !ReferenceEquals(Refresher.Current, before), "the refresh to be published");
    }

    public Task<ShardCapabilityProof?> ProveAsync(CancellationToken cancellationToken, ResourceType? type = null) =>
        ShardCapabilityAdmission.TryProveAsync(
            Shard.Client, Shard.Shard, Refresher, type ?? Patient, Policy, Certification, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync();
            if (_run is not null)
            {
                await _run.WaitAsync(Watchdog.Interval);
            }
        }
        finally
        {
            _stop.Dispose();
            await Shard.DisposeAsync();
            IsDisposed = true;
        }
    }
}
