using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Builder;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Api.Search;
using System.Text.Json.Nodes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Adapters;
using Ignixa.Federation.Tests.Integration.Writes;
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
/// <para>
/// <b>Release check (vNext A1).</b> Every owner is also configured with a distinct write credential and the host with a write
/// role, writes staying disabled unless a test enables them, so every rig test replays its v1 traffic with write identities
/// present. Disposal then fails if any write identity was acquired or an owner received a token this rig's provider did not
/// issue (<see cref="AssertNoWriteIdentityOrForwarding"/>). Such a failure replaces the test's own, deliberately: it is the
/// more serious defect.
/// </para>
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

    /// <summary>
    /// Gets or sets a last edit of the <c>Federation</c> JSON before it is written to <c>appsettings.json</c>, for shapes a
    /// key/value setting cannot express: an explicit <see langword="null"/>, an empty object, or a scalar where an object belongs.
    /// </summary>
    public Action<JsonObject>? EditSettingsFile { get; set; }

    /// <summary>Gets the write identities configured on the owners; none may ever be acquired while writes cannot dispatch.</summary>
    public IReadOnlySet<ShardAuth> WriteIdentities =>
        ShardRegistry.Create(
                [.. Owners.ShardOptions().Select((shard, i) =>
                {
                    shard.WriteAuth = WriteAuth(i, shard);
                    return shard;
                })],
                PrototypeBackendCatalog.Profiles,
                writesEnabled: true)
            .Shards.Select(s => s.WriteAuth!).ToHashSet();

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
    /// Composes the catalog host as Program does (search, then the catalog backend) over the rig's file-backed settings,
    /// starts it and returns the failure thrown while composing or starting it.
    /// </summary>
    /// <remarks>
    /// It owns the host's start and disposal, as the host start tests do, so a failure at start is not raced by the test
    /// server's disposal: under <c>WebApplicationFactory</c> a failure inside <c>Program</c>'s run can surface as an
    /// <see cref="ObjectDisposedException"/> instead of itself.
    /// </remarks>
    /// <param name="configure">The test's changes to the setup, applied after the rig's.</param>
    /// <param name="overlay">A configuration source layered over the rig's settings file, or <see langword="null"/>.</param>
    /// <param name="afterComposition">
    /// Runs after the host is composed and before it is built and started, for example to reload <paramref name="overlay"/>
    /// between what the builder captured and what the host captures at start.
    /// </param>
    public async Task<Exception> StartFailureAsync(
        Action<SearchHostSetup>? configure = null, IConfigurationSource? overlay = null, Action? afterComposition = null) =>
        (await TryStartAsync(configure, overlay, afterComposition)).ShouldNotBeNull("the host should not start");

    /// <summary>
    /// As <see cref="StartFailureAsync"/>, over the loopback owners and the rig's <see cref="Credentials"/>, so a test can
    /// count owner calls and credential acquisitions; a host that starts is checked to hold a valid policy and stopped.
    /// </summary>
    /// <param name="configure">The test's changes to the setup, applied after the rig's.</param>
    /// <param name="overlay">A configuration source layered over the rig's settings file, or <see langword="null"/>.</param>
    /// <param name="afterComposition">Runs after the host is composed and before it is built.</param>
    /// <param name="afterSearch">Runs after search is composed and before the catalog backend is.</param>
    /// <param name="beforeStart">Inspects the built host's services before it starts.</param>
    /// <returns>The failure, or <see langword="null"/> when the host started.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any failure to compose or start the host is the result the test asserts on.")]
    public async Task<Exception?> TryStartAsync(
        Action<SearchHostSetup>? configure = null,
        IConfigurationSource? overlay = null,
        Action? afterComposition = null,
        Action? afterSearch = null,
        Action<IServiceProvider>? beforeStart = null)
    {
        var setup = new SearchHostSetup();
        Configure(setup);
        configure?.Invoke(setup);
        MoveFederationSettingsToContentRoot(setup);
        WebApplication? host = null;
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _contentRoot.FullName });
            builder.WebHost.UseTestServer();
            if (overlay is not null)
            {
                ((IConfigurationBuilder)builder.Configuration).Add(overlay);
            }

            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.AddPrimarySearch();
            afterSearch?.Invoke();
            builder.AddPrototypeCatalogBackend();
            UseLoopbackRouter(builder.Services);
            afterComposition?.Invoke();
            host = builder.Build();
            beforeStart?.Invoke(host.Services);
            await host.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception failure)
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            return failure;
        }

        await using (host)
        {
            host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
            await host.StopAsync(TestContext.Current.CancellationToken);
            return null;
        }
    }

    /// <summary>
    /// Starts a configured host and waits for it to be ready. A witnessed admission makes about a hundred owner exchanges, so
    /// under a loaded parallel suite it can outlast the host's default readiness wait; this waits up to 90 seconds, for
    /// readiness only.
    /// </summary>
    /// <param name="logs">When given, captures the host's log entries.</param>
    /// <param name="writesEnabled">Whether <c>Federation:Writes:Enabled</c> is set.</param>
    /// <param name="configure">The test's changes to the setup, applied after the rig's.</param>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns the returned host; a failed wait releases it and reports both failures.")]
    public async Task<SearchHost> StartAdmittedAsync(CapturedLogs? logs = null, bool writesEnabled = false, Action<SearchHostSetup>? configure = null)
    {
        SearchHost host = Start(setup =>
        {
            configure?.Invoke(setup);
            if (writesEnabled)
            {
                setup.Settings["Federation:Writes:Enabled"] = "true";
            }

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

        AssertNoWriteIdentityOrForwarding();
    }

    /// <summary>
    /// Fails if a write identity was acquired, or an owner received an <c>Authorization</c> value other than a bearer token
    /// this rig's provider issued: a caller's token is never forwarded.
    /// </summary>
    internal void AssertNoWriteIdentityOrForwarding()
    {
        IReadOnlySet<ShardAuth> writes = WriteIdentities;
        ShardAuth? write = Credentials.Requested.FirstOrDefault(writes.Contains);
        if (write is not null)
        {
            throw new InvalidOperationException($"A write identity ({write.GetType().Name}) was acquired, but writes cannot dispatch.");
        }

        IReadOnlyList<string> issued = Credentials.Issued;
        foreach (RecordedRequest request in Owners.East.Requests.Concat(Owners.West.Requests))
        {
            if (request.HeaderValues("Authorization").Any(v => !v.StartsWith("Bearer ", StringComparison.Ordinal) || !issued.Contains(v["Bearer ".Length..])))
            {
                throw new InvalidOperationException($"{request.Method} {request.Target} reached an owner with a token the federation did not issue.");
            }
        }
    }

    private static AuthOptions WriteAuth(int index, ShardOptions shard) =>
        new() { Type = "ManagedIdentity", Resource = shard.Auth!.Resource, ClientId = $"federation-writer-{index}" };

    /// <summary>Selects the catalog backend over the owners in place of the corpus shards; the host starts cold and unscripted.</summary>
    private void Configure(SearchHostSetup setup)
    {
        foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith("Federation:Shards:", StringComparison.Ordinal)).ToArray())
        {
            setup.Settings.Remove(key);
        }

        setup.Settings["Federation:Backend:Mode"] = "PrototypeCatalog";
        setup.Settings[$"Federation:Host:WriteRoles:{QualifiedWriteTests.WriterRole}:0"] = "Patient";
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
            AuthOptions writeAuth = WriteAuth(i, shards[i]);
            setup.Settings[$"{prefix}:WriteAuth:Type"] = writeAuth.Type;
            setup.Settings[$"{prefix}:WriteAuth:Resource"] = writeAuth.Resource;
            setup.Settings[$"{prefix}:WriteAuth:ClientId"] = writeAuth.ClientId;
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

        EditSettingsFile?.Invoke(root);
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
