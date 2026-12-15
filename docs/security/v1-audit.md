# Ignixa Federation v1 security audit

| | |
| --- | --- |
| Revision audited | `09b0dc3` (`origin/main`, clean worktree) |
| Date | 2026-12-15 |
| Scope | `src/`, `samples/`, `deploy/`, `.github/`, build inputs (`Directory.*.props`, `nuget.config`, `global.json`), `docs/site` build tooling |
| Method | Full source-first audit using the security-audit workflow. The ledger had 24 coverage units. Two hunter waves ran, followed by a post-wave coverage critic, a separate final-clean critic, and independent verification of the candidate and of the final record. |
| Behaviour authority | [Design spec](../superpowers/specs/2026-11-19-fhir-federation-service-design.md) §2 anti-goals, §7.4, §7.8, §8, §10 and §11 |

## Result

| ID | Severity | Title | Status |
| --- | --- | --- | --- |
| M-1 | **Medium** | One authenticated caller can open a shard's shared circuit breaker and deny that shard to every caller | **Partly fixed, remainder accepted.** The cheap hold-open path is fixed test-first: a probe that proves nothing no longer extends the break. The initial trip caused by timeouts or 429s is an accepted v1 risk (owner-proxy decision). It is documented in spec §8, the [security guide](../site/security.md#limit-each-caller-at-ingress) and the [limits guide](../site/limits.md), and a v2 backlog item is recorded. |

The audit found **no Critical or High findings**, and no Low finding passed the evidence gate. The 27 hardening observations listed below are not findings, because none has a demonstrated affected principal or crossed boundary. They are recorded so they can be picked up as separate changes.

### Anti-goals and §10 controls

