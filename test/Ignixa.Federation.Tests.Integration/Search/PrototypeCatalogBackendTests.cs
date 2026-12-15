using System.Net;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Adapters;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using StepClock = Ignixa.Federation.Tests.Integration.Search.CapabilityPublicationWorkerTests.StepClock;
using StepTimer = Ignixa.Federation.Tests.Integration.Search.CapabilityPublicationWorkerTests.StepTimer;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The ordinary <c>Program</c> with <c>Federation:Backend:Mode=PrototypeCatalog</c> composes the real backend from
/// configuration alone: the pinned owners are discovered and proven, admission publishes, search, metadata and owner reads
/// go over the wire, publication follows the evidence, and nothing of it exists without the mode.
/// </summary>
public sealed class PrototypeCatalogBackendTests
{
    private const string Search = "/Patient?_id=p1";
    private const string Read = "/shards/k7q2/Patient/p1";
    private const string NotReady =
        """{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"transient","diagnostics":"Federation capabilities are not ready."}]}""";

    // The refresher's sweep timer and the publication worker's cadence wait. The host clock surfaces only these, each
    // elapsing when the test fires it, so every other wait keeps real time.
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WorkerCadence = TimeSpan.FromSeconds(1);

    private static readonly string Patient = Searchsets.Patient("p1");

    [Fact]
    public async Task ValidConfiguration_StartsCold_ThenPublishesFromTheOwners_AndServesSearchMetadataAndTheOwnersRead()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => Unpinned(rig, server, request) ?? Answers(rig, server, request);
        StepClock clock = HostClock();
        using SearchHost host = rig.Start(setup => setup.Time = clock);
        (StepTimer refresh, StepTimer attempt) = await StartupWaitsAsync(clock);
        ShardCapabilityRefresher refresher = host.Services.GetRequiredService<ShardCapabilityRefresher>();

