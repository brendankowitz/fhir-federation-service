using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.References;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// Resolves the reverse includes of one emitted page with <see cref="RevIncludePageExecutor"/> (design spec §7.6), over the
/// request's own client, registry and fit check. It holds no per-request state, so one instance serves concurrent requests.
/// </summary>
[SuppressMessage("Design", "CA1515:Consider making public types internal", Justification = "The host composition binds the resolver by default.")]
public sealed class RevIncludePageResolver : IRevIncludePageResolver
{
    private readonly IFederationSearchSpecification _specification;

    /// <summary>Initializes a new instance of the <see cref="RevIncludePageResolver"/> class.</summary>
    /// <param name="specification">The search specification every resolved plan must have been planned with.</param>
    /// <exception cref="ArgumentNullException"><paramref name="specification"/> is <see langword="null"/>.</exception>
    public RevIncludePageResolver(IFederationSearchSpecification specification)
    {
        ArgumentNullException.ThrowIfNull(specification);
        _specification = specification;
    }

    /// <inheritdoc/>
    public Task<RevIncludePageResult?> ResolveAsync(
        QueryPlan plan,
        IReadOnlyList<ShardEntry> emittedMatches,
        IReadOnlySet<ResourceType> readableTypes,
        IShardClient client,
        ShardRegistry registry,
        int maxParallelFetches,
        Func<ShardSearchRequest, bool> fits,
        int includeLimit,
        int remainingFetches,
        CancellationToken cancellationToken) =>
        ResolveAsync(plan, emittedMatches, readableTypes, client, registry, maxParallelFetches, fits, includeLimit, [], false, remainingFetches, cancellationToken);

    /// <inheritdoc/>
    public async Task<RevIncludePageResult?> ResolveAsync(
        QueryPlan plan,
        IReadOnlyList<ShardEntry> emittedMatches,
        IReadOnlySet<ResourceType> readableTypes,
        IShardClient client,
        ShardRegistry registry,
        int maxParallelFetches,
        Func<ShardSearchRequest, bool> fits,
        int includeLimit,
        IReadOnlyList<ShardEntry> retained,
        bool overflowed,
        int remainingFetches,
        CancellationToken cancellationToken)
    {
        var executor = new RevIncludePageExecutor(client, registry, _specification, maxParallelFetches, fits);
        try
        {
            RevIncludePage page = await executor.ExecuteAsync(
                plan, emittedMatches, readableTypes, includeLimit, retained, overflowed, remainingFetches, cancellationToken);
            return new RevIncludePageResult(page.Includes, page.Truncated);
        }
        catch (RevIncludeCompilationException ex) when (ex.Reason == RevIncludeCompilationReason.UnsupportedEvidence)
        {
            return null;
        }
        catch (RevIncludeCompilationException ex) when (ex.Reason == RevIncludeCompilationReason.TooCostly)
        {
            throw new FetchBudgetExhaustedException(ex.Message, ex);
        }
    }
}