| Control (spec) | Verdict | Strongest control in source |
| --- | --- | --- |
| Confused deputy: the service credential never lets a caller read a type its role forbids (§2, §10.1) | Holds at every stage | `CallerAccess.Evaluate`/`CanRead` ([CallerAccess.cs:70](../../src/Ignixa.Federation.Api/Authorization/CallerAccess.cs)). Grants are checked for the primary type, forward-chain targets and `_has` sources ([PrimarySearch.cs](../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs), in `ServeAsync` and `ContinueAsync`). They are also checked for include and revinclude stages (`ForwardIncludeStage`, `RevIncludeStage.Accepts`), before alias lookup in the proxied read ([ProxiedReads.cs](../../src/Ignixa.Federation.Api/Reads/ProxiedReads.cs)), and on every continuation, which is replanned and rechecked. A proxied-read body must match the requested `resourceType` and `id` (`HttpShardClient.ReadResource`). |
| SMART scopes refused, roles only (§10.1) | Holds | `CallerAccess.CarriesSmartScope` splits `scp` and `scope` on any whitespace and refuses `patient/`, `user/`, `system/` and `launch*`, ignoring case. Roles are matched ordinally. A principal must carry exactly one identity. |
| Caller JWT validation | Holds | [FederationCallerAuthentication.cs:44-69](../../src/Ignixa.Federation.Api/Authentication/FederationCallerAuthentication.cs) uses an exact issuer validator and a single audience with no trailing-slash equivalence. It requires signed tokens and a valid lifetime, allows 1 minute of skew, and disables inbound claim mapping. [SigningConfiguration.cs](../../src/Ignixa.Federation.Api/Authentication/SigningConfiguration.cs) pins discovery to the configured authority and issuer, accepts only asymmetric keys, and refreshes at most once per 30 s on a key miss. |
| Backend credentials go only to their own shard, and redirects are not followed (§2, §10.2) | Holds | Every request URI is built from the selected shard's `CanonicalBaseUrl` ([HttpShardClient.cs](../../src/Ignixa.Federation.Shards/Http/HttpShardClient.cs), metadata, read and search paths). A `next` link is reduced to a query only after an exact own-origin and base-path match ([LinkResolver.cs](../../src/Ignixa.Federation.Shards/Http/LinkResolver.cs)). The handler sets `AllowAutoRedirect=false` and uses no cookies and no pre-authentication. A 3xx response is a shard failure. Each token's scope is the shard's own `Resource`. The registry rejects shared or nested bases across shards ([ShardRegistry.cs](../../src/Ignixa.Federation.Core/Shards/ShardRegistry.cs)). |
| SSRF through shard-returned links or references | Holds | [ReferenceClassifier.cs](../../src/Ignixa.Federation.Core/Search/ReferenceClassifier.cs) returns only a `ResourceKey`, never a URL. It accepts https only, rejects userinfo and `%` in the authority, matches on segment boundaries, and validates type and id with regexes. `entry.fullUrl` and shard `self` links are never requested. CapabilityStatement URLs are never fetched. |
| Continuation integrity, replay, expiry and key ring (§7.4) | Holds | Each token kind has its own Data Protection purpose, and cached values add a per-handle subpurpose ([ContinuationProtector.cs](../../src/Ignixa.Federation.Api/Continuations/ContinuationProtector.cs), [ContinuationTokenService.cs](../../src/Ignixa.Federation.Api/Continuations/ContinuationTokenService.cs)). The binding covers issuer, subject, oid or client id, and the sorted roles, and is compared in fixed time ([ContinuationBinding.cs](../../src/Ignixa.Federation.Api/Continuations/ContinuationBinding.cs)). Sliding and absolute deadlines live inside the authenticated envelope. Redemption checks the route type and replans the query, and the saved streams must equal the replanned ones. The snapshot codecs bound every count by the bytes that remain. |
| Redis store trust | Holds | Each handle is 32 bytes from a CSPRNG, and its key is a SHA-256 hash. Stored values are protected and bound to the handle and the caller. The connection uses TLS to the pinned endpoint and checks for `-NOAUTH` before sending `AUTH`. The password comes from an environment variable ([StockRedisContinuations.cs](../../src/Ignixa.Federation.Api/Continuations/StockRedisContinuations.cs), [StockRedisTlsEndpoint.cs](../../src/Ignixa.Federation.Api/Continuations/StockRedisTlsEndpoint.cs)). A party that can write to Redis can delete entries, which gives 410, but cannot forge or move state. |
| Unbounded work, memory or cost from one request (§2, §7.8) | Holds per request; see M-1 for the cross-caller case | [RequestBudget.cs](../../src/Ignixa.Federation.Api/Budgets/RequestBudget.cs) charges every physical attempt, including retries, and every response chunk as it streams. Decompression is disabled. Authentication happens before the body is read, before `ct` is unprotected, and before any Redis or shard work. Inbound queries are capped at 8 KiB and bodies at 32 KiB. Chain, row, include and alternatives caps are checked before sending. Cyclic `next` links are detected across continuations. |
| Injection through parameter rewriting | Holds | [SearchQuery.cs](../../src/Ignixa.Federation.Core/Search/SearchQuery.cs) accepts visible ASCII only and decodes once as strict UTF-8. Controls are classified on the decoded key ([SearchPlanner.cs](../../src/Ignixa.Federation.Core/Search/SearchPlanner.cs)). Every generated value is percent-encoded ([QueryRewriter.cs](../../src/Ignixa.Federation.Core/Search/QueryRewriter.cs)). Ids that come from shards must match `[A-Za-z0-9\-.]{1,64}`. [QueryText.cs](../../src/Ignixa.Federation.Shards/Http/QueryText.cs) rechecks that the text is wire-safe before sending. |
| Response shaping and cross-shard leakage (§10.3, §11) | Holds | Attribution comes from the registry entry for the shard that answered, never from `fullUrl` or resource content ([Searchset.cs](../../src/Ignixa.Federation.Shards/Http/Searchset.cs), [SearchsetResponse.cs](../../src/Ignixa.Federation.Api/Responses/SearchsetResponse.cs)). Outcome texts are fixed and name only the alias. Links are built from `PublicBaseUrl`, never from `Host` or `X-Forwarded-*`. The only response headers set are `Content-Location`, built from validated parts, and `Allow`. |
| PHI and secrets kept out of logs and traces (§10.3) | Holds | Activity tags carry only the alias, stage and enum values. Logger templates contain no ids, names or query text. JwtBearer logging is filtered out, with `SaveToken=false` and `IncludeErrorDetails=false`. Baggage and caller headers are withheld from shards ([TraceContextOnlyPropagator.cs](../../src/Ignixa.Federation.Shards/Http/TraceContextOnlyPropagator.cs)). Exceptions are rethrown without the inner exception or message. |
| Read-only (§2, §5) | Holds | The gateway sends shards only four kinds of request: GET search, GET read, POST `{type}/_search`, and GET `/metadata` for capability refresh. It honours no method override. The refusal middleware and the route constraints share the same parsers ([UnsupportedInteractions.cs](../../src/Ignixa.Federation.Api/Search/UnsupportedInteractions.cs)). |
| One shard poisoning certification for others | Holds | The published view is the intersection across all shards ([SearchCapabilities.cs](../../src/Ignixa.Federation.Core/Search/SearchCapabilities.cs)). Each shard's proofs are bound to its own evidence. `/metadata` writes the spec's definitions, never text a shard supplied. Probe and witness budgets are fixed. The operator pins each profile, so a shard's advertised software identity can only cause a refusal. |
| Supply chain and CI | Holds | Workflows run only on `pull_request`, `push` and `workflow_dispatch`, never on `pull_request_target`. They have `contents: read` permission, set `persist-credentials: false`, and pin actions by SHA. Pages deploys only from main. `nuget.config` clears sources and maps `*` to nuget.org. Package versions are exact. NuGet audit runs with `all`/`low`, and warnings are errors. The docs build runs `npm ci` from the lockfile. |
| Container and deploy | Holds | The image uses a multi-stage build and runs as the non-root `USER $APP_UID`. Compose binds only to `127.0.0.1`. The compose placeholder `http://` shard bases cannot carry credentials, because `ShardBaseUrl.Canonicalize` rejects any base that is not HTTPS. |

