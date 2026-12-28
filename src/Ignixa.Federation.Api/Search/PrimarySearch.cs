using Ignixa.Federation.Api.Diagnostics;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Api.Responses;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The public primary search: <c>GET [type]</c>, <c>POST [type]/_search</c> and <c>GET [type]?ct=…</c>, one
/// authenticated path from caller to shards and back.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> Unsorted pages support ordinary predicates, certified distributed reverse chains and
/// depth-one native forward chains the operator listed as passthrough paths. A passthrough forward chain keeps its raw
/// occurrences and each owner joins locally, as an operator promise for that path only; the caller must be able to read the
/// target type. Native forward chains do not combine with reverse chains in one search.
/// A depth-one <c>_has</c> on a listed path every shard proves natively is likewise passed through unchanged to every
/// owner as an ordinary unsorted paged search, with no witness discovery; a witness that references a match on another
/// owner is therefore missed, as the operator's promise accepts. The caller must be able to read the source type. The
/// decoded <c>_has</c> key is the only chain in its search, though it may repeat: every owner receives all occurrences
/// unchanged and in order, and evaluates each as its own existential.
/// One distributed depth-one forward chain with only ordinary predicates executes through the optional
/// <see cref="IDistributedForwardSearch"/>: its resolver gets this request's one budget-bound client, and every owner then pages
/// its own canonical rewrite of the chain, never the raw chain. A host without that strategy refuses it before any client exists.
/// Ordinary count-only searches require exact shape proof and an explicit dialect for each shard. Count-only searches
/// with admitted distributed reverse chains resolve witnesses and then count every owner's generated request through the
/// same exact executor, within the remaining physical allowance. A requested total (<c>_total=accurate</c> or
/// <c>_total=estimate</c>) is served only on an ordinary unsorted paged search: every owner first counts the search's own
/// predicates through that executor, on the page's client and budget, and the page carries their sum, zero included. As for
/// count-only, a host without a dialect for every shard refuses it before any shard call, and a count that fails or cannot
/// be represented fails the whole request. A continued page counts again from its stored query; no total is carried in a
/// continuation. Ordinary unsorted paged <c>_revinclude</c> is staged by
/// the host's <see cref="IRevIncludePageResolver"/>, and a certified <c>_include</c> by <see cref="ForwardIncludeStage"/>,
/// from exactly the emitted page, on every page including a continued one; neither combines with a chain, a total, a count
/// or a sort. Both may appear in one search: the forward includes are staged first, then the reverse ones, under one
/// per-page cap with one copy of each resource version and of each outcome. A denied include type is a generic suppressed outcome,
/// never a 403. An ordinary paged search the planner certified for <c>_sort=_lastUpdated</c>
/// or <c>_sort=-_lastUpdated</c> merges the owners' sorted streams through <see cref="SortedPageExecutor"/>; a sort does
/// not combine with a chain, a total, a count, <c>_include</c> or <c>_revinclude</c>. Other chains, includes, sorts and
/// totals on any other shape are not executed.
/// </para>
/// <para>
/// <b>Continuations.</b> A token carries the stored original raw query and the executor's snapshot. Redemption
/// recognises <c>ct</c> before consulting the view, then replans that query on this host's view and requires exactly
/// the saved shard requests and page size. Expiry or relevant registry or plan drift is 410; unreadable authenticated
/// bytes or an inconsistent dependency manifest are 400, all before any shard call. An anchor found missing during
/// replay is 410 only while the request budget is live. Each admitted predicate pins its resolved definition's revision
/// (<see cref="ResolvedDefinitionRevisions.GetResolvedDefinitionRevision"/>), independent of the discovery projection;
/// only those definitions are compared. A forward chain pins its source reference and its target terminal definitions,
/// and redemption plans it again: a path no longer certified natively is 410, and the target-type permission is rechecked.
/// A forward include pins its packaged source definition with that definition's target list
/// (<see cref="ForwardIncludeStage.SourceRevision"/>), which the planner consults even when the source reference is not an
/// advertised parameter, and its target's common <c>_id</c>; an untyped include that would bind to another target is
/// therefore 410. A reverse include pins its common source reference. A redeemed page stages its includes again under the
/// current grants, so a downgrade applies to it.
/// Reverse-chain continuations also pin the witness definitions and all discovery
/// shards, recheck source-type permission, and replay frozen owner streams without repeating witness discovery. A
/// passthrough <c>_has</c> pins its source reference and terminal definition, rechecks source-type permission, and replays
/// its ordinary streams; a path now resolved in the other mode is 410.
/// The registry revision covers profile names only, so a profile changed in place still redeems: any unsorted continuation
/// whose saved owner input its owner's current profile no longer accepts (a first request beyond its maximum count, or a
/// cursor it now redeems another way) is 410 before any client.
/// A sorted token carries the sorted executor's snapshot in the same frame; its family is told apart by the snapshot's
/// version byte. Its redemption also requires the saved direction, and that every saved owner input is still one the
/// owner's current profile accepts (a saved first request within its maximum count, a saved cursor redeemed the same
/// way); a profile changed in place is 410 before any client exists.
/// A staged page with an already expired next link is 410 with no Bundle.
/// The optional shared store holds protected snapshots that exceed the inline envelope limit. Store unavailability or
/// a successor that cannot fit public ingress is 503, never a truncated or partial page. Without the store, overflowing
/// the inline limit is also 503.
/// </para>
/// <para>
/// <b>Failure.</b> One <see cref="RequestBudget"/> spans authentication, body read, planning, shard and cache work and
/// materializing the page. Discovery runs separately from requests. Every failure is a whole-request <c>OperationOutcome</c>
/// with fixed text that names no query value, token or backend detail; a failing shard is named only by its alias.
/// A needed owner that ran out of its call deadline is 504, and so is one whose typed credential timeout
/// (<see cref="Ignixa.Federation.Shards.Credentials.ShardCredentialFailure.TimedOut"/> as the failed call's direct cause)
/// stopped the call; one whose open circuit refused this attempt without sending it is 503 (an earlier attempt may already
/// have reached the owner); any other owner failure, including any other credential failure, is 502
/// (<see cref="ShardFailureOutcome"/>). The live request budget is checked first, so the request's own
/// cost or deadline stop outranks them. Caller cancellation propagates.
/// </para>
/// <para>Thread-safe: every field is immutable after construction; per-request state lives on the stack.</para>
/// </remarks>
internal sealed class PrimarySearch
{
    private const string Scheme = FederationCallerAuthentication.SchemeName;
    private const int MaxRawQueryLength = 8 * 1024;
    private const int MaxBodyBytes = 32 * 1024;
    private const string FormMediaType = "application/x-www-form-urlencoded";

    /// <summary>The continuation parameter, matched on the decoded key exactly as <see cref="SearchPlanner"/> does.</summary>
    private const string ContinuationKey = "ct";

    private static readonly IReadOnlyDictionary<int, string> NoReplacements = FrozenDictionary<int, string>.Empty;

    /// <summary>The claims that may carry the caller's client identifier, all of which must agree.</summary>

    private readonly SearchHostSettings _settings;
    private readonly SearchCapabilities _capabilities;
    private readonly ShardRegistry _registry;
    private readonly LimitOptions _limits;
    private readonly TimeoutOptions _timeouts;
    private readonly SearchPlanner _planner;
    private readonly ContinuationProtector _protector;
    private readonly ContinuationTokenService? _continuations;
    private readonly UnsortedSnapshotCodec _codec;
    private readonly SortedSnapshotCodec _sortedCodec;
    private readonly IShardClientFactory _clients;
    private readonly TimeProvider _time;
    private readonly int _maxRequestLineBytes;
    private readonly FrozenDictionary<string, string> _shardRevisions;
    private readonly FrozenDictionary<ShardId, CountDialect>? _countDialects;
    private readonly IRevIncludePageResolver? _revIncludes;
    private readonly IDistributedForwardSearch? _forward;
    private readonly CallerAdmission _admission;

    /// <summary>Gets the proxied read, built from the same enablement snapshot the search links and capability statement follow.</summary>
    public ProxiedReads Reads { get; }

    /// <summary>Gets the owner-qualified write admission, mapped only when writes are enabled; it never dispatches (vNext A1).</summary>
    public QualifiedWrites Writes { get; }

    /// <summary>Gets whether this search can execute admitted paged <c>_revinclude</c> requests.</summary>
    internal bool ExecutesReverseIncludes => _revIncludes is not null;

    private PrimarySearch(
        SearchHostSettings settings,
        SearchCapabilities capabilities,
        ShardRegistry configured,
        WriteSettings writes,
        FederationOptions options,
        IShardClientFactory clients,
        FrozenDictionary<ShardId, CountDialect>? countDialects,
        IShardReadBinding? readBinding,
        IReadOnlySet<ResourceType>? readableTypes,
        IRevIncludePageResolver? revIncludes,
        IDistributedForwardSearch? forward,
        IDataProtectionProvider protection,
        IContinuationCache? continuationCache,
        TimeProvider time,
        int maxRequestLineBytes,
        CallerAdmission admission)
    {
        _admission = admission;
        _revIncludes = revIncludes;
        _forward = forward;
        _settings = settings;
        _capabilities = capabilities;
        _registry = capabilities.Registry;
        IEnumerable<ResourceType> searchable = capabilities.Resources.Select(resource => resource.Type);
        Reads = new ProxiedReads(
            settings,
            _registry,
            options.ProxyReads ? readBinding : null,
            readableTypes is null ? searchable : searchable.Where(readableTypes.Contains),
            admission);
        Writes = new QualifiedWrites(writes, configured, admission, settings.Issuer);
        _limits = options.Limits;
        _timeouts = options.Timeouts;
        _planner = new SearchPlanner(capabilities, options.ChainResolution, options.Limits);
        _protector = new ContinuationProtector(protection, options.Tokens, time);
        _continuations = continuationCache is null ? null : new ContinuationTokenService(protection, options.Tokens, time, continuationCache);
        int snapshotLimit = _continuations is null ? options.Tokens.MaxInlineTokenBytes : ContinuationTokenService.DefaultMaxCachedPlaintextBytes;
        _codec = new UnsortedSnapshotCodec(snapshotLimit, _registry);
        _sortedCodec = new SortedSnapshotCodec(snapshotLimit, _registry);
        _clients = clients;
        _countDialects = countDialects;
        _time = time;
        _maxRequestLineBytes = maxRequestLineBytes;

        _shardRevisions = _registry.Shards
            .ToFrozenDictionary(s => s.Id.Value, s => _registry.ComputeVersion([s.Id]), StringComparer.Ordinal);
    }

