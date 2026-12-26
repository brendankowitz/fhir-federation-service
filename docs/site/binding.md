---
title: Bind the API to a backend
description: Identify the services a host must supply, when configuration is validated, and how a generation becomes eligible to serve.
sidebar_position: 6
---

# Bind the API to a backend

**Binding is host composition, not a connection string.** `Federation:Host` configures the public surface; `Federation:Shards` describes the owners. Neither setting alone creates an `IShardClientFactory` nor proves that any shard supports a query. The ordinary executable registers the API and, only under an explicit `PrototypeCatalog` mode, the verified HTTPS shard backend; the [integration host][fixture] shows how tests supply the pieces for other compositions. Its scripted transport is not a deployable backend. [Startup registration][routes] · [Catalog backend registration][catalog-backend] · [Search construction][dispatch].

## Choose one publication path

| Host composition | Result |
| --- | --- |
| No `Federation:Host`, no explicit backend mode | The probes run, but search and metadata return 503. [Endpoint registration][routes] · [Metadata][metadata] |
| Host settings; no explicit backend mode | With no registered `SearchCapabilities`, the host listens cold. A trusted component can publish a view later through `IFederationCapabilityPublisher`. A supplied startup view is prepared eagerly; invalid settings or a missing transport fail startup. Even without a startup view, invalid `Federation` limits, timeouts, tokens or chain-resolution settings fail startup, naming the setting but not its value, before a startup view is resolved. Every setting must have the shape of its option, or startup fails naming its path: a number, duration or switch needs a value (an explicit `null`, `{}`, `""`, `[]`, object or array is invalid, not a request for the default); a text setting takes no non-empty object or array (`{}` reads as unset and `[]` as empty text); a settings group such as `Limits` takes no value or array (omit it, or write `null` or `{}`, for the defaults); a list such as `Passthrough` takes no single value or named keys (`null`, `{}` and `[]` all mean an empty list); and a list entry must be present. Startup and every publication use one copy of the settings, taken once, so a later configuration reload changes neither. A few settings are read while the host is built, because what uses them is wired then: `Federation:Host` (caller authentication and read grants), in `PrototypeCatalog` mode the transport's `Timeouts:BackendCall` and `Limits:MaxResponseBytes`, and with stock Redis continuations `Tokens:MaxInlineTokenBytes`. Startup compares each with the copy and, if a reload changed it in between, fails with `<path> changed during startup; restart the host once its configuration is stable.` Configuration has no atomic snapshot, so a copy (the section, including its own value) is accepted only when two consecutive full reads are equal and no reload was signalled from before the first read until after the second; otherwise it is read again, and after three attempts startup fails. This detects a reload signalled during the capture. It does not detect a provider that changes its data repeatedly without signalling, in step with both reads, or a change that lands between a provider swapping its data and signalling it. The write separation rules do not rely on the copy being one generation: write roles are compared with the read grants read admission registered, and each shard's `WriteAuth` with the read credential the read transport and each installed view actually use. With writes off in both reads, the ignored write-only settings (`Writes`, `Host:WriteRoles` and each shard's `WriteAuth`) are left out of the comparison, so a change only to them, including adding or removing `WriteAuth` on a shard that has other settings, does not count; a shard row holding nothing but `WriteAuth` still counts as a row, and a change to `Federation:Writes:Enabled` itself always counts. The shard rules need a view's profiles and are checked when one is prepared. Withdrawing the view does not restore the seed. [Generation state][state] · [Publication tests][publication] |
| Host settings; explicit `Federation:Backend:Mode=PrototypeCatalog` | Invalid `Federation` limits, timeouts, tokens or chain-resolution settings fail startup before the worker runs, so no owner is contacted. One worker owns publication. It ignores a registered seed and does not register the manual publisher. The stock host builds one shard backend from `Federation:Shards`, `Timeouts` and `Limits`, plus per-shard wire limits and, for client credentials, mounted secret files. It registers the catalog admission source, search transport and read binding over that backend. Invalid backend settings fail startup naming paths, never values. A custom host that selects the mode without an `ICapabilityAdmissionSource` fails before listening. [Mode selection and registration][routes] · [Catalog backend][catalog-backend] · [Backend settings][backend-settings] · [Catalog startup tests][catalog] · [Catalog backend tests][catalog-tests] |

In catalog mode the source may decline admission, leaving the host cold (live 200, ready 503, metadata 503). Each shard's `Profile` must name one of four pinned [prototype profiles][prototype], or startup fails. They pin two commits, each as built from source (`Ignixa-src-2f07ac88`, `MicrosoftFhirServer-src-2a67597a`) and as its published image (`Ignixa-image-2f07ac88` for `ghcr.io/brendankowitz/ignixa-fhir:main-2f07ac8`, `MicrosoftFhirServer-image-5.2.84` for `mcr.microsoft.com/healthcareapis/r4-fhir-server:5.2.84`), because the two builds of one commit advertise different versions; the stock source then admits only when every shard advertises that profile's software and passes the strict and `_lastUpdated`-replay probes. Those profiles allow Patient `_id`, `given` and `name` search plus qualified Patient read. When it supplies evidence, the worker prepares search and metadata together, then asks the source to install the result **only if the evidence is still current**. A request cannot capture a stale generation merely because the worker has not yet withdrawn it. This is a contract with the source, not a substitute for verifying real servers. [Admission contract][source] · [Worker][worker] · [Generation state][state].

## Check what the host actually registered

| To serve… | Required binding or evidence |
| --- | --- |
| Any search page | A capability view whose registry matches the configured one, valid options, and an `IShardClientFactory`. Its client meters every physical send and consumed response chunk against the request budget; its fit check has no side effects. [Search construction][dispatch] · [Factory contract][factory] |
| Exact count or distributed `_has` | A complete valid shard-to-`CountDialect` map. Paged distributed `_has` uses the map to measure generated requests; it need not execute a count. Count-only queries additionally need exact-count proof for the shape. A paged total on an ordinary unsorted search uses the same map and exact-count proof, and makes one logical count per owner on every page, plus any retry sends. [Dispatch][dispatch] · [Reverse-count tests][counts] · [Paged-total tests][paged-total] |
| Paged distributed forward chain | The configured host supplies a default `IDistributedForwardSearch` without replacing an explicit strategy. The query still needs an admitted depth-one path, a certified rewrite shape and read grants for the primary and target types. [Default strategy][forward-strategy] · [Forward tests][forward] |
| Paged `_revinclude` | The configured host binds `RevIncludePageResolver` as its default `IRevIncludePageResolver` without replacing an explicit registration. The query still needs per-owner admitted paths and lookup forms, and read grants. Removing the binding refuses an admitted search with 501, first page and replay; it does not disable ordinary searches. [Default resolver][rev-resolver] · [Resolver tests][rev-resolver-tests] · [Reverse-include tests][includes] |
| Owner-qualified reads | `ProxyReads`, an `IShardReadBinding` and an eligible searchable type. A proof-backed admission can restrict readable types further. Check the metadata `read` interaction, not just the setting. [Read eligibility tests][reads] · [Metadata generation][metadata] |

For an admitted distributed forward chain, the default strategy searches for witnesses on the first page using the same metered client as primary paging. It checks request fit before sending each phase. A continuation rebuilds the owner-specific requests from the saved rewrites; it does not search for witnesses again. The stock Patient-only `PrototypeCatalog` does not certify forward chains, so it still refuses them before issuing any backend calls for the search.

For an admitted `_revinclude` on a page with matches, the default resolver searches every registered shard, for each readable include source type, for sources that reference exactly the page's emitted matches. It uses the request's own client, outbound fit check, remaining fetch allowance and cancellation. A denied source type is omitted with an outcome and does not reject the primary search. A bound resolver is not proof, and the checks run in this order:
1. A path the view cannot plan gets 400, or 410 on replay, before the resolver check.
2. A plannable search with no binding gets 501 before primary paging, so the per-match check below never runs.
3. With a resolver bound, a returned match that has no usable certified lookup form gets 400, or 410 on replay, after primary paging but before any source lookup.

During a mixed-version rollout, a replica with no binding, such as an older binary whose host registered none, answers an otherwise valid reverse-include next link with 501 before any shard call. The protector and replan checks run first, so a wrong key ring still gets 400 and a view that no longer admits the query gets 410. The unchanged link can still be redeemed on a peer that passes those [replica checks](deployment.md) and has the default or a compatible host resolver, so an older peer with its own compatible resolver needs no extra step. The stock `PrototypeCatalog` admits no reverse includes, so it refuses `_revinclude` before owner search and metadata does not list it.
## Diagnose validation in the right order

1. If the host **does not listen**, inspect the named `Federation:Host` key or explicit mode first; in catalog mode, also the named shard, timeout, limit or secret-file path. For a supplied startup view, also check missing transport and registry/profile mismatch. [Registration][routes] · [Search construction][dispatch].
2. If it **listens but stays cold**, do not treat that as successful shard validation. The state captures raw startup options; binding and validation wait for a view. Correct the deployment settings and rebuild the generation with the intended registry. [Generation state][state].
3. If **metadata works but search does not**, check signer readiness, type grants, then the [search support matrix](status.md). Adding a serializer, count map or resolver cannot make an arbitrary combination executable. [Signing tests][signing] · [Dispatch][dispatch].

[fixture]: ../../test/Ignixa.Federation.Tests.Integration/Search/SearchHost.cs
[routes]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs
[dispatch]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[state]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchState.cs
[source]: ../../src/Ignixa.Federation.Api/Search/ICapabilityAdmissionSource.cs
[worker]: ../../src/Ignixa.Federation.Api/Search/CapabilityPublicationWorker.cs
[catalog]: ../../test/Ignixa.Federation.Tests.Integration/Search/CatalogBackendHostTests.cs
[catalog-backend]: ../../src/Ignixa.Federation.Api/Search/PrototypeCatalogBackendExtensions.cs
[backend-settings]: ../../src/Ignixa.Federation.Shards/Capabilities/Refresh/PrototypeShardBackendSettings.cs
[prototype]: ../../src/Ignixa.Federation.Shards/Capabilities/Refresh/PrototypeBackendCatalog.cs
[catalog-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrototypeCatalogBackendTests.cs
[publication]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCapabilityPublicationTests.cs
[metadata]: ../../src/Ignixa.Federation.Api/Metadata/MetadataEndpoints.cs
[factory]: ../../src/Ignixa.Federation.Api/Search/IShardClientFactory.cs
[counts]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchReverseCountTests.cs
[paged-total]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchPagedTotalTests.cs
[forward-strategy]: ../../src/Ignixa.Federation.Api/Search/DistributedForwardSearch.cs
[forward]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchDistributedForwardTests.cs
[rev-resolver]: ../../src/Ignixa.Federation.Api/Search/RevIncludePageResolver.cs
[rev-resolver-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/RevIncludePageResolverTests.cs
[includes]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchRevIncludeTests.cs
[reads]: ../../test/Ignixa.Federation.Tests.Integration/Reads/ProxiedReadEligibilityTests.cs
[signing]: ../../test/Ignixa.Federation.Tests.Integration/Search/SigningReadinessTests.cs