## M-1: shared circuit breaker can be held open by one caller (Medium; hold-open fixed, trip accepted)

**Fingerprint:** `shards/http/shardresilience:caller-attributable-timeouts-open-shared-breaker`

**Root cause.** Each shard has a single `ShardResilience`, and every caller and request shares it. The `MultiShardHttpClient` singleton ([ShardCapabilityRefreshExtensions.cs:62](../../src/Ignixa.Federation.Shards/Capabilities/Refresh/ShardCapabilityRefreshExtensions.cs)) creates one `HttpShardClient` per shard. Searches ([HttpShardClientFactory.cs:23](../../src/Ignixa.Federation.Api/Search/HttpShardClientFactory.cs)) and proxied reads ([HttpShardReadBinding.cs:26](../../src/Ignixa.Federation.Api/Reads/HttpShardReadBinding.cs)) both reach that client through `ForRequest` views. The gateway has no per-principal rate or concurrency limit; `MaxParallelBackendCalls` applies only within one request.

The breaker counts `ShardFault.TimedOut` and `Transient` as backend failures, whichever caller caused them ([ShardResilience.cs:112-113](../../src/Ignixa.Federation.Shards/Http/ShardResilience.cs)). `Transient` covers 408, 429 and 5xx, classified at [HttpShardClient.cs:997](../../src/Ignixa.Federation.Shards/Http/HttpShardClient.cs). A per-call deadline expiry is raised at [HttpShardClient.cs:825](../../src/Ignixa.Federation.Shards/Http/HttpShardClient.cs). The circuit opens when a 30 s window holds at least 5 attempts and at least half of them failed. It then stays open for 15 s ([ShardResilience.cs:42-50](../../src/Ignixa.Federation.Shards/Http/ShardResilience.cs)).

The first attempt after the break becomes the half-open probe, whoever sends it ([ShardResilience.cs:151](../../src/Ignixa.Federation.Shards/Http/ShardResilience.cs)). At `09b0dc3`, **any** probe that ended without an answer reopened the circuit for another full 15 s. That included a probe whose caller cancelled or disconnected (the budget token is linked to `HttpContext.RequestAborted`), and a probe that the request's meter or the credential provider refused before sending. Tests `AProbeTheCallerCancels_ProvesNothing_AndLeavesTheCircuitOpen` and `AProbeTheMeterRefuses_ProvesNothing_AndLeavesTheCircuitOpen` pinned this.

