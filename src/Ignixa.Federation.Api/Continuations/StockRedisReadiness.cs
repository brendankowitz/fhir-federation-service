using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The <c>continuation-redis</c> readiness check. A store that can't be used is Degraded, never Unhealthy: the replica
/// stays in service for reads and for searches whose links fit inline, while creating or following a cached link is
/// 503 <c>transient</c>, and <c>FederationContinuationStoreDown</c> pages on the Degraded reading (#132).
/// </summary>
internal sealed class StockRedisReadiness(IContinuationCache cache) : IHealthCheck
{
    /// <summary>The description of a store that can't be used.</summary>
    public const string Unusable = "The continuation store can't be used; cached links are unavailable, inline links still work.";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // PING (or a cached connection flag) cannot prove the adapter can use its scripts and keyspace.
        // Each probe owns a synthetic key; even after cancellation or an outage its TTL bounds cleanup.
        string key = ContinuationTokenService.CacheKeyPrefix + "probe:" + Guid.NewGuid().ToString("N");
        try
        {
            await cache.SetAsync(key, [1], new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(1) }, cancellationToken);
            bool usable = await cache.GetAsync(key, cancellationToken) is [1]
                && await cache.TryShortenExpiryAsync(key, TimeSpan.FromSeconds(10), cancellationToken);
            await cache.RemoveAsync(key, cancellationToken);
            return usable ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(Unusable);
        }
        catch (Exception e) when (e is ContinuationCacheUnavailableException or ContinuationCacheEntryExpiredException)
        {
            return HealthCheckResult.Degraded(Unusable);
        }
    }
}
