using System.Net;
using System.Net.Http.Headers;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Adapters;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using HeaderNames = Microsoft.Net.Http.Headers.HeaderNames;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A needed search owner's failure, as the ordinary catalog composition meets it over the real scheduler and transport,
/// is a whole-request outcome that says only what kind of failure it was: the owner's own call deadline is 504, its typed
/// credential timeout is 504 ("could not be authorized in time") without that call sending anything to the owner, its open
/// circuit is 503 without sending that attempt (an earlier attempt may already have reached it), and anything else is 502,
/// including any other credential failure. A qualified read of an owner whose credential times out keeps its 504 but says
/// the owner did not respond in time. The request's own stop outranks all of them, and nothing of the owner's answer,
/// address or the transport's classification reaches the caller. The count fan-out, which the catalog does not admit, gets
/// the same translation for the real transport's failures and credential exceptions thrown by scripted owners; there, a
/// credential timeout under another exception is 502.
/// </summary>
public sealed class PrototypeCatalogFailureStatusTests
{
    private const string Search = "/Patient?_id=p1";
    private const string SearchTarget = "/fhir/Patient?_id=p1";
    private const string PostSearchTarget = "/fhir/Patient/_search";
    private const string Count = "/Patient?name=Orchid&_summary=count";
    private const string Read = "/shards/k7q2/Patient/p1";

    // Configuration refuses a call deadline longer than the request's, so the request deadline is passed on demand.
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(17);

    [Theory]
    [InlineData("400")]
    [InlineData("500")]
    [InlineData("malformed")]
    public async Task NeededOwnersOtherFailure_IsABadGateway_NamingOnlyItsAlias(string failure)
    {
        await using var rig = new CatalogBackendRig();
        EastAnswers(rig, () => failure switch
        {
            "malformed" => ScriptedResponse.Json("""{"resourceType":"Bundle","type":"searchset","entry":"""),
            _ => ScriptedResponse.Status(int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture), "backend says no at /secret-path"),
        });
        using SearchHost host = await StartAsync(rig);

        Answer answer = await SearchAsync(host);

        AssertOutcome(rig, answer, HttpStatusCode.BadGateway, "exception", "Shard k7q2 failed.");
        EastSearches(rig).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task NeededOwnerExceedingItsCallDeadline_IsAGatewayTimeout()
    {
        await using var rig = new CatalogBackendRig();
        EastAnswers(rig, ScriptedResponse.Stall);
        using SearchHost host = await StartAsync(rig, setup => setup.Settings["Federation:Timeouts:BackendCall"] = "00:00:02");

        Answer answer = await SearchAsync(host);

        AssertOutcome(rig, answer, HttpStatusCode.GatewayTimeout, "timeout", "Shard k7q2 did not respond in time.");

        // A call that ran out of time is not retried.
        EastSearches(rig).ShouldBe(1);
    }