**Exploit path at `09b0dc3`.**
1. The attacker is an authenticated caller with a role for any type the target shard serves.
2. *Trip:* the circuit must first open. The attacker can cause this by sending about 5 admitted searches that outlast `Federation:Timeouts:BackendCall` (10 s by default). Sending enough volume that the shard throttles the gateway's single credential with 429 also works. So does any genuine short failure of the shard.
3. For 15 s, every caller's search or read that needs that shard fails at once with 503.
4. *Hold:* when the break expires, the attacker sends any search and disconnects at once. Attempts rejected while the circuit is open cost almost nothing, so the attacker can win the race for the probe. The cancelled probe proves nothing, yet it reopened the circuit for another 15 s. Repeating this kept the shard unavailable to every caller indefinitely. It worked whatever the shard's latency and whatever `BackendCall` was set to.

**Impact.** One shard is unavailable to all callers. Responses stay fail-closed (503). No data is disclosed and no integrity is lost.

**Evidence.** `HttpShardClientBreakerTests.Timeouts_CountAgainstTheBackend` ([HttpShardClientBreakerTests.cs:69](../../test/Ignixa.Federation.Shards.UnitTests/Http/HttpShardClientBreakerTests.cs)) shows the trip: after 5 timed-out searches, the next unrelated search is rejected with `CircuitOpen` and is not sent. The two pinned tests above showed the hold at `09b0dc3`. An independent verifier confirmed the trace and that the breaker is shared across the whole process. The scoped review identified the hold-open path through cancelled probes.

**Severity.** Likelihood is medium. The attacker must be authenticated. The trip needs a shard that is slow or that throttles, or a genuine shard fault. Before the fix, the hold needed no special conditions. Impact is medium: one shard becomes unavailable to all callers, with no data exposure. Overall severity is **Medium**.

**Fix (hold-open), applied test-first.** In `HalfOpen`, a probe now reopens the circuit for `BreakDuration` only when its failure counts against the backend: a timeout, a transient status, or a wire fault. A probe that proves nothing still does not close the circuit. Such a probe was cancelled, or refused by the meter or the credential provider. It now re-arms the probe, so the next attempt from any caller becomes the single probe ([ShardResilience.cs:181-192](../../src/Ignixa.Federation.Shards/Http/ShardResilience.cs)). Only one probe is admitted at a time, and a failing shard still fails fast. Five regression tests in [HttpShardClientBreakerTests.cs](../../test/Ignixa.Federation.Shards.UnitTests/Http/HttpShardClientBreakerTests.cs) failed before the fix and pass after it:

- `AProbeTheCallerCancels_ProvesNothing_AndTheNextAttemptIsTheOnlyProbe`, which also checks that a second attempt still fails fast while the re-armed probe is in flight;
- `AProbeTheMeterRefuses_ProvesNothing_AndTheNextAttemptIsTheProbe`;
- `AProbeWhoseCredentialFails_ProvesNothing_AndTheNextAttemptIsTheProbe`;
- `ShardCallExceptionThrownByTheMeter_KeepsItsIdentityAndProvesNothingToAProbe`;
- `BrokenCircuitExceptionThrownByTheMeterDuringAProbe_KeepsItsIdentity`.

`AFailedProbe_ReopensTheCircuitForAnotherBreakPeriod` is unchanged and still passes.

**Decision (trip), accepted.** Stopping callers from tripping the breaker would change the semantics of spec §8. The owner's proxy (Astra) chose option A: **accept for v1 and document**. Timeouts and 429 still count, because they keep fast-fail protection for shards that really are hung or overloaded. Astra also approved the hold-open fix above. Operators must enforce per-principal rate and concurrency limits at ingress, and keep `BackendCall` tuned to reduce the chance of a timeout trip.

