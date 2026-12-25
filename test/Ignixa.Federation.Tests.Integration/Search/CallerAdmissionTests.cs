using System.Diagnostics.Metrics;
using System.Net;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Tests.Integration.Authentication;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Per-principal and process-wide admission limits (security audit M-1, gate 3). A caller is admitted only after it is
/// authenticated and authorised, and before any body read or owner call. A refused request makes no owner call.
/// </summary>
public sealed class CallerAdmissionTests
{
    private const string Query = "/Patient?name=Orchid";
    private const string Callers = "Federation:Limits:Callers";

    [Fact]
    public async Task PerPrincipalConcurrency_RefusesTheSameCallerWith429_AdmitsAnotherCaller_AndReleasesOnCompletion()
    {
        using SearchHost host = Start(concurrency: 1);
        host.Shards.Hang = true;
        Task<SearchResult> held = host.GetAsync(Query, Caller(host, "alice"));
        await host.Shards.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        int calls = host.Shards.Calls.Count;

        SearchResult refused = await host.GetAsync(Query, Caller(host, "alice"));

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.IssueCode.ShouldBe("throttled");
        refused.MediaType.ShouldBe("application/fhir+json");
        host.Shards.Calls.Count.ShouldBe(calls, "a refused request makes no owner call");

        Task<SearchResult> other = host.GetAsync(Query, Caller(host, "bob"));
        await WaitForAsync(() => host.Shards.Calls.Count > calls);
        host.Shards.ReleaseParked();
        (await held).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await other).StatusCode.ShouldBe(HttpStatusCode.OK);

        host.Shards.Hang = false;
        (await host.GetAsync(Query, Caller(host, "alice"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PerPrincipalRate_RefusesWith429AndRetryAfter_WithoutAnOwnerCall_AndLeavesOtherCallersAlone()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        (await host.GetAsync(Query, Caller(host, "alice"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        int calls = host.Shards.Calls.Count;

        SearchResult refused = await host.GetAsync(Query, Caller(host, "alice"));

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.IssueCode.ShouldBe("throttled");
        int.Parse(refused.RetryAfter.ShouldNotBeNull(), System.Globalization.CultureInfo.InvariantCulture).ShouldBeInRange(1, 60);
        host.Shards.Calls.Count.ShouldBe(calls);
        (await host.GetAsync(Query, Caller(host, "bob"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ProcessConcurrency_RefusesAnyCallerWith503WhileTheGatewayIsFull()
    {
        using SearchHost host = Start(total: 1);
        host.Shards.Hang = true;
        Task<SearchResult> held = host.GetAsync(Query, Caller(host, "alice"));
        await host.Shards.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        int calls = host.Shards.Calls.Count;

        SearchResult refused = await host.GetAsync(Query, Caller(host, "bob"));

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.IssueCode.ShouldBe("transient");
        host.Shards.Calls.Count.ShouldBe(calls);
        host.Shards.ReleaseParked();
        (await held).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheBudgetIsKeyedOnTheObjectIdNotTheSubjectRolesOrClient()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string first = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "oid-1", Subject = "sub-a", ClientId = "app-a" });
        string sameObject = host.Token(new SyntheticTokenRequest
        {
            Roles = [SearchWorld.ReaderRole, "Unmapped.Role"], ObjectId = "oid-1", Subject = "sub-b", ClientId = "app-b",
        });
        string sameSubject = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "oid-2", Subject = "sub-a" });

        (await host.GetAsync(Query, first)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Query, sameObject)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await host.GetAsync(Query, sameSubject)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReadsAndSearchesShareOneBudget()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string alice = Caller(host, "alice");

        (await host.GetAsync("/shards/k7q2/Patient/p1", alice)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);

        (await host.GetAsync(Query, alice)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task ACallerWithNoSingleObjectIdOrSubject_IsForbidden_NotPooledWithOtherSuchCallers()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string anonymousA = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], Subject = string.Empty, ClientId = "app-a" });
        string anonymousB = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], Subject = string.Empty, ClientId = "app-b" });
        int calls = host.Shards.Calls.Count;

        SearchResult read = await host.GetAsync("/shards/k7q2/Patient/p1", anonymousA);
        SearchResult other = await host.GetAsync("/shards/k7q2/Patient/p1", anonymousB);

        read.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        read.IssueCode.ShouldBe("forbidden");
        other.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Query, anonymousA)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        host.Shards.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task UnauthenticatedOrForbiddenCallersAreRefusedFirst_AndSpendNoBudget()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string forbidden = host.Token(new SyntheticTokenRequest { Roles = ["Unmapped.Role"], ObjectId = "oid-alice" });

        (await host.GetAsync(Query, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Query, forbidden)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Query, forbidden)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await host.GetAsync(Query, Caller(host, "alice"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LimitsAreOnByDefault_FourConcurrentRequestsPerCaller()
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith(Callers, StringComparison.Ordinal)).ToArray())
            {
                setup.Settings.Remove(key);
            }
        });
        host.Shards.Hang = true;
        string alice = Caller(host, "alice");
        var held = new List<Task<SearchResult>>();
        for (int i = 0; i < 4; i++)
        {
            int before = host.Shards.Calls.Count;
            held.Add(host.GetAsync(Query, alice));
            await WaitForAsync(() => host.Shards.Calls.Count > before);
        }

        SearchResult fifth = await host.GetAsync(Query, alice);

        fifth.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        host.Shards.ReleaseParked();
        foreach (Task<SearchResult> request in held)
        {
            (await request).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task RejectionsAreCountedByReasonOnly()
    {
        var seen = new List<KeyValuePair<string, object?>[]>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FederationTelemetry.Name && instrument.Name == "federation.caller.rejections")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (seen)
            {
                seen.Add([.. tags]);
            }
        });
        listener.Start();
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string caller = Caller(host, "metric-caller");

        await host.GetAsync(Query, caller);
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        KeyValuePair<string, object?>[][] snapshot;
        lock (seen)
        {
            snapshot = [.. seen];
        }

        snapshot.ShouldContain(tags => tags.Length == 1 && tags[0].Key == "reason" && (string?)tags[0].Value == "principal_rate");
        snapshot.ShouldAllBe(tags => tags.All(tag => tag.Key == "reason"));
    }

    private static SearchHost Start(int concurrency = 100, int requestsPerMinute = 6000, int burst = 1000, int total = 100) =>
        SearchHost.Start(setup =>
        {
            setup.Settings[$"{Callers}:MaxConcurrentRequests"] = $"{concurrency}";
            setup.Settings[$"{Callers}:RequestsPerMinute"] = $"{requestsPerMinute}";
            setup.Settings[$"{Callers}:Burst"] = $"{burst}";
            setup.Settings[$"{Callers}:MaxConcurrentRequestsTotal"] = $"{total}";
        });

    private static string Caller(SearchHost host, string objectId) =>
        host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = objectId, Subject = objectId });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, guard.Token);
        }
    }
}
