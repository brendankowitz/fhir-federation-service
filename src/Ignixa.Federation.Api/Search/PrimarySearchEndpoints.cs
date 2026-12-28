using System.Diagnostics.Metrics;
using Ignixa.Federation.Api.Diagnostics;
using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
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

        // The one security capture: Host, Writes:Enabled and every Shards row, read once with the layering rule and settled across
        // the reload token. Caller authentication, the read grants, the catalog transport and the policy copy are all built
        // from it; nothing reads those settings from configuration again, except the copy's check at start. They need a
        // restart to change.
        ConfigurationCapture security = FederationPolicy.CaptureSecurity(builder.Configuration);
        ((IHostApplicationBuilder)builder).Properties[typeof(ConfigurationCapture)] = security;

        if (SearchHostSettings.Read(security.Configuration) is not { } settings)
        {
            // No host registers no policy copy, so the switch is read here, as strictly as the policy reads it. Writes need
            // the caller authentication and write grants only a configured host has.
            if (!WriteSettings.TryReadEnabled(security.Configuration, out bool writesEnabled, out string? invalidSwitch))
            {
                throw new InvalidOperationException(invalidSwitch);
            }

            if (writesEnabled)
            {
                throw new InvalidOperationException($"{WriteSettings.EnabledPath} requires a valid {SearchHostSettings.SectionName} section.");
            }

            if (builder.Configuration.GetSection(ContinuationKeyRingSettings.SectionName).Exists())
            {
                throw new InvalidOperationException($"{ContinuationKeyRingSettings.SectionName} requires a valid {SearchHostSettings.SectionName} section.");
            }

            // Search stays off, but the capture is still checked at start: a read host or the write switch supplied after
            // this point would otherwise go unreported.
            FederationPolicy.AddCaptureCheck(builder.Services, security);
            return catalog
                ? throw new InvalidOperationException($"{CatalogBackendSelection.ModePath} requires a valid {SearchHostSettings.SectionName} section.")
                : builder;
        }

        // The policy rules need no backend profile, so they fail startup before any view, admission or shard call. The shard
        // rules need the view's profiles and are checked when a view is prepared (in PrototypeCatalog mode the backend
        // composition checks them at startup, too). The write switch, write grants and write credentials are checked with
        // them, from the same copy (WriteSettings).
        FederationPolicy.AddStartupCheck(builder.Services, settings, security);
        builder.Services.AddAuthentication().AddFederationCallerJwtBearer(settings.Authority, settings.Issuer, settings.Audience);
        ContinuationKeyRing.Add(builder.Services, builder.Configuration);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services => new SigningConfiguration(
            settings.Authority,
            settings.Issuer,
            services.GetRequiredService<TimeProvider>(),
            () => services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get(FederationCallerAuthentication.SchemeName).BackchannelHttpHandler,
            services.GetRequiredService<IMeterFactory>(),
            services.GetRequiredService<ILogger<SigningConfiguration>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<SigningConfiguration>());
        builder.Services.AddHealthChecks().AddCheck<SigningConfiguration>(SigningConfiguration.HealthCheckName, tags: ["ready"]);
        builder.Services.AddOptions<JwtBearerOptions>(FederationCallerAuthentication.SchemeName)
            .Configure<SigningConfiguration>((options, signing) => options.ConfigurationManager = signing);
        // The handler logs token validation exceptions from the library. Keep detailed token data out of host logs.
        builder.Logging.AddFilter(typeof(JwtBearerHandler).FullName, LogLevel.None);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<CallerAdmissions>();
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
    /// <see cref="WriteSettings.Enabled"/> in the host's <see cref="FederationPolicy"/>, the owner-qualified writes.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <returns>The same application.</returns>
    public static WebApplication MapPrimarySearch(this WebApplication app)
    {
        PrimarySearchState? state = app.Services.GetService<SearchHostSettings>() is null ? null : app.Services.GetRequiredService<PrimarySearchState>();
        string route = "/{type:" + ResourceTypeRouteConstraint.Name + "}";
        app.MapGet(route, (HttpContext http, string type) => Serve(state, http, type, post: false))
            .WithMetadata(SearchEndpoint.Marker, new FederationRoute("search"));
        app.MapPost(route + "/_search", (HttpContext http, string type) => Serve(state, http, type, post: true))
            .WithMetadata(SearchEndpoint.Marker, new FederationRoute("search"));

        // The proxied read is an owner-qualified read. It shares the search budget and signing check through the marker.
        // The unqualified form is ambiguous across owners: it carries no marker, needs no authentication, and never looks anything up.
        app.MapGet(
            "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}/{id}",
            (HttpContext http, string alias, string type, string id) => ServeRead(state, http, alias, type, id))
            .WithMetadata(SearchEndpoint.Marker, new FederationRoute("read"));
        app.MapGet(
            "/{type:" + ResourceTypeRouteConstraint.Name + "}/{id:" + ResourceIdRouteConstraint.Name + "}",
            () => ProxiedReads.Ambiguous(state?.Current?.Search.Reads.Enabled == true))
            .WithMetadata(new FederationRoute("unqualified_read"));

        // Writes are owner-qualified only, and exist only when enabled; disabled, the pre-routing refusal answers 405 as in v1.
        // The marker gives them the search budget, the signing check and the 503 of a host without a view.
        if (state is not null && app.Services.GetRequiredService<FederationPolicy>().Writes.Enabled)
        {
            app.MapPost(
                "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}",
                (HttpContext http, string alias, string type) => ServeWrite(http, alias, type, id: null)).WithMetadata(SearchEndpoint.Marker, new FederationRoute("write"));
            app.MapMethods(
                "/shards/{alias}/{type:" + ResourceTypeRouteConstraint.Name + "}/{id}",
                [HttpMethods.Put, HttpMethods.Delete],
                (HttpContext http, string alias, string type, string id) => ServeWrite(http, alias, type, id)).WithMetadata(SearchEndpoint.Marker, new FederationRoute("write"));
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

        // Transmission is bounded too: once the response starts, the client has one more request-timeout period to take
        // it, or the connection (or HTTP/2 stream) is aborted. Kestrel alone cuts off neither a stalled nor a trickling
        // reader. The body reaches the server in slices, so the handler waits for the client's backpressure and the
        // caller's admission permits, released when the response is disposed, are held until the server has accepted the
        // last slice, not until the client has received it; anything buffered beyond that is outside the replica limit.
        // The timer lives until the response is disposed.
        TimeProvider time = http.RequestServices.GetRequiredService<TimeProvider>();
        TimeSpan limit = search.RequestTimeout;
        http.Response.OnStarting(
            static state =>
            {
                (HttpContext context, TimeProvider clock, TimeSpan period) = ((HttpContext, TimeProvider, TimeSpan))state;
                context.Response.RegisterForDispose(TransmissionDeadline.Start(context, clock, period));
                return Task.CompletedTask;
            },
            (http, time, limit));

        IHttpResponseBodyFeature server = http.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        var sliced = new StreamResponseBodyFeature(new SlicedResponseStream(server.Stream), server);
        http.Features.Set<IHttpResponseBodyFeature>(sliced);
        try
        {
            await next(http);
            await sliced.CompleteAsync();
        }
        finally
        {
            http.Features.Set(server);
            FederationMetrics.RecordShardCalls(http, budget.BackendCalls);

            // The deadline is the cause only if it stopped the answer: a timeout sent, or no answer at all.
            if (budget.DeadlineReached && (!http.Response.HasStarted || http.Response.StatusCode == StatusCodes.Status504GatewayTimeout))
            {
                FederationMetrics.SetRequestDeadline(http);
            }
        }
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
