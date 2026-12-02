using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ignixa.Federation.Api.Continuations;

internal sealed class StockRedisReadiness(IContinuationCache cache) : IHealthCheck
{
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
            return usable ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
        }
        catch (Exception e) when (e is ContinuationCacheUnavailableException or ContinuationCacheEntryExpiredException)
        {
            return HealthCheckResult.Unhealthy();
        }
    }
}
