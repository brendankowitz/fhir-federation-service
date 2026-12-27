---
title: Observability
description: Distinguish liveness from serving readiness, collect the available federation signals, and verify a deployment without recording patient data.
sidebar_position: 13
---

# Observability

Use three checks for three different questions: **is the process answering, does this replica have the state to serve traffic, and can a caller complete a search?** Neither a green probe nor a successful metadata request answers all three. The [host pipeline][program], [route registrations][routes] and [metadata handler][metadata] implement different checks.

## Probe a replica before putting it in rotation

Start with the [quickstart](quickstart.md). Against each replica, make the following **unauthenticated** requests (example for a local listener):

```sh
curl -si http://localhost:5201/health/live
curl -si http://localhost:5201/health/ready
curl -si http://localhost:5201/metadata
```

| Observation | Interpretation and next check |
| --- | --- |
| Live 200, ready 200, metadata 503 | Possible on the stock, unconfigured host: liveness selects no checks; readiness selects only checks tagged `ready`. With no `Federation:Host`, the search and signing checks are not registered. Confirm effective [binding](binding.md) before declaring this deployment usable. [Program][program] · [registration][routes] · [health tests][health] |
| Live 200, ready 503, metadata 503 | Check `search-capabilities`: a configured host needs a usable published view. With no view a request can fail before either token validation or shard I/O. Check generation publication and current evidence, not just whether a shard URL responds. [Cold-host test][cold] · [publication tests][publication] |
| Live 200, ready 503, metadata 200 | The metadata route can use the view without fresh caller signing configuration. Check `caller-signing`, discovery and key freshness; also inspect other `ready`-tagged checks registered by your host. Do not disable authentication to turn this green. [Metadata][metadata] · [signing readiness tests][signing] |
| All three 200 | Proceed to a synthetic search on an admitted type, with a least-privilege caller and known test data. Run it through the ingress as well as directly. The probes bypass authentication, and metadata does not run the caller's search. [Program][program] · [metadata][metadata] · [authenticated search tests][search-tests] |

Use liveness for process restarts and readiness for traffic selection. Probe per replica so one cold instance does not hide behind a warm one. The HTTP health body is an aggregate (`Healthy`/`Unhealthy` in the cold-host test), not a per-shard diagnostic report. To distinguish failing checks in a custom host, inspect the named entries of `HealthCheckService` internally, as the [cold-host test][cold] does; do not expose identities or backend details on the public probe.

With [stock Redis paging](server-paging.md#configure-stock-redis-paging) enabled, `continuation-redis` writes and reads a short-lived synthetic entry, shortens its expiry and removes it. A Redis outage can therefore give **ready 503, live 200**. After recovery, ready returns 200 when this and all other readiness checks pass. Without the Redis section there is no such check. A healthy probe does not prove that a particular reference still exists. [Readiness operation](../../src/Ignixa.Federation.Api/Continuations/StockRedisReadiness.cs) · [Health routing][program].

## Export metrics

The stock host exports metrics over OTLP **only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set** (the standard OpenTelemetry variables, such as `OTEL_EXPORTER_OTLP_PROTOCOL` and `OTEL_EXPORTER_OTLP_HEADERS`, apply). Without it, nothing is exported and no exporter is created. It sends metrics from exactly four meters: `Ignixa.Federation`, `Microsoft.AspNetCore.Hosting`, `Microsoft.AspNetCore.Server.Kestrel` and `System.Runtime`. It exports **no traces**: ASP.NET Core and `HttpClient` spans carry URL attributes that can hold search values and resource IDs. Exemplars are off, whatever `OTEL_METRICS_EXEMPLAR_FILTER` says. Export runs on the reader's own schedule, so an unreachable or slow collector never delays startup, readiness or a request; a test starts the host against an unreachable collector and checks all three. Shutdown does wait for one last export: against a collector that never answers it took 5.0 to 5.1 s in three local runs (the SDK's own shutdown wait, not `OTEL_EXPORTER_OTLP_TIMEOUT`), so give the replica a termination grace period of at least that on top of draining requests. [Composition][composition] · [metrics tests][metrics-tests] · [decoded export test][export-tests]