    /// <summary>Gets the request deadline, which also bounds sending a response once it has started.</summary>
    internal TimeSpan RequestTimeout => _timeouts.Request;

    /// <summary>Creates the budget owned by the search middleware for this request.</summary>
    public RequestBudget StartBudget(CancellationToken caller) =>
        new(_limits, _timeouts, _registry.Shards.Count, _time, caller);

    /// <summary>The refusal of a view that reads a shard as a different principal from the shard's configured <c>Auth</c>.</summary>
    internal const string ViewReadPrincipalMismatch =
        "Federation:Shards: the view reads a shard as a different principal from the shard's configured Auth.";

    /// <summary>Builds the search from a capabilities view, the registered transport and the startup <c>Federation</c> options.</summary>
    /// <remarks>
    /// To enable count-only searches, register an <see cref="IReadOnlyDictionary{TKey,TValue}"/> from <see cref="ShardId"/>
    /// to <see cref="CountDialect"/> for that view. A missing or invalid map disables count execution, including distributed
    /// reverse-chain counts. The same registration serves a requested total (<c>_total=accurate</c> or <c>_total=estimate</c>)
    /// on an ordinary paged search, which counts every owner before its page. It also gates paged reverse-chain entry and
    /// continuation redemption: those paths only need the
    /// executor's explicit dialect map wired, to measure generated requests, and never execute counts.
    /// Paged <c>_revinclude</c> additionally requires an <see cref="IRevIncludePageResolver"/>. The configured host binds
    /// <see cref="RevIncludePageResolver"/> unless the host registers its own; without one such a search is a valid but
    /// unsupported request.
    /// </remarks>
    /// <param name="services">The application services.</param>
    /// <param name="settings">The validated host settings.</param>
    /// <param name="options">The <c>Federation</c> options bound from the startup snapshot; checked here against the view's profiles.</param>
    /// <param name="capabilities">The view this search plans against; the same instance the capability statement describes.</param>
    /// <param name="readableTypes">
    /// The proven-readable types that limit the owner-qualified read to searchable types in the set, or <see langword="null"/>
    /// to serve every searchable type.
    /// </param>
    /// <returns>The search.</returns>
    /// <exception cref="InvalidOperationException">
    /// No transport is registered, the <c>Federation</c> options are invalid, or its shards do not describe
    /// exactly the view's registry. Messages carry only configuration paths.
    /// </exception>
    public static PrimarySearch Create(
        IServiceProvider services,
        SearchHostSettings settings,
        FederationOptions options,
        SearchCapabilities capabilities,
        IReadOnlySet<ResourceType>? readableTypes = null)
    {
        IShardClientFactory clients = services.GetService<IShardClientFactory>()
            ?? throw new InvalidOperationException("Search is configured but no shard transport (IShardClientFactory) is registered.");

        BackendProfile[] profiles = [.. capabilities.Registry.Shards.Select(s => s.Profile).DistinctBy(p => p.Name)];
        ValidateOptionsResult validation = new FederationOptionsValidator(profiles).Validate(null, options);
        if (validation.Failed)
        {
            throw new InvalidOperationException(
                "The Federation options are invalid:" + Environment.NewLine + string.Join(Environment.NewLine, ConfiguredPaths(services, validation.Failures)));
        }

        // The view was certified against one registry; the configured shards must describe exactly that registry. Write
        // credentials are read only when writes are enabled, and never change the version.
        if (!ShardRegistry.TryCreate(options.Shards, profiles, options.Writes.Enabled, out ShardRegistry? configured, out IReadOnlyList<string> errors))
        {
            throw new InvalidOperationException(
                "The Federation shards are invalid:" + Environment.NewLine + string.Join(Environment.NewLine, ConfiguredPaths(services, errors)));
        }

        if (!string.Equals(configured.Version, capabilities.Registry.Version, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Federation:Shards does not describe the registry the registered SearchCapabilities view was certified against.");
        }

        // The version leaves Auth out, so a view with the configured topology can still read a shard as another principal than
        // its configured Auth: its write identity, or one the configuration never names. Code that supplies its own view
        // controls its own credentials, but no view is installed unless it reads every shard as the configured principal
        // (the audience may differ), writes on or off. Equal versions mean the same shards in the same order.
        if (!configured.HasSameShardsAndReadPrincipalsAs(capabilities.Registry))
        {
            throw new InvalidOperationException(ViewReadPrincipalMismatch);
        }

        // With the read principals equal, the view cannot read as a write identity the configuration's pairs admitted; this
        // stays the authoritative per-view check of each write credential against the read credential the view will use.
        // Every installation (the seed at startup, a manual publication, a proof-backed admission) is built here, so this is
        // the authoritative check of each write credential against the read credential the view will use. Equal versions
        // mean the same shards in the same order, so the view's shard at each position is the configured one.
        if (options.Writes.Enabled)
        {
            var conflicts = new List<string>();
            for (int position = 0; position < options.Shards.Count; position++)
            {
                conflicts.AddRange(ShardRegistry.ValidateWriteAuth(
                    options.Shards[position], position.ToString(CultureInfo.InvariantCulture), capabilities.Registry.Shards[position].Auth));
            }

            if (conflicts.Count > 0)
            {
                throw new InvalidOperationException(
                    "The view reads as a shard's write identity:" + Environment.NewLine + string.Join(Environment.NewLine, ConfiguredPaths(services, conflicts)));
            }
        }

        return new PrimarySearch(
            settings,
            capabilities,
            configured,
            services.GetService<FederationPolicy>()?.Writes ?? WriteSettings.Disabled,
            options,
            clients,
            CaptureCountDialects(capabilities.Registry, services.GetService<IReadOnlyDictionary<ShardId, CountDialect>>()),
            services.GetService<IShardReadBinding>(),
            readableTypes,
            services.GetService<IRevIncludePageResolver>(),
            services.GetService<IDistributedForwardSearch>(),
            services.GetRequiredService<IDataProtectionProvider>(),
            services.GetService<IContinuationCache>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestLineSize,
            services.GetRequiredService<CallerAdmissions>().Get(options.Limits.Callers, services.GetRequiredService<TimeProvider>()));
    }

    // The options were bound from the host's one policy copy, so its positions map back to the configured keys.
    private static IEnumerable<string> ConfiguredPaths(IServiceProvider services, IEnumerable<string> failures) =>
        services.GetService<FederationPolicy>() is { } policy ? FederationPolicy.ConfiguredPaths(failures, policy.Settings) : failures;

    /// <summary>Serves one search request.</summary>
    /// <param name="http">The request.</param>
    /// <param name="route">The route's resource type, already accepted by <see cref="ResourceTypeRouteConstraint"/>.</param>
    /// <param name="post">Whether the request is <c>POST [type]/_search</c>.</param>
    /// <param name="request">The budget and signing freshness bound established before authentication.</param>
    /// <returns>The searchset page or the refusal.</returns>
    /// <exception cref="OperationCanceledException">The caller aborted the request.</exception>
    public async Task<IResult> SearchAsync(HttpContext http, string route, bool post, PrimarySearchEndpoints.SearchRequest request)
    {
        ResourceType type = ResourceType.Parse(route);

        RequestBudget budget = request.Budget;
        try
        {
            try
            {
                IResult result = await ServeAsync(http, type, post, request);
                budget.Checkpoint();
                return result;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ShardFailureException
                or ContinuationAnchorMissingException or FetchBudgetExhaustedException or TotalOverflowException)
            {
                // Prefer the live request budget to failures discovered while executing the search.
                budget.Checkpoint();
                throw;
            }
        }
        catch (Exception ex) when (ex is RequestTooCostlyException or FetchBudgetExhaustedException)
        {
            FederationMetrics.RecordBudgetExhausted(ex is RequestTooCostlyException costly ? costly.Resource == BudgetResource.ResponseBytes ? "bytes" : "calls" : "fetches");
            return SearchOutcome.TooCostly();
        }
        catch (RequestDeadlineExceededException)
        {
            FederationMetrics.RecordBudgetExhausted("deadline");
            http.Response.Headers.Remove(HeaderNames.WWWAuthenticate);
            return SearchOutcome.TimedOut();
        }
        catch (ShardFailureException ex)
        {
            string alias = _registry.TryGetById(ex.Shard, out ShardDescriptor? shard) ? shard.Alias.Value : "unknown";
            FederationMetrics.RecordShardFailure(alias, Reason(ex.Reason));
            return ShardFailureOutcome.For(ex, alias);
        }
        catch (ContinuationAnchorMissingException)
        {
            return SearchOutcome.Gone();
        }
        catch (TotalOverflowException)
        {
            return SearchOutcome.Error(StatusCodes.Status502BadGateway, "exception", "The exact total cannot be represented in a searchset.");
        }
    }

    private async Task<IResult> ServeAsync(HttpContext http, ResourceType type, bool post, PrimarySearchEndpoints.SearchRequest request)
    {
        // Authenticate and authorise before reading any body or query semantics.
        AuthenticateResult authentication = await http.AuthenticateAsync(Scheme);
        RequestBudget budget = request.Budget;
        budget.Checkpoint();
        if (request.CheckSigning() is { } unavailable)
        {
            return unavailable;
        }

        CallerAccess access = CallerAccess.Evaluate(authentication, Scheme, _settings.RoleGrants);
        if (access.FailureStatusCode == StatusCodes.Status401Unauthorized)
        {
            await http.ChallengeAsync(Scheme);
            return SearchOutcome.Error(StatusCodes.Status401Unauthorized, "login", "A valid federation caller token is required.");
        }

        if (access.FailureStatusCode is not null
            || CallerIdentity.Read(_settings.Issuer, authentication.Principal!.Identities.Single()) is not { } caller
            || !access.CanRead(type))
        {
            return SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller may not search this resource type.");
        }

        // Admission comes before the body is read, so authorisation that needs the query (a chain or _has through another
        // type, which a POST carries in its body) is decided after it for either verb, and spends the token (spec §10.4).
        ContinuationBinding binding = caller.Binding;
        if (_admission.Admit(http, caller.PrincipalKey) is { } throttled)
        {
            return throttled;
        }

        string urlQuery = http.Request.QueryString.HasValue ? http.Request.QueryString.Value![1..] : string.Empty;
        if (urlQuery.Length > MaxRawQueryLength)
        {
            return SearchOutcome.Error(StatusCodes.Status414UriTooLong, "too-long", "The query string is too long.");
        }

        string raw = urlQuery;
        if (post)
        {
            if (!IsForm(http.Request.ContentType))
            {
                return SearchOutcome.NotSupported(StatusCodes.Status415UnsupportedMediaType, "A search body must be application/x-www-form-urlencoded in UTF-8.");
            }

            byte[]? body = http.Request.ContentLength > MaxBodyBytes ? null : await ReadBodyAsync(http.Request.Body, budget.Token);
            if (body is null)
            {
                return SearchOutcome.Error(StatusCodes.Status413PayloadTooLarge, "too-long", "The search body is too large.");
            }

            if (!StrictUtf8.TryGetString(body, out string? form))
            {
                return SearchOutcome.Invalid("The search body is not valid UTF-8.");
            }

            raw = urlQuery.Length == 0 ? form : form.Length == 0 ? urlQuery : urlQuery + "&" + form;
        }

        if (!TryParse(post, raw, out SearchQuery? query, out SearchFailure? failure))
        {
            return Rejected(failure);
        }

        // A continuation is recognised before the view is consulted: whether its type and predicates still plan here is
        // decided by replanning the token's stored query on redemption (410 when they no longer do), not by this URL.
        if (query.Occurrences.FirstOrDefault(o => o.Key == ContinuationKey) is { } ct)
        {
            return query.Occurrences.Count > 1 ? SearchOutcome.Invalid("A continuation token must be the only parameter.")
                : ct.Value.Length == 0 ? SearchOutcome.Invalid("The continuation is not valid.")
                : post ? SearchOutcome.Invalid("A continuation is followed with GET, not POST.")
                : await ContinueMeasuredAsync(http, type, access, binding, ct.Raw.Value, budget);
        }

        SearchPlanResult planned = _planner.Plan(type, query);
        if (planned.Failure is { } refused)
        {
            return Rejected(refused);
        }

        // Without a ct occurrence the planner always returns a plan.
        QueryPlan plan = planned.Plan!;
        ResourceType[] sources = ReverseSources(plan);
        if (!sources.All(access.CanRead))
        {
            return ReverseDenied();
        }

        if (!ForwardTargets(plan).All(access.CanRead))
        {
            return ForwardDenied();
        }

        if (plan.CountOnly && plan.Occurrences.All(o => (o.Kind, o.Action) is
            (OccurrenceKind.Control, OccurrenceAction.Remove) or (OccurrenceKind.Predicate, OccurrenceAction.Keep)
            or (OccurrenceKind.ReverseChain, OccurrenceAction.Replace)))
        {
            return await ExecuteCountAsync(plan, sources, post, raw, budget);
        }

        bool distributedReverse = IsDistributedReverse(plan);
        if (!TryPrepare(post, raw, plan, distributedReverse, out PreparedSearch? prepared))
        {
            return UnsupportedShape();
        }

        // TryPrepare admits a sort only on an ordinary search: no chain, reverse chain or include of any kind.
        if (prepared.Sort is { } direction)
        {
            return await ExecuteSortedAsync(type, binding, prepared, direction, predecessor: null, resumeFrom: null, budget);
        }

        // Fixed by plan and host composition, so a host without the strategy refuses before any client or shard exists.
        if (IsDistributedForward(plan))
        {
            return _forward is { } forward
                ? await ExecuteForwardAsync(plan, forward, binding, prepared, budget)
                : UnsupportedShape();
        }
        // Fixed by grants and plan, so a host without the resolver refuses before any client or shard exists.
        RevIncludeStage? revIncludes = RevIncludeStage.Create(plan, access);
        if (revIncludes is not null && _revIncludes is null)
        {
            return UnsupportedShape();
        }

        // TryPrepare admits a requested total only on an ordinary unsorted search, so it never meets an include here.
        if (plan.IncludeTotal)
        {
            return await ExecuteTotalledAsync(plan, binding, prepared, predecessor: null, resumeFrom: null, budget);
        }

        // A passthrough _has is an ordinary search: every owner joins the raw occurrence itself.
        if (!distributedReverse)
        {
            return await ExecuteAsync(type, binding, prepared, predecessor: null, resumeFrom: null, budget,
                revIncludes: revIncludes, forwardIncludes: ForwardIncludeStage.Create(plan, access));
        }

        return _countDialects is { } dialects
            ? await ExecuteReverseAsync(plan, sources, binding, prepared, dialects, budget)
            : UnsupportedShape();
    }

    // A token list over a shard's certified bound is too costly, as a generated list over its bound is; never split or truncated.
    private static IResult Rejected(SearchFailure failure) =>
        failure.Code == SearchFailureCode.TooManyAlternatives
            ? SearchOutcome.TooCostly()
            : failure.Code == SearchFailureCode.UnsupportedFormat
            ? SearchOutcome.NotSupported(StatusCodes.Status415UnsupportedMediaType, failure.Message)
            : failure.IsNotSupported
                ? SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, failure.Message)
                : SearchOutcome.Invalid(failure.Message);

