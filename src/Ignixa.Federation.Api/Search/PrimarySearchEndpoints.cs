using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Api.Search;

/// <summary>Registers and maps the public primary search.</summary>
/// <remarks>
/// Without a <c>Federation:Host</c> section the routes still exist and answer 503, so an unconfigured host is visibly
/// not a search service while its health endpoints keep working. With the section but no registered capabilities view the
/// host stays up and not ready: the routes that need the view answer 503 before any other work (see
/// <see cref="PrimarySearchState"/>). A registered view is resolved at startup and any gap fails the host rather than the
/// first request. A trusted component can publish, replace or withdraw the view later through
/// <see cref="IFederationCapabilityPublisher"/>, which exists only on a configured host.
/// An explicit <c>Federation:Backend:Mode=PrototypeCatalog</c> instead starts the host cold, never reads a registered view,
/// registers no publisher, and lets one hosted <see cref="CapabilityPublicationWorker"/> publish from the registered
/// <see cref="ICapabilityAdmissionSource"/>. That mode requires <c>Federation:Host</c> and a source, and fails startup without them.
/// </remarks>
internal static class PrimarySearchEndpoints
{
    /// <summary>The Data Protection application discriminator; instances that share a key ring and this name redeem each other's tokens.</summary>
    private const string ApplicationName = "Ignixa.Federation";
    private const string SigningUnavailable = "Caller signing configuration is not ready.";

    /// <summary>How often the catalog worker asks its source for a fresh admission or refusal.</summary>
    private static readonly TimeSpan CatalogCadence = TimeSpan.FromSeconds(1);

    /// <summary>Registers the search services when the host is configured for search.</summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="InvalidOperationException">The backend mode or host configuration is invalid, or the selected mode requires missing host settings.</exception>
    public static WebApplicationBuilder AddPrimarySearch(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<RouteOptions>(o =>
        {
            o.SetParameterPolicy<ResourceTypeRouteConstraint>(ResourceTypeRouteConstraint.Name);
            o.SetParameterPolicy<ResourceIdRouteConstraint>(ResourceIdRouteConstraint.Name);
        });
        // Decided first so an invalid explicit mode fails even on a host with no Federation:Host.
        bool catalog = CatalogBackendSelection.IsSelected(builder.Configuration);
        if (SearchHostSettings.Read(builder.Configuration) is not { } settings)
        {
            if (SearchHostSettings.ReadWritesEnabled(builder.Configuration))
            {
                // Writes need the caller authentication and write grants only a configured host has.
                throw new InvalidOperationException($"{SearchHostSettings.WritesEnabledPath} requires a valid {SearchHostSettings.SectionName} section.");
            }

            return catalog
                ? throw new InvalidOperationException($"{CatalogBackendSelection.ModePath} requires a valid {SearchHostSettings.SectionName} section.")
                : builder;
        }

        if (settings.WritesEnabled)
        {
            ValidateWriteCredentials(builder.Configuration);
        }

        builder.Services.AddAuthentication().AddFederationCallerJwtBearer(settings.Authority, settings.Issuer, settings.Audience);
        builder.Services.AddDataProtection().SetApplicationName(ApplicationName);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services => new SigningConfiguration(
            settings.Authority,
            settings.Issuer,
            services.GetRequiredService<TimeProvider>(),
            () => services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get(FederationCallerAuthentication.SchemeName).BackchannelHttpHandler,
            services.GetRequiredService<ILogger<SigningConfiguration>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<SigningConfiguration>());
        builder.Services.AddHealthChecks().AddCheck<SigningConfiguration>(SigningConfiguration.HealthCheckName, tags: ["ready"]);
        builder.Services.AddOptions<JwtBearerOptions>(FederationCallerAuthentication.SchemeName)
            .Configure<SigningConfiguration>((options, signing) => options.ConfigurationManager = signing);
        // The handler logs token validation exceptions from the library. Keep detailed token data out of host logs.
        builder.Logging.AddFilter(typeof(JwtBearerHandler).FullName, LogLevel.None);
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton<IDistributedForwardSearch, DistributedForwardSearch>();
        builder.Services.TryAddSingleton<IRevIncludePageResolver, RevIncludePageResolver>();
        if (catalog)
        {
            // The worker is the only publisher: no seed is resolved and no manual publisher exists. The source is resolved
            // when the host starts, before any request, so a test or deployment registration made after this call is seen.
            builder.Services.AddSingleton(services => PrimarySearchState.CreateCold(services, settings));
            builder.Services.AddHostedService(services => new CapabilityPublicationWorker(
                services.GetRequiredService<PrimarySearchState>(),
                services.GetService<ICapabilityAdmissionSource>() ?? throw new InvalidOperationException(
                    $"{CatalogBackendSelection.ModePath} requires a registered {nameof(ICapabilityAdmissionSource)}."),
                CatalogCadence,
                services.GetRequiredService<TimeProvider>()));
        }
        else
        {
            builder.Services.AddSingleton(services => PrimarySearchState.Create(services, settings));
            builder.Services.AddSingleton<IFederationCapabilityPublisher>(services => services.GetRequiredService<PrimarySearchState>());
        }

        builder.Services.AddHealthChecks().AddCheck<PrimarySearchState>(PrimarySearchState.HealthCheckName, tags: ["ready"]);
        return builder;
    }