The resource carries exactly `service.name` `ignixa-federation`, the release as `service.version`, and a `service.instance.id` generated per process. Of `OTEL_RESOURCE_ATTRIBUTES`, only two attributes are read, each 1 to 64 ASCII letters, digits, `.`, `_` or `-`, or startup fails (without echoing the value): `service.instance.id`, to give a replica a stable name such as its pod name, and `service.namespace`, to name the deployment. Prometheus's receiver makes `job` the namespace and service name (`team-a/ignixa-federation`), or the service name alone without a namespace, and every alert rule is evaluated per `job`. When several deployments share one Prometheus, give each its own `service.namespace`: deployments with the same namespace, or none, are one deployment to the alerts, so a healthy one can hide another with no ready replica. Every other resource attribute, and `OTEL_SERVICE_NAME`, is ignored. Point it at an OpenTelemetry Collector, or straight at Prometheus with its OTLP receiver enabled (`--web.enable-otlp-receiver`). Prometheus accepts only HTTP with protobuf, under `/api/v1/otlp`, so set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` and `OTEL_EXPORTER_OTLP_ENDPOINT=http://<prometheus>:9090/api/v1/otlp`; the exporter appends `/v1/metrics`. With the default gRPC protocol or without that path, every export fails and the alert rules have no data. The [alert rules][alerts] assume Prometheus's OTLP translation: dots become underscores, counters gain `_total`, histograms in seconds gain `_seconds`, each replica is one `instance`, taken from its `service.instance.id`, and each deployment one `job`.

## Know what you can collect

Every label value comes from a closed set: a configured shard alias, a route name, an HTTP status, an issue code the host chose, or a stage, outcome, reason or state name listed below. No label carries a caller identity, resource ID, query text, `ct`, token or backend payload; the [metrics tests][metrics-tests] check what the exporter would send, including the ASP.NET Core instruments.

| Instrument | Labels | Answers |
| --- | --- | --- |
| `federation.shard.calls` (counter) | `shard`, `stage` (`metadata`, `search`, `read`), `outcome` | Is a shard failing, and how? Each attempt sent over the network counts once, so a GET retried after a 503 counts the 503 and the answer. `outcome` is one of `ok`, `timeout`, `throttled` (429), `server_error` (408 or 5xx), `client_error` (another 4xx), `not_found`, `transport`, `malformed` (an unreadable answer, or a success or redirect status that cannot carry one), `auth_failure` (the shard refused the credential), `rejected` (the request's budget stopped reading the answer), `cancelled` or `error`. |
| `federation.shard.calls.unsent` (counter) | `shard`, `stage`, `reason` | Calls none of whose attempts was sent: `circuit_open`, `credential_unavailable` (the credential could not be obtained), `rejected` (a search or backend continuation too large for the shard's limits, or the request's budget), `timeout`, `cancelled` or `error`. They move neither a shard's error ratio nor its latency. |
| `federation.shard.call.duration` (histogram, s) | `shard`, `stage`, `result` (`ok`, `failed`) | Shard latency: each attempt sent, from its own send. Cancelled attempts are left out. |
| `federation.shard.breaker.state` (gauge) | `shard` | Is a breaker open? `0` closed, `1` open, `2` half-open; the worst state across the replica's clients for that alias. |
| `federation.shard.breaker.transitions` (counter) | `shard`, `to` (`open`, `half_open`, `closed`) | Is it re-opening? |
| `federation.requests` (counter) | `route`, `status`, `issue`, `cause` | Error rates by route, status and FHIR issue code. `route` is `search`, `read`, `unqualified_read`, `metadata`, `write` (when writes are enabled), `health`, or `other` for anything else, such as a refusal before routing. Each request is counted once, when its response has been written or aborted. `cause` says how it ended: `completed`; `request_deadline` (the request deadline stopped it; `status` 504 unless another was sent); `transmission_deadline` (the client did not take the response within the [transmission bound](limits.md)); `client_closed` (the client left and neither deadline fired; `status` 499 unless one was sent); or `failed` (an unhandled exception; `status` 500 unless one was sent). The response itself is never changed. |
| `federation.request.duration` (histogram, s) | `route`, `status`, `cause` | Request latency, to the end of the response. |
| `federation.request.shard_calls` (histogram) | `route` | Shard calls charged to one request. |
| `federation.requests.results` (counter) | `route`, `result` | The error-ratio alert's counter. `result` is `ok` (below 500), `server_error` (a 5xx the server caused, a request deadline's 504 included) or `client_caused` (`client_closed` or `transmission_deadline`, whatever the status). Every route and result exists at zero from start, unlike `federation.requests`, whose statuses and issue codes are open-ended. |
| `federation.request.budget_exhausted` (counter) | `kind` (`calls`, `bytes`, `fetches`, `deadline`) | Which budget stops requests. |
| `federation.search.shard_failures` (counter) | `shard`, `reason` (`timeout`, `contract_violation`, `failed`) | Which shard failed a search or read. |
| `federation.search.includes_truncated` (counter) | none | Pages whose includes were cut at the limit. |
| `federation.continuations` (counter) | `store` (`inline`, `cache`), `outcome` | Is paging failing? `store` is the kind the token names (a cached reference counts as `cache` even on a host without a store). `outcome` is `redeemed`, `invalid`, `forbidden`, `gone`, `unavailable`, `timeout` (the request deadline), `cancelled` (the client left) or `failed`, decided when the request ends, with its `cause`. A page the client was too slow to take (`transmission_deadline`) stays `redeemed`: the server produced it, so it isn't a paging failure, and the request counts as `client_caused`. |
| `federation.caller.rejections` (counter) | `reason` | Are callers throttled? See [Limits](limits.md). |
| `federation.health.status` (gauge) | none | Is this replica ready? Its overall readiness, as `/health/ready` answers it: `2` healthy, `1` degraded (still ready), `0` unhealthy. Healthy when no readiness check is registered. |
| `federation.health.check.status` (gauge) | `check` | Why not? `2` healthy, `1` degraded, `0` unhealthy, for each `ready`-tagged check. |
| `federation.request.deadline_callback_faults` (observable counter) | none | Deadline callbacks that threw. Not a count of slow searches or 504s. |