    private static FrozenDictionary<ShardId, CountDialect>? CaptureCountDialects(
        ShardRegistry registry, IReadOnlyDictionary<ShardId, CountDialect>? registered)
    {
        if (registered is null)
        {
            return null;
        }

        // Validate the same ordinal shard identities and values that will actually be used for requests.
        var copy = new Dictionary<ShardId, CountDialect>();
        foreach ((ShardId shard, CountDialect dialect) in registered)
        {
            if (shard is null || !registry.TryGetById(shard, out _) || !Enum.IsDefined(dialect) || !copy.TryAdd(shard, dialect))
            {
                return null;
            }
        }

        return copy.Count == registry.Shards.Count ? copy.ToFrozenDictionary() : null;
    }

    private async Task<IResult> ExecuteCountAsync(QueryPlan plan, ResourceType[] sources, bool post, string raw, RequestBudget budget)
    {
        if (_countDialects is not { } dialects)
        {
            return CountNotConfigured();
        }

        budget.Checkpoint();
        IShardClient client = _clients.CreateClient(_capabilities, budget);
        var executor = new FederatedCountExecutor(client, _capabilities, dialects, _limits.MaxParallelBackendCalls);
        ShardCountTarget[] targets;
        int allowance = FetchAllowance;
        if (sources.Length == 0)
        {
            targets = OrdinaryCountTargets(post);
        }
        else
        {
            (ReverseChainResolution? resolved, IResult? refused) = await ResolveReverseAsync(plan, sources, executor, client, budget);
            if (resolved is null)
            {
                return refused!;
            }

            // Every shard is a target: the shards the resolver found no candidate on are proven empty, never skipped.
            budget.Checkpoint();
            targets =
            [
                .. _registry.Shards.Select(s => resolved.Targets.FirstOrDefault(t => t.Shard == s.Id) is { } t
                    ? ShardCountTarget.Search(s.Id, t.Method, t.Replacements)
                    : ShardCountTarget.ProvenEmpty(s.Id)),
            ];
            allowance = (int)Math.Max(0, FetchAllowance - Math.Max(budget.BackendCalls, resolved.Calls));
        }

        int total;
        try
        {
            total = await executor.ExecuteAsync(plan, targets, allowance, budget.Token)
                ?? throw new InvalidOperationException("The count-only plan returned no total.");
        }
        catch (ExactCountNotCertifiedException)
        {
            return CountNotCertified();
        }

        budget.Checkpoint();
        return SearchsetResponse.Create(_registry, SelfLink(plan.Type, raw), [], [], [], total: total);
    }

    // Every owner counts the search's own predicates on its own resources, so owner-qualified identities count separately.
    private ShardCountTarget[] OrdinaryCountTargets(bool post) =>
        [.. _registry.Shards.Select(s => ShardCountTarget.Search(s.Id, SearchMethod(post, s), NoReplacements))];

