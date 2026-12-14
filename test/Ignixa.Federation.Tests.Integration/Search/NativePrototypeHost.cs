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

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The opt-in native runs' one host composition: the stock catalog <c>Program</c> (<c>Federation:Backend:Mode=PrototypeCatalog</c>)
/// over two real native shards started by <c>deploy/prototype/shards/start.py</c>, east a stock Ignixa server and west a stock
/// Microsoft FHIR Server. A run is opted in only when <c>FED_NATIVE_EAST_BASE</c> and <c>FED_NATIVE_WEST_BASE</c> hold the
/// absolute https base URLs that script prints; otherwise the caller is skipped, so no native behavior is claimed. When
/// <c>FED_NATIVE_RECEIPTS</c> names a directory, the caller writes its receipts there.
/// </summary>
/// <remarks>
/// The host is composed exactly as <see cref="CatalogBackendRig"/> composes it, with the two synthetic owners replaced by the
/// native base URLs. The only substitution is the router: it is the production <see cref="MultiShardHttpClient"/> built by its
/// public constructor (OS trust store, no test leaf), with <see cref="SyntheticCredentials"/> because the stock credential
/// provider is pinned to the Azure public cloud and this run must not use Azure. The native shards do not enforce auth.
/// </remarks>
internal static partial class NativePrototypeHost
{
    public const string EastEnvironment = "FED_NATIVE_EAST_BASE";
    public const string WestEnvironment = "FED_NATIVE_WEST_BASE";
    public const string ReceiptsEnvironment = "FED_NATIVE_RECEIPTS";
    public const int WireLimit = 8192;

    /// <summary>The two native bases, without a trailing slash; skips the calling test when they are not both set.</summary>
    public static (string East, string West) RequireBases()
    {
        string? east = Environment.GetEnvironmentVariable(EastEnvironment);
        string? west = Environment.GetEnvironmentVariable(WestEnvironment);
        Assert.SkipWhen(
            string.IsNullOrEmpty(east) || string.IsNullOrEmpty(west),
            $"No native shards were supplied ({EastEnvironment} and {WestEnvironment} are not both set), so no native behavior was validated.");
        return (east!.TrimEnd('/'), west!.TrimEnd('/'));
    }

    /// <summary>The receipts directory, created, or <see langword="null"/> when none was named.</summary>
    public static string? Receipts()
    {
        string? receipts = Environment.GetEnvironmentVariable(ReceiptsEnvironment);
        if (string.IsNullOrEmpty(receipts))
        {
            return null;
        }

        Directory.CreateDirectory(receipts);
        return receipts;
    }

    /// <summary>Starts the stock catalog host over the two native bases; it is not waited for.</summary>
    /// <param name="contentRoot">The host's content root, where its <c>appsettings.json</c> is written.</param>
    /// <param name="eastBase">East's base URL.</param>
    /// <param name="westBase">West's base URL.</param>
    /// <param name="configureServices">The test's own service changes, such as a log capture; applied before the router swap.</param>
    public static SearchHost Start(string contentRoot, string eastBase, string westBase, Action<IServiceCollection>? configureServices = null) =>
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
            setup.ConfigureServices = services =>
            {
                configureServices?.Invoke(services);
                UseProductionTlsRouter(services);
            };
        });

    // A next URL carries a live continuation token (docs/site/server-paging.md), so only the copy written to disk is redacted;
    // the test follows the original link in memory. The JSON writer may escape '&' as \u0026, so both forms precede the name.
    public static string Receipt(string requestLine, SearchResult result) =>
        Redact($"GET {requestLine}\n{(int)result.StatusCode}\n{result.Body}");

    public static string Redact(string text) => ContinuationToken().Replace(text, "ct=REDACTED");

    public static Task WriteAsync(string? receipts, string file, string content, CancellationToken cancellationToken) =>
        receipts is { Length: > 0 }
            ? File.WriteAllTextAsync(Path.Combine(receipts, file), content, cancellationToken)
            : Task.CompletedTask;

    [GeneratedRegex(@"(?<=[?&]|\\u0026)ct=[^&""\\\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContinuationToken();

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
    internal sealed class ContentRoot : IDisposable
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
