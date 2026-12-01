---
title: Search support
description: Which FHIR R4 searches the HTTP gateway executes, which require host bindings, and which exist only in Core or the design.
sidebar_position: 4
---

# Search support

**A valid FHIR search is not necessarily an executable gateway search.** The [planner] validates the request against a particular capability view. The [HTTP dispatcher] then chooses an execution path. The matrix below describes that second step on a **configured, ready host** with the required permissions. It does not mean the stock container can serve every row against a FHIR server.

[PR #17](https://github.com/brendankowitz/fhir-federation-service/pull/17) supplied the API in this checkout. Integration tests compose it with a capability view and scripted shards. The verified HTTPS shard backend from [PR #19](https://github.com/brendankowitz/fhir-federation-service/pull/19) is merged, but the stock executable registers it, with its admission source, only under explicit `Federation:Backend:Mode=PrototypeCatalog`. That opt-in admits owners only against two pinned [prototype profiles][prototype], which allow Patient `_id` and `given` search plus qualified Patient read. Its evidence is offline integration tests with synthetic loopback owners, not a production certification. [Catalog backend][catalog-backend] · [Catalog backend tests][catalog-tests]. See [Operate a gateway](operator.md) for the difference between an unconfigured, cold, and ready host, and [Configuration](https://brendankowitz.github.io/fhir-federation-service/configuration/) for option defaults.

## What can run through the API?

Examples assume the named types, parameters and reference paths are admitted. “Conditional” means an additional service or capability proof is required, not that a client can turn the feature on with a query flag.

| Request | HTTP status of the feature | Evidence and limits |
| --- | --- | --- |
| `GET /Patient?name=Smith` or form `POST /Patient/_search` | Implemented: ordinary unsorted search | Returns a JSON `searchset` in registry order. `_count` sets match page size; absent `_total` or `_total=none` omits `Bundle.total`. POST combines URL occurrences before body occurrences. Only supported predicates, repetitions, alternatives and modifiers pass the planner; it does not silently drop an unknown filter. [Endpoint tests][primary], [predicate tests][predicates]. |
| `GET /Patient?ct=…` | Implemented: inline; cached references with an internal store | Follow the returned URL unchanged with the same caller; `ct` must be the only parameter and the method must be GET, even after form POST. The stock executable issues only inline tokens and has no configurable store or cache readiness check. The cache-enabled route can use a shared store for state above the inline budget. Neither format exposes a shard cursor. See [Paging and continuations](server-paging.md) for limits and failures. [Continuation tests][continuations], [cached HTTP tests][cached-paging], [HTTP dispatcher]. |
| `_count=0` or `_summary=count` with ordinary predicates | Conditional: exact count only | Requires a complete per-shard count dialect map and exact-count evidence for this query. Sums physical owner counts; no entries or next page. If a required shard fails there is no total, not an estimate. [Count tests][count]. |
| `Observation?subject:Patient.name=Smith`, passthrough | Conditional: depth-one forward chain | With operator-asserted local placement and native proof, the dispatcher keeps the chain on the shard request. Requires the target type grant, including on replay. Unsorted pages only; this does not enable chain counts. [Passthrough tests][local-chain]. |
| Same forward chain, distributed | Conditional: **one** distributed forward hop | The configured host supplies a default `IDistributedForwardSearch` that discovers witnesses and builds owner-specific requests; replay uses the saved requests without rediscovering witnesses. Execution still requires per-owner proof for the path and rewrite shape, and read grants for the primary and target types. The pinned Patient-only prototype profiles refuse reference chains before shard search calls. If the binding is removed, an otherwise valid new search returns 501. Can keep ordinary predicates, but not combine this hop with another chain, include, sort, count or paged total. [Distributed endpoint tests][forward], [Core resolver][forward-core]. |
| `Patient?_has:Observation:subject:status=final` | Conditional: depth-one **distributed** reverse chain | Pages owner-specific matches after witness discovery. Multiple `_has` clauses intersect by owner and ID, not ID alone. Requires the witness type grant and an explicit dialect map even for pages that never count. A valid **passthrough** `_has` plan is not executed. [Reverse-chain tests][reverse]. |
| Same distributed `_has` with `_summary=count` or `_count=0` | Conditional: exact reverse-chain count | Resolves witnesses first, then counts on surviving owners within the remaining budget. No witness keys → exact zero; a dangling witness is not itself a match. [Reverse-count tests][reverse-count]. |
| `Patient?_revinclude=Observation:subject` | Conditional: reverse includes for an ordinary unsorted page | The configured host binds a default `IRevIncludePageResolver` (`RevIncludePageResolver`); a host's own registration replaces it. On a page with matches, it searches every registered shard, for each readable include source type, for sources that reference exactly the emitted matches. It matches by owning shard and ID, so two owners' `Patient/42` get their own includes. Every include keeps its own shard identity, unchanged resource JSON and, where reads are eligible, a qualified read link. The binding is not evidence: each owner must certify the include path and lookup form. An include path the view cannot plan is refused with 400 `not-supported` before the resolver check. With a resolver bound, a returned match with no usable certified lookup form gets 400 after primary paging but before any source lookup. A continuation replans against the current view and returns 410 in either case. The pinned prototype profiles admit no reverse includes, so the stock catalog host refuses `_revinclude` by GET or form POST with 400 before owner search. A denied include type is omitted with a generic outcome, not a forbidden primary search. Overflow adds an incomplete outcome. If the binding is removed, a plannable search returns 501 before primary paging, on the first page and on replay. No count, paged total, sort or chain combination; a forward `_include` on the same page is described in the next row. [Endpoint tests][revinclude], [default resolver tests][revinclude-resolver], [Core executor][revinclude-core]. |
| `Observation?_include=Observation:subject:Patient`, GET or form POST | Conditional: forward includes for an ordinary unsorted page | On every page, including continued and replayed pages, the gateway reads the include references in that page's matches and fetches each target from the owner the reference names: a relative reference from its match's owner, an absolute one from the shard registered at that base. `Observation:subject` can name several types, so its include must name the target; an untyped include is planned only for a reference with one target type. Each owner must certify the include path for reference extraction. The include's source definition, including its target types, and the target `_id` definition are pinned for replay, so a continuation whose include would now bind to another target returns 410. A target that is already a match on the page is not repeated. A versioned reference gets the current version and a `not-supported` warning outcome; the warning reports the version policy and does not mean a target was found. A denied target type is not fetched and is reported by a generic `suppressed` outcome, not a forbidden search. With `_revinclude` on the same page, forward includes are kept first and reverse includes fill the remaining `MaxIncludesPerPage` slots; a resource version both would add appears once, while two versions of one resource are kept separately. Once either kind has proved that cap exceeded, the default reverse resolver follows no further source page, so the extra paging cannot make the page too costly. Overflow adds an `incomplete` outcome. A failed target fetch fails the page; a fetch that cannot fit the transport or the remaining call budget is 400 `too-costly`. The pinned prototype profiles admit no includes, so the stock catalog host refuses `_include` by GET or form POST with 400 before owner search. Metadata does not yet advertise `searchInclude`. No count, paged total, sort or chain combination. [Endpoint tests][forward-include], [Core fetch tests][include], [Core resolver][include-core]. |
| `_sort=_lastUpdated` or `_sort=-_lastUpdated`, GET or form POST | Conditional: sorted ordinary search | Requires every shard profile to certify stable `_lastUpdated` order; the pinned prototype profiles do not, so the stock catalog host refuses the sort with 400. Merges owner pages by `_lastUpdated` and keeps every owner's resources distinct, even when instants or IDs coincide. Its next link keeps the page size and direction. Replay returns 410 if a change invalidates the saved search inputs or order proof, a relevant revision changes, or the saved anchor no longer matches. A profile edit that preserves replay compatibility does not by itself invalidate the link. No total, count, include, revinclude or chain combination. Other sort keys and multi-key sort are outside v1. [Sorted endpoint tests][sorted], [Core merge tests][sort]. |

## Not available over HTTP

| Request | What exists | What to expect |
| --- | --- | --- |
| `_total=accurate` or `_total=estimate` **on a page** | The [v1 design] calls for exact counts when certified, not a guessed total. | A paged plan with `IncludeTotal` is refused even when a count-only request works. Use a separate count-only query if needed; it is a separate observation, not a snapshot guarantee. [Paged-total refusal][count]. |
| Deeper chains, wildcard or `:iterate` includes, `_elements`, non-count `_summary`, non-JSON representation | Not supported in v1; see [control tests][controls], [include planner tests][include-plan] and the [v1 design]. | Unsupported search parameters are not forwarded as best effort. Unsupported representation or POST media type gets 415, not an XML Bundle. |
| System-level search: `GET [base]?_type=…` or `POST [base]/_search` | Refused locally; no shard is contacted. | These forms return 501 with a FHIR `OperationOutcome`. A base GET without `_type` (for example `GET [base]?name=Orchid`) still returns an empty 404. |
| Shard-scoped search, history, vread and `$` operations | Refused locally; no shard is contacted. Bulk jobs are [future work][vnext]. | Recognized requests return 501 with a FHIR `OperationOutcome`. |
| Create, update, patch, delete, batch and transaction | The gateway is read-only. Write placement is [future work][vnext]. | Recognized writes return 405 with `Allow` and a FHIR `OperationOutcome`. An unqualified `POST` to the federation base with `application/fhir+json` returns 501 for batch or transaction unless the declared body length is zero. The gateway does not read or validate the Bundle. |

These refusals use `application/fhir+json` and issue code `not-supported`. Unrelated URLs and other methods can still receive a framework 404 or 405 without a FHIR body. See [client error handling](client-errors.md).

For an authenticated type search on a warm host, **400 `not-supported`** can mean the planner lacks proof for that parameter or shape. A **501 `not-supported`** from the type-search handler means the plan is valid but the host has no execution path for it. The local interaction refusals above do not reach the planner. A **503** before planning can instead mean the generation or signing keys are unavailable. Narrowing the query will not fix a cold host.

## Discovery, reads and identity

`GET /metadata` serves a public R4 CapabilityStatement from the current generation. It lists searchable types and parameters, eligible proxy reads, and admitted reverse includes only while a resolver is bound (the configured default unless the host removes it). The stock prototype catalog admits none, so its metadata lists no reverse includes. It is not a promise that every combination executes. [Metadata implementation][metadata].

Two shards' `Patient/42` entries are distinct: `entry.fullUrl` points to the actual owner, and the resource JSON and its relative references stay unchanged. Where `ProxyReads`, the read binding, and type eligibility allow it, an alternate link uses `/shards/{alias}/{type}/{id}`. The unqualified `/{type}/{id}` is ambiguous, not a lookup across all shards. [Response tests][responses], [read route tests][reads].

[planner]: ../../src/Ignixa.Federation.Core/Search/SearchPlanner.cs
[HTTP dispatcher]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[primary]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchTests.cs
[predicates]: ../../test/Ignixa.Federation.Core.UnitTests/Search/SearchPlannerPredicateTests.cs
[continuations]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchContinuationTests.cs
[cached-paging]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCachedContinuationTests.cs
[count]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCountTests.cs
[local-chain]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchForwardChainTests.cs
[forward]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchDistributedForwardTests.cs
[forward-core]: ../../src/Ignixa.Federation.Core/Execution/Chains/ForwardChainResolver.cs
[reverse]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchReverseChainTests.cs
[reverse-count]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchReverseCountTests.cs
[revinclude]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchRevIncludeTests.cs
[revinclude-resolver]: ../../test/Ignixa.Federation.Tests.Integration/Search/RevIncludePageResolverTests.cs
[revinclude-core]: ../../src/Ignixa.Federation.Core/Execution/References/RevIncludePageExecutor.cs
[sort]: ../../test/Ignixa.Federation.Core.UnitTests/Execution/Sorted/SortedPageExecutorMergeTests.cs
[sorted]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchSortedTests.cs
[include]: ../../test/Ignixa.Federation.Core.UnitTests/Execution/Includes/ForwardIncludeFetchTests.cs
[forward-include]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchForwardIncludeTests.cs
[include-core]: ../../src/Ignixa.Federation.Core/Execution/Includes/ForwardIncludeResolver.cs
[controls]: ../../test/Ignixa.Federation.Core.UnitTests/Search/SearchPlannerControlTests.cs
[include-plan]: ../../test/Ignixa.Federation.Core.UnitTests/Search/SearchPlannerIncludeTests.cs
[v1 design]: ../superpowers/specs/2026-11-19-fhir-federation-service-design.md
[vnext]: ../vnext/README.md
[metadata]: ../../src/Ignixa.Federation.Api/Metadata/MetadataEndpoints.cs
[responses]: ../../test/Ignixa.Federation.Tests.Integration/Responses/SearchsetResponseTests.cs
[reads]: ../../test/Ignixa.Federation.Tests.Integration/Reads/ProxiedReadRouteTests.cs
[prototype]: ../../src/Ignixa.Federation.Shards/Capabilities/Refresh/PrototypeBackendCatalog.cs
[catalog-backend]: ../../src/Ignixa.Federation.Api/Search/PrototypeCatalogBackendExtensions.cs
[catalog-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrototypeCatalogBackendTests.cs
