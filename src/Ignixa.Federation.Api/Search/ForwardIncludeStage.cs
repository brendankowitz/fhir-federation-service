using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The forward-include work of one request, computed from the current plan and the caller's current grants, over
/// <see cref="ForwardIncludeResolver"/>, which does all classification, extraction, fetching, deduplication and overflow.
/// Never carried in a continuation: each page decides it again, so a downgrade takes effect on the next page.
/// </summary>
/// <param name="Includes">The plan's forward includes in query order, including those whose target type the caller may not read.</param>
/// <param name="Authorized">The include target types the caller may read, which is all the resolver may fetch.</param>
internal sealed record ForwardIncludeStage(IReadOnlyList<PlannedOccurrence> Includes, IReadOnlySet<ResourceType> Authorized)
{
    // Disjoint from the "{type}.{code}" keys of common definitions: a resource type never contains ':'.
    private const string SourceKeyPrefix = "include:";

    /// <summary>
    /// The continuation dependency key that pins the packaged source definition an include on <paramref name="path"/> was
    /// admitted on. It differs from the key of the common definition with the same code, which a reverse include pins.
    /// </summary>
    public static string SourceKey(ReferencePath path) => $"{SourceKeyPrefix}{path.Source.Value}.{path.Code}";

    /// <summary>Whether <paramref name="key"/> is in the namespace of <see cref="SourceKey"/>.</summary>
    public static bool IsSourceKey(string key) => key.StartsWith(SourceKeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The current revision of the packaged definition a <see cref="SourceKey"/> names, or <see langword="null"/> when the
    /// key is malformed or <paramref name="specification"/> no longer defines it.
    /// </summary>
    /// <remarks>
    /// The planner admits a forward include on the packaged definition, not on an advertised parameter, and an untyped
    /// include takes its target from that definition's target list. The revision therefore covers the list as well as the
    /// identity and expression, so a list change, which can rebind an untyped include, is drift. The planner reads the list
    /// only by membership or as its single element, so the targets are hashed in ordinal order: two packages that list the
    /// same targets in another order plan the same include and keep its continuations redeemable.
    /// </remarks>
    public static string? SourceRevision(IFederationSearchSpecification specification, string key)
    {
        if (!IsSourceKey(key))
        {
            return null;
        }

        int dot = key.IndexOf('.', StringComparison.Ordinal);
        if (dot <= SourceKeyPrefix.Length
            || !ResourceType.TryParse(key[SourceKeyPrefix.Length..dot], out ResourceType? source)
            || specification.FindDefinition(source, key[(dot + 1)..]) is not { } definition)
        {
            return null;
        }

        // No identity field or target name contains NUL, and the target count precedes the targets, so only the expression,
        // which is last and hashed verbatim, may hold any text. Sorting keeps a repeated target, so the count stays exact.
        string value = string.Join('\0', [
            "Ignixa.Federation.Search.IncludeSource.v1", source.Value, definition.Code, definition.Type.ToString(),
            definition.Url.OriginalString, definition.TargetResourceTypes.Count.ToString(CultureInfo.InvariantCulture),
            .. definition.TargetResourceTypes.Order(StringComparer.Ordinal), definition.Expression]);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>Builds the stage for a plan.</summary>
    /// <param name="plan">The current plan.</param>
    /// <param name="access">The caller's current grants.</param>
    /// <returns>The stage, or <see langword="null"/> when the plan requests no forward include.</returns>
    public static ForwardIncludeStage? Create(QueryPlan plan, CallerAccess access)
    {
        PlannedOccurrence[] includes = [.. plan.Occurrences.Where(o => o.Kind == OccurrenceKind.Include)];
        if (includes.Length == 0)
        {
            return null;
        }

        HashSet<ResourceType> authorized = [.. includes.Select(o => o.Hop!.Path.Target).Where(access.CanRead)];
        return new ForwardIncludeStage(includes, authorized);
    }

    /// <summary>
    /// Resolves the includes of the emitted matches. A denied target type is never fetched, and the page reports it only as
    /// <see cref="IncludeOutcomes.Suppressed"/>, whatever the data holds.
    /// </summary>
    /// <param name="matches">The authorized primary matches emitted on this page.</param>
    /// <param name="client">The request-bound client; it charges physical calls and bytes.</param>
    /// <param name="registry">The registry the plan was made against.</param>
    /// <param name="specification">The search specification the plan was made with; it must be that same instance.</param>
    /// <param name="fits">The transport's side-effect-free fit check, applied to each request before it is sent.</param>
    /// <param name="remainingFetches">The most shard calls still available; not negative.</param>
    /// <param name="maxIncludesPerPage">The configured most included resources one page holds; at least 1.</param>
    /// <param name="cancellationToken">The live request token, including its deadline.</param>
    /// <returns>The included resources with their physical identity and raw bytes, and the outcomes to report.</returns>
    /// <exception cref="FetchBudgetExhaustedException">The includes need more calls than remain, or a request cannot fit.</exception>
    /// <exception cref="ShardFailureException">
    /// A needed shard failed or broke the transport contract, or a match is not a valid resource of its type or holds a
    /// <c>Reference.reference</c> that is not a single string.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="specification"/> is not the instance the plan was made with, or <paramref name="matches"/> holds
    /// <see langword="null"/>. These are caller errors, thrown before any shard call.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="remainingFetches"/> is negative or <paramref name="maxIncludesPerPage"/> is less than 1.
    /// </exception>
    /// <exception cref="OperationCanceledException">The live request was canceled.</exception>
    public async Task<ForwardIncludePage> ResolveAsync(
        IReadOnlyList<ShardEntry> matches,
        IShardClient client,
        ShardRegistry registry,
        IFederationSearchSpecification specification,
        Func<ShardSearchRequest, bool> fits,
        int remainingFetches,
        int maxIncludesPerPage,
        CancellationToken cancellationToken)
    {
        var resolver = new ForwardIncludeResolver(client, registry, maxIncludesPerPage, specification, fits);
        try
        {
            IncludeResult result = await resolver.ResolveAsync(matches, Includes, Authorized, remainingFetches, cancellationToken);
            return new ForwardIncludePage(
                result.Includes,
                Reports(result, IncludeOutcomeKind.UnauthorizedType),
                Reports(result, IncludeOutcomeKind.VersionedReference),
                Reports(result, IncludeOutcomeKind.Truncated));
        }
        catch (ForwardIncludeRequestTooLargeException ex)
        {
            throw new FetchBudgetExhaustedException(ex.Message, ex);
        }
    }

    private static bool Reports(IncludeResult result, IncludeOutcomeKind kind) => result.Outcomes.Any(o => o.Kind == kind);
}
