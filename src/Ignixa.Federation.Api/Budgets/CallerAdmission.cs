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
/// Admits search, continuation, read and write requests under per-principal and replica-wide limits (design spec §8, §10.4;
/// security audit M-1), once the caller is authenticated and granted the route's resource type. Authorisation that needs the
/// query, such as a chain through another type, comes after admission. One instance serves the process for its lifetime,
/// so the limits survive capability view publications.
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
/// restores a budget. Each idle principal has exactly one entry in a set ordered by when its bucket becomes full, removed
/// when it is admitted again, so finding one to forget inspects at most one entry, however large the table and however
/// often principals come and go. A new principal that finds no such principal is refused with 503. The limits are in memory
/// and per replica.
/// </para>
/// </remarks>
internal sealed class CallerAdmission
{
    /// <summary>The most principals one replica tracks; a documented constant, not a setting.</summary>
    internal const int MaxTrackedPrincipals = 10_000;

    private const string RejectionsName = "federation.caller.rejections";

    /// <summary>The most idle entries one admission inspects for eviction.</summary>
    internal const int MaxEvictionInspections = 1;

    private const double TwoToThe64 = 18446744073709551616d;

    // Absorbs floating-point drift, so a caller that waits exactly the advertised Retry-After is admitted.
    private const double Tolerance = 1e-9;

    private static readonly Counter<long> Rejections = FederationTelemetry.Meter.CreateCounter<long>(
        RejectionsName, "{request}", "Search, continuation, read and write requests refused by the caller admission limits, by reason.");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Principal> _principals = new(StringComparer.Ordinal);

    // Exactly the idle principals, by the timestamp at which their buckets become full; the sequence breaks ties.
    private readonly SortedSet<IdleEntry> _idle = new(Comparer<IdleEntry>.Create(static (a, b) =>
        a.FullAt != b.FullAt ? a.FullAt.CompareTo(b.FullAt) : a.Sequence.CompareTo(b.Sequence)));
    private readonly TimeProvider _clock;
    private readonly int _perPrincipal;
    private readonly int _total;
    private readonly double _burst;
    private readonly double _tokensPerSecond;
    private readonly int _maxPrincipals;
    private int _inFlight;
    private long _inspections;
    private long _sequence;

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

    /// <summary>Gets how many idle entries eviction has inspected; tests compare it, not timings.</summary>
    internal long EvictionInspections => Interlocked.Read(ref _inspections);

    /// <summary>Gets the permits held now across all principals; tests wait on it rather than on a request's timing.</summary>
    internal int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight;
            }
        }
    }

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
    /// Admits an authenticated request granted its route type, holding its permit until the response is disposed, or
    /// returns the refusal: 429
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
            Refusal refusal = Decide(key, out permit, out long retryAfter);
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

    private static IResult RateRefusal(IHeaderDictionary headers, long retryAfterSeconds)
    {
        headers[HeaderNames.RetryAfter] = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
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

    private Refusal Decide(string key, out Permit? permit, out long retryAfterSeconds)
    {
        permit = null;
        retryAfterSeconds = 0;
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
                // Whole seconds straight from the exact wait, never via a TimeSpan, whose 100 ns ticks would truncate it.
                long seconds = Math.Max(1, (long)Math.Ceiling((1 - tokens) / _tokensPerSecond));
                retryAfterSeconds = tokens + (seconds * _tokensPerSecond) >= 1 - Tolerance ? seconds : seconds + 1;
                return Refusal.PrincipalRate;
            }

            if (principal is null)
            {
                principal = new Principal { Refilled = now };
                _principals.Add(key, principal);
            }
            else if (principal.Idle is { } idle)
            {
                _idle.Remove(idle);
                principal.Idle = null;
            }

            // The refill mark only moves forward; a timestamp behind it accrued nothing and leaves the mark alone.
            principal.Tokens = tokens - 1;
            principal.Refilled = Math.Max(principal.Refilled, now);
            principal.InFlight++;
            _inFlight++;
            permit = new Permit(this, key, principal);
            return Refusal.None;
        }
    }

    // Needs _gate. Inspects only the idle principal whose bucket becomes full first: if it is not full yet, none is.
    // Never modifies the bucket it inspects.
    private bool ForgetOne(long now)
    {
        if (_idle.Count == 0)
        {
            return false;
        }

        Interlocked.Increment(ref _inspections);
        IdleEntry first = _idle.Min!;
        Principal principal = _principals[first.Key];
        if (first.FullAt > now || TokensAt(principal, now) < _burst - Tolerance)
        {
            return false;
        }

        _idle.Remove(first);
        _principals.Remove(first.Key);
        return true;
    }

    // Needs _gate. The bucket's tokens at now, without changing it.
    private double TokensAt(Principal principal, long now)
    {
        // In the clock's own units, as FullAt computes when a bucket becomes full, so the two always agree. The difference
        // of two longs with now ahead always fits an unsigned long, even from a negative mark to a positive one.
        double elapsed = now > principal.Refilled
            ? unchecked((ulong)now - (ulong)principal.Refilled) / (double)_clock.TimestampFrequency
            : 0;
        return Math.Min(_burst, principal.Tokens + (elapsed * _tokensPerSecond));
    }

    private void Release(string key, Principal principal)
    {
        lock (_gate)
        {
            principal.InFlight--;
            _inFlight--;
            if (principal.InFlight == 0)
            {
                long fullAt = FullAt(principal.Refilled, Math.Max(0, _burst - principal.Tokens), _tokensPerSecond, _clock.TimestampFrequency);
                principal.Idle = new IdleEntry(fullAt, ++_sequence, key);
                _idle.Add(principal.Idle);
            }
        }
    }

    /// <summary>
    /// The timestamp at which a bucket refilled at <paramref name="refilled"/> and <paramref name="missing"/> tokens short
    /// becomes full, saturating at <see cref="long.MaxValue"/>: a time that does not fit sorts last, never early. Only the
    /// final timestamp saturates; a wait too long for a long still yields its exact deadline when that deadline fits.
    /// </summary>
    internal static long FullAt(long refilled, double missing, double tokensPerSecond, long frequency)
    {
        double seconds = missing / tokensPerSecond;
        if (double.IsNaN(seconds) || seconds <= 0)
        {
            return double.IsNaN(seconds) ? long.MaxValue : refilled;
        }

        // Whole seconds times the frequency are exact in Int128, so the frequency is never rounded to a double for them;
        // only the sub-second part is, and it is rounded up. From any refilled (at least -2^63), 2^64 or more whole
        // seconds end past long.MaxValue at any frequency of at least one.
        double whole = Math.Floor(seconds);
        if (whole >= TwoToThe64)
        {
            return long.MaxValue;
        }

        Int128 wait = (Int128)whole * frequency + (Int128)Math.Ceiling((seconds - whole) * frequency);
        Int128 fullAt = refilled + wait;
        return fullAt > long.MaxValue ? long.MaxValue : (long)fullAt;
    }

    private sealed record IdleEntry(long FullAt, long Sequence, string Key);

    private sealed class Principal
    {
        public int InFlight { get; set; }

        public double Tokens { get; set; }

        // A monotonic timestamp from the clock.
        public long Refilled { get; set; }

        // Its entry in the idle set while nothing is in flight; null while it is active.
        public IdleEntry? Idle { get; set; }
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

    /// <summary>Gets the shared admission once created, or <see langword="null"/> before the first search is built.</summary>
    internal CallerAdmission? Current => Volatile.Read(ref _instance);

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