**The readiness gauges lag `/health/ready`.** Only when export is configured, a background publisher runs the `ready`-tagged checks 5 seconds after start and then every 30 seconds, so the gauges are at most one period plus a check's own duration behind the probe. Each run adds that check's own work once per period per replica: four Redis operations for `continuation-redis`, and nothing for the capability, signing and probe checks, which read state already in memory. Without export there is no publisher and no extra work. Degraded keeps a replica ready; the write path will report it when writes are unavailable while reads still work.

**Series budget.** Per replica, with `S` configured shards: `federation.shard.calls` has at most 3 stages × 12 outcomes = `36·S` series and `federation.shard.calls.unsent` 3 stages × 6 reasons = `18·S`; the duration histogram has 3 stages × 2 results = `6·S` series, each with 13 buckets plus sum and count (`90·S` time series); the breaker gauge `S`, transitions `3·S`, and shard failures `3·S`. At 50 shards that is at most 1,800 + 900 + 300 histogram series (4,500 time series) + 50 + 150 + 150. The route-level instruments do not grow with shards: a few routes times the statuses, issue codes and causes the host actually returns; almost every request ends `completed`. `federation.requests.results` has 7 routes × 3 results = 21 series, whatever the shard count. Series appear only for combinations that occur, except for the zeros every alert counts. Every configured shard starts with its breaker's `open` transitions, its `credential_unavailable` unsent calls, and its calls for each stage with every outcome the error-ratio and credential alerts count, at zero: `ok`, `client_error`, `not_found`, `timeout`, `throttled`, `server_error`, `transport`, `malformed` and `auth_failure`, 27 of its 36 call series. Every request route and result, and every continuation store (`inline`, `cache`) with the outcomes the paging alert counts (`redeemed`, `gone`, `unavailable`, `failed`, `timeout`), starts at zero too: 21 + 10 series per replica. Those zeros are sent in one export at startup, in the background and ahead of the periodic export, so a first burst counts in the alerts' `increase()` and `rate()` (a series whose first sample is already 3 has nothing to increase from). That export is best effort: failures that happen before it succeeds (the collector is down, or a burst arrives within the first moments) can still be missed if they stop there, because Prometheus then first observes the series at the burst's value. The rules do not page on a series that appears already raised, which would page falsely after any gap in collection; a failure that continues is counted from its next export.

**A dead replica is not visible at once.** Pushed metrics get no staleness markers: when a replica stops exporting, Prometheus keeps answering with its last values until its lookback window (5 minutes by default) has passed the last sample. A replica exports every `OTEL_METRIC_EXPORT_INTERVAL` (60 s by default). So `FederationNoReadyReplicas` pages for a dead fleet at most about lookback + one export interval + its 1 minute `for` after the last push (about 7 minutes with the defaults), and the loss of one replica out of several is not an alert here at all: watch the replica count where your orchestrator reports it.

The `shard {stage}` activity the shard client starts (tags `federation.shard.alias` and `federation.stage`) is still available to an in-process listener, but the stock exporter does not send it. [Helper][activity]

## Acceptance test for your instrumentation

