using System.Diagnostics;
using System.Net;
using System.Text;
using Ignixa.Federation.Api.Diagnostics;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Diagnostics;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Reads;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Drills.DrillChecks;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>
/// Drill A4: one shard is slow, then flaky, then down, then recovered, and separately its credential fails. The catalog
/// host runs the real router over two loopback TLS owners, so the breaker, the retry and the shard metrics are the
/// shipped ones; east (alias <c>k7q2</c>) fails, west (<c>p5w8</c>) stays healthy. The catalog refuses a requested total and
/// includes before any owner I/O, so those are drilled over the scripted owners (west, alias <c>p9xm</c>, failing).
/// </summary>
[Collection(nameof(DrillIsolation))]
public sealed class ShardOutageDrill
{
    private const string Drill = "A4 shard outage";
    private const string Search = "/Patient?_id=p1";
    private const string SearchTarget = "/fhir/Patient?_id=p1";
    private const string WestRead = "/shards/p5w8/Patient/p1";
    private const string Alias = "k7q2";

    // Successful searches before the first fault, counting the first; each is one answered attempt to east.
    private const int HealthyWarmUp = 6;

    private const int FlakySearches = 2;

    // The outcomes FederationShardErrorRatio counts as the shard's fault.
    private static readonly string[] ShardFaultOutcomes = ["timeout", "throttled", "server_error", "transport", "malformed"];

