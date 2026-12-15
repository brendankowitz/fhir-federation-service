using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Adapters;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The real <c>Program</c> with <c>Federation:Backend:Mode=PrototypeCatalog</c> over two synthetic prototype owners. Program
/// composes the whole backend from ordinary configuration; <see cref="Start"/> replaces only its router with the same
/// transport built over the container's own registry and the configured per-call deadline and response limit, trusting
/// just the loopback leaf and presenting a synthetic token, so nothing touches the OS trust store or an identity service.
/// </summary>
/// <remarks>
/// <para>
/// The host reads its <c>Federation</c> settings from <c>appsettings.json</c> in the rig's own content root, as a deployment
/// supplies them. The test factory's <c>UseSetting</c> channel cannot carry them: it passes every parent path as well, with
/// an empty value, and the backend refuses a section that has both a value and nested settings.
/// </para>
/// <para>Dispose the host first: it stops the workers and disposes the router it owns. This rig then stops the owners.</para>
/// </remarks>
internal sealed class CatalogBackendRig : IAsyncDisposable
{
    /// <summary>Both wire limits every configured shard gets.</summary>
    public const int WireLimit = 8192;

    private readonly DirectoryInfo _contentRoot;

    public CatalogBackendRig()
    {
        _contentRoot = Directory.CreateTempSubdirectory("federation-catalog-");
        try
        {
            Owners = new PrototypeOwners();
        }
        catch (Exception setup)
        {
            // No caller holds a rig whose constructor threw, so it releases what it had acquired.
            RigStart.ReleaseAfterFailedSetup(setup, _contentRoot);
            throw;
        }
    }

    public PrototypeOwners Owners { get; }

    public SyntheticCredentials Credentials { get; } = new();

    /// <summary>Gets the registry the configured shard rows bind to; its version is the host's.</summary>
    public ShardRegistry Registry => ShardRegistry.Create(Owners.ShardOptions(), PrototypeBackendCatalog.Profiles);

    /// <summary>Starts a configured host; <paramref name="configure"/> runs after the rig's configuration and can still change anything.</summary>
    /// <param name="configure">The test's changes to the setup.</param>
    /// <param name="loopbackRouter">
    /// Whether a router Program registered is replaced by the loopback one; without it the host keeps the production router
    /// and credential provider.
    /// </param>
    public SearchHost Start(Action<SearchHostSetup>? configure = null, bool loopbackRouter = true) =>
        SearchHost.Start(setup =>
        {
            Configure(setup);
            configure?.Invoke(setup);
            MoveFederationSettingsToContentRoot(setup);
            if (loopbackRouter)
            {
                Action<IServiceCollection>? test = setup.ConfigureServices;
                setup.ConfigureServices = services =>
                {
                    test?.Invoke(services);
                    UseLoopbackRouter(services);
                };
            }
        });

    /// <summary>
    /// Starts a configured host and waits for it to be ready. A witnessed admission makes about a hundred owner exchanges, so
    /// under a loaded parallel suite it can outlast the host's default readiness wait; this waits up to 90 seconds, for
    /// readiness only.
    /// </summary>
    /// <param name="logs">When given, captures the host's log entries.</param>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns the returned host; a failed wait releases it and reports both failures.")]
    public async Task<SearchHost> StartAdmittedAsync(CapturedLogs? logs = null)
    {
        SearchHost host = Start(setup =>
        {
            if (logs is not null)
            {
                setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs);
            }
        });
        try
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            guard.CancelAfter(TimeSpan.FromSeconds(90));
            while (true)
            {
                using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), guard.Token);
                if (ready.IsSuccessStatusCode)
                {
                    return host;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), guard.Token);
            }
        }
        catch (Exception readiness)
        {
            // The caller gets the host only once it is ready; a disposal that fails is reported with the wait's failure.
            RigStart.ReleaseAfterFailedSetup(readiness, host);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Owners.DisposeAsync();
        }
        finally
        {
            _contentRoot.Delete(recursive: true);
        }
    }

    /// <summary>Selects the catalog backend over the owners in place of the corpus shards; the host starts cold and unscripted.</summary>
    private void Configure(SearchHostSetup setup)
    {
        foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith("Federation:Shards:", StringComparison.Ordinal)).ToArray())
        {
            setup.Settings.Remove(key);
        }

        setup.Settings["Federation:Backend:Mode"] = "PrototypeCatalog";
        IReadOnlyList<ShardOptions> shards = Owners.ShardOptions();
        for (int i = 0; i < shards.Count; i++)
        {
            string prefix = $"Federation:Shards:{i}";
            setup.Settings[$"{prefix}:Id"] = shards[i].Id;
            setup.Settings[$"{prefix}:Alias"] = shards[i].Alias;
            setup.Settings[$"{prefix}:BaseUrl"] = shards[i].BaseUrl;
            setup.Settings[$"{prefix}:Profile"] = shards[i].Profile;
            setup.Settings[$"{prefix}:Auth:Type"] = shards[i].Auth!.Type;
            setup.Settings[$"{prefix}:Auth:Resource"] = shards[i].Auth!.Resource;
            setup.Settings[$"{prefix}:WireLimits:MaxGetTargetBytes"] = $"{WireLimit}";
            setup.Settings[$"{prefix}:WireLimits:MaxPostBodyBytes"] = $"{WireLimit}";
        }

        setup.Capabilities = null;
        setup.RegisterTransport = false;
        setup.WaitForReadiness = false;
    }

    private void MoveFederationSettingsToContentRoot(SearchHostSetup setup)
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

        File.WriteAllText(Path.Combine(_contentRoot.FullName, "appsettings.json"), root.ToJsonString());
        setup.Settings[WebHostDefaults.ContentRootKey] = _contentRoot.FullName;
        setup.Settings["hostBuilder:reloadConfigOnChange"] = "false";
    }

    // Only a router Program registered is replaced. The factory registration keeps one owner: the container creates the
    // router once and disposes it with the host. Its per-call deadline and response limit come from the host's own
    // Federation:Timeouts:BackendCall and Federation:Limits:MaxResponseBytes (their defaults when unset), which Program's
    // composition has already validated, so a test sets them as a deployment does.
    private void UseLoopbackRouter(IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(MultiShardHttpClient)))
        {
            return;
        }

        services.RemoveAll<MultiShardHttpClient>();
        services.AddSingleton(provider =>
        {
            var options = new FederationOptions();
            provider.GetRequiredService<IConfiguration>().GetSection(FederationOptions.SectionName).Bind(options);
            return PrototypeOwners.CreateRouter(
                provider.GetRequiredService<ShardRegistry>(),
                Credentials,
                options.Timeouts.BackendCall,
                options.Limits.MaxResponseBytes,
                new ShardRequestLimits(WireLimit, WireLimit));
        });
    }
}
