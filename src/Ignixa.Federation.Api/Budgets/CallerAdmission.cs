using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Ignixa.Federation.Api.Budgets;

/// <summary>
/// Admits authorised search and read requests under per-principal and process-wide limits (design spec §8, §10; security
/// audit M-1). One instance serves the process for its lifetime, so the limits survive capability view publications.
/// </summary>
/// <remarks>
/// <para>
/// A principal is the pinned issuer and the token's single <c>oid</c>, or its single <c>sub</c> when it carries no
/// <c>oid</c>; roles and client identifiers are not part of the key, so a caller cannot widen its budget by changing them.
/// A token that identifies neither is refused with 403, as search refuses it, rather than sharing one partition.
/// </para>
/// <para>
/// Order: the principal's concurrency, then the process concurrency, then a rate token. A refusal never queues, releases
/// whatever it already held and spends no rate token; an admitted request holds its permits until the response completes,
/// fails or is aborted. A depleted bucket is kept while it refills, so evicting idle callers never restores a budget.
/// The limits are in memory and per replica.
/// </para>
/// </remarks>
internal sealed class CallerAdmission : IDisposable
{
    private const string RejectionsName = "federation.caller.rejections";

    private static readonly Counter<long> Rejections = FederationTelemetry.Meter.CreateCounter<long>(
        RejectionsName, "{request}", "Search and read requests refused by the caller admission limits, by reason.");

    private readonly PartitionedRateLimiter<string> _concurrency;
    private readonly PartitionedRateLimiter<string> _rate;
    private readonly ConcurrencyLimiter _total;

    /// <summary>Initializes a new instance of the <see cref="CallerAdmission"/> class.</summary>
    /// <param name="limits">The validated <c>Federation:Limits:Callers</c> options.</param>
    public CallerAdmission(CallerLimitOptions limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        int perCaller = limits.MaxConcurrentRequests;
        _concurrency = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetConcurrencyLimiter(
            key, _ => new ConcurrencyLimiterOptions { PermitLimit = perCaller, QueueLimit = 0 }));

        (TimeSpan period, int tokens) = Replenishment(limits.RequestsPerMinute);
        int burst = limits.Burst;
        _rate = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetTokenBucketLimiter(
            key,
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = burst,
                TokensPerPeriod = tokens,
                ReplenishmentPeriod = period,
                QueueLimit = 0,

                // The partitioned limiter replenishes its buckets from one timer.
                AutoReplenishment = false,
            }));

        _total = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = limits.MaxConcurrentRequestsTotal, QueueLimit = 0 });
    }

    /// <summary>
    /// Admits an authorised request, holding its permits until the response is disposed, or returns the refusal: 429
    /// <c>throttled</c> when the principal is over a limit (with <c>Retry-After</c> for the rate limit), or 503
    /// <c>transient</c> when the replica is full.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="issuer">The pinned issuer the caller's token was validated against.</param>
    /// <param name="identity">The authenticated caller.</param>
    /// <returns><see langword="null"/> when admitted; otherwise the refusal.</returns>
    public IResult? Admit(HttpContext http, string issuer, ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(identity);

        // Search already refuses such a caller; a read must not pool it with every other caller that has no subject.
        if (PartitionKey(issuer, identity) is not { } key)
        {
            return SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller token must identify one subject.");
        }

        RateLimitLease concurrency = _concurrency.AttemptAcquire(key);
        if (!concurrency.IsAcquired)
        {
            concurrency.Dispose();
            return Refuse("principal_concurrency", "The caller has too many requests in progress.");
        }

        RateLimitLease total = _total.AttemptAcquire();
        if (!total.IsAcquired)
        {
            total.Dispose();
            concurrency.Dispose();
            Rejections.Add(1, new KeyValuePair<string, object?>("reason", "process_concurrency"));
            return SearchOutcome.Unavailable("The gateway is at capacity; retry later.");
        }

        RateLimitLease rate = _rate.AttemptAcquire(key);
        if (!rate.IsAcquired)
        {
            if (rate.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
            {
                long seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
                http.Response.Headers[HeaderNames.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture);
            }

            rate.Dispose();
            total.Dispose();
            concurrency.Dispose();
            return Refuse("principal_rate", "The caller has exceeded its request rate.");
        }

        rate.Dispose();
        http.Response.RegisterForDispose(total);
        http.Response.RegisterForDispose(concurrency);
        return null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _concurrency.Dispose();
        _rate.Dispose();
        _total.Dispose();
    }

    /// <summary>
    /// Derives the partition key: a digest of the issuer and the caller's single <c>oid</c> or, without one, its single
    /// <c>sub</c>; <see langword="null"/> when the token identifies neither.
    /// </summary>
    internal static string? PartitionKey(string issuer, ClaimsIdentity identity)
    {
        string? subject = Single(identity, "oid") is { } oid ? "oid:" + oid
            : Single(identity, "sub") is { } sub ? "sub:" + sub
            : null;
        if (subject is null)
        {
            return null;
        }

        // Length-prefixed so that no issuer and subject pair can collide with another.
        string material = string.Create(CultureInfo.InvariantCulture, $"{issuer.Length}:{issuer}|{subject}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static string? Single(ClaimsIdentity identity, string type)
    {
        string? value = null;
        foreach (Claim claim in identity.FindAll(type))
        {
            if (value is not null)
            {
                return null;
            }

            value = claim.Value;
        }

        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static (TimeSpan Period, int Tokens) Replenishment(int requestsPerMinute)
    {
        // One token per interval when the interval is at least the partitioned limiter's 100 ms tick; otherwise several
        // tokens per tick, so the sustained rate is never below the configured one.
        var minute = TimeSpan.FromMinutes(1);
        var tick = TimeSpan.FromMilliseconds(100);
        TimeSpan interval = minute / requestsPerMinute;
        if (interval >= tick)
        {
            return (interval, 1);
        }

        int tokens = (int)Math.Ceiling(requestsPerMinute * tick.TotalMilliseconds / minute.TotalMilliseconds);
        Debug.Assert(tokens >= 1, "A positive rate yields at least one token per tick.");
        return (tick, tokens);
    }

    private static IResult Refuse(string reason, string diagnostics)
    {
        Rejections.Add(1, new KeyValuePair<string, object?>("reason", reason));
        return SearchOutcome.Error(StatusCodes.Status429TooManyRequests, "throttled", diagnostics);
    }
}

/// <summary>
/// The process's one <see cref="CallerAdmission"/>. Every search built from a view publication binds the same startup options,
/// so the first build creates the instance and later builds share it, keeping budgets across publications.
/// </summary>
internal sealed class CallerAdmissions : IDisposable
{
    private CallerAdmission? _instance;

    /// <summary>Gets the shared admission, creating it from <paramref name="limits"/> on first use.</summary>
    /// <param name="limits">The validated startup options.</param>
    /// <returns>The shared admission.</returns>
    public CallerAdmission Get(CallerLimitOptions limits)
    {
        if (Volatile.Read(ref _instance) is { } existing)
        {
            return existing;
        }

        var created = new CallerAdmission(limits);
        CallerAdmission? raced = Interlocked.CompareExchange(ref _instance, created, null);
        if (raced is null)
        {
            return created;
        }

        created.Dispose();
        return raced;
    }

    /// <inheritdoc/>
    public void Dispose() => _instance?.Dispose();
}