    [Fact]
    public async Task OwnerSlowFlakyDownThenRecovered_NeverServesAPartialBundle_AndTheBreakerOpensAndCloses()
    {
        await using var rig = new CatalogBackendRig();
        var east = new EastScript(rig);
        using var recorder = new FederationMetricsTests.Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost host = await StartAsync(rig);
        string[] complete = [rig.Owners.East.BaseUrl + "/Patient/p1", rig.Owners.West.BaseUrl + "/Patient/p1"];
        ShouldBeComplete(await host.GetAsync(Search), complete);

        // Every fault below is injected while the breaker is closed. It opens at 5 or more attempts in its 30 s window with
        // at least half failed. These successes keep the impact phase's six failed attempts (two flaky first attempts,
        // a down attempt and its retry, two timeouts) below half of the window, so the trip comes only from the outage.
        for (int i = 1; i < HealthyWarmUp; i++)
        {
            ShouldBeComplete(await host.GetAsync(Search), complete);
        }

        var log = new DrillLog(Drill, "owner flaky, down, slow, then a sustained outage, recovered");
        using (log.Phase(DrillPhase.Impact, "with the breaker closed, east is flaky, then down, then slow past its 2 s call deadline; west's read and readiness are unaffected"))
        {
            // Flaky: each search's first attempt to east is a 503 and the GET's one retry is answered, so the caller gets
            // the complete bundle.
            east.Mode = EastMode.Flaky;
            for (int i = 0; i < FlakySearches; i++)
            {
                int sent = east.Searches;
                ShouldBeComplete(await host.GetAsync(Search), complete);
                (east.Searches - sent).ShouldBe(2, "a failed first attempt and its answered retry");
            }

            BreakerShouldBeClosed(recorder);
            recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", "server_error")).ShouldBe(FlakySearches);

            // Down: east drops the connection; the attempt and its retry are both sent and both fail.
            east.Mode = EastMode.Down;
            int beforeDown = east.Searches;
            ShouldNameOnly(await host.GetAsync(Search), HttpStatusCode.BadGateway, "exception", "Shard k7q2 failed.");
            (east.Searches - beforeDown).ShouldBe(2, "the down answer was served to the attempt and to its retry");
            recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", "transport")).ShouldBe(2);
            BreakerShouldBeClosed(recorder);

            // Slow: east never answers; each call ends at its deadline and is not retried.
            east.Mode = EastMode.Slow;
            for (int i = 0; i < 2; i++)
            {
                int sent = east.Searches;
                ShouldNameOnly(await host.GetAsync(Search), HttpStatusCode.GatewayTimeout, "timeout", "Shard k7q2 did not respond in time.");
                (east.Searches - sent).ShouldBe(1);
            }

            recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", "timeout")).ShouldBe(2);
            BreakerShouldBeClosed(recorder);
            (await ReadResponse.GetAsync(host, WestRead, host.Token())).Status.ShouldBe(200);
            (await ReadyAsync(host)).ShouldBe(HttpStatusCode.OK);
        }

        TimeSpan opened;
        using (log.Phase(DrillPhase.Detect, "east stays down: the breaker opens, a search is refused without sending to east, and the alerts' series show it"))
        {
            east.Mode = EastMode.Down;
            long outage = Stopwatch.GetTimestamp();
            int outageSearches = 0;
            await UntilAsync(
                async () =>
                {
                    outageSearches++;
                    int sent = east.Searches;
                    SearchResult answer = await host.GetAsync(Search);
                    ShouldBeCompleteOrFailure(answer, complete);
                    return east.Searches == sent;
                },
                "a search is refused before it is sent to east");
            opened = Stopwatch.GetElapsedTime(outage);
            ShouldNameOnly(await host.GetAsync(Search), HttpStatusCode.ServiceUnavailable, "transient", "Shard k7q2 is temporarily unavailable.");

            // FederationShardBreakerOpen: the state gauge above zero, with opens counted.
            recorder.Observe();
            recorder.Last(ShardMetrics.BreakerStateName, ("shard", Alias)).ShouldBe(1);
            recorder.Sum(ShardMetrics.BreakerTransitionsName, ("shard", Alias), ("to", "open")).ShouldBe(1);

            // FederationShardErrorRatio: failures the shard caused, against every sent call; refusals are unsent.
            double failed = ShardFaultOutcomes.Sum(outcome => recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", outcome)));
            double sentCalls = recorder.Sum(ShardMetrics.CallsName, ("shard", Alias)) - recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", "cancelled"));
            (failed / sentCalls).ShouldBeGreaterThan(0.05);
            recorder.Sum(ShardMetrics.UnsentCallsName, ("shard", Alias), ("reason", "circuit_open")).ShouldBeGreaterThanOrEqualTo(1);
            recorder.Sum(ShardMetrics.CallsName, ("shard", "p5w8"), ("outcome", "timeout")).ShouldBe(0);
            log.Note($"The breaker opened during the outage, not before it: search {outageSearches} of the outage was the first refused unsent; k7q2 sent calls {sentCalls}, failed {failed}; opens 1.");
        }

        log.Measure("sustained_outage_to_breaker_open", opened);
        TimeSpan recovered;
        int probes;
        using (log.Phase(DrillPhase.Recover, "east recovers; callers keep searching; the first attempt after the 15 s break is the probe and closes the breaker"))
        {
            east.Mode = EastMode.Healthy;
            int sent = east.Searches;
            long healed = Stopwatch.GetTimestamp();
            await UntilAsync(
                async () =>
                {
                    SearchResult answer = await host.GetAsync(Search);
                    ShouldBeCompleteOrFailure(answer, complete);
                    if (answer.StatusCode != HttpStatusCode.OK)
                    {
                        await Task.Delay(250, TestContext.Current.CancellationToken);
                    }

                    return answer.StatusCode == HttpStatusCode.OK;
                },
                "a search succeeds again",
                seconds: 40);
            probes = east.Searches - sent;
            recovered = Stopwatch.GetElapsedTime(healed);
        }

        log.Measure("owner_recovered_to_first_complete_search", recovered);
        using (log.Phase(DrillPhase.Verify, "one probe closed the breaker; searches are complete again"))
        {
            probes.ShouldBe(1);
            recorder.Sum(ShardMetrics.BreakerTransitionsName, ("shard", Alias), ("to", "half_open")).ShouldBeGreaterThanOrEqualTo(1);
            recorder.Sum(ShardMetrics.BreakerTransitionsName, ("shard", Alias), ("to", "closed")).ShouldBe(1);
            for (int i = 0; i < 3; i++)
            {
                ShouldBeComplete(await host.GetAsync(Search), complete);
            }

            (await ReadyAsync(host)).ShouldBe(HttpStatusCode.OK);
        }

        log.Note("Faults run flaky, down, slow, each with the breaker closed: once it is open, every attempt is refused unsent until a probe, so a fault is only served while it is closed.");
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("refused")]
    public async Task OwnerCredentialUnavailableOrRefused_FailsItsSearches_AndCountsWhatTheAuthAlertReads(string failure)
    {
        await using var rig = new CatalogBackendRig();
        var east = new EastScript(rig);
        using var recorder = new FederationMetricsTests.Recorder([FederationMetricsComposition.ExportedMeters[0]]);
        using SearchHost host = await StartAsync(rig);
        string[] complete = [rig.Owners.East.BaseUrl + "/Patient/p1", rig.Owners.West.BaseUrl + "/Patient/p1"];
        ShouldBeComplete(await host.GetAsync(Search), complete);
        bool unavailable = failure == "unavailable";

        var log = new DrillLog(Drill, $"credential {failure}");
        using (log.Phase(DrillPhase.Impact, unavailable
            ? "the federation's credential cannot be acquired: every search is 502, sent to no owner"
            : "east refuses the federation's credential (401): searches needing east are 502"))
        {
            if (unavailable)
            {
                // One synthetic credential serves both owners, so both lose it; the search names the first owner it meets.
                rig.Credentials.Acquire = _ => throw new ShardCredentialException(ShardCredentialFailure.TokenUnavailable);
            }
            else
            {
                east.Mode = EastMode.Unauthorized;
            }

            for (int i = 0; i < 3; i++)
            {
                ShouldNameOnly(await host.GetAsync(Search), HttpStatusCode.BadGateway, "exception", "Shard k7q2 failed.");
            }
        }

        using (log.Phase(DrillPhase.Detect, unavailable
            ? "three unsent calls with reason credential_unavailable: FederationShardAuthFailing's threshold"
            : "three sent calls with outcome auth_failure: FederationShardAuthFailing's threshold"))
        {
            double counted = unavailable
                ? recorder.Sum(ShardMetrics.UnsentCallsName, ("shard", Alias), ("reason", "credential_unavailable"))
                : recorder.Sum(ShardMetrics.CallsName, ("shard", Alias), ("outcome", "auth_failure"));
            counted.ShouldBeGreaterThanOrEqualTo(3);

            // Credentials say nothing about the backend: the breaker stays closed.
            recorder.Sum(ShardMetrics.BreakerTransitionsName, ("shard", Alias), ("to", "open")).ShouldBe(0);
        }

        TimeSpan recovered;
        using (log.Phase(DrillPhase.Recover, "the credential is fixed (secret rotated back, role reassigned); the next search uses it"))
        {
            long fixedAt = Stopwatch.GetTimestamp();
            rig.Credentials.Acquire = _ => ValueTask.FromResult(SyntheticCredentials.Token);
            east.Mode = EastMode.Healthy;
            SearchResult first = await host.GetAsync(Search);
            recovered = Stopwatch.GetElapsedTime(fixedAt);
            ShouldBeComplete(first, complete);
        }

        log.Measure("credential_fixed_to_first_complete_search", recovered);
        using (log.Phase(DrillPhase.Verify, "searches are complete; the replica was ready throughout"))
        {
            ShouldBeComplete(await host.GetAsync(Search), complete);
            (await ReadyAsync(host)).ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task ScriptedOwnerDown_ATotalAnIncludeAndALaterPage_AreNeverPartial()
    {
        var log = new DrillLog(Drill, "requested total, includes and paging over a failing owner (scripted owners)");
        using (log.Phase(DrillPhase.Impact, "west (p9xm) fails every call: a search with a total or an include is 502 naming it"))
        {
            using SearchHost totals = SearchHost.Start(setup =>
            {
                setup.Capabilities = SearchWorld.Capabilities(exactCountShapes: ["Patient?name"]);
                setup.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(new Dictionary<ShardId, CountDialect>
                {
                    [ShardId.Parse("east")] = CountDialect.CountZeroWithSummaryCount,
                    [ShardId.Parse("west")] = CountDialect.CountZero,
                });
                setup.Shards.Matches = (_, resource) => resource.Id == "dup";
                setup.Shards.CountAnswer = request => new ShardPage([], null, request.Shard.Value == "east" ? 2 : 3);
            });
            SearchResult counted = await totals.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate");
            counted.StatusCode.ShouldBe(HttpStatusCode.OK, counted.Body);
            counted.Json.GetProperty("total").GetInt32().ShouldBe(5);
            totals.Shards.FailingShard = "west";
            ShouldNameOnly(await totals.GetAsync("/Patient?name=Orchid&_count=1&_total=accurate"), HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.");

            using SearchHost includes = StartWithIncludes();
            const string Include = "/Patient?family=Doe&_include=Patient:organization&_count=5";
            SearchResult included = await includes.GetAsync(Include);
            included.StatusCode.ShouldBe(HttpStatusCode.OK, included.Body);
            included.Json.GetProperty("entry").EnumerateArray()
                .Count(e => e.GetProperty("search").GetProperty("mode").GetString() == "include").ShouldBe(1);

            // Only west's include fetch fails; the page's own matches still answer.
            includes.Shards.Fault = shard => shard.Value == "west"
                && includes.Shards.Calls.LastOrDefault(c => c.Shard == "west")?.Parameters?.Contains("_id=", StringComparison.Ordinal) == true
                ? new HttpRequestException("include owner down")
                : null;
            ShouldNameOnly(await includes.GetAsync(Include), HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.");
        }

        using (log.Phase(DrillPhase.Verify, "a first page that needs only east is served with its next link; that link fails whole once it needs west"))
        {
            using SearchHost paged = SearchHost.Start(setup => setup.Shards.Matches = (_, resource) => resource.Id == "dup");
            paged.Shards.FailingShard = "west";
            SearchResult first = await paged.GetAsync("/Patient?name=Orchid&_count=1");
            first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
            first.Entries.Select(e => e.FullUrl).ShouldBe([SearchWorld.EastDupUrl]);
            string next = first.Link("next").ShouldNotBeNull("a page that is not the last must say so");
            ShouldNameOnly(await paged.FollowAsync(next), HttpStatusCode.BadGateway, "exception", "Shard p9xm failed.");
        }

        log.Note("Not drilled here: detect and recover. The scripted owners have no breaker or shard metrics; the catalog drill covers both.");
    }

    private static async Task<SearchHost> StartAsync(CatalogBackendRig rig)
    {
        SearchHost host = rig.Start(setup => setup.Settings["Federation:Timeouts:BackendCall"] = "00:00:02");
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

    // East holds Patient/p1 and refers it to an Organization west holds; west holds only that Organization.
    private static SearchHost StartWithIncludes()
    {
        const string west = "https://fhir-west.example.org/";
        Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus = new(StringComparer.Ordinal)
        {
            ["east"] = [Seed("Patient", "a", $$$"""{"resourceType":"Patient","id":"a","name":[{"family":"Doe"}],"managingOrganization":{"reference":"{{{west}}}Organization/o2"}}""")],
            ["west"] = [Seed("Organization", "o2", """{"resourceType":"Organization","id":"o2","name":"west o2"}""")],
        };
        return SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(organizationInclude: true);
            setup.Settings[$"Federation:Host:Roles:{SearchWorld.ReaderRole}:2"] = "Organization";
            setup.Shards.Resources = corpus;
            setup.Shards.FilterGeneratedIds = true;
        });

        static SearchWorld.SeedResource Seed(string type, string id, string json) => new(type, id, Encoding.UTF8.GetBytes(json));
    }

    // The fault was served with the circuit closed: it has never opened and refused nothing.
    private static void BreakerShouldBeClosed(FederationMetricsTests.Recorder recorder)
    {
        recorder.Sum(ShardMetrics.BreakerTransitionsName, ("shard", Alias), ("to", "open")).ShouldBe(0);
        recorder.Sum(ShardMetrics.UnsentCallsName, ("shard", Alias), ("reason", "circuit_open")).ShouldBe(0);
    }

    private static void ShouldBeComplete(SearchResult result, string[] complete)
    {
        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        result.Entries.Select(e => e.FullUrl).Order(StringComparer.Ordinal).ShouldBe(complete.Order(StringComparer.Ordinal));
        result.Link("next").ShouldBeNull();
    }

    // Never a partial bundle: a 200 holds every owner's match, and anything else is a whole-request failure that names
    // only the failing owner's alias.
    private static void ShouldBeCompleteOrFailure(SearchResult result, string[] complete)
    {
        if (result.StatusCode == HttpStatusCode.OK)
        {
            ShouldBeComplete(result, complete);
            return;
        }

        result.StatusCode.ShouldBeOneOf(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout);
        ShouldBeOutcome(result, result.StatusCode, result.IssueCode!);
        Diagnostics(result).ShouldStartWith("Shard k7q2 ");
    }

    private static void ShouldNameOnly(SearchResult result, HttpStatusCode status, string issue, string diagnostics)
    {
        ShouldBeOutcome(result, status, issue);
        Diagnostics(result).ShouldBe(diagnostics);
    }

    private static string? Diagnostics(SearchResult result) => result.Json.GetProperty("issue")[0].GetProperty("diagnostics").GetString();

    private enum EastMode
    {
        Healthy,
        Slow,
        Flaky,
        Down,
        Unauthorized,
    }

    /// <summary>Both owners hold <c>Patient/p1</c>; east answers its searches as <see cref="Mode"/> says, west always answers.</summary>
    private sealed class EastScript
    {
        private int _searches;
        private int _flaky;
        private volatile EastMode _mode;

        public EastScript(CatalogBackendRig rig) =>
            rig.Owners.Override = (server, request) =>
            {
                if (!request.Target.StartsWith(SearchTarget, StringComparison.Ordinal))
                {
                    return null;
                }

                string self = server.BaseUrl + request.Target["/fhir".Length..];
                ScriptedResponse answer = ScriptedResponse.Json(Searchsets.Page(self, null, null, Searchsets.Entry(Searchsets.Patient("p1"))));
                if (!ReferenceEquals(server, rig.Owners.East))
                {
                    return answer;
                }

                Interlocked.Increment(ref _searches);
                return Mode switch
                {
                    EastMode.Slow => ScriptedResponse.Stall(),
                    EastMode.Flaky when Interlocked.Increment(ref _flaky) % 2 == 1 => ScriptedResponse.Status(503, "flaking"),
                    EastMode.Down => ScriptedResponse.Hangup(),
                    EastMode.Unauthorized => ScriptedResponse.Status(401),
                    _ => answer,
                };
            };

        /// <summary>Gets or sets how east answers. Flaky fails every odd request from the moment it is set, so each search's first attempt fails and its retry is answered.</summary>
        public EastMode Mode
        {
            get => _mode;
            set
            {
                Volatile.Write(ref _flaky, 0);
                _mode = value;
            }
        }

        /// <summary>Gets how many searches reached east over the wire.</summary>
        public int Searches => Volatile.Read(ref _searches);
    }
}
