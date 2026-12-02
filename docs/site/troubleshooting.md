---
title: Troubleshoot by symptom
description: Check the failing gateway boundary, recover safely, and verify the fix with synthetic searches.
sidebar_position: 15
---

# Troubleshoot by symptom

Start with one replica, a known synthetic query and the route that failed: **first page, `next`, owner read, metadata, or health probe**. Record the HTTP status and FHIR `issue[].code` if present. Leave tokens, complete URLs, patient IDs, request bodies and backend payloads out of incident tickets. A status alone is ambiguous: for example, a 410 on `next` and a 410 on an owner read require different actions. [Search dispatcher][search] · [owner read handler][reads] · [redaction guidance][privacy]

## “The container is healthy, but every search returns 503”

- [ ] Call `/health/live`, `/health/ready` and `/metadata` separately on the affected replica. Both probes green with metadata unavailable? Check that the running process actually received `Federation:Host`. In the unconfigured host, green health does not establish that search was configured. Compare with the [quickstart](quickstart.md) before debugging a shard. [Startup][program] · [route setup][routes]
- [ ] Live but not ready, and metadata also returns 503? Check whether a **current usable view** was installed. A missing, withdrawn or no-longer-eligible view can refuse requests before authentication or any backend connection. In manual publication mode, verify that the host supplied the transport and that publication succeeded. In `PrototypeCatalog` mode the stock host composes the transport and admission source itself; a cold host there means admission has not succeeded. Check that every owner is reachable with its configured credential, advertises its pinned profile's software, and passes the admission probes. Adding URLs alone does not install these components. [Registration][routes] · [publication tests][publication] · [cold-host tests][cold] · [catalog backend tests][catalog]
- [ ] Metadata succeeds but protected routes return a signing-unavailable outcome? Check authority reachability from the replica, discovery issuer and signing-key availability. Restore discovery and wait for fresh keys; do not disable token validation or restart healthy replicas to chase a readiness failure. Confirm with a protected synthetic search, not just metadata. [Signing recovery tests][signing] · [authentication](authentication.md)

