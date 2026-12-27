using System.Diagnostics.Metrics;
using System.Net;
using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Budgets;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Drills.DrillChecks;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>
/// Drill A3a: the identity provider rotates its caller signing key, then retires the old one, then its discovery becomes
/// unavailable for longer than the gateway trusts a fetched key set. The gateway's clock is simulated, so the refresh
/// schedule (a fetch every 5 minutes, retries 30 s apart, a key set trusted for 1 hour after its fetch) is driven by the
/// drill; each logged simulated time is what that schedule, not this machine, took.
/// </summary>
[Collection(nameof(DrillIsolation))]
public sealed class CallerKeyRotationDrill
{
    private const string Drill = "A3a caller signing-key rotation";
    private const string SearchPath = "/Patient?name=Orchid";

    [Fact]
    public async Task NewKeyIsAcceptedWithoutARestart_TheRetiredKeyIsRefused_AndStaleDiscoveryFailsClosed()
    {
        var time = new ManualTimeProvider();
        using var issuer = new SyntheticIdentityProvider();
        using SearchHost replica = SearchHost.Start(setup =>
        {
            setup.IdentityProvider = issuer;
            setup.Time = time;
        });
        string oldKeyToken = replica.Token();
        (await replica.GetAsync(SearchPath, oldKeyToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await RotateAsync(replica, issuer, time, oldKeyToken);
        await StaleDiscoveryAsync(replica, issuer, time, oldKeyToken);
    }

    private static async Task RotateAsync(SearchHost replica, SyntheticIdentityProvider issuer, ManualTimeProvider time, string oldKeyToken)
    {
        var log = new DrillLog(Drill, "rotate then retire");
        log.Note("No alert fires for a planned rotation; detection is the gateway's next scheduled key fetch.");
        TimeSpan published;
        using (log.Phase(DrillPhase.Detect, "the issuer publishes a second key; the gateway's scheduled refresh fetches it"))
        {
            int fetched = JwksFetches(issuer);
            issuer.PublishReplacement();
            published = await AdvanceUntilAsync(time, () => Task.FromResult(JwksFetches(issuer) > fetched), "the gateway fetched the JWKS again");
        }

        log.MeasureSimulated("new_key_published_to_gateway_holds_it", published);

        // The documented window: a key change reaches the gateway within one scheduled fetch, 5 minutes.
        published.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
        string newKeyToken;
        using (log.Phase(DrillPhase.Impact, "the issuer signs with the new key: accepted without a restart; the old key's tokens still work"))
        {
            issuer.SignWithReplacement();
            newKeyToken = replica.Token();
            await UntilAsync(async () => (await replica.GetAsync(SearchPath, newKeyToken)).StatusCode == HttpStatusCode.OK, "the new key's token is accepted");
            (await replica.GetAsync(SearchPath, oldKeyToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await ReadyAsync(replica)).ShouldBe(HttpStatusCode.OK);
        }

        TimeSpan retired;
        using (log.Phase(DrillPhase.Recover, "the issuer retires the old key; the gateway drops it at its next scheduled refresh"))
        {
            issuer.Rotate();

            // The gateway still holds the old key until it refetches: a key it knows causes no refresh hint.
            (await replica.GetAsync(SearchPath, oldKeyToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
            retired = await AdvanceUntilAsync(
                time, async () => (await replica.GetAsync(SearchPath, oldKeyToken)).StatusCode == HttpStatusCode.Unauthorized, "the old key's token is refused");
        }

        log.MeasureSimulated("old_key_retired_to_its_tokens_refused", retired);
        retired.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
        using (log.Phase(DrillPhase.Verify, "old-key tokens are 401 with a Bearer challenge; new-key tokens are served; the replica stays ready"))
        {
            SearchResult refused = await replica.GetAsync(SearchPath, oldKeyToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            refused.Challenges.ShouldBe(["Bearer"]);
            (await replica.GetAsync(SearchPath, replica.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await CheckAsync(replica, SigningConfiguration.HealthCheckName)).ShouldBe(HealthStatus.Healthy);
        }

        log.Note("A token signed with a retired key stays accepted until the gateway's next scheduled fetch (at most 5 minutes), "
            + "so an issuer that must revoke a compromised key now has no faster path than restarting the replicas.");
    }

    private static async Task StaleDiscoveryAsync(SearchHost replica, SyntheticIdentityProvider issuer, ManualTimeProvider time, string oldKeyToken)
    {
        var log = new DrillLog(Drill, "discovery unavailable past the freshness bound");
        using var metrics = new RefreshMetrics(replica);
        double lastSuccess = metrics.LastSuccess().ShouldNotBeNull();
        double failuresBefore = metrics.Failures();
        string token = replica.Token();
        TimeSpan stale;
        using (log.Phase(DrillPhase.Detect, "discovery fails; the last fetched keys serve for an hour, then caller-signing is unhealthy and /health/ready is 503"))
        {
            int attemptsBefore = DiscoveryAttempts(issuer);
            issuer.BeforeResponse = (_, _, _) => throw new HttpRequestException("discovery is down");
            time.Advance(TimeSpan.FromMinutes(5));

            // Inside the hour a discovery outage changes nothing a caller sees.
            (await replica.GetAsync(SearchPath, token)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await ReadyAsync(replica)).ShouldBe(HttpStatusCode.OK);
            stale = TimeSpan.FromMinutes(5) + await AdvanceUntilAsync(
                time, async () => await ReadyAsync(replica) == HttpStatusCode.ServiceUnavailable, "the replica is not ready", step: TimeSpan.FromMinutes(1), limitMinutes: 70);
            (await CheckAsync(replica, SigningConfiguration.HealthCheckName)).ShouldBe(HealthStatus.Unhealthy);

            // #133: every failed attempt is counted once. Each one fails at the discovery document, which the issuer
            // records; the clock no longer moves, so the last attempt is the last one there will be until it does. Wait
            // until it has been counted, then require exactly one count per attempt.
            int attempts = DiscoveryAttempts(issuer) - attemptsBefore;
            attempts.ShouldBeGreaterThan(0);
            await UntilAsync(() => Task.FromResult(metrics.Failures() - failuresBefore >= attempts), "every failed attempt is counted");
            (metrics.Failures() - failuresBefore).ShouldBe(attempts);
            (DiscoveryAttempts(issuer) - attemptsBefore).ShouldBe(attempts);
            log.Note($"Failed refreshes while discovery was down: {attempts} attempts at the issuer, {attempts} counted.");
        }

        log.MeasureSimulated("discovery_down_to_not_ready", stale);

        // The 1-hour bound runs from the last successful fetch, at most one 5-minute interval before the outage began; the
        // clock moves a minute at a time. SigningReadinessTests pins the exact boundary (ready at 59:59, failing closed at 60:00).
        stale.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(55));
        stale.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(61));

        // The last-success time the alerts read has not moved.
        metrics.LastSuccess().ShouldBe(lastSuccess);
        using (log.Phase(DrillPhase.Impact, "no token is verified on stale keys: every search is 503 transient, before any shard call"))
        {
            int calls = replica.Shards.Calls.Count;
            foreach (string presented in new[] { token, replica.Token(), oldKeyToken })
            {
                SearchResult refused = await replica.GetAsync(SearchPath, presented);
                ShouldBeOutcome(refused, HttpStatusCode.ServiceUnavailable, "transient");
                refused.Challenges.ShouldBeEmpty();
            }

            replica.Shards.Calls.Count.ShouldBe(calls);
        }

        TimeSpan recovered;
        using (log.Phase(DrillPhase.Recover, "discovery comes back; the gateway's next retry (30 s apart) fetches it"))
        {
            issuer.BeforeResponse = null;
            recovered = await AdvanceUntilAsync(time, async () => await ReadyAsync(replica) == HttpStatusCode.OK, "the replica is ready");
        }

        log.MeasureSimulated("discovery_restored_to_ready", recovered);
        using (log.Phase(DrillPhase.Verify, "ready again, current-key tokens served, the retired key still refused"))
        {
            (await CheckAsync(replica, SigningConfiguration.HealthCheckName)).ShouldBe(HealthStatus.Healthy);
            (await replica.GetAsync(SearchPath, replica.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await replica.GetAsync(SearchPath, oldKeyToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            metrics.LastSuccess().ShouldNotBeNull().ShouldBeGreaterThan(lastSuccess);
        }

        log.Note("Not driven here: the 10 s fetch deadline and a hung discovery call (SigningReadinessTests covers both). "
            + "The FederationReplicaNotReady alert reads federation_health_check_status{check=\"caller-signing\"}, the status checked above.");
    }

    private static int DiscoveryAttempts(SyntheticIdentityProvider issuer) =>
        issuer.Requests.Count(uri => uri == SyntheticIdentityProvider.MetadataAddress);

    private static int JwksFetches(SyntheticIdentityProvider issuer) => issuer.Requests.Count(uri => uri == issuer.JwksAddress);

    // Moves the host clock in steps, letting the refresh worker run between them, until the condition holds; returns the
    // simulated time that took.
    private static async Task<TimeSpan> AdvanceUntilAsync(
        ManualTimeProvider time, Func<Task<bool>> condition, string what, TimeSpan? step = null, int limitMinutes = 10)
    {
        TimeSpan by = step ?? TimeSpan.FromSeconds(30);
        var simulated = TimeSpan.Zero;
        while (!await condition())
        {
            if (simulated >= TimeSpan.FromMinutes(limitMinutes))
            {
                throw new ShouldAssertException($"After {simulated} of simulated time, still not: {what}.");
            }

            time.Advance(by);
            simulated += by;

            // The worker fetches on its own thread once a timer fires; the next check waits for it.
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return simulated;
    }

    // This replica's caller-signing refresh metrics only: its own meter comes from its own IMeterFactory.
    private sealed class RefreshMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private double _failures;
        private double? _lastSuccess;

        public RefreshMetrics(SearchHost replica)
        {
            object scope = replica.Services.GetRequiredService<IMeterFactory>();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == scope && instrument.Name.StartsWith("federation.caller_signing.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (instrument.Name == "federation.caller_signing.refresh_failures")
                {
                    lock (_listener)
                    {
                        _failures += value;
                    }
                }
            });
            _listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (instrument.Name == "federation.caller_signing.last_success")
                {
                    _lastSuccess = value;
                }
            });
            _listener.Start();
        }

        public double Failures()
        {
            lock (_listener)
            {
                return _failures;
            }
        }

        public double? LastSuccess()
        {
            _lastSuccess = null;
            _listener.RecordObservableInstruments();
            return _lastSuccess;
        }

        public void Dispose() => _listener.Dispose();
    }
}
