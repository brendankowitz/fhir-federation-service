using System.Diagnostics.Metrics;
using System.Net;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.Extensions.DependencyInjection;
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
    private const string Read = "/shards/k7q2/Patient/dup";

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
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1, binding: binding);
        string alice = Caller(host, "alice");

        // A successful read spends the token a search would.
        (await host.GetAsync(Read, alice)).StatusCode.ShouldBe(HttpStatusCode.OK);
        binding.Calls.Count.ShouldBe(1);
        (await host.GetAsync(Query, alice)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        // And a throttled read reaches no owner.
        (await host.GetAsync(Read, alice)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        binding.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACallerWithNoSingleObjectIdOrSubject_IsForbidden_NotPooledWithOtherSuchCallers()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string anonymousA = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], Subject = string.Empty, ClientId = "app-a" });
        string anonymousB = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], Subject = string.Empty, ClientId = "app-b" });
        int calls = host.Shards.Calls.Count;

        SearchResult read = await host.GetAsync(Read, anonymousA);
        SearchResult other = await host.GetAsync(Read, anonymousB);

        read.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        read.IssueCode.ShouldBe("forbidden");
        other.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Query, anonymousA)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        host.Shards.Calls.Count.ShouldBe(calls);
    }

    // A read needs only the admission key: one non-blank oid, or without one a single non-blank sub. Claims only the search
    // binding needs (sub beside an oid, client identifiers) never refuse a read, so every shape main served is still served;
    // a shape with no usable key is refused before any owner call.
    [Theory]
    [InlineData("oid with a blank sub", true)]
    // Token validation refuses a repeated or missing sub with 401 before admission, on main as here.
    [InlineData("oid with a repeated sub", false)]
    [InlineData("oid with no sub", false)]
    [InlineData("oid with conflicting client ids", true)]
    [InlineData("oid with a repeated client_id", true)]
    [InlineData("sub alone", true)]
    [InlineData("repeated oid", false)]
    [InlineData("blank oid", false)]
    [InlineData("no oid and a blank sub", false)]
    [InlineData("no oid and a repeated sub", false)]
    [InlineData("no oid and no sub", false)]
    public async Task AReadNeedsOnlyTheAdmissionKey(string shape, bool served)
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(binding: binding);
        string token = host.Token(shape switch
        {
            "oid with a blank sub" => Shaped(subject: string.Empty, objectId: "oid-1"),
            "oid with a repeated sub" => Shaped(objectId: "oid-1", extra: new() { ["sub"] = ["s1", "s2"] }),
            "oid with no sub" => Shaped(objectId: "oid-1", extra: new() { ["sub"] = [] }),
            "oid with conflicting client ids" => Shaped(objectId: "oid-1", extra: new() { ["azp"] = ["app-a"], ["appid"] = ["app-b"] }),
            "oid with a repeated client_id" => Shaped(objectId: "oid-1", extra: new() { ["client_id"] = ["app-a", "app-b"] }),
            "sub alone" => Shaped(),
            "repeated oid" => Shaped(extra: new() { ["oid"] = ["oid-x", "oid-y"] }),
            "blank oid" => Shaped(objectId: string.Empty),
            "no oid and a blank sub" => Shaped(subject: string.Empty),
            "no oid and a repeated sub" => Shaped(extra: new() { ["sub"] = ["s1", "s2"] }),
            _ => Shaped(extra: new() { ["sub"] = [] }),
        });

        SearchResult read = await host.GetAsync(Read, token);

        if (served)
        {
            read.StatusCode.ShouldBe(HttpStatusCode.OK);
            binding.Calls.Count.ShouldBe(1);
        }
        else
        {
            // Token validation itself rejects some shapes (401) before admission is reached; either way no owner is called.
            read.StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
            binding.Calls.ShouldBeEmpty();
        }
    }

    // Search keeps the v1 binding: a repeated or blank oid is refused, as before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASearchWithARepeatedOrBlankObjectId_IsForbidden(bool repeated)
    {
        using SearchHost host = Start();
        string token = host.Token(repeated ? Shaped(extra: new() { ["oid"] = ["oid-x", "oid-y"] }) : Shaped(objectId: string.Empty));

        (await host.GetAsync(Query, token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static SyntheticTokenRequest Shaped(string subject = "shaped-sub", string? objectId = null, Dictionary<string, string[]>? extra = null) =>
        new() { Roles = [SearchWorld.ReaderRole], Subject = subject, ObjectId = objectId, ExtraClaims = extra };

    [Fact]
    public async Task UnauthenticatedOrForbiddenCallersAreRefusedFirst_AndSpendNoBudget()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string forbidden = host.Token(new SyntheticTokenRequest { Roles = ["Unmapped.Role"], ObjectId = "oid-alice" });

        (await host.GetAsync(Query, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Query, forbidden)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Query, forbidden)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await host.GetAsync(Query, Caller(host, "oid-alice"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Admission precedes any body read, and a POST search's chain is in its body, so a chain or _has through an unauthorised
    // type is refused after admission for either verb (spec §10.4): 403 while within limits, spending one token, then 429.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChainThroughAnUnauthorisedType_IsRefusedAfterAdmission_SpendingAToken(bool post)
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(forwardChain: true);
            setup.Settings["Federation:ChainResolution:Passthrough:0"] = "Observation.subject:Patient";
            setup.Settings[$"{Callers}:RequestsPerMinute"] = "1";
            setup.Settings[$"{Callers}:Burst"] = "1";
        });
        string observationOnly = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ObservationRole], ObjectId = "oid-obs" });
        const string chain = "subject:Patient.name:exact=Orchid";

        Task<SearchResult> Send() => post
            ? host.PostFormAsync("/Observation/_search", chain, observationOnly)
            : host.GetAsync("/Observation?" + chain, observationOnly);

        SearchResult refused = await Send();
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        refused.IssueCode.ShouldBe("forbidden");

        SearchResult throttled = await Send();
        throttled.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        throttled.RetryAfter.ShouldNotBeNull();
        (await host.GetAsync("/Observation?code=oracle-code", observationOnly)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        host.Shards.Calls.ShouldBeEmpty();
    }

    // The same for an independent _has: a Patient-only caller's reverse chain through Observation (issue #90).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReverseChainThroughAnUnauthorisedType_IsRefusedAfterAdmission_SpendingAToken(bool post)
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(reverseChain: true);
            setup.Settings.Remove($"Federation:Host:Roles:{SearchWorld.ReaderRole}:1");
            setup.Settings[$"{Callers}:RequestsPerMinute"] = "1";
            setup.Settings[$"{Callers}:Burst"] = "1";
        });
        string patientOnly = host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole], ObjectId = "oid-patient" });
        const string has = "_has:Observation:subject:code=oracle-code";

        Task<SearchResult> Send() => post
            ? host.PostFormAsync("/Patient/_search", has, patientOnly)
            : host.GetAsync("/Patient?" + has, patientOnly);

        SearchResult refused = await Send();
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        refused.IssueCode.ShouldBe("forbidden");

        SearchResult throttled = await Send();
        throttled.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        throttled.RetryAfter.ShouldNotBeNull();
        (await host.GetAsync("/Patient?name=Orchid", patientOnly)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        host.Shards.Calls.ShouldBeEmpty();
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

    // Blocking group 2: the container oracle's sequential pager, under the shipped defaults. One search and 99 redemptions of
    // its next link (each charged, as a replay is) come from a fresh bucket with no refusal.
    [Fact]
    public async Task UnderTheDefaults_ASequentialClientMakesOneHundredRequestsFromAFreshBucket_WithNoRefusal()
    {
        using SearchHost host = StartWithDefaults();
        string caller = Caller(host, "pager");
        SearchResult first = await host.GetAsync(Query + "&_count=1", caller);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        string next = first.Link("next").ShouldNotBeNull();

        for (int i = 0; i < 99; i++)
        {
            SearchResult page = await host.FollowAsync(next, caller);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, $"request {i + 2}: {page.Body}");
        }
    }

    // Blocking group 1: the shipped bucket holds 100, refills at 20 a second, and a rate refusal asks for one second. The
    // clock is frozen, so the drain does not depend on how fast the runner is.
    [Fact]
    public async Task UnderTheDefaults_ASpentBucketRefillsAtTwentyPerSecond()
    {
        var clock = new Continuations.SettableClock(DateTimeOffset.UtcNow) { FreezeTimestamps = true };
        using SearchHost host = StartWithDefaults(clock);
        string caller = Caller(host, "refill");

        (await AdmittedUntilRefusedAsync(host, caller)).ShouldBe(100);
        SearchResult refused = await host.GetAsync(Query, caller);
        refused.IssueCode.ShouldBe("throttled");
        refused.RetryAfter.ShouldBe("1");

        clock.Now = clock.Now.AddSeconds(1);
        (await AdmittedUntilRefusedAsync(host, caller)).ShouldBe(20);
    }

    // Blocking group 3: searches, continuations and reads spend one bucket; after Retry-After the same next link succeeds.
    [Fact]
    public async Task SearchesContinuationsAndReads_ShareOneBucket_AndTheSameNextLinkSucceedsAfterRetryAfter()
    {
        var clock = new Continuations.SettableClock(DateTimeOffset.UtcNow) { FreezeTimestamps = true };
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(requestsPerMinute: 60, burst: 4, clock: clock, binding: binding);
        string caller = Caller(host, "mixed");
        SearchResult first = await host.GetAsync(Query + "&_count=1", caller);
        string next = first.Link("next").ShouldNotBeNull();
        (await host.GetAsync(Read, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        SearchResult followed = await host.FollowAsync(next, caller);
        followed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        int calls = host.Shards.Calls.Count;

        SearchResult refused = await host.FollowAsync(next, caller);

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        int seconds = int.Parse(refused.RetryAfter.ShouldNotBeNull(), System.Globalization.CultureInfo.InvariantCulture);
        host.Shards.Calls.Count.ShouldBe(calls);
        (await host.GetAsync(Read, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        binding.Calls.Count.ShouldBe(1);
        clock.Now = clock.Now.AddSeconds(seconds);
        SearchResult retried = await host.FollowAsync(next, caller);
        retried.StatusCode.ShouldBe(HttpStatusCode.OK, retried.Body);
        retried.Entries.ShouldBe(followed.Entries);
    }

    // Blocking group 5: under the defaults the seventeenth request in flight on a replica is refused, whoever sends it.
    [Fact]
    public async Task UnderTheDefaults_TheSeventeenthRequestInFlightOnAReplica_IsRefusedWith503()
    {
        using SearchHost host = StartWithDefaults();
        host.Shards.Hang = true;
        var held = new List<Task<SearchResult>>();
        for (int principal = 0; principal < 4; principal++)
        {
            string caller = Caller(host, $"busy-{principal}");
            for (int request = 0; request < 4; request++)
            {
                int before = host.Shards.Calls.Count;
                held.Add(host.GetAsync(Query, caller));
                await WaitForAsync(() => host.Shards.Calls.Count > before);
            }
        }

        SearchResult refused = await host.GetAsync(Query, Caller(host, "seventeenth"));

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.IssueCode.ShouldBe("transient");
        host.Shards.ReleaseParked();
        foreach (Task<SearchResult> request in held)
        {
            (await request).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    // Blocking group 6: refusals spend no token; permits come back after completion, failure and cancellation.
    [Fact]
    public async Task ConcurrencyRefusals_SpendNoToken_AndPermitsReturnAfterFailureAndCancellation()
    {
        using SearchHost host = Start(concurrency: 1, requestsPerMinute: 1, burst: 4);
        string caller = Caller(host, "returns");
        host.Shards.Hang = true;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<SearchResult> cancelled = host.GetCancellableAsync(Query, caller, abort.Token);
        await host.Shards.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        for (int i = 0; i < 5; i++)
        {
            (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        }

        // Token 1 spent; cancellation must return the permit.
        await abort.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled);
        host.Shards.ReleaseParked();
        host.Shards.Hang = false;
        SearchResult afterCancel = await WaitForAdmissionAsync(host, Query, caller);
        afterCancel.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Token 3: a backend failure must return the permit too.
        host.Shards.FailingShard = "west";
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        host.Shards.FailingShard = null;

        // Token 4 is still there: the five concurrency refusals spent none.
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    // Blocking group 7: a capability refresh keeps the budgets. That eviction never restores a spent bucket is covered
    // deterministically by CallerAdmissionLimiterTests, at capacity.
    [Fact]
    public async Task ASpentBucket_SurvivesACapabilityRefresh()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string caller = Caller(host, "survivor");
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);

        host.Services.GetRequiredService<Ignixa.Federation.Api.Search.IFederationCapabilityPublisher>().Publish(SearchWorld.Capabilities());
        (await host.GetAsync(Query, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    private static SearchHost StartWithDefaults(TimeProvider? clock = null) =>
        SearchHost.Start(setup =>
        {
            setup.Time = clock;
            foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith(Callers, StringComparison.Ordinal)).ToArray())
            {
                setup.Settings.Remove(key);
            }
        });

    private static async Task<int> AdmittedUntilRefusedAsync(SearchHost host, string caller)
    {
        for (int admitted = 0; admitted <= 1000; admitted++)
        {
            SearchResult result = await host.GetAsync(Query, caller);
            if (result.StatusCode != HttpStatusCode.OK)
            {
                result.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
                return admitted;
            }
        }

        throw new InvalidOperationException("No refusal in 1,000 requests.");
    }

    private static async Task<SearchResult> WaitForAdmissionAsync(SearchHost host, string path, string caller)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            SearchResult result = await host.GetAsync(path, caller);
            if (result.StatusCode != HttpStatusCode.TooManyRequests || result.RetryAfter is not null)
            {
                return result;
            }

            await Task.Delay(20, guard.Token);
        }
    }

    private static SearchHost Start(
        int concurrency = 100, int requestsPerMinute = 6000, int burst = 1000, int total = 100, TimeProvider? clock = null, ScriptedReadBinding? binding = null) =>
        SearchHost.Start(setup =>
        {
            setup.Time = clock;
            if (binding is not null)
            {
                setup.ConfigureServices = services => services.AddSingleton<Ignixa.Federation.Api.Reads.IShardReadBinding>(binding);
            }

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