- Spec §8 has a new paragraph, "Shared breaker (accepted v1 risk)".
- [docs/site/security.md § Limit each caller at ingress](../site/security.md#limit-each-caller-at-ingress) is new, and [docs/site/limits.md](../site/limits.md) has a new bullet, "Across callers".
- **v2 backlog:** built-in rate and concurrency limits keyed on issuer and subject, tests of availability across callers, and an evaluation of recovery probes that the gateway owns.

These options were considered for the trip and not taken in v1:

| Option | Why not in v1 |
| --- | --- |
| B: built-in per-principal limiter | Raises the attacker's cost but does not stop abuse from many principals. Needs a moderate change to code, spec and docs. |
| C: stop counting timeouts and 429 | A shard that is genuinely hung would never fail fast, so every caller would wait out the full deadline. This weakens §8. |
| D: probe owned by the gateway | The re-arm fix already removes the attacker's hold. A gateway-owned probe would not prevent the trip. |

## Hardening observations (not findings)

None of these meets the evidence gate, because none has a demonstrated affected principal or boundary violation. They are listed in priority order.

| # | Area | Observation | Location | Suggested change |
| --- | --- | --- | --- | --- |
| 1 | Availability | An unclassified exception from capability admission faults `CapabilityPublicationWorker`. Because `BackgroundServiceExceptionBehavior` defaults to `StopHost`, the gateway's uptime depends on every shard-data path being classified. The one candidate path found was disproved. | `src/Ignixa.Federation.Api/Search/CapabilityPublicationWorker.cs:94-106` | Treat any exception other than cancellation as a refusal and stay cold, or add a test that pins the current behaviour. |
| 2 | Credentials | The registry accepts two shards that share one `Auth.Resource` (audience). A token issued for shard A is then also valid at shard B. Only operator configuration can cause this. | `src/Ignixa.Federation.Core/Shards/ShardAuth.cs:46-58`, `ShardRegistry.cs:231-260` | Reject duplicate audiences, or document that each shard needs its own. |
| 3 | Key ring | The stock host sets only the Data Protection application name, with no configuration for key persistence or at-rest protection. The docs require operators to persist and protect the key ring but offer no supported setting for it. | `src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs:54` | Add a `Federation:DataProtection` setting for a key directory and key wrapping, and fail readiness when several replicas run without one. |
| 4 | Capacity | There is no process-wide concurrency gate. Each request can buffer up to `MaxResponseBytes` (64 MiB), so memory grows linearly with the number of concurrent authorised requests. This is related to M-1. | `src/Ignixa.Federation.Core/Configuration/LimitOptions.cs:25-28`, `HttpShardClient.cs:1014` | Limit at ingress (see M-1), and add a built-in limiter in v2. |
| 5 | JWT | `ValidAlgorithms` and `ValidTypes` are not pinned. The key filter already excludes symmetric keys. | `src/Ignixa.Federation.Api/Authentication/FederationCallerAuthentication.cs:61-69` | Pin `RS256` and `ES256`, and the access-token `typ`. |
| 6 | JWT | RSA keys of 1024 bits and longer are accepted. | `src/Ignixa.Federation.Api/Authentication/SigningConfiguration.cs:150` | Require at least 2048 bits. |
| 7 | AuthN pipeline | Because only one scheme is registered, it becomes the default, and `UseAuthentication` runs JWT validation on anonymous routes too. Authorization is not affected, because each endpoint authenticates its explicit scheme. | `src/Ignixa.Federation.Api/Program.cs:67` | Suppress the automatic default scheme. |
| 8 | Proxied read | `entry.Key.Equals(key)` is always true. The real identity check happens in the transport. | `src/Ignixa.Federation.Api/Reads/ProxiedReads.cs:200`, `HttpShardClient.cs:494-495` | Carry the identity the transport verified up to this check, or document and test the dependency. |
| 9 | Caching | Responses that can carry PHI are sent without `Cache-Control: no-store`. | `src/Ignixa.Federation.Api/Responses/SearchsetResponse.cs`, `Reads/ProxiedReads.cs:240` | Add `no-store`. |
| 10 | Disclosure | For a POST `_search`, the `self` link carries the predicates from the form body. It goes only to the same caller. | `src/Ignixa.Federation.Api/Search/PrimarySearch.cs` (self link) | Consider leaving body predicates out of `self`. |
| 11 | Logging | The default log level is Information. If an operator lowers the `Microsoft.AspNetCore` category to Information, request lines that carry PHI predicates and `ct` values would be logged. | `src/Ignixa.Federation.Api/appsettings.json` | Document this in `docs/site/security.md`. |
| 12 | Query text | A raw `;` inside a kept predicate is forwarded as is, so a shard whose parser splits on `;` would see an extra parameter. The effect stays within the caller's own type. | `src/Ignixa.Federation.Core/Search/SearchQuery.cs:16`, `QueryRewriter.cs:82-86` | Percent-encode `;`, or make "no `;` separator" a backend admission requirement. |
| 13 | Query text | A raw `+` inside a kept predicate is forwarded as is, so a shard that decodes by RFC 3986 rules reads it differently. Only the same caller's own predicate is affected. | `src/Ignixa.Federation.Core/Search/SearchQuery.cs:144` | Re-encode kept predicates with `QueryRewriter.Encode`. |
| 14 | Pre-auth work | Every anonymous `/health/ready` request runs 4 Redis operations on the shared multiplexer. | `src/Ignixa.Federation.Api/Continuations/StockRedisReadiness.cs:15-18` | Cache the result briefly, or restrict the probe paths at ingress. |
| 15 | Pre-auth work | Search and read routes create a budget timer and a linked CTS before authentication. The cost is constant. | `src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs:135` | Rate-limit at ingress. |
| 16 | Refusals | The refusal exemption matches any path under `/health/live` or `/health/ready`, but the health checks match exact paths. So `/Health/live/_history` returns 404 instead of 501. This is cosmetic. | `src/Ignixa.Federation.Api/Search/UnsupportedInteractions.cs:60-61` | Match the exact paths. |
| 17 | Tracing | A caller-chosen `traceparent` and `tracestate` are forwarded to every shard. | `src/Ignixa.Federation.Shards/Http/TraceContextOnlyPropagator.cs:21-30` | Consider starting a new trace at the gateway. |
| 18 | Secrets | The reparse-point check on a mounted secret is a time-of-check to time-of-use race. The code documents it as best effort. | `src/Ignixa.Federation.Shards/Credentials/MountedShardSecretResolver.cs:142-153` | Open the file without following links and check the opened handle. |
| 19 | Codec | `ReadRequest` does not bound the per-request count itself. It relies on the bytes being authenticated and on the stream-equality check. | `src/Ignixa.Federation.Api/Continuations/SnapshotPayloadReader.cs:58-61` | Add a local check that the count is positive. |
| 20 | Codec | The unsorted anchor key is not checked against the continuation's shard and type in this code. | `src/Ignixa.Federation.Api/Continuations/UnsortedContinuationSnapshot.cs:61-74` | Check it in the constructor. |
| 21 | Correctness | A forward include sends an unsplit `_id` list when the owner has no `MaxTokenAlternatives` entry. Spec §7.5 says a shard that does not prove token alternatives gets no list of two or more values. The planner gate for this was not traced. This is a correctness issue, not a security one, because rows are still limited to the requested ids. | `src/Ignixa.Federation.Core/Execution/Includes/ForwardIncludeResolver.cs:386` | Confirm the planner gate, or split the list into single ids. |
| 22 | Budget | Unlike forward chains, reverse-chain witness pages are not charged against a Core payload budget. They are still metered at the transport and capped by row count. | `src/Ignixa.Federation.Core/Execution/ReverseChains/ReverseChainResolver.cs` | Charge them the same way as forward chains. |
| 23 | Capabilities | `IsTokenName` accepts names that start with a digit, and such a name makes the public bridge API throw. No host path calls that API today. | `src/Ignixa.Federation.Shards/Capabilities/CapabilityStatementReader.cs:343` | Align it with `SearchSyntax.IsSearchCode`. |
| 24 | Supply chain | Base images are pinned by tag (`sdk:11.0`, `aspnet:11.0`, `busybox:stable`), not by digest. There are no NuGet lock files. `global.json` sets `rollForward: latestFeature`. `backend-contracts.yml` pins older action versions and a literal SDK version. | `deploy/Dockerfile:3,18`, `deploy/compose.yaml:29,34`, `global.json:4`, `.github/workflows/backend-contracts.yml:41,46` | Pin images by digest, add lock files with `RestoreLockedMode` in CI, and align the workflow with the others. |
| 25 | Container | The container serves plain HTTP on port 8080, so TLS must be terminated at ingress. `.dockerignore` has no secret patterns such as `*.pfx` or `.env`. | `deploy/Dockerfile:26`, `.dockerignore` | Add those exclusions, and document the TLS termination requirement. |
| 26 | Sample client | The CLI sends the same `SHARD_ACCESS_TOKEN` to every `--direct-shard` it is given. `NoRedirects` inspects only the top-level handler. Response bodies are parsed with no size cap. The library API is not affected by any of these. | `samples/Ignixa.Federation.SampleClient/CliApp.cs:139-147`, `FederationClient.cs:177-183`, `ScopedEndpoint.cs:80-90` | Use a token per shard and cap the body size. |
| 27 | Availability | Admission is all or nothing, so one shard that fails a probe leaves the whole federation cold. This is a deliberate design trade-off. | `src/Ignixa.Federation.Shards/Capabilities/Refresh/PrototypeBackendCatalog.cs` | A spec decision; not changed here. |

## Coverage

| Wave | Units | Agents | Result |
| --- | --- | --- | --- |
| 1 | 18 | 7 hunters, one each for: authN and authZ; credentials and SSRF; continuations and Redis; DoS; injection; leakage and logging; supply chain and deploy | 17 covered, 1 candidate |
| Post-wave critic | +6 | 1 | It accepted six gaps: capability certification as a control plane, cross-shard executors, snapshot codecs, anonymous health and metadata, read-only refusal middleware, and the sample client. |
| 2 | 6 | 5 hunters | 6 covered, 0 candidates |
| Final-clean critic | 0 | 1 | `stop: true`, with no missing units or reassignments |
| Verification | 1 candidate | 2 independent verifiers | M-1 confirmed, and the record verified line by line |
| Scoped review of the audit diff | — | 1 reviewer | Found the hold-open path through cancelled probes (now fixed) and corrected the read-only row to include GET `/metadata` |

The coverage claim rests on the 24-unit ledger. This is the first audit run; there is no prior ledger. All checks were source-only, apart from two local results: the existing breaker tests, and the M-1 regression tests. Both were run in the repository suite. The skill's ledger and findings validators need POSIX no-follow file I/O, which this Windows host does not provide. They were therefore run through a read-only file-read shim, with their validation logic unchanged, and both passed (24 coverage units, 1 finding).

These are outside this audit: the deployed ingress, the identity provider's configuration, network egress rules, Redis ACLs, shard-side authorization, and live backend latency. Spec §10.3 requires a separate protected audit sink. The stock host does not install one, and [docs/site/security.md](../site/security.md) already says so.

## Validation

| Run | Command | Result |
| --- | --- | --- |
| Baseline at `09b0dc3` | `dotnet build Ignixa.Federation.slnx -c Release`, then `dotnet test --solution Ignixa.Federation.slnx -c Release --no-build` | Build: 0 warnings, 0 errors. Tests: 6,195 total; 6,171 passed, 24 skipped, 0 failed. |
| M-1 regression, before the fix | `dotnet test --project test/Ignixa.Federation.Shards.UnitTests/Ignixa.Federation.Shards.UnitTests.csproj -c Release --filter-class Ignixa.Federation.Shards.UnitTests.Http.HttpShardClientBreakerTests` | 34 total; 5 failed (the five rewritten probe tests, each rejected with `CircuitOpen`), 29 passed. |
| M-1 regression, after the fix | Same command | 34 total; 34 passed. |
| Audit branch, run 1 | `dotnet build Ignixa.Federation.slnx -c Release`, then `dotnet test --solution Ignixa.Federation.slnx -c Release --no-build` | Build: 0 warnings, 0 errors. Tests: 6,195 total; 6,171 passed, 24 skipped, 0 failed. |
| Audit branch, run 2 | Same commands | Build: 0 errors. Tests: 6,195 total; 6,171 passed, 24 skipped, 0 failed. |

The audit's one runtime change is the hold-open fix in `ShardResilience` for M-1. The documentation and spec edits do not change behaviour.
