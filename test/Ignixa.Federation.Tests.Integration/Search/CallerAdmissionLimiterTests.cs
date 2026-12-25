using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Tests.Integration.Continuations;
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
    private readonly SettableClock _clock = new(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero));
    private readonly List<IDisposable> _held = [];

    [Fact]
    public void AtSixHundredAndOnePerMinute_SixtySecondsAdmitExactlySixHundredAndOneAfterTheBurst()
    {
        CallerAdmission admission = Create(requestsPerMinute: 601, burst: 1);
        int admitted = 0;
        DateTimeOffset end = _clock.Now.AddSeconds(60);
        while (_clock.Now <= end)
        {
            if (Admit(admission, "steady") is null)
            {
                admitted++;
                ReleaseAll();
            }

            _clock.Now = _clock.Now.AddMilliseconds(1);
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

        _clock.Now = _clock.Now.AddSeconds(seconds).AddMilliseconds(-1);
        if (perMinute == 1)
        {
            // At one a minute, a millisecond early is still too early: nothing is rounded up.
            Status(Admit(admission, "patient").ShouldNotBeNull()).ShouldBe(StatusCodes.Status429TooManyRequests);
        }

        _clock.Now = _clock.Now.AddMilliseconds(1);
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

        _clock.Now = _clock.Now.AddSeconds(1);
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
        _clock.Now = _clock.Now.AddSeconds(2);
        Admit(admission, "c").ShouldBeNull();
        admission.TrackedPrincipals.ShouldBe(2);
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
}