    [Fact]
    public async Task NeededOwnersOpenCircuit_IsUnavailable_WithoutSendingToIt()
    {
        await using var rig = new CatalogBackendRig();
        EastAnswers(rig, () => ScriptedResponse.Status(503, "overloaded at /secret-path"));
        using SearchHost host = await StartAsync(rig);

        // Each search sends east an attempt and a retry, each a failure, until the breaker opens. A search whose retry meets
        // the circuit its own first attempt opened has already sent to east. The first search that sends east nothing found
        // the circuit open before sending.
        Answer? rejected = null;
        for (int search = 0; search < 10 && rejected is null; search++)
        {
            int sent = rig.Owners.East.Requests.Count;
            Answer answer = await SearchAsync(host);
            if (rig.Owners.East.Requests.Count == sent)
            {
                rejected = answer;
            }
            else
            {
                answer.Status.ShouldBeOneOf(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable);
            }
        }

        rejected.ShouldNotBeNull("east was sent every search, so its circuit never opened");
        AssertOutcome(rig, rejected, HttpStatusCode.ServiceUnavailable, "transient", "Shard k7q2 is temporarily unavailable.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequestDeadline_OutranksTheHangingOwnersCallDeadline(bool timerDelivered)
    {
        // Delivered: the deadline's timer cancels east's call long before its own 10 s deadline. Not delivered: east's
        // 2 s call deadline ends the call as a shard timeout, by which time the request deadline has already passed.
        var clock = new DeadlineClock(RequestDeadline);
        bool fired = false;
        await using var rig = new CatalogBackendRig();
        EastAnswers(rig, () => Hang(() =>
        {
            if (timerDelivered)
            {
                fired = clock.Expire();
            }
            else
            {
                clock.Pass();
            }
        }));
        using SearchHost host = await StartAsync(rig, setup =>
        {
            setup.Time = clock;
            setup.Settings["Federation:Timeouts:Request"] = "00:00:17";
            if (!timerDelivered)
            {
                setup.Settings["Federation:Timeouts:BackendCall"] = "00:00:02";
            }
        });

        Answer answer = await SearchAsync(host);

        AssertOutcome(rig, answer, HttpStatusCode.GatewayTimeout, "timeout", "The search did not complete in time.");
        fired.ShouldBe(timerDelivered);
        EastSearches(rig).ShouldBe(1);
    }

    [Fact]
    public async Task CallerAbort_WhileTheNeededOwnerHangs_PropagatesCancellation()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new CatalogBackendRig();
        EastAnswers(rig, () => Hang(() => arrived.TrySetResult()));
        using SearchHost host = await StartAsync(rig);
        using var caller = new CancellationTokenSource();
        string token = host.Token();

        // Set RequestAborted independently of the test client's wait so client cancellation cannot hide a server response.
        Task<HttpContext> search = host.Server.SendAsync(http =>
        {
            http.Request.Method = HttpMethods.Get;
            http.Request.Path = "/Patient";
            http.Request.QueryString = new QueryString("?_id=p1");
            http.Request.Headers[HeaderNames.Authorization] = "Bearer " + token;
            http.RequestAborted = caller.Token;
        }, TestContext.Current.CancellationToken);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        HttpContext response = await search.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        response.Response.StatusCode.ShouldBe(StatusCodes.Status499ClientClosedRequest);
        EastSearches(rig).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeededOwnersCredentialTimeout_IsAGatewayTimeout_WithoutSendingToIt(bool post)
    {
        // Both owners share one synthetic credential; the merge meets east, the first owner, first.
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await StartWithCredentialsAsync(
            rig, _ => throw new ShardCredentialException(ShardCredentialFailure.TimedOut));
        int acquired = rig.Credentials.Calls;

        Answer answer = await SearchAsync(host, post);

        AssertOutcome(rig, answer, HttpStatusCode.GatewayTimeout, "timeout", "Shard k7q2 could not be authorized in time.");
        rig.Credentials.Calls.ShouldBeGreaterThan(acquired);
        OwnerSearches(rig).ShouldBe(0);
    }

    [Theory]
    [InlineData(ShardCredentialFailure.InvalidConfiguration, false)]
    [InlineData(ShardCredentialFailure.SecretUnavailable, false)]
    [InlineData(ShardCredentialFailure.TokenUnavailable, false)]
    [InlineData(ShardCredentialFailure.InvalidToken, false)]
    [InlineData(ShardCredentialFailure.TokenUnavailable, true)]
    public async Task NeededOwnersOtherCredentialFailure_IsABadGateway_WithoutSendingToIt(ShardCredentialFailure failure, bool post)
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await StartWithCredentialsAsync(rig, _ => throw new ShardCredentialException(failure));
        int acquired = rig.Credentials.Calls;

        Answer answer = await SearchAsync(host, post);

        AssertOutcome(rig, answer, HttpStatusCode.BadGateway, "exception", "Shard k7q2 failed.");
        rig.Credentials.Calls.ShouldBeGreaterThan(acquired);
        OwnerSearches(rig).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequestDeadline_OutranksTheNeededOwnersCredentialTimeout(bool timerDelivered)
    {
        // Delivered: the deadline's timer cancels the acquisition; the client usually stops waiting with a cancellation
        // first, so the provider's late timeout may never be observed. Not delivered: the provider times out at once,
        // after the request deadline has passed but before its timer has run, so its timeout does reach the mapping.
        var clock = new DeadlineClock(RequestDeadline);
        bool fired = false;
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await StartWithCredentialsAsync(
            rig,
            async token =>
            {
                if (timerDelivered)
                {
                    fired |= clock.Expire();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                else
                {
                    clock.Pass();
                }

                throw new ShardCredentialException(ShardCredentialFailure.TimedOut);
            },
            setup =>
            {
                setup.Time = clock;
                setup.Settings["Federation:Timeouts:Request"] = "00:00:17";
            });

        Answer answer = await SearchAsync(host);

        AssertOutcome(rig, answer, HttpStatusCode.GatewayTimeout, "timeout", "The search did not complete in time.");
        fired.ShouldBe(timerDelivered);
        OwnerSearches(rig).ShouldBe(0);
    }

    [Fact]
    public async Task CallerAbort_WhileTheNeededOwnersCredentialIsAcquired_PropagatesCancellation()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await StartWithCredentialsAsync(rig, async token =>
        {
            // The provider throws a late credential timeout after its token is canceled; the client usually has already
            // stopped waiting with a cancellation, and either way the caller's stop wins.
            arrived.TrySetResult();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new ShardCredentialException(ShardCredentialFailure.TimedOut);
        });
        using var caller = new CancellationTokenSource();
        string token = host.Token();

        Task<HttpContext> search = host.Server.SendAsync(http =>
        {
            http.Request.Method = HttpMethods.Get;
            http.Request.Path = "/Patient";
            http.Request.QueryString = new QueryString("?_id=p1");
            http.Request.Headers[HeaderNames.Authorization] = "Bearer " + token;
            http.RequestAborted = caller.Token;
        }, TestContext.Current.CancellationToken);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        HttpContext response = await search.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        response.Response.StatusCode.ShouldBe(StatusCodes.Status499ClientClosedRequest);
        OwnerSearches(rig).ShouldBe(0);
    }

    [Fact]
    public async Task QualifiedRead_OfAnOwnerWhoseCredentialTimesOut_KeepsItsGatewayTimeout()
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await StartWithCredentialsAsync(
            rig, _ => throw new ShardCredentialException(ShardCredentialFailure.TimedOut));

        ReadResponse read = await ReadResponse.GetAsync(host, Read, host.Token());

        var answer = new Answer(
            (HttpStatusCode)read.Status,
            read.ContentType,
            string.Join('\n', read.Headers.Select(h => $"{h.Key}: {h.Value}")),
            read.Body);
        AssertOutcome(rig, answer, HttpStatusCode.GatewayTimeout, "timeout", "Shard k7q2 did not respond in time.");
        rig.Owners.East.Requests.ShouldNotContain(r => r.Target == "/fhir/Patient/p1");
    }

    [Theory]
    [InlineData("timeout", HttpStatusCode.GatewayTimeout, "timeout", "Shard p9xm did not respond in time.")]
    [InlineData("circuit", HttpStatusCode.ServiceUnavailable, "transient", "Shard p9xm is temporarily unavailable.")]
    [InlineData("status", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    [InlineData("another-owners-timeout", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    [InlineData("unclassified", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    [InlineData("credential-timeout", HttpStatusCode.GatewayTimeout, "timeout", "Shard p9xm could not be authorized in time.")]
    [InlineData("credential-refused", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    [InlineData("credential-timeout-under-a-wrapper", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    [InlineData("credential-timeout-under-a-transport-failure", HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.")]
    public async Task CountFanOut_TranslatesOnlyTheNeededOwnersOwnTransportFailure(
        string failure, HttpStatusCode status, string code, string diagnostics)
    {
        // Real classified failures from the loopback transport, attributed to the owner that failed. West's count throws
        // one; a failure attributed to east, or to no owner, says nothing about west. A credential failure speaks for west
        // only as the exception its own client threw, not from under another exception.
        Exception thrown = failure switch
        {
            "timeout" => await TransportFailureAsync("west", ShardCallFailure.Timeout),
            "circuit" => await TransportFailureAsync("west", ShardCallFailure.CircuitOpen),
            "status" => await TransportFailureAsync("west", ShardCallFailure.UnexpectedStatus),
            "another-owners-timeout" => await TransportFailureAsync("east", ShardCallFailure.Timeout),
            "credential-timeout" => new ShardCredentialException(ShardCredentialFailure.TimedOut),
            "credential-refused" => new ShardCredentialException(ShardCredentialFailure.TokenUnavailable),
            "credential-timeout-under-a-wrapper" => new InvalidOperationException(
                "wrapped", new ShardCredentialException(ShardCredentialFailure.TimedOut)),
            "credential-timeout-under-a-transport-failure" => new ShardCallException(
                "transport failed", new ShardCredentialException(ShardCredentialFailure.TimedOut)),
            _ => new ShardCallException("transport failed at https://fhir-west.example.org/secret-path"),
        };
        using var host = SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(exactCountShapes: ["Patient?name"]);
            setup.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(
                new Dictionary<ShardId, CountDialect>
                {
                    [ShardId.Parse("east")] = CountDialect.CountZeroWithSummaryCount,
                    [ShardId.Parse("west")] = CountDialect.CountZero,
                });
            setup.Shards.CountAnswer = _ => new ShardPage([], null, 1);
        });
        host.Shards.Fault = shard => shard.Value == "west" ? thrown : null;

        SearchResult result = await host.GetAsync(Count);

        result.StatusCode.ShouldBe(status);
        result.MediaType.ShouldBe("application/fhir+json");
        result.Body.ShouldBe(Outcome(code, diagnostics));
        host.Shards.Calls.ShouldContain(c => c.Shard == "west" && c.PageSize == 0);
    }

    private static async Task<SearchHost> StartAsync(CatalogBackendRig rig, Action<SearchHostSetup>? configure = null)
    {
        SearchHost host = rig.Start(configure);
        try
        {
            await host.WaitForReadinessAsync();
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    // East answers the search with the scripted failure; west answers it with an empty first page. Everything else is the
    // owners' default script, so admission proves both before any search.
    private static void EastAnswers(CatalogBackendRig rig, Func<ScriptedResponse> failure) =>
        rig.Owners.Override = (server, request) =>
            !request.Target.StartsWith(SearchTarget, StringComparison.Ordinal) ? null
            : ReferenceEquals(server, rig.Owners.East) ? failure()
            : ScriptedResponse.Json(Searchsets.Page(server.BaseUrl + request.Target["/fhir".Length..]));

    // Records the request, runs the action, then holds the answer until the owner stops.
    private static ScriptedResponse Hang(Action onArrival) =>
        ScriptedResponse.Status(200, beforeHead: async stopping =>
        {
            onArrival();
            await Task.Delay(Timeout.Infinite, stopping);
        });

    private static int EastSearches(CatalogBackendRig rig) =>
        rig.Owners.East.Requests.Count(r => r.Target.StartsWith(SearchTarget, StringComparison.Ordinal));

    // Every search either owner was sent, by either verb.
    private static int OwnerSearches(CatalogBackendRig rig) =>
        new[] { rig.Owners.East, rig.Owners.West }.Sum(owner => owner.Requests.Count(r =>
            r.Target.StartsWith(SearchTarget, StringComparison.Ordinal) || r.Target.StartsWith(PostSearchTarget, StringComparison.Ordinal)));

    // Readiness has proved both owners with the synthetic token; only acquisitions after it see the scripted failure.
    private static async Task<SearchHost> StartWithCredentialsAsync(
        CatalogBackendRig rig, Func<CancellationToken, ValueTask<string>> acquire, Action<SearchHostSetup>? configure = null)
    {
        SearchHost host = await StartAsync(rig, configure);
        rig.Credentials.Acquire = acquire;
        return host;
    }

    private static async Task<Answer> SearchAsync(SearchHost host, bool post = false)
    {
        using var request = post
            ? new HttpRequestMessage(HttpMethod.Post, "/Patient/_search") { Content = new FormUrlEncodedContent([new("_id", "p1")]) }
            : new HttpRequestMessage(HttpMethod.Get, Search);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token());
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        string headers = string.Join('\n', response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(", ", h.Value)}"));
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Answer(response.StatusCode, response.Content.Headers.ContentType?.ToString(), headers, body);
    }

    // The exact outcome, and neither it nor any header carries the owners' addresses, ids or answers, or the transport's
    // exception, classification or message.
    private static void AssertOutcome(CatalogBackendRig rig, Answer answer, HttpStatusCode status, string code, string diagnostics)
    {
        answer.Status.ShouldBe(status);
        answer.ContentType.ShouldBe("application/fhir+json; charset=utf-8");
        answer.Body.ShouldBe(Outcome(code, diagnostics));
        string[] leaks =
        [
            "127.0.0.1", $":{rig.Owners.East.Port}", $":{rig.Owners.West.Port}", "/fhir/", "secret-path", "Scripted",
            "east", "west", "p5w8", nameof(ShardCallException), "(HTTP", "Timeout", "CircuitOpen", "UnexpectedStatus",
            "MalformedResponse", "call failed", "Credential", "credential", "TimedOut", "TokenUnavailable", "SecretUnavailable",
            "InvalidConfiguration", "InvalidToken", "canceled", SyntheticCredentials.Token,
        ];
        foreach (string leak in leaks)
        {
            answer.Headers.ShouldNotContain(leak, Case.Sensitive);
            answer.Body.ShouldNotContain(leak, Case.Sensitive);
        }

        foreach (string backendStatus in new[] { "400", "500", "503" })
        {
            answer.Body.ShouldNotContain(backendStatus, Case.Sensitive);
        }
    }

    private static string Outcome(string code, string diagnostics) =>
        $$"""{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"{{code}}","diagnostics":"{{diagnostics}}"}]}""";

    // A search the loopback transport fails as expected for this owner. Timeouts are never retried; five failed attempts
    // open the owner's circuit, so a retry or a later search meets it within a few searches.
    private static async Task<ShardCallException> TransportFailureAsync(string owner, ShardCallFailure expected)
    {
        await using var owners = new PrototypeOwners();
        owners.Override = (_, request) => request.Target.StartsWith(SearchTarget, StringComparison.Ordinal)
            ? expected == ShardCallFailure.Timeout ? ScriptedResponse.Stall() : ScriptedResponse.Status(503)
            : null;
        // Only the timeout case needs a short deadline (its owner stalls). The 503 cases get a generous one, so a slow loopback
        // under a loaded suite cannot turn an expected status into a timeout.
        using MultiShardHttpClient router = PrototypeOwners.CreateRouter(
            ShardRegistry.Create(owners.ShardOptions(), PrototypeBackendCatalog.Profiles),
            new SyntheticCredentials(),
            expected == ShardCallFailure.Timeout ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10),
            1 << 20,
            new ShardRequestLimits(CatalogBackendRig.WireLimit, CatalogBackendRig.WireLimit));
        var search = new ShardSearchRequest(
            ShardId.Parse(owner), ResourceType.Parse("Patient"), [new ParameterOccurrence("_id", "p1")], 1, ShardSearchMethod.Get);

        for (int attempt = 0; attempt < 10; attempt++)
        {
            ShardCallException failure = await Should.ThrowAsync<ShardCallException>(
                () => router.SearchAsync(search, TestContext.Current.CancellationToken));
            failure.Shard.ShouldBe(ShardId.Parse(owner));
            if (failure.Failure == expected)
            {
                return failure;
            }

            failure.Failure.ShouldBe(ShardCallFailure.UnexpectedStatus);
        }

        throw new ShouldAssertException($"The transport never failed {owner}'s search with {expected}.");
    }

    private sealed record Answer(HttpStatusCode Status, string? ContentType, string Headers, string Body);

    /// <summary>
    /// The system clock, except that its timestamps can be moved past the request deadline, with or without firing the
    /// deadline's timer at once. Every other wait, including the host's workers, keeps real time.
    /// </summary>
    private sealed class DeadlineClock(TimeSpan deadline) : TimeProvider
    {
        private long _skew;
        private ITimer? _deadlineTimer;

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _skew);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ObservedTimer(this, base.CreateTimer(callback, state, dueTime, period));
            Observe(timer.Inner, dueTime);
            return timer;
        }

        /// <summary>Moves every timestamp past the deadline without delivering any timer, as when its callback is late.</summary>
        public void Pass() => Interlocked.Add(ref _skew, (long)(deadline.TotalSeconds * TimestampFrequency));

        /// <summary>Moves every timestamp past the deadline and fires the latest timer armed for it.</summary>
        /// <returns>Whether such a timer was armed and fired.</returns>
        public bool Expire()
        {
            Pass();
            return Volatile.Read(ref _deadlineTimer)?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) ?? false;
        }

        // A request budget arms its timer for the whole deadline as it starts, less any time already elapsed.
        private void Observe(ITimer timer, TimeSpan dueTime)
        {
            if (dueTime <= deadline && dueTime > deadline - TimeSpan.FromSeconds(1))
            {
                Volatile.Write(ref _deadlineTimer, timer);
            }
        }

        private sealed class ObservedTimer(DeadlineClock owner, ITimer inner) : ITimer
        {
            public ITimer Inner => inner;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool changed = inner.Change(dueTime, period);
                owner.Observe(inner, dueTime);
                return changed;
            }

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