    /// <summary>
    /// Checks every configured write credential at startup, from configuration alone and without acquiring one: a cold host
    /// builds no registry until a view is prepared. The raw shape comes first, because binding silently drops what is not
    /// usable: a <c>WriteAuth</c> that is a scalar, an explicit JSON <c>null</c> or an empty object would leave the shard
    /// looking as if it had none, and a dropped or blank field (a <c>ClientId</c> that is an object, an array, <c>null</c>,
    /// empty or blank; the JSON provider reads <c>[]</c> as empty) would turn a user-assigned managed identity into the
    /// host's system-assigned one. So a present <c>WriteAuth</c> must be an object, each of its credential fields that is
    /// present must be one non-blank value, and only omitting a field leaves it unset. Unknown fields are ignored, as for
    /// <c>Auth</c>. Then each pair, bound row by row, is checked as the registry checks it.
    /// <para>
    /// Diagnostics follow the catalog reader's contract: a shard is named by its configured key, which must be a
    /// non-negative decimal index (sparse indexes keep their own number). A key that is not one, or repeats an index, fails as
    /// a whole-list error that never echoes the provider-supplied key.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">A write credential is malformed or names the read principal; the message carries configuration paths only.</exception>
    private static void ValidateWriteCredentials(ConfigurationManager configuration)
    {
        const string ShardsPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}";
        var errors = new List<string>();
        var rows = new SortedDictionary<int, IConfigurationSection>();
        bool badKey = false;
        bool repeated = false;
        foreach (IConfigurationSection child in configuration.GetSection(ShardsPath).GetChildren())
        {
            if (!TryIndex(child.Key, out int index))
            {
                badKey = true;
            }
            else if (!rows.TryAdd(index, child))
            {
                repeated = true;
            }
        }

        if (badKey)
        {
            errors.Add($"{ShardsPath}: every entry key must be a non-negative decimal index.");
        }

        if (repeated)
        {
            errors.Add($"{ShardsPath}: must not repeat an index.");
        }

        foreach (IConfigurationSection row in rows.Values)
        {
            // Presence among the row's children: a null or empty object neither exists nor has a value, but was written.
            IConfigurationSection? writeAuth = row.GetChildren()
                .FirstOrDefault(child => string.Equals(child.Key, nameof(ShardOptions.WriteAuth), StringComparison.OrdinalIgnoreCase));
            if (writeAuth is null)
            {
                continue;
            }

            string path = $"{ShardsPath}:{row.Key}:{nameof(ShardOptions.WriteAuth)}";
            if (!string.IsNullOrEmpty(writeAuth.Value) || !writeAuth.GetChildren().Any())
            {
                errors.Add($"{path}: must be an object holding the write credential's settings.");
                continue;
            }

            // Only the credential's own fields, reported by their canonical names: a provider-supplied key is never echoed.
            foreach (string field in CredentialFields)
            {
                if (writeAuth.GetChildren().FirstOrDefault(child => string.Equals(child.Key, field, StringComparison.OrdinalIgnoreCase)) is { } value
                    && (value.GetChildren().Any() || string.IsNullOrWhiteSpace(value.Value)))
                {
                    errors.Add($"{path}:{field}: must be a single non-blank value; omit it to leave it unset.");
                }
            }
        }

        if (errors.Count == 0)
        {
            foreach (IConfigurationSection row in rows.Values)
            {
                var shard = new ShardOptions();
                row.Bind(shard);
                errors.AddRange(ShardRegistry.ValidateWriteAuth(shard, row.Key));
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "The Federation write credentials are invalid:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }
    }

    // The catalog reader's index rule: ASCII digits only, so no sign, space or other numeral system, and within Int32.
    private static bool TryIndex(string key, out int index)
    {
        index = 0;
        return key.Length > 0 && key.All(char.IsAsciiDigit)
            && int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index);
    }

    private static readonly string[] CredentialFields =
    [
        nameof(AuthOptions.Type),
        nameof(AuthOptions.Resource),
        nameof(AuthOptions.ClientId),
        nameof(AuthOptions.TenantId),
        nameof(AuthOptions.SecretName),
    ];

    /// <summary>Starts the single search budget after routing but before the explicit authentication middleware.</summary>
    public static void UsePrimarySearchBudget(this WebApplication app)
    {
        var state = app.Services.GetRequiredService<PrimarySearchState>();
        var signing = app.Services.GetRequiredService<SigningConfiguration>();
        app.Use((http, next) => http.GetEndpoint()?.Metadata.GetMetadata<SearchEndpoint>() is null
            ? next(http)
            : ServeWithBudgetAsync(http, next, state, signing));
    }

