using System.Diagnostics.Metrics;
using System.Globalization;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Ignixa.Federation.Api.Budgets;

/// <summary>
/// Admits authorised search, continuation and read requests under per-principal and replica-wide limits (design spec §8,
/// §10.4; security audit M-1). One instance serves the process for its lifetime, so the limits survive capability view
/// publications.
/// </summary>
/// <remarks>
/// <para>
/// A principal is <see cref="CallerIdentity.ReadPrincipalKey"/>: the issuer and the <c>oid</c>, or the <c>sub</c> without
/// one. Each holds an in-flight count and a token bucket that refills continuously at exactly the configured rate (a
/// fraction of a token accrues as time passes; nothing is rounded up), up to the burst. Time is the clock's monotonic
/// timestamp, read inside the lock, so a wall-clock step grants or withholds nothing and racing requests cannot apply their
/// times out of order; a bucket's refill mark never moves backward.
/// </para>
/// <para>
/// One decision, under one lock, makes the checks in order: for a principal not yet tracked, room in the table of at most
/// <see cref="MaxTrackedPrincipals"/>; the principal's concurrency; the replica's concurrency; then one token. Nothing is
/// allocated or held until all pass, so a refusal queues nothing, holds nothing and spends no token. An admitted request
/// holds one <see cref="Permit"/>, released exactly once when the response is disposed; until it is handed to the response
/// it is released in a <see langword="finally"/>, so no failure can strand it.
/// </para>
/// <para>
/// A tracked principal is forgotten only when the table is full and it has nothing in flight and a full bucket, which is
/// exactly the state of a principal never seen; an active or depleted principal is never evicted, so forgetting never
/// restores a budget. Idle principals wait in a queue ordered by when their buckets become full, so finding one inspects
/// at most <see cref="MaxEvictionInspections"/> entries, however large the table. A new principal that finds no such
/// principal is refused with 503. The limits are in memory and per replica.
/// </para>
/// </remarks>
internal sealed class CallerAdmission
{
    /// <summary>The most principals one replica tracks; a documented constant, not a setting.</summary>
    internal const int MaxTrackedPrincipals = 10_000;

    private const string RejectionsName = "federation.caller.rejections";

    /// <summary>The most queued candidates one admission inspects for eviction.</summary>
    internal const int MaxEvictionInspections = 8;

    // Absorbs floating-point drift, so a caller that waits exactly the advertised Retry-After is admitted.
    private const double Tolerance = 1e-9;

    private static readonly Counter<long> Rejections = FederationTelemetry.Meter.CreateCounter<long>(
        RejectionsName, "{request}", "Search, continuation and read requests refused by the caller admission limits, by reason.");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Principal> _principals = new(StringComparer.Ordinal);

    // Idle principals by the timestamp at which their buckets become full. An entry is current only while its principal
    // is still tracked, idle and at the same version; anything else is skipped as stale.
    private readonly PriorityQueue<Candidate, long> _idle = new();
    private readonly TimeProvider _clock;
    private readonly int _perPrincipal;
    private readonly int _total;
    private readonly double _burst;
    private readonly double _tokensPerSecond;
    private readonly int _maxPrincipals;
    private int _inFlight;
    private long _inspections;