1. Run a synthetic first page with a known match on a known alias. Check that `federation.requests` counts it under `route="search"` with its status, and that `federation.shard.calls` counts one `ok` call per shard it reached. If a series is missing, check `OTEL_EXPORTER_OTLP_ENDPOINT`, then the collector's receiver and the translation. [Composition][composition] · [budget contract][budget]
2. In staging, withdraw the view, then restore it. Expect live to stay green and new capability-dependent requests to fail without new shard work while cold. Do not demand that an already-running request abandon its captured view. Alert on sustained loss of ready replicas, not on an isolated 503 from a single search. [Cold-host test][cold] · [overlap and recovery tests][publication]
3. Separate failures by HTTP status **and FHIR issue code**, which `federation.requests` carries. For example, trend 400 `too-costly` separately from planner refusals; compare 502 shard failures with 504 timeouts rather than treating both as missed probes. Inspect warning outcome entries separately from HTTP failures for reverse includes. See [Errors](errors.md) and [Limits](limits.md).
4. Inspect a sample of exported telemetry before enabling production traffic. Allowlist route templates, status, bounded stage names and configured aliases. Exclude raw paths with resource IDs, query strings, POST bodies, `ct`, tokens, claims and backend payloads. Apply the same redaction at the ingress, exporter and backend. Do not turn a caller pseudonym into a metric label. [Caller-correlation handling][privacy] · [host JWT log filter][routes] · [Security](security.md)

## Alerts and runbook

[`deploy/observability/alerts.yaml`][alerts] holds Prometheus rules for the instruments above, and [`alerts.test.yaml`][alerts-tests] holds `promtool` unit tests for them, which CI runs. Thresholds marked STARTING in the rules are derived from the synthetic load test, not native backends: tune them on your own traffic. Every ratio alert has a minimum-traffic guard, so a quiet hour does not page.

| Alert | Severity | Fires when | First checks |
| --- | --- | --- | --- |
| `FederationShardBreakerOpen` | page | On one replica, a shard's breaker is not closed **and** opened at least 3 times in 10 minutes, for 2 minutes. | The circuit leaves open only when a call arrives after its 15 s break, and that call is the probe; 3 opens means the trip plus at least two failed probes while callers wanted the shard. Each replica has its own breaker, so opens are counted per replica: one blip trips every replica once without firing. An idle shard can stay open after a blip without firing. Look at `federation.shard.calls` by `outcome` for the alias, then at the shard itself. A caller can also trip it (M-1, [Security](security.md)): look for one route or caller driving timeouts. |
| `FederationShardErrorRatio` | ticket | More than 5% of calls that reached a shard failed (`timeout`, `throttled`, `server_error`, `transport`, `malformed`) over 10 minutes, with at least 100 calls; calls refused before any send are not counted. | `client_error` and `not_found` are answers a caller can provoke, so they count only as traffic; `circuit_open`, `rejected` and `cancelled` never reached the shard. Check the shard's health and its throttling of the federation credential. |
| `FederationShardAuthFailing` | page | At least 3 calls to one shard in 15 minutes whose credential the shard refused (`auth_failure`) or could not be obtained (`credential_unavailable`, an unsent call). | The federation's own backend credential is refused or cannot be obtained; it will not heal itself. Check the [credential binding](binding.md), its expiry and the shard's grant. |
| `FederationNoReadyReplicas` | page | For 1 minute, a deployment (`job`) that exported readiness in the last day has no replica whose `federation.health.status` is healthy or degraded, including when none of its series remain; or no readiness series exists at all. | A dead replica's last value stands until the lookback window passes it (see above), so a dead fleet pages within about 7 minutes with the defaults, not at once. A deployment silent for over a day drops out of the expected set; to page for it indefinitely, add a rule per deployment such as `absent(federation_health_status{job="team-a/ignixa-federation"})`. The rule can't tell a retired deployment from a dead one: retiring a deployment, or changing its `job` (first setting `service.namespace`, or renaming one), pages for the old `job` for up to a day, so silence `job="<old job>"` for a day when you do. Check the orchestrator, then `/health/ready` per replica. |
| `FederationReplicaNotReady` | ticket | One replica has an unhealthy check for 5 minutes. | The `check` label names it: `search-capabilities`, `caller-signing`, `continuation-redis` or a shard-capability check. See the probe table above. |
| `FederationReplicaDegraded` | ticket | One replica has a degraded check for 15 minutes. | The replica still serves. Find the degraded check, for example retained capabilities that could not be refreshed. |
| `FederationContinuationStoreDown` | page | `continuation-redis` is unhealthy on a replica for 5 minutes. | Paging through the stock Redis store fails on that replica. Check Redis reachability and TLS from the replica. [Server paging](server-paging.md) |
| `FederationPagingFailures` | ticket | More than 2% of continuation redemptions end `gone`, `unavailable`, `timeout` or `failed` over 15 minutes, with at least 50. | `invalid`, `forbidden` and `cancelled` are left out: one client sending junk or another caller's `ct`, or disconnecting mid-page, can drive them at will. Check the store, snapshot lifetimes against client paging speed, and shard cursor expiry. [Server paging](server-paging.md) |
| `FederationCallersThrottled` | ticket | More than one per-principal refusal a second, sustained over 10 minutes. | A normal pager never reaches 1,200 a minute. Find the principal at the ingress, then decide whether its limits or its client are wrong. [Limits](limits.md) |
| `FederationReplicaSaturated` | ticket | A replica refuses more than 0.1 requests a second at capacity (16 in flight or 10,000 principals) for 5 minutes. | Add replicas, or look for slow requests holding slots. |
| `FederationErrorRatio` | page | More than 5% of searches and reads end `server_error` in `federation.requests.results` over 10 minutes, with at least 100 requests. Requests the client ended (`client_closed`) or was too slow to take (`transmission_deadline`) are `client_caused` and left out of both sides; a request deadline (504) counts. | The synthetic load test measured 2.6% (16 shards) and 3.1% (50 shards) under injected per-shard failures, so 5% clears that floor. Split by `status` and `issue`, then by `federation.search.shard_failures`. |
| `FederationSearchLatencyP95` | ticket | Successful search p95 is above 300 ms for 15 minutes, with at least 100 searches. | About three times the measured 50-shard p95 (89.5 ms). Check `federation.shard.call.duration` for a slow shard. |
| `FederationDeadlineCallbackFaults` | ticket | Any deadline callback fault in an hour. | Cancellation handling threw; collect logs and report it. |