    /// <summary>
    /// Maps <c>GET [type]</c>, <c>POST [type]/_search</c> and the owner-qualified read and, only when
    /// <see cref="SearchHostSettings.WritesEnabled"/>, the owner-qualified writes.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <returns>The same application.</returns>
    public static WebApplication MapPrimarySearch(this WebApplication app)
    {
        PrimarySearchState? state = app.Services.GetService<SearchHostSettings>() is null ? null : app.Services.GetRequiredService<PrimarySearchState>();
        string route = "/{type:" + ResourceTypeRouteConstraint.Name + "}";
        app.MapGet(route, (HttpContext http, string type) => Serve(state, http, type, post: false)).WithMetadata(SearchEndpoint.Marker);
        app.MapPost(route + "/_search", (HttpContext http, string type) => Serve(state, http, type, post: true)).WithMetadata(SearchEndpoint.Marker);

        // The proxied read is an owner-qualified read. It shares the search budget and signing check through the marker.
        // The unqualified form is ambiguous across owners: it carries no marker, needs no authentication, and never looks anything up.
        app.MapGet(
            "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}/{id}",
            (HttpContext http, string alias, string type, string id) => ServeRead(state, http, alias, type, id)).WithMetadata(SearchEndpoint.Marker);
        app.MapGet(
            "/{type:" + ResourceTypeRouteConstraint.Name + "}/{id:" + ResourceIdRouteConstraint.Name + "}",
            () => ProxiedReads.Ambiguous(state?.Current?.Search.Reads.Enabled == true));

        // Writes are owner-qualified only, and exist only when enabled; disabled, the pre-routing refusal answers 405 as in v1.
        // The marker gives them the search budget, the signing check and the 503 of a host without a view.
        if (state is not null && app.Services.GetRequiredService<SearchHostSettings>().WritesEnabled)
        {
            app.MapPost(
                "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}",
                (HttpContext http, string alias, string type) => ServeWrite(http, alias, type, id: null)).WithMetadata(SearchEndpoint.Marker);
            app.MapMethods(
                "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}/{id}",
                [HttpMethods.Put, HttpMethods.Delete],
                (HttpContext http, string alias, string type, string id) => ServeWrite(http, alias, type, id)).WithMetadata(SearchEndpoint.Marker);
        }

        return app;
    }

    private static async Task ServeWithBudgetAsync(HttpContext http, RequestDelegate next, PrimarySearchState state, SigningConfiguration signing)
    {
        // Capture the view once. With none, refuse before any budget, authentication, body read or shard client exists.
        if (state.Current is not { } ready)
        {
            await SearchOutcome.Unavailable(PrimarySearchState.NotReady).ExecuteAsync(http);
            return;
        }

        PrimarySearch search = ready.Search;
        using RequestBudget budget = search.StartBudget(http.RequestAborted);
        if (signing.FreshPublicationTimestamp is not { } publishedAt)
        {
            IResult result = SearchOutcome.Unavailable(SigningUnavailable);
            try
            {
                budget.Checkpoint();
            }
            catch (RequestDeadlineExceededException)
            {
                result = SearchOutcome.TimedOut();
            }

            await result.ExecuteAsync(http);
            return;
        }

        http.Features.Set(new SearchRequest(search, budget, signing, publishedAt));
        await next(http);
    }

    private static Task<IResult> Serve(PrimarySearchState? state, HttpContext http, string type, bool post)
    {
        if (state is null)
        {
            return Task.FromResult(SearchOutcome.Unavailable("Search is not configured on this host."));
        }

        SearchRequest request = SearchRequest.Of(http);
        return request.Search.SearchAsync(http, type, post, request);
    }

    private static Task<IResult> ServeRead(PrimarySearchState? state, HttpContext http, string alias, string type, string id)
    {
        if (state is null)
        {
            return Task.FromResult(SearchOutcome.Unavailable("Search is not configured on this host."));
        }

        SearchRequest request = SearchRequest.Of(http);
        return request.Search.Reads.ReadAsync(http, alias, type, id, request);
    }

    private static Task<IResult> ServeWrite(HttpContext http, string alias, string type, string? id)
    {
        SearchRequest request = SearchRequest.Of(http);
        return request.Search.Writes.WriteAsync(http, alias, type, id, request);
    }

    private sealed class SearchEndpoint
    {
        public static SearchEndpoint Marker { get; } = new();
    }

    /// <summary>Per-search feature holding the search captured for this request, the budget and the pre-authentication signing freshness bound.</summary>
    internal sealed record SearchRequest(PrimarySearch Search, RequestBudget Budget, SigningConfiguration Signing, long SigningPublishedAt)
    {
        public static SearchRequest Of(HttpContext http) => http.Features.GetRequiredFeature<SearchRequest>();

        // A refresh completing concurrently must not extend an in-flight authentication's freshness bound.
        public IResult? CheckSigning() => Signing.IsFresh(SigningPublishedAt) ? null : SearchOutcome.Unavailable(SigningUnavailable);
    }
}
