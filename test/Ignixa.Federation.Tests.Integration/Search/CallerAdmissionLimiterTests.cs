using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Primitives;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// <see cref="CallerAdmission"/> against a settable clock: exact refill, a sufficient Retry-After, permits that are never
/// stranded, and the bound on tracked principals.
/// </summary>
public sealed class CallerAdmissionLimiterTests
{
    private readonly LimiterClock _clock = new();
    private readonly List<IDisposable> _held = [];

    [Fact]
    public void AtSixHundredAndOnePerMinute_SixtySecondsAdmitExactlySixHundredAndOneAfterTheBurst()
    {
        CallerAdmission admission = Create(requestsPerMinute: 601, burst: 1);
        int admitted = 0;
        TimeSpan end = TimeSpan.FromSeconds(60);
        while (_clock.Elapsed <= end)
        {
            if (Admit(admission, "steady") is null)
            {
                admitted++;
                ReleaseAll();
            }

            _clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        // One from the full bucket, then 601 a minute: rounding a tick's 1.0017 tokens up to 2 would admit about 1,200.
        admitted.ShouldBeInRange(601, 602);
    }

    [Theory]
    [InlineData(601)]
    [InlineData(1)]
    public void ARateRefusal_AsksForLongEnough_ForTheSameRetryToSucceed(int perMinute)
    {
        CallerAdmission admission = Create(requestsPerMinute: perMinute, burst: 1);
        Admit(admission, "patient").ShouldBeNull();
        ReleaseAll();

        var headers = new HeaderDictionary();
        IResult refused = admission.Admit("patient", headers, _held.Add).ShouldNotBeNull();
        Status(refused).ShouldBe(StatusCodes.Status429TooManyRequests);
        int seconds = int.Parse(headers["Retry-After"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
        seconds.ShouldBe(perMinute == 1 ? 60 : 1);

        _clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        if (perMinute == 1)
        {
            // At one a minute, a millisecond early is still too early: nothing is rounded up.
            Status(Admit(admission, "patient").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);
        }

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Admit(admission, "patient").ShouldBeNull();
    }

    [Fact]
    public void APermitIsReleasedOnCompletion_ExactlyOnce()
    {
        CallerAdmission admission = Create(concurrency: 1);
        Admit(admission, "once").ShouldBeNull();
        IDisposable permit = _held.Single();

        permit.Dispose();
        permit.Dispose();

        Admit(admission, "once").ShouldBeNull();
        Status(Admit(admission, "once").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public void AFailedHandOver_ReleasesThePermit()
    {
        CallerAdmission admission = Create(concurrency: 1, total: 1);

        Should.Throw<InvalidOperationException>(() =>
            admission.Admit("stranded", new HeaderDictionary(), _ => throw new InvalidOperationException("hand-over failed")));

        Admit(admission, "stranded").ShouldBeNull();
        Status(Admit(admission, "other").ShouldNotBeNull()).ShouldBe(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public void AFailedRetryAfterWrite_HoldsNothingAndSpendsNothing()
    {
        CallerAdmission admission = Create(concurrency: 1, requestsPerMinute: 60, burst: 1);
        Admit(admission, "headers").ShouldBeNull();
        ReleaseAll();

        Should.Throw<InvalidOperationException>(() => admission.Admit("headers", new ThrowingHeaders(), _held.Add));

        _clock.Advance(TimeSpan.FromSeconds(1));
        Admit(admission, "headers").ShouldBeNull();
    }

    [Fact]
    public void AtCapacity_ANewPrincipalIsRefusedWith503_KnownPrincipalsContinue_AndNoActiveOrDepletedPrincipalIsForgotten()
    {
        CallerAdmission admission = Create(requestsPerMinute: 60, burst: 2, maxPrincipals: 2);
        Admit(admission, "a").ShouldBeNull();
        Admit(admission, "b").ShouldBeNull();

        Status(Admit(admission, "c").ShouldNotBeNull()).ShouldBe(StatusCodes.Status503ServiceUnavailable);
        Admit(admission, "a").ShouldBeNull();

        // Nothing in flight, but both buckets are below full: forgetting either would restore its budget.
        ReleaseAll();
        Status(Admit(admission, "c").ShouldNotBeNull()).ShouldBe(StatusCodes.Status503ServiceUnavailable);
        admission.TrackedPrincipals.ShouldBe(2);

        // Once b's bucket is full again it is indistinguishable from a principal never seen, and may be forgotten.
        _clock.Advance(TimeSpan.FromSeconds(2));
        Admit(admission, "c").ShouldBeNull();
        admission.TrackedPrincipals.ShouldBe(2);
    }

    [Fact]
    public void ATimestampBehindTheRefillMark_AccruesNothing_AndReturningToTheMarkGrantsNoSecondRefill()
    {
        CallerAdmission admission = Create(requestsPerMinute: 60, burst: 2);
        Admit(admission, "mark").ShouldBeNull();
        Admit(admission, "mark").ShouldBeNull();
        _clock.Advance(TimeSpan.FromSeconds(1));
        Admit(admission, "mark").ShouldBeNull();
        ReleaseAll();

        _clock.Advance(TimeSpan.FromSeconds(-1));
        Status(Admit(admission, "mark").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Status(Admit(admission, "mark").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Admit(admission, "mark").ShouldBeNull();
    }

    [Fact]
    public void AWallClockStep_GrantsAndWithholdsNothing()
    {
        CallerAdmission admission = Create(requestsPerMinute: 60, burst: 1);
        Admit(admission, "wall").ShouldBeNull();
        ReleaseAll();

        _clock.Wall += TimeSpan.FromHours(1);
        Status(Admit(admission, "wall").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);

        _clock.Wall -= TimeSpan.FromHours(2);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Admit(admission, "wall").ShouldBeNull();
    }

    [Theory]
    [InlineData(16)]
    [InlineData(4000)]
    public void AtCapacity_ARefusalInspectsABoundedNumberOfCandidates_HoweverLargeTheTable(int tableSize)
    {
        CallerAdmission admission = Create(total: 100_000, requestsPerMinute: 60, burst: 2, maxPrincipals: tableSize);
        for (int i = 0; i < tableSize; i++)
        {
            Admit(admission, $"p{i}").ShouldBeNull();
        }

        // Every principal goes idle with a depleted bucket, then is admitted again: the queue holds one stale candidate
        // per principal, and every principal is active.
        ReleaseAll();
        for (int i = 0; i < tableSize; i++)
        {
            Admit(admission, $"p{i}").ShouldBeNull();
        }

        for (int refusal = 0; refusal < 20; refusal++)
        {
            long before = admission.EvictionInspections;
            Status(Admit(admission, $"new{refusal}").ShouldNotBeNull()).ShouldBe(StatusCodes.Status503ServiceUnavailable);
            (admission.EvictionInspections - before).ShouldBeLessThanOrEqualTo(CallerAdmission.MaxEvictionInspections);
        }

        // Idle but depleted principals are still never forgotten, and the earliest one bounds the search.
        ReleaseAll();
        long idleBefore = admission.EvictionInspections;
        Status(Admit(admission, "late").ShouldNotBeNull()).ShouldBe(StatusCodes.Status503ServiceUnavailable);
        (admission.EvictionInspections - idleBefore).ShouldBeLessThanOrEqualTo(CallerAdmission.MaxEvictionInspections);
        admission.TrackedPrincipals.ShouldBe(tableSize);
    }

    // A nanosecond clock, as on Linux: the instant a bucket is due full, its principal must be evictable.
    [Fact]
    public void OnANanosecondClock_APrincipalDueFullIsForgotten_AtExactlyItsDueTime()
    {
        _clock.Frequency = 1_000_000_000;
        CallerAdmission admission = Create(requestsPerMinute: 7, burst: 1, maxPrincipals: 1);
        Admit(admission, "due").ShouldBeNull();
        ReleaseAll();

        // One token at 7 a minute is 8,571,428,571.4 ns away, so due at the next whole nanosecond. Measured in 100 ns ticks
        // that instant reads as 85 ns short, a shortfall above the tolerance; it must still count as full.
        _clock.AdvanceRaw(8_571_428_572);
        Admit(admission, "next").ShouldBeNull();
        admission.TrackedPrincipals.ShouldBe(1);
    }

    [Fact]
    public void TheFullTime_IsExact_InRange()
    {
        // Half a token at 1 a second on a 10 MHz clock is 5,000,000 units after the refill mark.
        CallerAdmission.FullAt(1_000, 0.5, 1, TimeSpan.TicksPerSecond).ShouldBe(5_001_000);
    }

    [Fact]
    public void TheFullTime_Saturates_WhenTheWaitDoesNotFitAnInt64()
    {
        // One token at 1 a minute on a 1e15 Hz clock is 6e16 units, then scaled past 2^63 by a slow refill.
        CallerAdmission.FullAt(0, 1_000_000, 1.0 / 60, 1_000_000_000_000_000).ShouldBe(long.MaxValue);
    }

    [Fact]
    public void TheFullTime_Saturates_WhenAddingTheWaitOverflows()
    {
        CallerAdmission.FullAt(long.MaxValue - 10, 1, 1, 1_000).ShouldBe(long.MaxValue);
    }

    // However often principals came and went, a table whose principals are all idle with full buckets admits every new
    // principal at once: history leaves no entries behind to exhaust the inspection.
    [Fact]
    public void ATableOfIdleFullPrincipals_AdmitsEveryNewPrincipal_WhateverTheirHistory()
    {
        const int tableSize = 50;
        CallerAdmission admission = Create(total: 100_000, requestsPerMinute: 60, burst: 2, maxPrincipals: tableSize);
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < tableSize; i++)
            {
                Admit(admission, $"p{i}").ShouldBeNull();
                ReleaseAll();
            }

            _clock.Advance(TimeSpan.FromSeconds(2));
        }

        for (int i = 0; i < tableSize; i++)
        {
            Admit(admission, $"new{i}").ShouldBeNull($"new principal {i}");
            ReleaseAll();
        }

        admission.TrackedPrincipals.ShouldBe(tableSize);
    }

    [Fact]
    public void TheFullTime_IsExact_FromANegativeOrigin()
    {
        CallerAdmission.FullAt(-10, 1, 1, 5).ShouldBe(-5);
        CallerAdmission.FullAt(long.MinValue, 1, 1, 5).ShouldBe(long.MinValue + 5);
    }

    [Fact]
    public void TheFullTime_IsExact_JustBelowTheInt64Boundary()
    {
        // The largest double below 2^63 is 2^63 - 1024, which still converts exactly.
        double largest = Math.BitDecrement(9223372036854775808d);
        CallerAdmission.FullAt(0, largest, 1, 1).ShouldBe((long)largest);
        CallerAdmission.FullAt(0, 9223372036854775808d, 1, 1).ShouldBe(long.MaxValue);
    }

    [Fact]
    public void TheFullTime_IsExact_WhenOnlyTheWaitExceedsInt64_ButTheDeadlineFits()
    {
        // Two tokens at 1 a second on a 2^62 Hz clock is a 2^63-unit wait, which no long holds; from long.MinValue the
        // deadline is exactly 0, so the bucket is evictable then, not never.
        CallerAdmission.FullAt(long.MinValue, 2, 1, 1L << 62).ShouldBe(0);
        CallerAdmission.FullAt(long.MinValue, 4, 1, 1L << 62).ShouldBe(long.MaxValue);
        CallerAdmission.FullAt(long.MinValue, double.MaxValue, 1, 1L << 62).ShouldBe(long.MaxValue);
    }

    [Fact]
    public void TheFullTime_DoesNotRoundTheFrequency_ForWholeSeconds()
    {
        // 2 × (2^63 - 1) units from long.MinValue is long.MaxValue - 1; as a double the frequency rounds up to 2^63 and the
        // wait to 2^64, which would saturate (issue #90).
        CallerAdmission.FullAt(long.MinValue, 2, 1, long.MaxValue).ShouldBe(long.MaxValue - 1);
        CallerAdmission.FullAt(long.MinValue, 2.5, 1, long.MaxValue).ShouldBe(long.MaxValue);
        CallerAdmission.FullAt(7, 0, 1, long.MaxValue).ShouldBe(7);
    }

    [Fact]
    public void ABucketRefills_AcrossTheZeroTimestamp_FromANegativeMark()
    {
        _clock.SetRaw(-5 * TimeSpan.TicksPerSecond);
        CallerAdmission admission = Create(requestsPerMinute: 60, burst: 1);
        Admit(admission, "origin").ShouldBeNull();
        ReleaseAll();
        Status(Admit(admission, "origin").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);

        _clock.SetRaw(long.MaxValue - 1);
        Admit(admission, "origin").ShouldBeNull();
    }

    // On a nanosecond clock at 7 a minute the exact wait is just above whole seconds that a 100 ns tick would round down.
    [Fact]
    public void OnANanosecondClock_RetryAfterIsLongEnough_AtSevenAMinute()
    {
        _clock.Frequency = 1_000_000_000;

        // One token takes 8,571,428,571.4 ns; after this offset the wait is 8 s and 50 ns, which a 100 ns TimeSpan reads as
        // exactly 8 s, a Retry-After 50 ns too short.
        AssertRetryAfterSuffices(7, 571_428_521);
    }

    // A retry after Retry-After is always admitted when nothing else used the bucket, whatever the rate or phase.
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(59)]
    [InlineData(61)]
    [InlineData(601)]
    [InlineData(1200)]
    [InlineData(7777)]
    public void ARetryAfterRetryAfter_IsAlwaysAdmitted(int perMinute)
    {
        _clock.Frequency = 1_000_000_000;
        long period = (long)(60e9 / perMinute);

        // Includes, per rate, the offset that leaves the wait 50 ns above a whole second.
        foreach (long offset in new long[] { 0, 1, 99, 100, 101, 123_456_789, 999_999_999, (period % 1_000_000_000) - 50 })
        {
            AssertRetryAfterSuffices(perMinute, offset);
        }
    }

    private void AssertRetryAfterSuffices(int perMinute, long offsetNanoseconds)
    {
        CallerAdmission admission = Create(requestsPerMinute: perMinute, burst: 1);
        string key = $"retry-{perMinute}-{offsetNanoseconds}";
        Admit(admission, key).ShouldBeNull();
        ReleaseAll();
        _clock.AdvanceRaw(offsetNanoseconds % (long)(60e9 / perMinute));

        var headers = new HeaderDictionary();
        if (admission.Admit(key, headers, _held.Add) is null)
        {
            ReleaseAll();
            return;
        }

        long seconds = long.Parse(headers["Retry-After"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
        _clock.AdvanceRaw(seconds * 1_000_000_000);
        admission.Admit(key, new HeaderDictionary(), _held.Add).ShouldBeNull($"{perMinute}/min, offset {offsetNanoseconds} ns, Retry-After {seconds}");
        ReleaseAll();
    }

    private static int Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 0;

    private CallerAdmission Create(int concurrency = 100, int total = 100, int requestsPerMinute = 6000, int burst = 1000, int maxPrincipals = CallerAdmission.MaxTrackedPrincipals) =>
        new(
            new CallerLimitOptions { MaxConcurrentRequests = concurrency, MaxConcurrentRequestsTotal = total, RequestsPerMinute = requestsPerMinute, Burst = burst },
            _clock,
            maxPrincipals);

    private IResult? Admit(CallerAdmission admission, string key) => admission.Admit(key, new HeaderDictionary(), _held.Add);

    private void ReleaseAll()
    {
        foreach (IDisposable permit in _held)
        {
            permit.Dispose();
        }

        _held.Clear();
    }

    private sealed class ThrowingHeaders : IHeaderDictionary
    {
        private readonly HeaderDictionary _inner = new();

        public long? ContentLength { get => _inner.ContentLength; set => _inner.ContentLength = value; }

        public int Count => _inner.Count;

        public bool IsReadOnly => false;

        public ICollection<string> Keys => _inner.Keys;

        public ICollection<StringValues> Values => _inner.Values;

        public StringValues this[string key]
        {
            get => _inner[key];
            set => throw new InvalidOperationException("The response has started.");
        }

        public void Add(string key, StringValues value) => throw new InvalidOperationException("The response has started.");

        public void Add(KeyValuePair<string, StringValues> item) => throw new InvalidOperationException("The response has started.");

        public void Clear() => _inner.Clear();

        public bool Contains(KeyValuePair<string, StringValues> item) => _inner.Contains(item);

        public bool ContainsKey(string key) => _inner.ContainsKey(key);

        public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex) => _inner.CopyTo(array, arrayIndex);

        public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator() => _inner.GetEnumerator();

        public bool Remove(string key) => _inner.Remove(key);

        public bool Remove(KeyValuePair<string, StringValues> item) => _inner.Remove(item);

        public bool TryGetValue(string key, out StringValues value) => _inner.TryGetValue(key, out value);

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class LimiterClock : TimeProvider
    {
        public DateTimeOffset Wall { get; set; } = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Elapsed { get; private set; }

        private long _raw = TimeSpan.TicksPerDay;
        private long _frequency = TimeSpan.TicksPerSecond;

        // Set before the first timestamp is read; the raw count restarts at one day in the new units.
        public long Frequency
        {
            get => _frequency;
            set
            {
                _frequency = value;
                _raw = 86_400 * value;
            }
        }

        public override long TimestampFrequency => _frequency;

        public override long GetTimestamp() => _raw;

        public override DateTimeOffset GetUtcNow() => Wall;

        public void Advance(TimeSpan by)
        {
            Elapsed += by;
            _raw += (long)Math.Round(by.TotalSeconds * _frequency);
        }

        public void AdvanceRaw(long units) => _raw += units;

        public void SetRaw(long units) => _raw = units;
    }
}
