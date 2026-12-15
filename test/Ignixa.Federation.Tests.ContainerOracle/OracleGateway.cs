using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Oracle;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// The stock gateway host (<c>Federation:Backend:Mode=PrototypeCatalog</c>, the real <see cref="Program"/>) over the
/// scenario's two containers. Its configuration is a deployment's; the only test seams are the caller's identity
/// provider, an ephemeral Data Protection key ring, and the router, rebuilt through the transport's existing test
/// constructor so it trusts the run's certificate and counts every send.
/// </summary>
[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Released through OracleReleases, which attempts every release independently.")]
internal sealed class OracleGateway : IDisposable
{
    public const string PublicBase = "https://federation.container-oracle.test";

    private const int WireLimit = 8192;
    private const int MaxPages = 50;
    private const string CallerScheme = "FederationCaller";
    private const string ReaderRole = "Federation.Reader";

    private readonly WebApplicationFactory<Program> _root;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly DirectoryInfo _contentRoot;
    private readonly SyntheticIdentityProvider _identity = new();
    private readonly HttpClient _client;
    private readonly IReadOnlyDictionary<string, string> _shardBases;

    // This host's own shard credential, so OutgoingRequests can tell its sends from the other host's.
    private readonly string _credential = $"oracle-gateway-{Guid.NewGuid():N}";

    private OracleGateway(IReadOnlyDictionary<string, string> shardBases, X509Certificate2 trust, bool passthrough)
    {
        // Subscribed before the host starts, so the admission's first probe is already recorded.
        _ = OutgoingRequests.Instance;
        _shardBases = shardBases;
        _contentRoot = Directory.CreateTempSubdirectory("federation-container-oracle-");
        try
        {
            File.WriteAllText(Path.Combine(_contentRoot.FullName, "appsettings.json"), Settings(shardBases, passthrough).ToJsonString());
            _root = new WebApplicationFactory<Program>();
            _factory = _root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting(WebHostDefaults.ContentRootKey, _contentRoot.FullName);
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.ConfigureLogging(logging => logging.ClearProviders().AddProvider(new ConsoleLines(passthrough ? "gateway/passthrough" : "gateway")));
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                    services.Configure<JwtBearerOptions>(CallerScheme, options => options.BackchannelHttpHandler = _identity);
                    services.RemoveAll<MultiShardHttpClient>();
                    services.AddSingleton(provider =>
                    {
                        var options = new FederationOptions();
                        provider.GetRequiredService<IConfiguration>().GetSection(FederationOptions.SectionName).Bind(options);
                        return CreateRouter(provider.GetRequiredService<ShardRegistry>(), options.Timeouts.BackendCall, options.Limits.MaxResponseBytes, trust, Sends, _credential);
                    });
                });
            });
            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri(PublicBase) });
        }
        catch (Exception startup)
        {
            OracleReleases.ReleaseAll(startup, [.. Releases()]);
            throw;
        }
    }

    /// <summary>
    /// Gets every send the router made under its own meter: the refresher's and the admission's. A search request meters
    /// its sends against its own budget instead, so those are counted by <see cref="CaseSends"/>.
    /// </summary>
    public SendCounter Sends { get; } = new();

    /// <param name="passthrough">Lists <c>Observation.subject:Patient</c> as a Passthrough chain path.</param>
    public static OracleGateway Start(IReadOnlyDictionary<string, string> shardBases, X509Certificate2 trust, bool passthrough) =>
        new(shardBases, trust, passthrough);

    /// <summary>Waits until the host's readiness check passes: its admission has installed a view.</summary>
    /// <exception cref="InvalidOperationException">The host was not ready within the budget.</exception>
    public async Task WaitReadyAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(budget);
        try
        {
            while (true)
            {
                using HttpResponseMessage ready = await _client.GetAsync(new Uri("/health/ready", UriKind.Relative), phase.Token);
                if (ready.IsSuccessStatusCode)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), phase.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The gateway was not ready within {budget.TotalMinutes:0} minutes; see the gateway log lines.");
        }
    }

    /// <summary>
    /// Observes a host expected to admit nothing: readiness must fail throughout <paramref name="observation"/>, and by its
    /// end this host's own credential must have sent <paramref name="deficientOwner"/> the Patient replay probe, so admission
    /// actually probed the owner whose seeds refuse it, rather than never getting past the metadata fetch. Admission stops at
    /// the first refusing owner, so later owners need not have been probed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host became ready, or never sent that owner the replay probe.</exception>
    public async Task StayColdAsync(TimeSpan observation, string deficientOwner, CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < observation)
        {
            using HttpResponseMessage ready = await _client.GetAsync(new Uri("/health/ready", UriKind.Relative), cancellationToken);
            if (ready.IsSuccessStatusCode)
            {
                throw new InvalidOperationException("The gateway became ready, but the seeds admit nothing.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        if (!OutgoingRequests.Instance.SentReplayProbe(_credential, new Uri(_shardBases[deficientOwner]).Authority))
        {
            throw new InvalidOperationException($"The gateway never sent {deficientOwner} the Patient replay probe within {observation.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Sends one request as the reader role; with <paramref name="execution"/> (from <see cref="CaseSends.NewExecution"/>),
    /// every shard send it causes is counted for that execution.
    /// </summary>
    public async Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string pathAndQuery, CancellationToken cancellationToken, string? execution = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ToLocal(pathAndQuery), UriKind.Relative));
        if (execution is not null)
        {
            CaseSends.Tag(request, execution);
        }

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", _identity.IssueToken(new SyntheticTokenRequest { Roles = [ReaderRole], ObjectId = "container-oracle" }));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/fhir+json"));
        using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    /// <summary>Runs a search through the gateway and follows every <c>next</c> link; each page must be a 200.</summary>
    /// <exception cref="InvalidOperationException">A page failed, or the search did not end within the page bound.</exception>
    public async Task<IReadOnlyList<JsonNode>> SearchAllAsync(string query, CancellationToken cancellationToken, string? execution = null)
    {
        var pages = new List<JsonNode>();
        string? next = "/" + query;
        while (next is not null)
        {
            if (pages.Count == MaxPages)
            {
                throw new InvalidOperationException($"{query} did not end within {MaxPages} gateway pages.");
            }

            (HttpStatusCode status, JsonNode? body) = await GetAsync(next, cancellationToken, execution);
            if (status != HttpStatusCode.OK || body is null)
            {
                throw new InvalidOperationException($"{query} answered HTTP {(int)status} on gateway page {pages.Count + 1}: {body?.ToJsonString()}");
            }

            pages.Add(body);
            next = ShardHttp.NextLink(body);
        }

        return pages;
    }

    public void Dispose() => OracleReleases.ReleaseAll(null, [.. Releases()]);

    // Every resource this host owns, released independently; a member not yet created is skipped.
    private IEnumerable<Action> Releases() =>
    [
        () => _client?.Dispose(),
        () => _factory?.Dispose(),
        () => _root?.Dispose(),
        _identity.Dispose,
        () => _contentRoot.Delete(recursive: true),
    ];

    // The gateway's links are absolute under the public base; the in-memory server serves it at its root.
    private static string ToLocal(string link) =>
        link.StartsWith(PublicBase + "/", StringComparison.Ordinal) ? link[PublicBase.Length..]
        : link.Length > 0 && link[0] == '/' ? link
        : throw new InvalidOperationException($"'{link}' is not a gateway link.");

    // A deployment's settings: the host, its reader role, and the two shards under the pinned image profiles. Written as
    // nested JSON in the content root, because a flat setting cannot carry a nested section beside an empty parent value.
    private static JsonObject Settings(IReadOnlyDictionary<string, string> shardBases, bool passthrough)
    {
        var federation = new JsonObject
        {
            ["Host"] = new JsonObject
            {
                ["PublicBaseUrl"] = PublicBase,
                ["Authority"] = SyntheticIdentityProvider.Authority.OriginalString,
                ["Issuer"] = SyntheticIdentityProvider.TrustedIssuer,
                ["Audience"] = SyntheticIdentityProvider.TrustedAudience,
                ["Roles"] = new JsonObject { [ReaderRole] = new JsonArray("Patient", "Observation") },
            },
            ["Backend"] = new JsonObject { ["Mode"] = "PrototypeCatalog" },
            ["Shards"] = new JsonArray(
                Shard("east", "k7q2", shardBases["east"], PrototypeBackendCatalog.Profiles[2].Name),
                Shard("west", "p5w8", shardBases["west"], PrototypeBackendCatalog.Profiles[3].Name)),
        };
        if (passthrough)
        {
            federation["ChainResolution"] = new JsonObject { ["Passthrough"] = new JsonArray("Observation.subject:Patient") };
        }

        return new JsonObject { ["Federation"] = federation };
    }

    private static JsonObject Shard(string id, string alias, string baseUrl, string profile) => new()
    {
        ["Id"] = id,
        ["Alias"] = alias,
        ["BaseUrl"] = baseUrl,
        ["Profile"] = profile,
        ["Auth"] = new JsonObject { ["Type"] = "ManagedIdentity", ["Resource"] = "https://synthetic.example" },
        ["WireLimits"] = new JsonObject { ["MaxGetTargetBytes"] = WireLimit, ["MaxPostBodyBytes"] = WireLimit },
    };

    // The transport's existing test constructor: the production router, trusting only the given leaf and metering sends.
    private static MultiShardHttpClient CreateRouter(
        ShardRegistry registry, TimeSpan callTimeout, long maxResponseBytes, X509Certificate2 trust, IShardTransferMeter meter, string credential)
    {
        ConstructorInfo constructor = typeof(MultiShardHttpClient).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(ShardRegistry), typeof(IShardCredentialProvider), typeof(TimeSpan), typeof(long),
                typeof(IReadOnlyDictionary<ShardId, ShardRequestLimits>), typeof(IShardTransferMeter), typeof(X509Certificate2)])
            ?? throw new InvalidOperationException("The transport's test constructor is missing.");
        return (MultiShardHttpClient)constructor.Invoke(
            [registry, new SyntheticCredentials { Acquire = _ => ValueTask.FromResult(credential) }, callTimeout, maxResponseBytes,
                registry.Shards.ToDictionary(shard => shard.Id, _ => new ShardRequestLimits(WireLimit, WireLimit)), meter, trust]);
    }

    /// <summary>Counts every send the router meters itself, per shard.</summary>
    internal sealed class SendCounter : IShardTransferMeter
    {
        private readonly ConcurrentDictionary<ShardId, int> _sends = new();

        public int Total => _sends.Values.Sum();

        public void RecordSend(ShardId shard) => _sends.AddOrUpdate(shard, 1, (_, count) => count + 1);

        public void RecordResponseBytes(ShardId shard, int count)
        {
        }
    }

    // The host's own log lines on standard output, so a refused admission is diagnosable from the job log.
    private sealed class ConsoleLines(string label) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Lines(label, categoryName);

        public void Dispose()
        {
        }

        private sealed class Lines(string label, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) =>
                logLevel >= LogLevel.Warning || (logLevel >= LogLevel.Information && category.StartsWith("Ignixa.Federation", StringComparison.Ordinal));

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    Console.WriteLine($"[{label}] {logLevel} {category}: {formatter(state, exception)}{(exception is null ? string.Empty : $" ({exception.GetType().Name})")}");
                }
            }
        }
    }
}
