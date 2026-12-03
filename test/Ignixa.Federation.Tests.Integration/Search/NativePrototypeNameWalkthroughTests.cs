using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The developer-guide walkthrough <c>Patient?name=Orchid&amp;_count=1</c>, run by the stock catalog <c>Program</c> over two
/// real native shards: east is a stock Ignixa server and west a stock Microsoft FHIR Server, both started by
/// <c>deploy/prototype/shards/start.py</c>. The test is opt-in. It runs only when <c>FED_NATIVE_EAST_BASE</c> and
/// <c>FED_NATIVE_WEST_BASE</c> hold the absolute https base URLs that script prints; otherwise it is skipped, so no native
/// behaviour is claimed. When <c>FED_NATIVE_RECEIPTS</c> names a directory, the gateway requests and responses and the direct
/// owner reads are written there.
/// </summary>
/// <remarks>
/// The host is composed exactly as <see cref="CatalogBackendRig"/> composes it, with the two synthetic owners replaced by the
/// native base URLs. The only substitution is the router: it is the production <see cref="MultiShardHttpClient"/> built by its
/// public constructor (OS trust store, no test leaf), with <see cref="SyntheticCredentials"/> because the stock credential
/// provider is pinned to the Azure public cloud and this run must not use Azure. The native shards do not enforce auth.
/// </remarks>
public sealed partial class NativePrototypeNameWalkthroughTests
{
    private const string EastEnvironment = "FED_NATIVE_EAST_BASE";
    private const string WestEnvironment = "FED_NATIVE_WEST_BASE";
    private const string ReceiptsEnvironment = "FED_NATIVE_RECEIPTS";
    private const int WireLimit = 8192;
    private const int MaxPages = 5;

    [Fact]
    public async Task NameSearch_MergesTheSameIdFromTwoNativeOwners_AndFamilyIsStillRefused()
    {
        string? east = Environment.GetEnvironmentVariable(EastEnvironment);
        string? west = Environment.GetEnvironmentVariable(WestEnvironment);
        Assert.SkipWhen(
            string.IsNullOrEmpty(east) || string.IsNullOrEmpty(west),
            $"No native shards were supplied ({EastEnvironment} and {WestEnvironment} are not both set), so no native behavior was validated.");
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string? receipts = Environment.GetEnvironmentVariable(ReceiptsEnvironment);
        if (!string.IsNullOrEmpty(receipts))
        {
            Directory.CreateDirectory(receipts);
        }

        string eastBase = east!.TrimEnd('/');
        string westBase = west!.TrimEnd('/');
        using var contentRoot = new ContentRoot(receipts);
        using SearchHost host = StartHost(contentRoot.Path, eastBase, westBase);

        // 1. Admitted: the catalog backend reads the owners' capability statements and goes ready.
        await host.WaitForReadinessAsync();
        SearchResult ready = await host.GetAsync("/health/ready", token: null);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);
        await WriteAsync(receipts, "ready.txt", $"GET /health/ready\n{(int)ready.StatusCode}\n{ready.Body}", cancellationToken);

        // 2. The first page has one entry and a next link.
        const string Search = "/Patient?name=Orchid&_count=1";
        SearchResult page = await host.GetAsync(Search, host.Token());
        await WriteAsync(receipts, "gateway-page1.json", Receipt(Search, page), cancellationToken);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        page.Entries.Count.ShouldBe(1);
        page.Link("next").ShouldNotBeNull();

        // 3. Following next gives the other owner's entry, and nothing follows it.
        var entries = new List<(string FullUrl, string Resource)>(page.Entries);
        int pages = 1;
        while (page.Link("next") is { } next)
        {
            pages++;
            pages.ShouldBeLessThanOrEqualTo(MaxPages);
            page = await host.FollowAsync(next);
            await WriteAsync(receipts, $"gateway-page{pages}.json", Receipt(SearchHost.ToLocal(next), page), cancellationToken);
            page.StatusCode.ShouldBe(HttpStatusCode.OK);
            if (pages == 2)
            {
                page.Entries.Count.ShouldBe(1);
            }

            entries.AddRange(page.Entries);
        }

        entries.Count.ShouldBe(2);