If the process **never starts**, compare [binding](binding.md) and [configuration](https://brendankowitz.github.io/fhir-federation-service/configuration/) with the settings actually supplied. Distinguish invalid mode, missing required service and invalid options when constructing a warm view from an intentionally cold host. Restart with corrected settings rather than assuming a later publication rereads startup settings. [Route composition][routes] · [publication and settings tests][publication]

## “Metadata works; the same caller gets 401 or 403”

- [ ] First distinguish a **gateway route** from a direct URL on a shard. On a gateway search, 401 `login` is a bearer authentication failure. Check token issuer, audience, validity interval and signing keys using approved tooling; never paste the token into a ticket. On a direct shard link, use credentials intended for that shard, not the federation token. [Authorization tests][auth] · [signing tests][signing] · [credential boundaries](security.md)
- [ ] For 403, confirm the caller's configured role/type grants and required scopes. Test an ordinary search of a granted type first; then add the chain or reverse chain. Authorization for the primary type alone does not authorize the witness type. Do not solve a 403 by increasing backend service-account privileges. [Authorization tests][auth] · [search dispatch][search]
- [ ] If only `next` fails, compare the validated caller and roles with those on page one. Retry with the intended caller and current grants, not a token copied from another session. [Replay tests][replay]

## “A basic search works, but my filter, count or sort doesn't”

- [ ] Separate **400 `invalid`**, **400 `not-supported`**, **400 `too-costly`** and **501 `not-supported`** before changing configuration. With synthetic values, start with an admitted type and add one occurrence at a time. Check encoding, repetition and modifiers; don't remove a production predicate and present the result as equivalent. [Search handler][search] · [failure tests][failure]
- [ ] For an unsupported shape, compare the current metadata and the [support matrix](status.md). A planner refusal for lack of proof is different from a valid plan with no HTTP executor. For example, a sort beside an include is refused even when every owner certifies the sort. Exact count requires its own proof and shard count dialects. A paged `_total=accurate` or `_total=estimate` needs the same proof and dialects and is served only on an ordinary unsorted search; with a sort, chain, `_has`, `_include` or `_revinclude` it is still a valid plan with no HTTP executor (501). [Dispatcher][search] · [count tests][count] · [paged-total tests][paged-total]
- [ ] For 413/414/415, check the request at ingress **and** the gateway. For an initial search, try a UTF-8 form POST to `/{type}/_search`; sending JSON is not a workaround. Never convert an opaque next link into a POST. [Ingress cases][failure] · [continuation tests][replay]

## “The first page worked, then paging broke”

| Symptom | Check in order |
| --- | --- |
| 400 on the next GET | Follow the returned link unchanged: same type, `ct` only. If failures follow replica turnover rather than a particular client, test issuance on A and redemption on B. Check shared Data Protection keys and application name before changing JWT settings. A cached reference sent to an older or no-store receiver gets 400 even with the right keys; check the serving pool. [Route registration][routes] · [replay tests][replay] · [server paging](server-paging.md) |
| 403 on `next` | Check identity, roles and grants; decryption alone does not authorize replay. [Replay tests][replay] |
| 410 `not-found` on `next` | Restart the original search. Check age against both token lifetimes, relevant definition changes, and a missing replay anchor. For a cached reference, check that the replicas use the same store and that the entry wasn't evicted or expired, including after predecessor shortening. Save neither shard cursors nor offsets as substitutes. [Continuation tests][replay] · [lifetime tests][lifetime] |
| 503 `transient`: cannot link next page | The gateway withholds the whole page, not just `next`. On a no-store host, check whether the next state exceeds the inline budget. With or without Redis, the next URL must fit query and request-line limits. Reproduce with fewer synthetic predicates or streams. [Dispatcher][search] · [failure tests][failure] |
| 503 `transient`: continuation store unavailable | An unconfirmed store operation is not a 410 miss. Check `continuation-redis` readiness, TLS trust, credentials and supported topology on the affected replica. After recovery, retry a still-valid link unchanged. [Stock Redis paging](server-paging.md#configure-stock-redis-paging) |
| 500 `exception`: continuation storage limit | In the cache-enabled composition the next state exceeds the cached envelope limit. Narrow the search or its rewrites; the error is not an empty final page. [Limits and budgets](limits.md) |
| 501 on a first page with `_total=accurate` or `_total=estimate`, or 410 `not-found` or 400 `invalid` on its `next`, around a rollout or rollback | A replica that predates paged-total support answers the first page with 501, and an inline `next` link it can open with 410 and no owner call; a cached `r1.` link sent to a replica with no store is 400 `invalid`. Upgrade every replica that can receive a `next` GET, with the same certified configuration, dialect map, key ring and store, before any replica admits paged-total searches. On rollback, stop admitting paged-total first pages and keep upgraded receivers until outstanding links expire (`AbsoluteLifetime`, 60 minutes by default), or have clients restart. Ordinary links without a total are unaffected. A 410 on an upgraded replica can also mean the exact-count proof was withdrawn or an owner no longer accepts its saved cursor; restart the search. [Paged-total tests][paged-total] · [server paging](server-paging.md) |
| `total` differs from page to page | Expected. Every page, including a continued or replayed one, counts every owner again when it is served, so the total is not a snapshot and need not equal the entries the client receives. Do not use it to detect lost entries; restart the search for a fresh count. [Paged-total tests][paged-total] |

Confirm recovery by following two successive pages across replicas. See [server paging](server-paging.md) before rotating keys or changing token sizes.

## “Search times out, costs too much, or names a failing shard”

- [ ] **400 `too-costly`:** separate work from time. Compare granted attempts (including retries and backend next follows), consumed bytes, and chain expansion with the relevant [limit](limits.md). A small `_count` is not a ceiling on witness discovery or backend response size. Narrow the synthetic query before considering a global increase. [Request budget][budget] · [dispatcher][search]
- [ ] **502, 400 `too-costly` or 504 on a search with `_total=accurate` or `_total=estimate` that succeeds without `_total`:** every page counts every owner first, within the same request budget, and returns no page if any count fails. Compare the same synthetic search with and without the total. A 502 means an owner's count failed or reported no total, so check that owner's count with its certified dialect; `too-costly` means the extra count call per owner or the count response bytes no longer fit the [limits](limits.md); 504 means the deadline expired. Fix the owner or budget, or drop the total and use a separate count-only query where that is certified. [Paged-total tests][paged-total] · [dispatcher][search]
- [ ] **504 `timeout`:** compare request duration with the overall deadline, then inspect time spent in individual calls and subqueries. `The search did not complete in time.` names no owner: it is the request deadline, a forward-chain sub-query deadline, or a reverse-chain sub-query deadline that expired while no owner's witness scan was running. `Shard {alias} did not respond in time.` is that needed owner's call deadline (`Federation:Timeouts:BackendCall`), or a reverse-chain (`_has`) sub-query deadline (`Federation:Timeouts:ChainSubquery`) that expired during that owner's witness scan. The call deadline also covers credential acquisition, so `did not respond in time` can also mean a credential that did not arrive within `BackendCall`, with nothing sent on that call; this is the common case for a slow credential (for example with `AzureShardCredentialProvider`). `Shard {alias} could not be authorized in time.` appears only when the credential provider reports its own timeout, before that call sent any request. In either credential case, earlier calls in the same search, such as backend `next` follows, may already have reached that owner. For both, check the identity platform and secret store the binding uses, not the owner. Verify cancellation and retry behavior in your binding. Increasing the request deadline will not correct a shard that refuses a supported predicate. [Budget][budget] · [failure tests][failure] · [owner status tests][owner-status] · [reverse-chain deadline tests][reverse-fanout]
- [ ] **503 `transient` naming a shard:** that needed owner's circuit breaker is open after recent failures and refused this attempt without sending it; earlier attempts, such as the failure that opened the circuit, may already have reached the owner. Check the owner's health and recent errors, then retry with backoff; waiting alone does not repair a failing owner. [Owner status tests][owner-status]
- [ ] **502 `exception`:** isolate the named alias if available; check the binding's service credential (a refused or unusable credential is 502; the credential provider's own timeout is 504; other credential failures, including most secret-store errors, are 502), response identity/shape, paging link and strict-search contract using synthetic data. For an owner read also check for a mismatched returned key. A necessary backend failure fails the operation; do not turn it into an empty or partial success. Restore and retest that owner before returning it to service. [Failure tests][failure] · [read failure tests][read-tests] · [owner status tests][owner-status] · [shard certification](shards.md)

## “An entry is missing, duplicated, or unreadable”

- [ ] Inspect `entry.search.mode` before counting results: a reverse include can contribute `include` entries or a warning `outcome`. Suppression for a denied include type is different from truncation at the include cap. Do not widen grants merely to eliminate a warning. [Reverse-include tests][includes]
- [ ] Compare **owner plus type plus ID**, not bare IDs. Follow the Bundle's entry links; a bare `/{type}/{id}` read is deliberately ambiguous. For a qualified 404 check the read binding, type, selected alias and actual owner record. A 410 `deleted` on a read is not token expiry. Do not probe other owners for the same ID. [Read dispatch][reads] · [search response tests][bundle]
- [ ] For intermittent behavior at rollout, compare the affected replicas' view, public base, grants, signing readiness and continuation keys. A request already in flight may finish on its captured generation after withdrawal; a new request must observe the new state. Verify with a fresh synthetic request before declaring a stale-view incident. [Publication tests][publication] · [replay tests][replay]

For escalation, attach the revision, replica, time window, route template, status/issue code, affected alias if disclosed, the three probe results, and whether the same synthetic request succeeds on a second replica. Include sanitized counts and durations rather than a raw trace. See [observability](observability.md) for which signals require host instrumentation and [errors](errors.md) for the full response map.

[program]: ../../src/Ignixa.Federation.Api/Program.cs
[routes]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs
[search]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[reads]: ../../src/Ignixa.Federation.Api/Reads/ProxiedReads.cs
[budget]: ../../src/Ignixa.Federation.Api/Budgets/RequestBudget.cs
[cold]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchColdHostTests.cs
[publication]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCapabilityPublicationTests.cs
[signing]: ../../test/Ignixa.Federation.Tests.Integration/Search/SigningReadinessTests.cs
[auth]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchAuthorizationTests.cs
[replay]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchContinuationTests.cs
[lifetime]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/ContinuationLifetimeTests.cs
[failure]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchFailureTests.cs
[count]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCountTests.cs
[paged-total]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchPagedTotalTests.cs
[read-tests]: ../../test/Ignixa.Federation.Tests.Integration/Reads/ProxiedReadFailureTests.cs
[catalog]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrototypeCatalogBackendTests.cs
[owner-status]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrototypeCatalogFailureStatusTests.cs
[reverse-fanout]: ../../test/Ignixa.Federation.Core.UnitTests/Execution/ReverseChains/ReverseChainFanOutTests.cs
[includes]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchRevIncludeTests.cs
[bundle]: ../../test/Ignixa.Federation.Tests.Integration/Responses/SearchsetResponseTests.cs
[privacy]: ../guides/CallerCorrelation.md
