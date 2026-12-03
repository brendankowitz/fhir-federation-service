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

        // 3. Following next gives the other owner's entry, and nothing follows it. The raw Bundle bodies are kept: the
        // witness below reads search.mode, which SearchResult.Entries drops.
        var bodies = new List<string> { page.Body };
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

            bodies.Add(page.Body);
        }

        // 4. Exactly the two raw matches, canonical unversioned owner URLs, before anything is read from an owner.
        NameWalkthroughWitness.AssertExactlyTheTwoDups(bodies, eastBase, westBase);

        // 5. Each of those exact URLs reads the same resource straight from its owner.
        // No redirects: a 302 must fail the 200 assertion rather than be followed and recorded as the owner's answer.
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var direct = new HttpClient(handler, disposeHandler: false);
        await ReadDirectAsync(direct, NameWalkthroughWitness.DupUrl(eastBase), "Eli", receipts, "direct-east.json", cancellationToken);
        await ReadDirectAsync(direct, NameWalkthroughWitness.DupUrl(westBase), "Gus", receipts, "direct-west.json", cancellationToken);

        // 6. The stock catalog admits name, and only name.
        const string Family = "/Patient?family=Orchid";
        SearchResult refused = await host.GetAsync(Family, host.Token());
        await WriteAsync(receipts, "gateway-family.json", Receipt(Family, refused), cancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task ReadDirectAsync(
        HttpClient direct,
        string url,
        string given,
        string? receipts,
        string file,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/fhir+json");
        using HttpResponseMessage response = await direct.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        await WriteAsync(receipts, file, $"GET {url}\n{(int)response.StatusCode}\n{body}", cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using JsonDocument document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("resourceType").GetString().ShouldBe("Patient");
        document.RootElement.GetProperty("id").GetString().ShouldBe("dup");
        NameWalkthroughWitness.FamilyName(document.RootElement).ShouldBe("Orchid");
        NameWalkthroughWitness.GivenName(document.RootElement).ShouldBe(given);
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

/// <summary>
/// What counts as a successful <c>Patient?name=Orchid&amp;_count=1</c> run (docs/guides/client-developer-guide.md, "What counts
/// as success"), read from the raw gateway Bundle pages. <c>SearchResult.Entries</c> drops <c>search.mode</c>, so a pair of
/// <c>include</c> entries would pass a check built on it; this reads the Bundle JSON itself.
/// </summary>
internal static class NameWalkthroughWitness
{
    /// <summary>Gets the one canonical, unversioned URL of <c>Patient/dup</c> at an owner.</summary>
    public static string DupUrl(string ownerBase) => ownerBase.TrimEnd('/') + "/Patient/dup";

    /// <summary>Reads every entry of every page, in order, whatever its mode or resource.</summary>
    public static IReadOnlyList<Entry> Read(IEnumerable<string> rawPageBodies)
    {
        var entries = new List<Entry>();
        foreach (string body in rawPageBodies)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("entry", out JsonElement page))
            {
                continue;
            }

            foreach (JsonElement entry in page.EnumerateArray())
            {
                string mode = entry.TryGetProperty("search", out JsonElement search) && search.TryGetProperty("mode", out JsonElement m)
                    ? m.GetString() ?? string.Empty
                    : string.Empty;
                string fullUrl = entry.TryGetProperty("fullUrl", out JsonElement url) ? url.GetString() ?? string.Empty : string.Empty;
                if (entry.TryGetProperty("resource", out JsonElement resource))
                {
                    entries.Add(new Entry(
                        mode,
                        fullUrl,
                        resource.TryGetProperty("resourceType", out JsonElement type) ? type.GetString() ?? string.Empty : string.Empty,
                        resource.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? string.Empty : string.Empty,
                        GivenName(resource),
                        FamilyName(resource)));
                }
                else
                {
                    entries.Add(new Entry(mode, fullUrl, string.Empty, string.Empty, string.Empty, string.Empty));
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Requires exactly two entries across all pages, both raw <c>match</c> entries of <c>Patient/dup</c>, whose full URLs,
    /// family and given names are exactly the east canonical URL with Orchid Eli and the west canonical URL with Orchid Gus.
    /// Full URLs compare as strings, so a version, query string, trailing slash, other id or other host fails, as does any
    /// extra entry of any mode. The family must be exactly Orchid: a same-id patient named otherwise does not match
    /// <c>name=Orchid</c>.
    /// </summary>
    public static void AssertExactlyTheTwoDups(IEnumerable<string> rawPageBodies, string eastBase, string westBase)
    {
        IReadOnlyList<Entry> entries = Read(rawPageBodies);
        entries.Count.ShouldBe(2, "Exactly two entries must appear across all pages.");
        entries.Select(e => e.Mode).ShouldAllBe(mode => mode == "match", "Every entry must be a raw match.");
        entries.ShouldAllBe(e => e.ResourceType == "Patient" && e.Id == "dup", "Both matches must be Patient/dup.");
        (string FullUrl, string Family, string Given)[] expected =
            [(DupUrl(eastBase), "Orchid", "Eli"), (DupUrl(westBase), "Orchid", "Gus")];
        entries.Select(e => (e.FullUrl, e.Family, e.Given)).OrderBy(t => t.FullUrl, StringComparer.Ordinal).ShouldBe(
            expected.OrderBy(t => t.FullUrl, StringComparer.Ordinal),
            "The matches must be exactly the canonical east and west URLs, each with family Orchid and its own given name.");
    }

    /// <summary>Gets the Patient's family names, comma-joined: one name for the fixture's single-name patients.</summary>
    public static string FamilyName(JsonElement patient) =>
        patient.TryGetProperty("name", out JsonElement names) && names.ValueKind == JsonValueKind.Array
            ? string.Join(
                ",",
                names.EnumerateArray()
                    .Where(n => n.TryGetProperty("family", out _))
                    .Select(n => n.GetProperty("family").GetString() ?? string.Empty))
            : string.Empty;

    /// <summary>Gets the Patient's given names, comma-joined: one name for the fixture's single-given patients.</summary>
    public static string GivenName(JsonElement patient) =>
        patient.TryGetProperty("name", out JsonElement names) && names.ValueKind == JsonValueKind.Array
            ? string.Join(
                ",",
                names.EnumerateArray()
                    .Where(n => n.TryGetProperty("given", out _))
                    .SelectMany(n => n.GetProperty("given").EnumerateArray().Select(g => g.GetString() ?? string.Empty)))
            : string.Empty;

    /// <summary>One Bundle entry as the witness sees it.</summary>
    internal readonly record struct Entry(string Mode, string FullUrl, string ResourceType, string Id, string Given, string Family);
}