        // 4. Two owners, the same id, distinct owner-qualified URLs; the same-named non-match never appears.
        entries.Select(e => e.FullUrl).Distinct(StringComparer.Ordinal).Count().ShouldBe(2);
        foreach ((_, string resource) in entries)
        {
            using JsonDocument document = JsonDocument.Parse(resource);
            document.RootElement.GetProperty("resourceType").GetString().ShouldBe("Patient");
            document.RootElement.GetProperty("id").GetString().ShouldBe("dup");
            Families(document.RootElement).ShouldNotContain("Cedar");
        }

        (string FullUrl, string Resource) fromEast = entries.Single(e => e.FullUrl.StartsWith(eastBase + "/", StringComparison.Ordinal));
        (string FullUrl, string Resource) fromWest = entries.Single(e => e.FullUrl.StartsWith(westBase + "/", StringComparison.Ordinal));
        Givens(fromEast.Resource).ShouldContain("Eli");
        Givens(fromWest.Resource).ShouldContain("Gus");

        // 5. Each fullUrl reads the same resource straight from its owner.
        // No redirects: a 302 must fail the 200 assertion rather than be followed and recorded as the owner's answer.
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var direct = new HttpClient(handler, disposeHandler: false);
        await ReadDirectAsync(direct, fromEast, "Eli", receipts, "direct-east.json", cancellationToken);
        await ReadDirectAsync(direct, fromWest, "Gus", receipts, "direct-west.json", cancellationToken);