        // Discovered, but west advertises a release the catalog does not pin: an attempt against it admits nothing.
        await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(entry => entry.Evidence is not null), TestContext.Current.CancellationToken);
        attempt = await AttemptAsync(clock, attempt);
        await AssertColdAsync(host, rig);

        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        await RefreshAsync(refresher, refresh);
        await AttemptAsync(clock, attempt);
        await host.WaitForReadinessAsync();

        SearchResult search = await host.GetAsync(Search);
        search.StatusCode.ShouldBe(HttpStatusCode.OK);
        search.Entries.ShouldBe([(rig.Owners.East.BaseUrl + "/Patient/p1", Patient)]);
        (await host.GetAsync("/metadata", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        ReadResponse read = await ReadResponse.GetAsync(host, Read, host.Token());
        read.Status.ShouldBe(200);
        read.Body.ShouldBe(Patient);
        rig.Owners.East.Requests.Count(r => r.Target == "/fhir/Patient/p1").ShouldBe(1);
        rig.Owners.West.Requests.ShouldNotContain(r => r.Target.Contains("/Patient/p1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvidenceThatStopsMatching_WithdrawsPublication_AndRestoredEvidence_RepublishesIt()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        StepClock clock = HostClock();
        using SearchHost host = rig.Start(setup => setup.Time = clock);
        (StepTimer refresh, StepTimer attempt) = await StartupWaitsAsync(clock);
        ShardCapabilityRefresher refresher = host.Services.GetRequiredService<ShardCapabilityRefresher>();
        await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(entry => entry.Evidence is not null), TestContext.Current.CancellationToken);
        attempt = await AttemptAsync(clock, attempt);
        await host.WaitForReadinessAsync();
        (await host.GetAsync(Search)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // West now advertises an unpinned release: the published view is withdrawn at once, and the worker's next attempt
        // cannot admit it again.
        rig.Owners.Override = (server, request) => Unpinned(rig, server, request) ?? Answers(rig, server, request);
        await RefreshAsync(refresher, refresh);
        await AssertColdAsync(host, rig);
        attempt = await AttemptAsync(clock, attempt);
        await AssertColdAsync(host, rig);

        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        await RefreshAsync(refresher, refresh);
        await AttemptAsync(clock, attempt);
        await host.WaitForReadinessAsync();
        (await host.GetAsync(Search)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync("/metadata", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Federation:Shards:1:Profile", "Hostile-Profile-73", "Federation:Shards:1:Profile")]
    [InlineData("Federation:Shards:0:WireLimits:MaxGetTargetBytes", "Hostile-Limit-58", "Federation:Shards:0:WireLimits:MaxGetTargetBytes")]
    [InlineData("Federation:Shards:1:WireLimits", null, "Federation:Shards:1:WireLimits")]
    public async Task InvalidBackendConfiguration_FailsStartup_NamingThePathWithoutTheValue(string key, string? value, string expectedPath)
    {
        await using var rig = new CatalogBackendRig();

        Exception failure = Should.Throw<Exception>(() =>
        {
            using SearchHost host = rig.Start(setup =>
            {
                foreach (string configured in setup.Settings.Keys.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToArray())
                {
                    setup.Settings.Remove(configured);
                }

                if (value is not null)
                {
                    setup.Settings[key] = value;
                }
            });
        });

        OptionsValidationException validation = Chain(failure).OfType<OptionsValidationException>().ShouldHaveSingleItem();
        validation.Failures.ShouldContain(f => f.StartsWith(expectedPath + ":", StringComparison.Ordinal));
        if (value is not null)
        {
            failure.ToString().ShouldNotContain(value);
        }

        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ClientCredentials_ComposeFromTheMountSettings_AndTheSecretIsFirstNeededByACall_WhichFailsClosed()
    {
        await using var rig = new CatalogBackendRig();
        DirectoryInfo mount = Directory.CreateTempSubdirectory("federation-secrets-");
        try
        {
            // The production router and credential provider: no loopback trust, no synthetic token. The mapped file is absent.
            using SearchHost host = rig.Start(
                setup =>
                {
                    for (int i = 0; i < 2; i++)
                    {
                        string auth = $"Federation:Shards:{i}:Auth";
                        setup.Settings[$"{auth}:Type"] = "ClientCredentials";
                        setup.Settings[$"{auth}:TenantId"] = "synthetic-tenant";
                        setup.Settings[$"{auth}:ClientId"] = "synthetic-client";
                        setup.Settings[$"{auth}:SecretName"] = "shard-secret";
                    }

                    setup.Settings["Federation:Backend:SecretMountRoot"] = mount.FullName;
                    setup.Settings["Federation:Backend:SecretFiles:0:Name"] = "shard-secret";
                    setup.Settings["Federation:Backend:SecretFiles:0:FileName"] = "missing-secret.txt";
                },
                loopbackRouter: false);

            ShardCapabilityRefresher refresher = host.Services.GetRequiredService<ShardCapabilityRefresher>();
            await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(entry => entry.Failure is not null), TestContext.Current.CancellationToken);

            refresher.Current.Shards.Values.ShouldAllBe(entry => entry.Failure == ShardCallFailure.CredentialUnavailable && entry.Evidence == null);
            await AssertColdAsync(host, rig);
            rig.Owners.East.Requests.ShouldBeEmpty();
            rig.Owners.West.Requests.ShouldBeEmpty();
        }
        finally
        {
            mount.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("corpus")]
    [InlineData("prototype-rows-without-mode")]
    [InlineData("unconfigured")]
    public async Task WithoutTheMode_NoBackendIsComposed(string start)
    {
        // Only this row configures the rig's owners into the host, so only it can show they are never called.
        await using CatalogBackendRig? rig = start == "prototype-rows-without-mode" ? new CatalogBackendRig() : null;
        using SearchHost host = start switch
        {
            "prototype-rows-without-mode" when rig is not null => rig.Start(setup => setup.Settings.Remove("Federation:Backend:Mode")),
            "unconfigured" => SearchHost.Start(setup =>
            {
                setup.Unconfigure();
                setup.Capabilities = null;
                setup.WaitForReadiness = false;
            }),
            _ => SearchHost.Start(),
        };

        (await host.GetAsync("/health/live", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetService<ShardRegistry>().ShouldBeNull();
        host.Services.GetService<MultiShardHttpClient>().ShouldBeNull();
        host.Services.GetService<ShardCapabilityRefresher>().ShouldBeNull();
        host.Services.GetService<ICapabilityAdmissionSource>().ShouldBeNull();
        host.Services.GetService<IShardReadBinding>().ShouldBeNull();
        host.Services.GetServices<IShardClientFactory>().OfType<HttpShardClientFactory>().ShouldBeEmpty();
        BackendWorkers(host).ShouldBeEmpty();
        if (rig is not null)
        {
            rig.Owners.East.Requests.ShouldBeEmpty();
            rig.Owners.West.Requests.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task OneRegistryRouterAndRefresher_ServeDiscoveryProbesSearchAndReads()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        int[] composed = [];
        using SearchHost host = rig.Start(setup => setup.ConfigureServices = services =>
            composed = [.. new[] { typeof(ShardRegistry), typeof(MultiShardHttpClient), typeof(ShardCapabilityRefresher) }
                .Select(type => services.Count(d => d.ServiceType == type))]);
        await host.WaitForReadinessAsync();

        (await host.GetAsync(Search)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadResponse.GetAsync(host, Read, host.Token())).Status.ShouldBe(200);

        composed.ShouldBe([1, 1, 1]);
        host.Services.GetServices<ICapabilityAdmissionSource>().ShouldHaveSingleItem().ShouldBeOfType<PrototypeCapabilityAdmissionSource>();
        host.Services.GetServices<IShardClientFactory>().ShouldHaveSingleItem().ShouldBeOfType<HttpShardClientFactory>();
        host.Services.GetServices<IShardReadBinding>().ShouldHaveSingleItem().ShouldBeOfType<HttpShardReadBinding>();
        BackendWorkers(host).ShouldHaveSingleItem();

        // Discovery, the admission probes, the search and the read all left through the one container router: only it
        // presents the synthetic token.
        RecordedRequest[] wire = [.. rig.Owners.East.Requests, .. rig.Owners.West.Requests];
        wire.Select(r => r.Target).ShouldContain("/fhir/metadata");
        wire.Select(r => r.Target).ShouldContain("/fhir/Patient?ignixa-strict-probe=1&_count=1");
        wire.Select(r => r.Target).ShouldContain(t => t.StartsWith("/fhir/Patient?_id=p1", StringComparison.Ordinal));
        wire.Select(r => r.Target).ShouldContain("/fhir/Patient/p1");
        wire.ShouldAllBe(r => r.HeaderValues("Authorization").SequenceEqual(new[] { "Bearer " + SyntheticCredentials.Token }));
        rig.Credentials.Calls.ShouldBe(wire.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockReverseInclude_IsRefusedBeforeAnyOwnerIo_ThoughTheDefaultResolverIsBound(bool post)
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();
        const string Query = "_id=p1&_revinclude=Observation:subject";

        SearchResult refused = post ? await host.PostFormAsync("/Patient/_search", Query) : await host.GetAsync("/Patient?" + Query);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        SearchesOnTheWire(rig).ShouldBe(0);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests)
            .ShouldNotContain(r => r.Target.Contains("Observation", StringComparison.Ordinal));
        (await host.GetAsync("/metadata", token: null)).Body.ShouldNotContain("searchRevInclude");
        host.Services.GetServices<IRevIncludePageResolver>().ShouldHaveSingleItem().ShouldBeOfType<RevIncludePageResolver>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockForwardInclude_IsRefusedBeforeAnyOwnerIo(bool post)
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => Answers(rig, server, request);
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();
        const string Query = "_id=p1&_include=Patient:organization";

        SearchResult refused = post ? await host.PostFormAsync("/Patient/_search", Query) : await host.GetAsync("/Patient?" + Query);

        // The stock profile certifies no include extraction, so the planner refuses as it did before the route served any.
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        SearchesOnTheWire(rig).ShouldBe(0);
        (await host.GetAsync("/metadata", token: null)).Body.ShouldNotContain("searchInclude");
    }

    private static StepClock HostClock() => new(due => due == RefreshInterval || due == WorkerCadence);

    // Starting the host creates the refresher's one periodic timer and, once its first attempt ends, the worker's first
    // cadence wait, in either order. Every wait surfaced after these two is the worker's.
    private static async Task<(StepTimer Refresh, StepTimer Attempt)> StartupWaitsAsync(StepClock clock)
    {
        StepTimer[] waits = [await clock.NextWaitAsync(), await clock.NextWaitAsync()];
        waits.Select(wait => wait.Due).Order().ShouldBe([WorkerCadence, RefreshInterval]);
        return (waits.Single(wait => wait.Due == RefreshInterval), waits.Single(wait => wait.Due == WorkerCadence));
    }

    // Ends the worker's pending wait, so it attempts admission unless a current view is installed. It starts its next wait
    // only once that attempt, and any install, has finished; that wait is returned.
    private static async Task<StepTimer> AttemptAsync(StepClock clock, StepTimer wait)
    {
        wait.Fire();
        StepTimer next = await clock.NextWaitAsync();
        next.Due.ShouldBe(WorkerCadence);
        return next;
    }

    private static async Task RefreshAsync(ShardCapabilityRefresher refresher, StepTimer refresh)
    {
        ShardCapabilitySnapshot before = refresher.Current;
        refresh.Fire();
        await AdapterRig.UntilAsync(() => refresher.Current.Shards.All(entry => !ReferenceEquals(entry.Value, before.Shards[entry.Key])), TestContext.Current.CancellationToken);
    }

    // Cold refuses before any owner sees the search.
    private static async Task AssertColdAsync(SearchHost host, CatalogBackendRig rig)
    {
        int searched = SearchesOnTheWire(rig);
        (await host.GetAsync("/health/live", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync("/health/ready", token: null)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        SearchResult metadata = await host.GetAsync("/metadata", token: null);
        metadata.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        metadata.Body.ShouldBe(NotReady);
        SearchResult search = await host.GetAsync(Search);
        search.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        search.Body.ShouldBe(NotReady);
        SearchesOnTheWire(rig).ShouldBe(searched);
    }

    private static int SearchesOnTheWire(CatalogBackendRig rig) =>
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests).Count(r => r.Target.Contains("_id=p1", StringComparison.Ordinal));

    // West advertises a release the catalog does not pin; nothing else differs.
    private static ScriptedResponse? Unpinned(CatalogBackendRig rig, LoopbackFhirServer server, RecordedRequest request) =>
        ReferenceEquals(server, rig.Owners.West) && request.Target == "/fhir/metadata"
            ? ScriptedResponse.Json(PrototypeOwners.Metadata("west").Replace("\"version\": \"1.0.0\"", "\"version\": \"9.9.9\"", StringComparison.Ordinal))
            : null;

    // Only east holds Patient/p1; the read itself is in the owners' default script. A first page reports the search it
    // answers in its self link.
    private static ScriptedResponse? Answers(CatalogBackendRig rig, LoopbackFhirServer server, RecordedRequest request)
    {
        if (!request.Target.StartsWith("/fhir/Patient?_id=p1", StringComparison.Ordinal))
        {
            return null;
        }

        string self = server.BaseUrl + request.Target["/fhir".Length..];
        return ScriptedResponse.Json(ReferenceEquals(server, rig.Owners.East)
            ? Searchsets.Page(self, null, null, Searchsets.Entry(Patient))
            : Searchsets.Page(self));
    }

    private static List<IHostedService> BackendWorkers(SearchHost host) =>
        [.. host.Services.GetServices<IHostedService>().Where(s => s.GetType().Assembly == typeof(ShardCapabilityRefresher).Assembly)];

    private static IEnumerable<Exception> Chain(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions.SelectMany(Chain))
                {
                    yield return inner;
                }

                yield break;
            }
        }
    }
}