    private static IResult CountNotConfigured() =>
        SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, "An exact count is not configured on every shard.");

    private static IResult CountNotCertified() =>
        SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, "An exact count is not certified for this query on every shard.");

    private async Task<(ReverseChainResolution? Resolved, IResult? Refused)> ResolveReverseAsync(
        QueryPlan plan, ResourceType[] sources, FederatedCountExecutor counts, IShardClient client, RequestBudget budget)
    {
        var resolver = new ReverseChainResolver(client, _capabilities, counts, _clients.FitsSearchRequest,
            _limits.MaxChainKeys, _limits.MaxChainSourceRows, _limits.MaxParallelBackendCalls, _timeouts.ChainSubquery);
        var authorizedTypes = new HashSet<ResourceType>(sources) { plan.Type };
        try
        {
            return (await resolver.ResolveAsync(plan, authorizedTypes, FetchAllowance, budget.Token), null);
        }
        catch (ReverseChainRefusedException ex)
        {
            return (null, ex.Reason switch
            {
                ReverseChainRefusal.TooCostly => SearchOutcome.TooCostly(),
                ReverseChainRefusal.NotCertified => UnsupportedShape(),
                ReverseChainRefusal.UnauthorizedType => ReverseDenied(),
                _ => throw new InvalidOperationException("Unhandled reverse-chain refusal."),
            });
        }
        catch (TimeoutException)
        {
            return (null, SearchOutcome.TimedOut());
        }
    }

    private async Task<IResult> ExecuteReverseAsync(QueryPlan plan, ResourceType[] sources, ContinuationBinding binding,
        PreparedSearch search, FrozenDictionary<ShardId, CountDialect> dialects, RequestBudget budget)
    {
        budget.Checkpoint();
        IShardClient client = _clients.CreateClient(_capabilities, budget);
        var counts = new FederatedCountExecutor(client, _capabilities, dialects, _limits.MaxParallelBackendCalls);
        (ReverseChainResolution? resolved, IResult? refused) = await ResolveReverseAsync(plan, sources, counts, client, budget);
        if (resolved is null)
        {
            return refused!;
        }

        budget.Checkpoint();
        if (resolved.Targets.Count == 0)
        {
            return SearchsetResponse.Create(_registry, SelfLink(plan.Type, search.RawQuery), [], [], []);
        }

        return await ExecuteAsync(plan.Type, binding,
            search with { Streams = [.. resolved.Targets.Select(t => t.Request(search.PageSize))] },
            predecessor: null, resumeFrom: null, budget, client,
            (int)Math.Max(0, FetchAllowance - Math.Max(budget.BackendCalls, resolved.Calls)));
    }

    /// <summary>
    /// Resolves one distributed forward chain with the host's strategy on the request's single client, then pages exactly the
    /// canonical owner streams it returned.
    /// </summary>
    /// <remarks>
    /// The strategy is trusted for what a witness means, not for what the host may send: its streams must be the canonical
    /// boundary shape and every one must fit the transport before any owner is asked for a page. Budget, deadline and shard
    /// failures propagate to <see cref="SearchAsync"/>, which classifies them; none yields a partial page.
    /// </remarks>
    private async Task<IResult> ExecuteForwardAsync(
        QueryPlan plan, IDistributedForwardSearch forward, ContinuationBinding binding, PreparedSearch search, RequestBudget budget)
    {
        budget.Checkpoint();
        IShardClient client = _clients.CreateClient(_capabilities, budget);
        var readable = new HashSet<ResourceType>(ForwardTargets(plan)) { plan.Type };

        // The logical allowance and the physical one coincide at entry; later the shared budget's own count is the bound.
        int allowance = RemainingPhysicalFetches(budget);
        long payloadAllowance = Math.Max(0, _limits.MaxResponseBytes - budget.ResponseBytes);
        (IReadOnlyList<ShardSearchRequest> Streams, int RemainingFetches)? resolved;
        try
        {
            resolved = await forward.ResolveAsync(
                plan, _capabilities, readable, client, _limits, _timeouts, _clients.FitsSearchRequest, allowance, payloadAllowance, budget.Token);
        }
        catch (TimeoutException)
        {
            budget.Checkpoint();
            return SearchOutcome.TimedOut();
        }

        budget.Checkpoint();
        if (resolved is null)
        {
            return SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, "The required reference forms are not certified for this chain.");
        }

        (IReadOnlyList<ShardSearchRequest> streams, int remainingFetches) = resolved.Value;

        if (streams.Count == 0)
        {
            return SearchsetResponse.Create(_registry, SelfLink(plan.Type, search.RawQuery), [], [], []);
        }

        if (remainingFetches < 0
            || remainingFetches > allowance
            || !DistributedForwardStreams.IsCanonical(_registry, plan, search.PageSize, streams, resumed: null))
        {
            return StrategyViolation();
        }

        if (!DistributedForwardStreams.AllFit(_registry, streams, _clients.FitsSearchRequest))
        {
            return SearchOutcome.TooCostly();
        }

        return await ExecuteAsync(plan.Type, binding, search with { Streams = [.. streams] },
            predecessor: null, resumeFrom: null, budget, client, Math.Min(remainingFetches, RemainingPhysicalFetches(budget)));
    }

    private int RemainingPhysicalFetches(RequestBudget budget) => (int)Math.Max(0, FetchAllowance - budget.BackendCalls);

    private static IResult StrategyViolation() =>
        SearchOutcome.Error(StatusCodes.Status500InternalServerError, "exception", "The distributed forward strategy returned streams this host cannot execute.");

    // Every redemption is counted once, when the request ends (FederationMetrics), by the outcome of the page it produced
    // and the store its token names. Only the response status is read.
    private async Task<IResult> ContinueMeasuredAsync(
        HttpContext http, ResourceType type, CallerAccess access, ContinuationBinding binding, string token, RequestBudget budget)
    {
        string store = token.StartsWith(ContinuationTokenService.ReferencePrefix, StringComparison.Ordinal) ? "cache" : "inline";
        string outcome = "failed";
        try
        {
            IResult result = await ContinueAsync(type, access, binding, token, budget);
            outcome = (result as IStatusCodeHttpResult)?.StatusCode switch
            {
                null or (>= 200 and < 300) => "redeemed",
                StatusCodes.Status400BadRequest => "invalid",
                StatusCodes.Status403Forbidden => "forbidden",
                StatusCodes.Status410Gone => "gone",
                StatusCodes.Status503ServiceUnavailable => "unavailable",
                StatusCodes.Status504GatewayTimeout => "timeout",
                _ => "failed",
            };
            return result;
        }
        catch (ContinuationAnchorMissingException)
        {
            outcome = "gone";
            throw;
        }
        catch (RequestDeadlineExceededException)
        {
            outcome = "timeout";
            throw;
        }
        finally
        {
            FederationMetrics.SetContinuation(http, store, outcome);
        }
    }

    private static string Reason(ShardFailureReason reason) => reason switch
    {
        ShardFailureReason.Timeout => "timeout",
        ShardFailureReason.ContractViolation => "contract_violation",
        _ => "failed",
    };

    private async Task<IResult> ContinueAsync(ResourceType type, CallerAccess access, ContinuationBinding binding, string token, RequestBudget budget)
    {
        // Only expiry, relevant registry or plan drift, and a missing anchor are 410; authentic bytes this host cannot
        // read (malformed, or another frame or snapshot version) are 400, per the snapshot codec's outcomes.
        budget.Checkpoint();
        ContinuationRedemption redemption = _continuations is null
            ? _protector.Redeem(token, binding, CurrentRevision)
            : await _continuations.RedeemAsync(token, binding, CurrentRevision, budget.Token);
        budget.Checkpoint();
        switch (redemption.Outcome)
        {
            case ContinuationRedemptionOutcome.Redeemed:
                break;
            case ContinuationRedemptionOutcome.CallerMismatch:
                return SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The continuation belongs to another caller.");
            case ContinuationRedemptionOutcome.Gone:
                return SearchOutcome.Gone();
            case ContinuationRedemptionOutcome.Invalid:
                return SearchOutcome.Invalid("The continuation is not valid.");
            case ContinuationRedemptionOutcome.StoreUnavailable:
                return ContinuationStoreUnavailable();
            case ContinuationRedemptionOutcome.KeysUnavailable:
                return ContinuationKeysUnavailable();
            default:
                throw new InvalidOperationException("Unhandled continuation redemption outcome.");
        }

        RedeemedContinuation predecessor = redemption.Continuation!;
        if (SearchContinuationFrame.TryRead(predecessor.Snapshot.AsSpan(), out SearchContinuationFrame? frame) != UnsortedSnapshotOutcome.Success)
        {
            return SearchOutcome.Invalid("The continuation is not valid.");
        }

        // The two snapshot families have disjoint version bytes, so each is an unsupported version to the other's codec.
        switch (_codec.Decode(frame!.Snapshot, out UnsortedContinuationSnapshot? snapshot))
        {
            case UnsortedSnapshotOutcome.Success:
                break;
            case UnsortedSnapshotOutcome.Gone:
                return SearchOutcome.Gone();
            case UnsortedSnapshotOutcome.UnsupportedVersion:
                return await ContinueSortedAsync(type, binding, predecessor, frame, budget);
            default:
                return SearchOutcome.Invalid("The continuation is not valid.");
        }

        if (snapshot!.Streams[0].Type != type)
        {
            return SearchOutcome.Invalid("The continuation belongs to another resource type.");
        }

        // Replan the stored query on this host's view: it must admit exactly the saved shard requests. A stored query
        // is never itself a continuation, so anything but a plan is drift.
        if (!TryParse(frame.Post, frame.RawQuery, out SearchQuery? stored, out _)
            || _planner.Plan(type, stored).Plan is not { } plan)
        {
            return SearchOutcome.Gone();
        }

        ResourceType[] sources = ReverseSources(plan);
        if (!sources.All(access.CanRead))
        {
            return ReverseDenied();
        }

        if (!ForwardTargets(plan).All(access.CanRead))
        {
            return ForwardDenied();
        }

        // Only witness discovery has evidence to rebuild; a passthrough _has replays as the ordinary streams it planned.
        bool reverse = IsDistributedReverse(plan);
        if (!TryPrepare(frame.Post, frame.RawQuery, plan, reverse, out PreparedSearch? prepared)
            || prepared.PageSize != snapshot.PageSize)
        {
            return SearchOutcome.Gone();
        }

        if (IsDistributedForward(plan))
        {
            // Everything that can disagree with the current plan, grants, proof, registry or limits is decided here, purely
            // and before any client exists. Witness discovery is never repeated: the saved rewrites are the evidence.
            if (_forward is null)
            {
                return SearchOutcome.Gone();
            }

            IReadOnlyList<ShardSearchRequest>? rebuilt = _forward.Rebuild(
                plan, _capabilities, snapshot.Streams, _limits.MaxChainKeys, _clients.FitsSearchRequest);
            if (rebuilt is null
                || !DistributedForwardStreams.IsCanonical(_registry, plan, prepared.PageSize, rebuilt, snapshot.Continuation)
                || !DistributedForwardStreams.AllFit(_registry, rebuilt, _clients.FitsSearchRequest))
            {
                return SearchOutcome.Gone();
            }

            prepared = prepared with { Streams = [.. rebuilt] };
        }
        else if (reverse)
        {
            if (!ReverseChainReplay.TryRebuild(
                _registry, plan, snapshot, _limits.MaxChainKeys, _clients.FitsSearchRequest, out ShardSearchRequest[]? rebuilt))
            {
                return SearchOutcome.Gone();
            }

            prepared = prepared with { Streams = rebuilt };
        }

        if (!prepared.Streams.SequenceEqual(snapshot.Streams, SameRequest.Instance))
        {
            return SearchOutcome.Gone();
        }

        // Only a token whose saved streams this host would replay is merely unsupported without a dialect map; any other
        // saved shape, such as a passthrough _has redeemed where the path is now distributed, was a restart above.
        if (reverse && _countDialects is null)
        {
            return UnsupportedShape();
        }

        // Redemption proved the carried revisions still current, not that they cover the whole witness registry.
        // An intact old manifest can therefore be stale even when the owner streams still match.
        if (!SameDependencies(predecessor.Dependencies, Dependencies(prepared)))
        {
            return reverse && WitnessRegistryGrew(predecessor.Dependencies, prepared)
                ? SearchOutcome.Gone()
                : SearchOutcome.Invalid("The continuation is not valid.");
        }

        // Genuine plan, proof or registry drift was decided above; a host that cannot stage includes is merely unconfigured.
        // Both include stages are decided again from this page's plan and grants; neither is carried in the token.
        RevIncludeStage? revIncludes = RevIncludeStage.Create(plan, access);
        if (revIncludes is not null && _revIncludes is null)
        {
            return UnsupportedShape();
        }

        // Registry revisions miss in-place profile changes. Whatever the plan, the resume owner's saved request or cursor is
        // replayed as saved, so reject one the owner no longer accepts before a recount or any page call creates a client.
        if (!OwnerStillAccepts(snapshot.Continuation, prepared.Streams))
        {
            return SearchOutcome.Gone();
        }

        // The stored query still requests its total, so each continued page counts again; no total is carried in the token.
        if (plan.IncludeTotal)
        {
            return await ExecuteTotalledAsync(plan, binding, prepared, predecessor, snapshot.Continuation, budget);
        }

        return await ExecuteAsync(type, binding, prepared, predecessor, snapshot.Continuation, budget,
            revIncludes: revIncludes, forwardIncludes: ForwardIncludeStage.Create(plan, access));
    }

    /// <summary>Establishes a requested total from every owner's exact count, then serves the page carrying it.</summary>
    /// <remarks>
    /// The count runs first, through the same client and budget as the page, so its calls and bytes are charged to this
    /// request's limits, and a count that does not succeed stops the request before any page call. An uncertified count is
    /// refused here (400 <c>not-supported</c>); a failing count, an overflowing or missing total, and a budget or deadline
    /// breach propagate to <see cref="SearchAsync"/>, which classifies them. Only the primary type's owner-qualified matches
    /// are counted, never includes.
    /// </remarks>
    private async Task<IResult> ExecuteTotalledAsync(
        QueryPlan plan,
        ContinuationBinding binding,
        PreparedSearch search,
        RedeemedContinuation? predecessor,
        UnsortedContinuation? resumeFrom,
        RequestBudget budget)
    {
        if (_countDialects is not { } dialects)
        {
            return CountNotConfigured();
        }

        budget.Checkpoint();
        IShardClient client = _clients.CreateClient(_capabilities, budget);
        var counts = new FederatedCountExecutor(client, _capabilities, dialects, _limits.MaxParallelBackendCalls);
        int total;
        try
        {
            total = await counts.ExecuteAsync(plan, OrdinaryCountTargets(search.Post), RemainingPhysicalFetches(budget), budget.Token)
                ?? throw new InvalidOperationException("A plan with a requested total returned no total.");
        }
        catch (ExactCountNotCertifiedException)
        {
            return CountNotCertified();
        }

        return await ExecuteAsync(plan.Type, binding, search, predecessor, resumeFrom, budget, client, RemainingPhysicalFetches(budget),
            total: total);
    }

    /// <summary>Runs the shards for one page, links its successor, and materializes the response within the deadline.</summary>
    /// <remarks>Budget, deadline and shard failures propagate to <see cref="SearchAsync"/>, which classifies them.</remarks>
    private async Task<IResult> ExecuteAsync(
        ResourceType type,
        ContinuationBinding binding,
        PreparedSearch search,
        RedeemedContinuation? predecessor,
        UnsortedContinuation? resumeFrom,
        RequestBudget budget,
        IShardClient? client = null,
        int? remainingFetches = null,
        RevIncludeStage? revIncludes = null,
        ForwardIncludeStage? forwardIncludes = null,
        int? total = null)
    {
        // A request whose deadline passed while its body was read or planned never reaches a shard.
        budget.Checkpoint();
        client ??= _clients.CreateClient(_capabilities, budget);
        var executor = new UnsortedPageExecutor(client, _registry, _limits.MaxParallelBackendCalls);
        UnsortedPage page = await executor.ExecuteAsync(search.Streams, search.PageSize, resumeFrom, remainingFetches ?? FetchAllowance, budget.Token);

        // A page that exceeded the cost budget is too costly, not a page with an unlinkable successor.
        budget.Checkpoint();

        // The page is complete here: its includes are staged from exactly its matches, before any successor is issued.
        StagedIncludes staged = revIncludes is null && forwardIncludes is null
            ? StagedIncludes.None
            : await StageIncludesAsync(revIncludes, forwardIncludes, page, client, budget, predecessor is not null);
        if (staged.Refusal is { } refusal)
        {
            return refusal;
        }

        byte[]? snapshot = null;
        if (page.Next is { } continuation)
        {
            UnsortedSnapshotOutcome encoded = _codec.Encode(
                new UnsortedContinuationSnapshot(search.Streams, search.PageSize, continuation),
                out snapshot);
            if (encoded == UnsortedSnapshotOutcome.TooLarge)
            {
                return SnapshotTooLarge();
            }

            if (encoded != UnsortedSnapshotOutcome.Success)
            {
                throw new InvalidOperationException("The executor's continuation could not be encoded.");
            }
        }

        return await RespondAsync(type, binding, search, predecessor, page.Matches, snapshot, staged, budget, total);
    }

    /// <summary>
    /// Redeems a sorted token: the stored query must replan on this host's view to exactly the saved direction, page size
    /// and shard requests, and every saved owner input must still be one the owner's current profile accepts.
    /// </summary>
    /// <remarks>
    /// Every refusal is decided purely, before any client exists. A host that no longer certifies the sort cannot plan the
    /// stored query, which is 410 like any other plan drift.
    /// </remarks>
    private async Task<IResult> ContinueSortedAsync(
        ResourceType type,
        ContinuationBinding binding,
        RedeemedContinuation predecessor,
        SearchContinuationFrame frame,
        RequestBudget budget)
    {
        switch (_sortedCodec.Decode(frame.Snapshot, out SortedContinuationSnapshot? snapshot))
        {
            case SortedSnapshotOutcome.Success:
                break;
            case SortedSnapshotOutcome.Gone:
                return SearchOutcome.Gone();
            default:
                return SearchOutcome.Invalid("The continuation is not valid.");
        }

        SortedContinuation saved = snapshot!.Continuation;
        if (saved.Type != type)
        {
            return SearchOutcome.Invalid("The continuation belongs to another resource type.");
        }

        // A sorted search has no chain or include, so no other type's grant is involved; anything but the same ordinary
        // sorted plan with the same owner requests is drift. Each ordinary owner request carries the page size and the
        // _sort occurrence, so equal requests also mean the saved page cut and direction.
        if (!TryParse(frame.Post, frame.RawQuery, out SearchQuery? stored, out _)
            || _planner.Plan(type, stored).Plan is not { } plan
            || !TryPrepare(frame.Post, frame.RawQuery, plan, IsDistributedReverse(plan), out PreparedSearch? prepared)
            || !prepared.Streams.SequenceEqual(snapshot.Streams, SameRequest.Instance))
        {
            return SearchOutcome.Gone();
        }

        if (!SameDependencies(predecessor.Dependencies, Dependencies(prepared)))
        {
            return SearchOutcome.Invalid("The continuation is not valid.");
        }

        if (!OwnersStillAccept(saved, prepared.Streams))
        {
            return SearchOutcome.Gone();
        }

        return await ExecuteSortedAsync(type, binding, prepared, saved.Direction, predecessor, saved, budget);
    }

    /// <summary>
    /// Whether every saved owner input is still one the owner's current profile accepts: a saved first request within its
    /// maximum count, and a saved cursor redeemed the way the owner now redeems cursors of its stream's method.
    /// </summary>
    /// <remarks>
    /// The registry revision a token carries covers profile names only, so a profile changed in place still redeems. This
    /// is the executor's own plan check, decided here so that such drift is 410 rather than an argument fault; the shards,
    /// order, type, direction, page size and templates were already compared with the replanned search.
    /// </remarks>
    private bool OwnersStillAccept(SortedContinuation saved, IReadOnlyList<ShardSearchRequest> streams)
    {
        foreach (SortedStreamContinuation owner in saved.Streams)
        {
            if (!_registry.TryGetById(owner.Shard, out ShardDescriptor? shard)
                || streams.FirstOrDefault(stream => stream.Shard == owner.Shard) is not { } stream)
            {
                return false;
            }

            if ((owner.Search is { } search && search.PageSize > shard.Profile.MaxCount)
                || (owner.Cursor is { } cursor && cursor.Redemption != shard.Profile.RedemptionFor(stream.Method)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the saved unsorted owner input is still one its owner's current profile accepts, as <see cref="OwnersStillAccept"/> decides for a sorted one.</summary>
    /// <remarks>
    /// A saved first request must be within the owner's maximum count, and a saved cursor must be redeemed the way the owner now
    /// redeems cursors of its stream's method; the executor refuses anything else with an argument fault.
    /// </remarks>
    private bool OwnerStillAccepts(UnsortedContinuation saved, IReadOnlyList<ShardSearchRequest> streams)
    {
        if (!_registry.TryGetById(saved.Shard, out ShardDescriptor? shard)
            || streams.FirstOrDefault(stream => stream.Shard == saved.Shard) is not { } stream)
        {
            return false;
        }

        return !((saved.Search is { } search && search.PageSize > shard.Profile.MaxCount)
            || (saved.Cursor is { } cursor && cursor.Redemption != shard.Profile.RedemptionFor(stream.Method)));
    }

    /// <summary>Merges the owners' sorted streams into one page, links its successor, and materializes the response.</summary>
    /// <remarks>Budget, deadline and shard failures propagate to <see cref="SearchAsync"/>, which classifies them.</remarks>
    private async Task<IResult> ExecuteSortedAsync(
        ResourceType type,
        ContinuationBinding binding,
        PreparedSearch search,
        LastUpdatedSort direction,
        RedeemedContinuation? predecessor,
        SortedContinuation? resumeFrom,
        RequestBudget budget)
    {
        // A request whose deadline passed while its body was read or planned never reaches a shard.
        budget.Checkpoint();
        IShardClient client = _clients.CreateClient(_capabilities, budget);
        var executor = new SortedPageExecutor(client, _registry, _limits.MaxParallelBackendCalls);
        SortedPage page = await executor.ExecuteAsync(search.Streams, direction, search.PageSize, resumeFrom, FetchAllowance, budget.Token);

        // A page that exceeded the cost budget is too costly, not a page with an unlinkable successor.
        budget.Checkpoint();

        byte[]? snapshot = null;
        if (page.Next is { } continuation)
        {
            SortedSnapshotOutcome encoded = _sortedCodec.Encode(new SortedContinuationSnapshot(search.Streams, continuation), out snapshot);
            if (encoded == SortedSnapshotOutcome.TooLarge)
            {
                return SnapshotTooLarge();
            }

            if (encoded != SortedSnapshotOutcome.Success)
            {
                throw new InvalidOperationException("The executor's continuation could not be encoded.");
            }
        }

        return await RespondAsync(type, binding, search, predecessor, page.Matches, snapshot, StagedIncludes.None, budget);
    }

    /// <summary>
    /// Stages a complete searchset before issuing its successor, then links it within the successor's deadline.
    /// </summary>
    private async Task<IResult> RespondAsync(
        ResourceType type,
        ContinuationBinding binding,
        PreparedSearch search,
        RedeemedContinuation? predecessor,
        IReadOnlyList<ShardEntry> matches,
        byte[]? snapshot,
        StagedIncludes staged,
        RequestBudget budget,
        int? total = null)
    {
        SearchsetResponse.Staged page;
        try
        {
            page = SearchsetResponse.Stage(_registry, SelfLink(type, search.RawQuery), matches, staged.Includes, staged.Outcomes,
                Reads.AlternateBase, Reads.Serves, total);
        }
        catch (SearchsetEntryException ex) when (_registry.TryGetById(ex.Key.Shard, out ShardDescriptor? shard))
        {
            return SearchOutcome.Error(StatusCodes.Status502BadGateway, "exception", $"Shard {shard.Alias.Value} returned a resource the federation cannot serve.");
        }
        catch (ArgumentException)
        {
            return SearchOutcome.Error(StatusCodes.Status502BadGateway, "exception", "A shard returned a resource the federation cannot serve.");
        }

        if (staged.Outcomes.Any(outcome => outcome.Equals(IncludeOutcomes.Incomplete)))
        {
            FederationMetrics.RecordIncludesTruncated();
        }

        Uri? next = null;
        long? nextDeadlineTicks = null;
        if (snapshot is not null)
        {
            budget.Checkpoint();
            var frame = new SearchContinuationFrame(search.Post, search.RawQuery, snapshot);
            ContinuationDependencySet dependencies = predecessor?.Dependencies ?? Dependencies(search);
            string token;
            if (_continuations is null)
            {
                byte[] bytes = frame.ToArray();
                ContinuationIssue issue;
                try
                {
                    issue = predecessor is null
                        ? _protector.Issue(binding, dependencies, bytes)
                        : _protector.IssueSuccessor(predecessor, bytes);
                }
                catch (ContinuationKeysUnavailableException)
                {
                    return ContinuationKeysUnavailable();
                }

                if (issue.InlineToken is not { } inline)
                {
                    return NextTooLarge();
                }

                token = inline;
                nextDeadlineTicks = issue.DeadlineTicks;
            }
            else
            {
                long envelopeBytes = ContinuationEnvelope.Measure(dependencies, frame.EncodedLength);
                if (envelopeBytes > ContinuationTokenService.DefaultMaxCachedPlaintextBytes)
                {
                    return SnapshotTooLarge();
                }

                byte[] bytes = frame.ToArray();
                bool AdmitToken(string candidate) => FitsIngress(ContinuationLink(type, candidate));
                ContinuationIssuance issue = predecessor is null
                    ? await _continuations.IssueAsync(binding, dependencies, bytes, budget.Token, AdmitToken)
                    : await _continuations.IssueSuccessorAsync(predecessor, bytes, budget.Token, AdmitToken);
                budget.Checkpoint();
                if (!issue.IsIssued)
                {
                    return issue.Outcome switch
                    {
                        ContinuationIssuanceOutcome.TooLarge => SnapshotTooLarge(),
                        ContinuationIssuanceOutcome.Gone => SearchOutcome.Gone(),
                        ContinuationIssuanceOutcome.StoreUnavailable => ContinuationStoreUnavailable(),
                        ContinuationIssuanceOutcome.TokenRejected => NextTooLarge(),
                        ContinuationIssuanceOutcome.KeysUnavailable => ContinuationKeysUnavailable(),
                        _ => throw new InvalidOperationException("Unhandled continuation issuance outcome."),
                    };
                }

                token = issue.Token;
                nextDeadlineTicks = issue.DeadlineTicks;
            }

            next = ContinuationLink(type, token);
            if (!FitsIngress(next))
            {
                return NextTooLarge();
            }
        }

        IResult response = page.Complete(next);
        if (nextDeadlineTicks is long deadline && _time.GetUtcNow().UtcTicks >= deadline)
        {
            return SearchOutcome.Gone();
        }

        return response;
    }

    private static IResult NextTooLarge() =>
        SearchOutcome.Unavailable("The next page cannot be linked: its continuation does not fit in a link this server accepts.");

    private IResult SnapshotTooLarge() => _continuations is null ? NextTooLarge() :
        SearchOutcome.Error(StatusCodes.Status500InternalServerError, "exception", "The next page exceeds the continuation storage limit.");

    private static IResult ContinuationStoreUnavailable() => SearchOutcome.Unavailable("The continuation store is unavailable.");

    // The key ring check found no usable key, or Data Protection still serves a revoked one: retryable, never a 500.
    private static IResult ContinuationKeysUnavailable() => SearchOutcome.Unavailable("The continuation keys are unavailable; retry later.");

    /// <summary>
    /// Stages the includes of exactly the emitted page, on the request's own client and within what its budget has left:
    /// the forward includes first, then the reverse includes, under the one per-page cap.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The forward stage runs first, with the whole cap and nothing yet retained, and is asked even for a page without
    /// matches, so a denied target type is still reported. Its resolver measures and fetches a later group only while the
    /// page-wide retained count allows, so the forward part of a mixed search fetches, fails and truncates exactly as the
    /// same forward search alone would.
    /// </para>
    /// <para>
    /// The reverse resolver then runs under the same cap, given the forward includes as retained and whether the forward
    /// stage proved overflow, with the fetch allowance the forward calls left. A reverse include already retained is a
    /// duplicate, neither counted nor overflow, and filling the cap exactly proves nothing; only a further distinct
    /// resource proves overflow. Its first lookup pages, sent in successive batches, are mandatory, but once either stage
    /// has proved the shared cap exceeded it follows no cursor, so an optional follow cannot exhaust the allowance. When the
    /// forward stage kept at least one include and no room remains, the default resolver checks every remaining first lookup
    /// page before any follow, and a further distinct resource on any of them proves it; otherwise, with nothing kept by the
    /// forward stage or room remaining, it follows cursors in order as a reverse-only search does.
    /// While overflow is unproved a follow is still needed to settle the cap, and one the allowance cannot afford fails the
    /// request as too costly. A resolver that implements only the overload without the shared state settles its own whole
    /// cap instead, as before. It is never asked when no requested source type is readable or the page has no match; a
    /// denied type is reported by one fixed outcome whatever the data holds. A <see langword="null"/> result is insufficient
    /// evidence, not an empty include set: a 400 not-supported outcome for a new search, or a 410 restart for a continuation.
    /// </para>
    /// <para>
    /// Forward includes are kept first, then reverse ones not already kept by <c>(key, versionId)</c>, up to the shared cap;
    /// the merge still dedupes and caps, as a resolver without the shared state can return a kept include or more than the
    /// room. The page is incomplete when either stage proved overflow or the merge met a further distinct include. Every
    /// outcome is reported at most once, in <see cref="IncludeOutcomes.Of"/> order.
    /// </para>
    /// </remarks>
    private async Task<StagedIncludes> StageIncludesAsync(
        RevIncludeStage? reverse,
        ForwardIncludeStage? forward,
        UnsortedPage page,
        IShardClient client,
        RequestBudget budget,
        bool redeemed)
    {
        IReadOnlyList<ShardEntry> retained = [];
        bool suppressed = reverse is { Denied: true };
        bool versioned = false;
        bool truncated = false;
        if (forward is not null)
        {
            ForwardIncludePage included = await forward.ResolveAsync(
                page.Matches,
                client,
                _registry,
                _capabilities.Specification,
                _clients.FitsSearchRequest,
                RemainingFetches(),
                _limits.MaxIncludesPerPage,
                budget.Token);

            // Work a resolver did past the budget is too costly, not a page.
            budget.Checkpoint();
            retained = included.Includes;
            suppressed |= included.Suppressed;
            versioned = included.Versioned;
            truncated = included.Truncated;
        }

        List<ShardEntry> merged = [.. retained];
        if (reverse is not null && reverse.Sources.Count != 0 && page.Matches.Count != 0)
        {
            RevIncludePageResult? result = await _revIncludes!.ResolveAsync(
                reverse.Plan,
                page.Matches,
                reverse.Readable,
                client,
                _registry,
                _limits.MaxParallelBackendCalls,
                _clients.FitsSearchRequest,
                _limits.MaxIncludesPerPage,
                retained,
                truncated,
                RemainingFetches(),
                budget.Token);

            budget.Checkpoint();
            if (result is null)
            {
                return StagedIncludes.Refused(redeemed
                    ? SearchOutcome.Gone()
                    : SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, "The required reverse-include reference forms are not certified."));
            }

            if (!reverse.Accepts(result, _limits.MaxIncludesPerPage, page.Matches))
            {
                return StagedIncludes.Refused(SearchOutcome.Error(
                    StatusCodes.Status502BadGateway, "exception", "The included resources cannot be served."));
            }

            truncated |= result.Truncated;
            HashSet<(ResourceKey, string?)> kept = [.. merged.Select(e => (e.Key, e.VersionId))];
            foreach (ShardEntry entry in result.Includes)
            {
                if (!kept.Add((entry.Key, entry.VersionId)))
                {
                    continue;
                }

                if (merged.Count == _limits.MaxIncludesPerPage)
                {
                    truncated = true;
                    break;
                }

                merged.Add(entry);
            }
        }

        return new StagedIncludes(merged, IncludeOutcomes.Of(suppressed, versioned, truncated), null);

        int RemainingFetches() => (int)Math.Max(0, FetchAllowance - Math.Max(budget.BackendCalls, page.Fetches));
    }

    /// <summary>The includes and outcomes of one page, or the refusal that replaces it.</summary>
    private sealed record StagedIncludes(IReadOnlyList<ShardEntry> Includes, IReadOnlyList<ReadOnlyMemory<byte>> Outcomes, IResult? Refusal)
    {
        public static StagedIncludes None { get; } = new([], [], null);

        public static StagedIncludes Refused(IResult refusal) => new([], [], refusal);
    }

    /// <summary>
    /// Whether a client following <paramref name="next"/> would get past this server's own ingress: the query limit
    /// <see cref="ServeAsync"/> applies, and Kestrel's HTTP/1.1 request-line limit, which counts the method, the
    /// escaped origin-form path and query, the version and the terminating CRLF.
    /// </summary>
    /// <remarks>
    /// The link is built only from the configured public base, so this is the line a client sends to that base. A
    /// proxy or base path in front of the host, or HTTP/2's header-field limit on <c>:path</c>, is not modelled.
    /// </remarks>
    private bool FitsIngress(Uri next)
    {
        string query = next.Query.Length == 0 ? string.Empty : next.Query[1..];
        return query.Length <= MaxRawQueryLength
            && Encoding.UTF8.GetByteCount($"GET {next.PathAndQuery} HTTP/1.1\r\n") <= _maxRequestLineBytes;
    }

    private static string DefinitionKey(ResourceType type, string code) => $"{type.Value}.{code}";

    // Every parameter must be charset=utf-8, compared after RFC 9110 quoted-string unescaping (section 5.6.4), so
    // charset="utf-8" and charset=utf-8 are the same, as on the write path. Unlike the write path, a repeated charset that
    // agrees is still accepted, as in v1.
    private static bool IsForm(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? media)
        && media.MediaType.Equals(FormMediaType, StringComparison.OrdinalIgnoreCase)
        && media.Parameters.All(p =>
            p.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)
            && p.GetUnescapedValue().Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads at most one byte past the limit, so an unannounced oversized body is refused without buffering it.</summary>
    /// <returns>The body, or <see langword="null"/> when it exceeds the limit.</returns>
    private static async Task<byte[]?> ReadBodyAsync(Stream body, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxBodyBytes + 1];
        int total = 0;
        int read;
        while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
        {
            total += read;
        }

        return total > MaxBodyBytes ? null : buffer[..total];
    }

    /// <summary>Parses a search by the same rule when it arrives and when its stored query is replanned.</summary>
    private static bool TryParse(
        bool post,
        string raw,
        [NotNullWhen(true)] out SearchQuery? query,
        [NotNullWhen(false)] out SearchFailure? failure)
    {
        SearchQueryParseResult parsed = post ? SearchQuery.ParseForm(raw) : SearchQuery.Parse("?" + raw);
        query = parsed.Query;
        failure = parsed.Failure;
        return query is not null;
    }

    /// <summary>Accepts only what this host executes faithfully, and builds its shard requests.</summary>
    private bool TryPrepare(bool post, string raw, QueryPlan plan, bool reverse, [NotNullWhen(true)] out PreparedSearch? prepared)
    {
        prepared = null;
        if (plan.PageSize is not { } pageSize)
        {
            return false;
        }

        var revisions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        bool staged = false;
        bool chained = false;
        bool distributed = false;
        bool nativeReverse = false;
        int chains = 0;
        string? firstLocalReverseKey = null;
        foreach (PlannedOccurrence occurrence in plan.Occurrences)
        {
            switch (occurrence.Kind, occurrence.Action)
            {
                case (OccurrenceKind.Control, OccurrenceAction.Remove):
                    break;
                case (OccurrenceKind.Sort, OccurrenceAction.Keep):
                    // The planner keeps, and sets plan.Sort for, only a _lastUpdated sort certified for every owner.
                    break;
                case (OccurrenceKind.RevInclude, OccurrenceAction.Remove):
                    // The caller's grants decide later which sources run; every requested source reference is pinned
                    // regardless, because the planner consulted it for all of them.
                    staged = true;
                    ReferenceHop included = occurrence.Hop!;
                    if (!Pin(included.Path.Source, included.Path.Code))
                    {
                        return false;
                    }

                    break;
                case (OccurrenceKind.Include, OccurrenceAction.Remove):
                    // As for a reverse include, the grants decide later which targets are fetched, and every include is
                    // pinned regardless. The planner admits a forward include on the packaged source definition, which need
                    // not be advertised, and on the target's common _id, so those are what is pinned.
                    staged = true;
                    ReferenceHop extracted = occurrence.Hop!;
                    string source = ForwardIncludeStage.SourceKey(extracted.Path);
                    if (ForwardIncludeStage.SourceRevision(_capabilities.Specification, source) is not { } sourceRevision
                        || !Pin(extracted.Path.Target, "_id"))
                    {
                        return false;
                    }

                    revisions[source] = sourceRevision;
                    break;
                case (OccurrenceKind.Predicate, OccurrenceAction.Keep):
                    if (!Pin(plan.Type, occurrence.Occurrence.Key))
                    {
                        return false;
                    }

                    break;
                case (OccurrenceKind.ReverseChain, OccurrenceAction.Replace):
                    chained = true;
                    ReferenceHop hop = occurrence.Hop!;
                    if (!Pin(hop.Path.Source, hop.Path.Code)
                        || !Pin(hop.Path.Source, WebUtility.UrlDecode(hop.Terminal!.Key))
                        || !Pin(plan.Type, "_id"))
                    {
                        return false;
                    }

                    break;
                case (OccurrenceKind.ReverseChain, OccurrenceAction.Keep):
                    // The first occurrence counts one chain and records its decoded key. A later occurrence with an equal key is
                    // a repeat of that chain and counts nothing: each is an independent existential the owner joins locally,
                    // and the planner has already required every owner's repetition proof. A key that differs ordinally from
                    // the first counts another chain, which is refused below.
                    if (firstLocalReverseKey is null)
                    {
                        firstLocalReverseKey = occurrence.Occurrence.Key;
                        chains++;
                    }
                    else if (!string.Equals(firstLocalReverseKey, occurrence.Occurrence.Key, StringComparison.Ordinal))
                    {
                        chains++;
                    }

                    chained = true;
                    nativeReverse = true;
                    // Each owner joins the raw _has locally, so the primary _id is never consulted. A passthrough hop has no
                    // Terminal: the source's terminal definition is the fourth segment of the planned decoded key
                    // _has:Source:code:terminal[:modifier] (the planner admitted no deeper path).
                    ReferenceHop local = occurrence.Hop!;
                    if (local.Mode != ChainResolutionMode.Passthrough
                        || occurrence.Occurrence.Key.Split(':') is not [_, _, _, string terminal, ..]
                        || !Pin(local.Path.Source, local.Path.Code)
                        || !Pin(local.Path.Source, terminal))
                    {
                        return false;
                    }

                    break;
                case (OccurrenceKind.ForwardChain, OccurrenceAction.Keep):
                    chains++;
                    chained = true;
                    // A passthrough hop has no Terminal, so the terminal definition comes from the planned decoded key: the
                    // text after the dot of the one depth-one chain (the planner admitted no deeper path).
                    ReferenceHop forward = occurrence.Hop!;
                    string key = occurrence.Occurrence.Key;
                    if (reverse
                        || forward.Mode != ChainResolutionMode.Passthrough
                        || !Pin(forward.Path.Source, forward.Path.Code)
                        || !Pin(forward.Path.Target, key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..]))
                    {
                        return false;
                    }

                    break;
                case (OccurrenceKind.ForwardChain, OccurrenceAction.Replace):
                    chains++;
                    chained = true;
                    distributed = true;
                    // The planner consults the source reference and the target's terminal definition, never the target's
                    // _id, so those are the only definitions pinned for this hop.
                    ReferenceHop witnessed = occurrence.Hop!;
                    if (reverse
                        || witnessed.Mode != ChainResolutionMode.Distributed
                        || !Pin(witnessed.Path.Source, witnessed.Path.Code)
                        || !Pin(witnessed.Path.Target, WebUtility.UrlDecode(witnessed.Terminal!.Key)))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        // An include of either direction next to any chain would need the chain's own evidence and joins; it is not combined.
        // One distributed forward chain stands alone: it is the only chain in the search. So does one passthrough reverse
        // chain, including repeats of that same _has parameter: its owners' local joins are not combined with any other chain's.
        // A sort merges only ordinary owner streams: no chain of any kind and no staged include.
        // A requested total is counted only on an ordinary unsorted search, the shape the ordinary count targets describe.
        if ((staged && chained)
            || ((distributed || nativeReverse) && (chains != 1 || reverse))
            || ((plan.Sort is not null || plan.IncludeTotal) && (staged || chained || reverse))
            || (plan.Sort is not null && plan.IncludeTotal))
        {
            return false;
        }

        // A distributed forward chain's streams are the strategy's to produce, as a reverse chain's are the resolver's.
        ShardSearchRequest[] streams = [];
        if (!reverse && !distributed)
        {
            IReadOnlyList<ParameterOccurrence> parameters = plan.BuildBackendParameters(NoReplacements);
            streams = [.. _registry.Shards.Select(s => new ShardSearchRequest(s.Id, plan.Type, parameters, pageSize, SearchMethod(post, s)))];
        }

        prepared = new PreparedSearch(post, raw, streams, pageSize, revisions, plan.Sort);
        return true;

        bool Pin(ResourceType type, string key)
        {
            string code = key.Split(':', 2)[0];
            if (_capabilities.GetResolvedDefinitionRevision(type, code) is not { } revision)
            {
                return false;
            }

            revisions[DefinitionKey(type, code)] = revision;
            return true;
        }
    }

    private static ResourceType[] ReverseSources(QueryPlan plan) =>
        [.. plan.Occurrences.Where(o => o.Kind == OccurrenceKind.ReverseChain).Select(o => o.Hop!.Path.Source).Distinct()];

    /// <summary>Whether the plan discovers reverse-chain witnesses itself, as opposed to passing a native <c>_has</c> through.</summary>
    private static bool IsDistributedReverse(QueryPlan plan) =>
        plan.Occurrences.Any(o => (o.Kind, o.Action) is (OccurrenceKind.ReverseChain, OccurrenceAction.Replace));

    private static bool IsDistributedForward(QueryPlan plan) =>
        plan.Occurrences.Any(o => (o.Kind, o.Action) is (OccurrenceKind.ForwardChain, OccurrenceAction.Replace));

    /// <summary>The target types the caller must be able to read, regardless of how the planned forward chains are resolved.</summary>
    private static ResourceType[] ForwardTargets(QueryPlan plan) =>
        [.. plan.Occurrences
            .Where(o => o.Kind == OccurrenceKind.ForwardChain)
            .Select(o => o.Hop!.Path.Target)
            .Distinct()];

    private static IResult ForwardDenied() =>
        SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller may not search a resource type on the forward-chain path.");

    private static IResult ReverseDenied() =>
        SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller may not search a resource type on the reverse-chain path.");

    private static IResult UnsupportedShape() =>
        SearchOutcome.NotSupported(StatusCodes.Status501NotImplemented, "The search is valid but this host does not yet execute it.");

    private int FetchAllowance => (int)Math.Min((long)_limits.BackendCallsPerShard * _registry.Shards.Count, int.MaxValue);

    private static ShardSearchMethod SearchMethod(bool post, ShardDescriptor shard) =>
        post && shard.Profile.SupportsPostSearch ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get;

    private Uri SelfLink(ResourceType type, string raw) =>
        new($"{_settings.PublicBase}/{type.Value}" + (raw.Length == 0 ? string.Empty : "?" + raw));

    private Uri ContinuationLink(ResourceType type, string token) =>
        new($"{_settings.PublicBase}/{type.Value}?{ContinuationKey}={token}");

    private ContinuationDependencySet Dependencies(PreparedSearch search) =>
        // Even shards without a primary stream contributed to reverse-chain discovery.
        ContinuationDependencySet.Create(_shardRevisions, search.DefinitionRevisions);

    private bool WitnessRegistryGrew(ContinuationDependencySet carried, PreparedSearch search)
    {
        int carriedShardCount = 0;
        bool revisionsCurrent = carried.AreCurrent((group, key) =>
        {
            if (group == ContinuationDependencyGroup.Shard)
            {
                carriedShardCount++;
            }

            return CurrentRevision(group, key);
        });

        // Shard revisions include their ordinal. If they still match, a prior registry with fewer shards can
        // only be a prefix. It must include every saved owner and exactly the same resolved definitions.
        if (!revisionsCurrent || carriedShardCount >= _registry.Shards.Count)
        {
            return false;
        }

        var prefix = _registry.Shards.Take(carriedShardCount)
            .ToDictionary(s => s.Id.Value, s => _shardRevisions[s.Id.Value], StringComparer.Ordinal);
        return search.Streams.All(s => prefix.ContainsKey(s.Shard.Value))
            && SameDependencies(carried, ContinuationDependencySet.Create(prefix, search.DefinitionRevisions));
    }

    /// <summary>Whether two dependency sets are the same canonical set, compared by their canonical encodings.</summary>
    /// <remarks>Lengths are compared first, so the buffers are allocated only at the size of the carried, token-bounded set.</remarks>
    private static bool SameDependencies(ContinuationDependencySet carried, ContinuationDependencySet replanned)
    {
        if (carried.EncodedLength != replanned.EncodedLength)
        {
            return false;
        }

        byte[] expected = new byte[checked((int)carried.EncodedLength)];
        byte[] actual = new byte[expected.Length];
        carried.WriteTo(expected);
        replanned.WriteTo(actual);
        return expected.AsSpan().SequenceEqual(actual);
    }

    /// <summary>The current revision of a dependency an authenticated token names, or <see langword="null"/> when this view lacks it.</summary>
    private string? CurrentRevision(ContinuationDependencyGroup group, string key)
    {
        switch (group)
        {
            case ContinuationDependencyGroup.Shard:
                return _shardRevisions.GetValueOrDefault(key);
            case ContinuationDependencyGroup.Definition when ForwardIncludeStage.IsSourceKey(key):
                return ForwardIncludeStage.SourceRevision(_capabilities.Specification, key);
            case ContinuationDependencyGroup.Definition:
                int dot = key.IndexOf('.', StringComparison.Ordinal);
                return dot > 0 && ResourceType.TryParse(key[..dot], out ResourceType? type)
                    ? _capabilities.GetResolvedDefinitionRevision(type, key[(dot + 1)..])
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// An accepted search: its origin, stored raw query, shard requests, the revision of each definition it depends on,
    /// keyed <c>{type}.{code}</c> for a common definition or <see cref="ForwardIncludeStage.SourceKey"/> for a forward
    /// include's packaged source, and its certified <c>_lastUpdated</c> direction, if sorted.
    /// </summary>
    private sealed record PreparedSearch(
        bool Post,
        string RawQuery,
        ShardSearchRequest[] Streams,
        int PageSize,
        IReadOnlyDictionary<string, string> DefinitionRevisions,
        LastUpdatedSort? Sort);

    /// <summary>Exact equality of shard requests, which do not define equality themselves.</summary>
    private sealed class SameRequest : IEqualityComparer<ShardSearchRequest>
    {
        public static readonly SameRequest Instance = new();

        public bool Equals(ShardSearchRequest? x, ShardSearchRequest? y) =>
            x is not null && y is not null
            && x.Shard == y.Shard
            && x.Type == y.Type
            && x.Method == y.Method
            && x.PageSize == y.PageSize
            && x.Parameters.SequenceEqual(y.Parameters);

        public int GetHashCode(ShardSearchRequest obj) => HashCode.Combine(obj.Shard, obj.Type, obj.Method, obj.PageSize);
    }
}