        // 6. The stock catalog admits name, and only name.
        const string Family = "/Patient?family=Orchid";
        SearchResult refused = await host.GetAsync(Family, host.Token());
        await WriteAsync(receipts, "gateway-family.json", Receipt(Family, refused), cancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task ReadDirectAsync(
        HttpClient direct,
        (string FullUrl, string Resource) entry,
        string given,
        string? receipts,
        string file,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, entry.FullUrl);
        request.Headers.Accept.ParseAdd("application/fhir+json");
        using HttpResponseMessage response = await direct.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        await WriteAsync(receipts, file, $"GET {entry.FullUrl}\n{(int)response.StatusCode}\n{body}", cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using JsonDocument document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("id").GetString().ShouldBe("dup");
        Givens(body).ShouldContain(given);
    }

    // A next URL carries a live continuation token (docs/site/server-paging.md), so only the copy written to disk is redacted;
    // the test follows the original link in memory. The JSON writer may escape '&' as \u0026, so both forms precede the name.
    private static string Receipt(string requestLine, SearchResult result) =>
        Redact($"GET {requestLine}\n{(int)result.StatusCode}\n{result.Body}");

    private static string Redact(string text) => ContinuationToken().Replace(text, "ct=REDACTED");

    [GeneratedRegex(@"(?<=[?&]|\\u0026)ct=[^&""\\\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContinuationToken();

    private static Task WriteAsync(string? receipts, string file, string content, CancellationToken cancellationToken) =>
        receipts is { Length: > 0 }
            ? File.WriteAllTextAsync(Path.Combine(receipts, file), content, cancellationToken)
            : Task.CompletedTask;

    private static IEnumerable<string> Givens(string patient)
    {
        using JsonDocument document = JsonDocument.Parse(patient);
        return [.. Names(document.RootElement).SelectMany(n => n.TryGetProperty("given", out JsonElement given)
            ? given.EnumerateArray().Select(g => g.GetString()!)
            : [])];
    }

    private static IEnumerable<string> Families(JsonElement patient) =>
        [.. Names(patient).Where(n => n.TryGetProperty("family", out _)).Select(n => n.GetProperty("family").GetString()!)];

    private static JsonElement[] Names(JsonElement patient) =>
        patient.TryGetProperty("name", out JsonElement names) ? names.EnumerateArray().ToArray() : [];

    private static SearchHost StartHost(string contentRoot, string eastBase, string westBase) =>
        SearchHost.Start(setup =>
        {
            foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith("Federation:Shards:", StringComparison.Ordinal)).ToArray())
            {
                setup.Settings.Remove(key);
            }

            setup.Settings["Federation:Backend:Mode"] = "PrototypeCatalog";
            (string Id, string Alias, string BaseUrl, string Profile)[] shards =
            [
                ("east", "k7q2", eastBase, PrototypeBackendCatalog.Profiles[0].Name),
                ("west", "p5w8", westBase, PrototypeBackendCatalog.Profiles[1].Name),
            ];
            for (int i = 0; i < shards.Length; i++)
            {
                string prefix = $"Federation:Shards:{i}";
                setup.Settings[$"{prefix}:Id"] = shards[i].Id;
                setup.Settings[$"{prefix}:Alias"] = shards[i].Alias;
                setup.Settings[$"{prefix}:BaseUrl"] = shards[i].BaseUrl;
                setup.Settings[$"{prefix}:Profile"] = shards[i].Profile;
                setup.Settings[$"{prefix}:Auth:Type"] = "ManagedIdentity";
                setup.Settings[$"{prefix}:Auth:Resource"] = "https://synthetic.example";
                setup.Settings[$"{prefix}:WireLimits:MaxGetTargetBytes"] = $"{WireLimit}";
                setup.Settings[$"{prefix}:WireLimits:MaxPostBodyBytes"] = $"{WireLimit}";
            }

            setup.Capabilities = null;
            setup.RegisterTransport = false;
            setup.WaitForReadiness = false;
            MoveFederationSettingsToContentRoot(setup, contentRoot);
            setup.ConfigureServices = UseProductionTlsRouter;
        });

    // The one substitution: the production router, built by its public constructor, so TLS is validated against the OS
    // trust store with no test leaf, but with synthetic credentials because the stock provider is pinned to the Azure
    // public cloud and this run must not use Azure. The native shards do not enforce auth. Nothing else is changed.
    private static void UseProductionTlsRouter(IServiceCollection services)
    {
        // Fail loudly if the stock host stopped registering a router: a router added here would hide a broken host.
        if (!services.Any(d => d.ServiceType == typeof(MultiShardHttpClient)))
        {
            throw new InvalidOperationException("The stock host registered no MultiShardHttpClient to replace.");
        }

        services.RemoveAll<MultiShardHttpClient>();
        services.AddSingleton(provider =>
        {
            var options = new FederationOptions();
            provider.GetRequiredService<IConfiguration>().GetSection(FederationOptions.SectionName).Bind(options);
            var registry = provider.GetRequiredService<ShardRegistry>();
            var limits = new ShardRequestLimits(WireLimit, WireLimit);
            return new MultiShardHttpClient(
                registry,
                new SyntheticCredentials(),
                options.Timeouts.BackendCall,
                options.Limits.MaxResponseBytes,
                registry.Shards.ToDictionary(s => s.Id, _ => limits));
        });
    }

    // The host's Federation settings live in appsettings.json under its content root, as a deployment supplies them; the
    // test factory's UseSetting channel cannot carry nested sections next to their empty parent values.
    private static void MoveFederationSettingsToContentRoot(SearchHostSetup setup, string contentRoot)
    {
        var root = new JsonObject();
        foreach ((string key, string? value) in setup.Settings.Where(s => s.Key.StartsWith("Federation:", StringComparison.Ordinal) && s.Value is not null).ToArray())
        {
            string[] segments = key.Split(':');
            JsonObject node = root;
            foreach (string segment in segments[..^1])
            {
                if (node[segment] is not JsonObject child)
                {
                    child = [];
                    node[segment] = child;
                }

                node = child;
            }

            node[segments[^1]] = value;
            setup.Settings.Remove(key);
        }

        File.WriteAllText(Path.Combine(contentRoot, "appsettings.json"), root.ToJsonString());
        setup.Settings[WebHostDefaults.ContentRootKey] = contentRoot;
        setup.Settings["hostBuilder:reloadConfigOnChange"] = "false";
    }

    /// <summary>A temporary content root, under the receipts directory when there is one, deleted on disposal.</summary>
    private sealed class ContentRoot : IDisposable
    {
        private readonly DirectoryInfo _directory;

        public ContentRoot(string? receipts)
        {
            _directory = string.IsNullOrEmpty(receipts)
                ? Directory.CreateTempSubdirectory("federation-native-")
                : Directory.CreateDirectory(System.IO.Path.Combine(receipts, $"host-{Guid.NewGuid():N}"));
        }

        public string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