### Caller-limit refusals

`federation.caller.rejections` counts each refusal once, by `reason`. A refusal spends nothing, holds nothing and never touches a breaker. See [Limits](limits.md) and the design, §10.4.

| `reason` | Answer | Alert | What it means and what to do |
| --- | --- | --- | --- |
| `principal_rate` | 429 `throttled` with `Retry-After` | `FederationCallersThrottled` | One principal used its bucket (default 1,200 a minute, burst 100). A client that honors `Retry-After` recovers by itself. Sustained refusals mean a client that does not back off, or a shared service principal whose callers together need more: fix the client, give its callers their own identities, or raise `RequestsPerMinute` and `Burst`. |
| `principal_concurrency` | 429 `throttled` | `FederationCallersThrottled` | One principal has 4 requests in flight. Look for a client fanning out in parallel, or slow requests: compare `federation.request.duration` and `federation.shard.call.duration`. |
| `process_concurrency` | 503 `transient` | `FederationReplicaSaturated` | The replica has 16 requests in flight across all callers. This is load shedding, not fairness. Add replicas, or find slow shards holding slots. |
| `principal_capacity` | 503 `transient` | `FederationReplicaSaturated` | The replica tracks 10,000 principals, all active or with a spent bucket, so a new one cannot be admitted. Known principals continue. Expect it only from very many distinct identities; check for token churn (a new `oid` per request) before adding replicas. |

Not yet covered, until those components exist: the write ledger, the placement catalog and the evidence store have no instruments or alerts. Write requests are counted under `route="write"`, but no alert covers them while write dispatch is disabled.

[composition]: ../../src/Ignixa.Federation.Api/Diagnostics/FederationMetricsComposition.cs
[metrics-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/FederationMetricsTests.cs
[export-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/FederationMetricsExportTests.cs
[alerts]: ../../deploy/observability/alerts.yaml
[alerts-tests]: ../../deploy/observability/alerts.test.yaml

[program]: ../../src/Ignixa.Federation.Api/Program.cs
[routes]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs
[metadata]: ../../src/Ignixa.Federation.Api/Metadata/MetadataEndpoints.cs
[health]: ../../test/Ignixa.Federation.Tests.Integration/HealthEndpointTests.cs
[cold]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchColdHostTests.cs
[publication]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCapabilityPublicationTests.cs
[signing]: ../../test/Ignixa.Federation.Tests.Integration/Search/SigningReadinessTests.cs
[search-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchTests.cs
[activity]: ../../src/Ignixa.Federation.Shards/Diagnostics/ShardActivity.cs
[budget]: ../../src/Ignixa.Federation.Api/Budgets/RequestBudget.cs
[spec]: ../superpowers/specs/2026-11-19-fhir-federation-service-design.md
[search]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[privacy]: ../guides/CallerCorrelation.md