    /// <summary>Initializes a new instance of the <see cref="CallerAdmission"/> class.</summary>
    /// <param name="limits">The validated <c>Federation:Limits:Callers</c> options.</param>
    /// <param name="clock">The clock the buckets refill by.</param>
    /// <param name="maxPrincipals">The most principals tracked; tests lower it.</param>
    public CallerAdmission(CallerLimitOptions limits, TimeProvider clock, int maxPrincipals = MaxTrackedPrincipals)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPrincipals);
        _clock = clock;
        _perPrincipal = limits.MaxConcurrentRequests;
        _total = limits.MaxConcurrentRequestsTotal;
        _burst = limits.Burst;
        _tokensPerSecond = limits.RequestsPerMinute / 60d;
        _maxPrincipals = maxPrincipals;
    }

    private enum Refusal
    {
        None,
        PrincipalCapacity,
        PrincipalConcurrency,
        ProcessConcurrency,
        PrincipalRate,
    }

    /// <summary>Gets how many eviction candidates have been inspected; tests compare it, not timings.</summary>
    internal long EvictionInspections => Interlocked.Read(ref _inspections);

    /// <summary>Gets the number of principals tracked now.</summary>
    internal int TrackedPrincipals
    {
        get
        {
            lock (_gate)
            {
                return _principals.Count;
            }
        }
    }

    /// <summary>
    /// Admits an authorised request, holding its permit until the response is disposed, or returns the refusal: 429
    /// <c>throttled</c> when the principal is over a limit (with <c>Retry-After</c> for the rate limit), or 503
    /// <c>transient</c> when the replica is full or tracks as many principals as it can.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="principalKey">The caller's <see cref="CallerIdentity.ReadPrincipalKey"/>.</param>
    /// <returns><see langword="null"/> when admitted; otherwise the refusal.</returns>
    public IResult? Admit(HttpContext http, string principalKey)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(principalKey);
        return Admit(principalKey, http.Response.Headers, http.Response.RegisterForDispose);
    }

    /// <summary>Admits the principal <paramref name="key"/>, handing an admitted permit to <paramref name="handOver"/>.</summary>
    internal IResult? Admit(string key, IHeaderDictionary headers, Action<IDisposable> handOver)
    {
        Permit? permit = null;
        try
        {
            Refusal refusal = Decide(key, out permit, out TimeSpan retryAfter);
            if (permit is null)
            {
                Rejections.Add(1, new KeyValuePair<string, object?>("reason", Reason(refusal)));
                return refusal switch
                {
                    Refusal.PrincipalCapacity or Refusal.ProcessConcurrency => SearchOutcome.Unavailable("The gateway is at capacity; retry later."),
                    Refusal.PrincipalConcurrency => Throttled("The caller has too many requests in progress."),
                    _ => RateRefusal(headers, retryAfter),
                };
            }

            handOver(permit);
            permit = null;
            return null;
        }
        finally
        {
            // Until the response owns it, the permit is this method's to release, whatever failed.
            permit?.Dispose();
        }
    }

    private static IResult RateRefusal(IHeaderDictionary headers, TimeSpan retryAfter)
    {
        long seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
        headers[HeaderNames.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture);
        return Throttled("The caller has exceeded its request rate.");
    }

    private static IResult Throttled(string diagnostics) =>
        SearchOutcome.Error(StatusCodes.Status429TooManyRequests, "throttled", diagnostics);

    private static string Reason(Refusal refusal) => refusal switch
    {
        Refusal.PrincipalCapacity => "principal_capacity",
        Refusal.PrincipalConcurrency => "principal_concurrency",
        Refusal.ProcessConcurrency => "process_concurrency",
        _ => "principal_rate",
    };

    private Refusal Decide(string key, out Permit? permit, out TimeSpan retryAfter)
    {
        permit = null;
        retryAfter = TimeSpan.Zero;
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            if (!_principals.TryGetValue(key, out Principal? principal) && _principals.Count >= _maxPrincipals && !ForgetOne(now))
            {
                return Refusal.PrincipalCapacity;
            }

            if (principal?.InFlight >= _perPrincipal)
            {
                return Refusal.PrincipalConcurrency;
            }

            if (_inFlight >= _total)
            {
                return Refusal.ProcessConcurrency;
            }

            double tokens = principal is null ? _burst : TokensAt(principal, now);
            if (tokens < 1 - Tolerance)
            {
                retryAfter = TimeSpan.FromSeconds(((1 - tokens) / _tokensPerSecond) + Tolerance);
                return Refusal.PrincipalRate;
            }

            if (principal is null)
            {
                principal = new Principal { Refilled = now };
                _principals.Add(key, principal);
            }

            // The refill mark only moves forward; a timestamp behind it accrued nothing and leaves the mark alone.
            principal.Tokens = tokens - 1;
            principal.Refilled = Math.Max(principal.Refilled, now);
            principal.InFlight++;
            principal.Version++;
            _inFlight++;
            permit = new Permit(this, key, principal);
            return Refusal.None;
        }
    }

    // Needs _gate. Inspects at most MaxEvictionInspections queued candidates and forgets the first that is idle with a full
    // bucket; stale entries are dropped. Never modifies the bucket of a principal it only inspects.
    private bool ForgetOne(long now)
    {
        for (int inspected = 0; inspected < MaxEvictionInspections && _idle.TryPeek(out Candidate candidate, out long fullAt); inspected++)
        {
            Interlocked.Increment(ref _inspections);
            bool current = _principals.TryGetValue(candidate.Key, out Principal? principal)
                && ReferenceEquals(principal, candidate.Principal) && principal.Version == candidate.Version && principal.InFlight == 0;
            if (current && fullAt > now)
            {
                // The earliest candidate is not full yet, so none is.
                return false;
            }

            _idle.Dequeue();
            if (current)
            {
                if (TokensAt(principal!, now) >= _burst - Tolerance)
                {
                    _principals.Remove(candidate.Key);
                    return true;
                }

                // Never drop a current candidate: one not quite full yet is queued again, so it stays evictable.
                Enqueue(candidate.Key, principal!);
            }
        }

        return false;
    }

    // Needs _gate. The bucket's tokens at now, without changing it.
    private double TokensAt(Principal principal, long now)
    {
        // In the clock's own units, as Enqueue computes when a bucket becomes full, so the two always agree.
        double elapsed = now > principal.Refilled ? (now - principal.Refilled) / (double)_clock.TimestampFrequency : 0;
        return Math.Min(_burst, principal.Tokens + (elapsed * _tokensPerSecond));
    }

    private void Release(string key, Principal principal)
    {
        lock (_gate)
        {
            principal.InFlight--;
            _inFlight--;
            if (principal.InFlight == 0 && ReferenceEquals(_principals.GetValueOrDefault(key), principal))
            {
                // Stale entries are dropped as they surface; rebuilding when they outnumber the table keeps the queue bounded.
                if (_idle.Count >= 2 * Math.Max(_maxPrincipals, 16))
                {
                    RebuildIdle();
                }

                Enqueue(key, principal);
            }
        }
    }

    // Needs _gate.
    private void Enqueue(string key, Principal principal)
    {
        double missing = Math.Max(0, _burst - principal.Tokens);
        long fullAt = principal.Refilled + (long)Math.Ceiling(missing / _tokensPerSecond * _clock.TimestampFrequency);
        _idle.Enqueue(new Candidate(key, principal, principal.Version), fullAt);
    }

    // Needs _gate.
    private void RebuildIdle()
    {
        _idle.Clear();
        foreach ((string key, Principal principal) in _principals)
        {
            if (principal.InFlight == 0)
            {
                Enqueue(key, principal);
            }
        }
    }

    private readonly record struct Candidate(string Key, Principal Principal, long Version);

    private sealed class Principal
    {
        public int InFlight { get; set; }

        public double Tokens { get; set; }

        // A monotonic timestamp from the clock.
        public long Refilled { get; set; }

        // Advances on every admission, so a queued eviction candidate from an earlier idle period is recognised as stale.
        public long Version { get; set; }
    }

    /// <summary>One admitted request's hold on its principal's and the replica's concurrency; released exactly once.</summary>
    private sealed class Permit(CallerAdmission owner, string key, Principal principal) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(key, principal);
            }
        }
    }
}

/// <summary>
/// The process's one <see cref="CallerAdmission"/>. Every search built from a view publication binds the same startup options,
/// so the first build creates the instance and later builds share it, keeping budgets across publications.
/// </summary>
internal sealed class CallerAdmissions
{
    private CallerAdmission? _instance;

    /// <summary>Gets the shared admission, creating it from <paramref name="limits"/> on first use.</summary>
    /// <param name="limits">The validated startup options.</param>
    /// <param name="clock">The host clock.</param>
    /// <returns>The shared admission.</returns>
    public CallerAdmission Get(CallerLimitOptions limits, TimeProvider clock)
    {
        if (Volatile.Read(ref _instance) is { } existing)
        {
            return existing;
        }

        CallerAdmission? raced = Interlocked.CompareExchange(ref _instance, new CallerAdmission(limits, clock), null);
        return raced ?? _instance!;
    }
}