---
title: Deploy and validate replicas
description: Configure a cold container, set ingress and probes, and qualify a composed deployment before routing traffic.
sidebar_position: 5
---

# Deploy and validate replicas

## Run the configured image

Build from the repository root. The [Dockerfile][image] publishes a Release build and runs the ASP.NET 11 host as `$APP_UID` on **HTTP 8080**. Stop any [quickstart](quickstart.md) instance first. The following POSIX-shell example supplies [host settings][settings], **not a backend**. Replace the tenant, audience and public URL with deployment values:

```sh
docker build -f deploy/Dockerfile -t ignixa-federation:local .
docker run --rm -p 127.0.0.1:5201:8080 \
  -e Federation__Host__PublicBaseUrl=https://gateway.example.org/fhir \
  -e Federation__Host__Authority=https://login.microsoftonline.com/TENANT-ID/v2.0 \
  -e Federation__Host__Issuer=https://login.microsoftonline.com/TENANT-ID/v2.0 \
  -e Federation__Host__Audience=api://GATEWAY-APP-ID \
  -e Federation__Host__Roles__Federation.Reader__0=Patient \
  ignixa-federation:local
```

Leave `Federation__Backend__Mode` unset. Expect liveness 200 but readiness and metadata 503: no registry or transport is fabricated from the host settings. Setting it to `PrototypeCatalog` instead composes the verified HTTPS shard backend from the `Federation:Shards` section and, for client credentials, mounted secret files; the replica stays cold until every owner passes admission. The authority must be reachable for signing discovery even after a view is supplied. [Cold-host tests][cold] · [Signing checks][signing] · [Catalog backend tests][catalog]. See [binding](binding.md) for what it takes to serve traffic.

## Ingress and probes

On a platform such as Azure Container Apps or AKS, use an image built from the [Dockerfile][image], pin its digest, and target the internal port **8080**. Terminate client TLS at ingress. Set `PublicBaseUrl` to the external HTTPS URL; if that includes `/fhir`, configure ingress to strip that prefix when routing to the application's root. Verify an emitted self or next link **from the client network**: the gateway uses the configured base, not forwarded headers. [URL validation][settings] · [Route paths][routes].

Use `/health/live` for process liveness and `/health/ready` for traffic admission, without bearer tokens. A replica that is alive but lacks a current generation or fresh signing keys should be removed from traffic, not repeatedly restarted. `GET /metadata` independently checks the generation; it is not an authenticated end-to-end probe. [Startup][startup] · [Signing readiness tests][signing] · [Metadata endpoint][metadata].

## Rollout checklist for a composed host

1. **Check every replica directly.** Use the same public base, issuer, audience, grants, ordered registry, options and compatible capability evidence. Configuration for generation building is captured at startup; do not assume editing a file updates an installed generation. Inspect the published metadata and compare it to the intended registry and routes. [Generation state][state] · [Binding checks][dispatch].
2. **Prove that replicas agree on the caller and continuation.** Give every replica the same continuation key ring: set `Federation:KeyRing:Path` to a directory they all mount, provisioned once with its `ignixa-keyring.id` marker, with a certificate ([Configure the key ring](server-paging.md#configure-the-key-ring)). Alternatively, configure Data Protection yourself with the application name `Ignixa.Federation`. Roll out a new ring certificate in two phases: decrypt-only on every replica first, then primary. Check that `continuation-keys` is healthy on each replica; without a ring it is Degraded and the log warns at startup. Replicas can start in any order. Using synthetic records, start a small paged search on replica A and redeem its next URL on B with the same caller. Sticky sessions would hide a broken key ring. A relevant plan/registry change may still require a restart of the search. Shared keys are necessary, not sufficient for sorted paging, and an unsorted token passing this smoke test does not prove sorted compatibility: an older replica cannot read a sorted snapshot. For an inline token its protector answers first: 400 for a wrong ring or tampered token, 403 for a different caller, 410 for a link outside its validity window or whose saved dependency revision changed. A sorted link that passes all of those, including one whose plan or anchor drifted (visible only after decoding), gets 400 invalid, not 410, with no owner call. Certify privately, then roll out publicly. The stock profile never issues a sorted link, so bring up two **upgraded** replicas outside public traffic, an issuer A and a non-issuer B, with the same sort-certified configuration, the shared key ring and the same caller. Issue a sorted first page on A and redeem its next link on B with the path and `ct` unchanged, through a private route to B that applies the same path handling as the public ingress (the link is built on the public base, so sent unchanged it reaches the public ingress, and sent straight to port 8080 it fails if the base includes `/fhir`). Then upgrade **every** replica that can receive a next GET, and only then admit public sorted traffic. If you isolate sorted traffic to a dedicated upgraded pool instead, give that pool its own configured public base (step 1's same-base check then applies within each pool) so that both its searches and the next GETs it emits stay on the pool: the next link is only `{public base}/{type}?ct=…` and carries no `_sort`, so routing on `_sort` strands continuations. [Data Protection registration][routes] · [Continuation tests][paging] · [Sorted redemption][dispatch].

   **If enabling Redis**, do not mix enabled and no-store receivers on the public base: even an inline next GET can issue a cached successor. For an in-place change, pause admission of searches and next GETs, let in-flight requests finish, then [configure the whole pool](server-paging.md#configure-stock-redis-paging) before reopening traffic. Alternatively, prepare a compatible enabled pool outside public traffic and switch all requests on the base to it together. Use the [cached replay smoke test](server-paging.md#prove-cached-replay-across-replicas) before admission: an inline next GET on B proves nothing about store sharing. A receiver without a store rejects a cached reference with **400 `invalid`**, even with the right keys. [Cached HTTP tests][cached-paging].
3. **Prove permissions and ownership.** Exercise one granted and one denied resource type, then verify two equal IDs on different shards produce distinct owner links. Test an eligible alternate read only if the host supplies a read binding. Do not use live patient data for a smoke test. [Authorization tests][auth] · [Response tests][entries] · [Read eligibility tests][reads].
4. **Drain before rollback.** If the candidate fails the checks, keep traffic on the previous image and matching configuration. Retain still-needed keys; do not promise old next links survive an incompatible view. Rolling back to a binary without the sorted decoder: stop admitting sorted first pages (GET and form POST) while upgraded replicas with unchanged sort certification, public base, compatible configuration and keys keep serving `ct`-only next GETs and their successors; if ingress cannot reliably classify sorted first pages (a POST may carry `_sort` in its URL or body), allow only continuation GETs on the draining pool. Keep serving those links until the [drain deadline](server-paging.md#drain-deadline) of the sorted chains has passed, not `AbsoluteLifetime` counted from now or from the cutoff: a first page admitted just before the cutoff issues its first token after it, and the chain's deadline runs from that issuance; removing sort certification instead makes those links 410 at once; the older route refuses a sorted search, so after rollback affected clients must restart without that sort unless an upgraded pool still serves them; ordinary unsorted inline links without a requested total stay compatible both ways (for links that request a total, upgrade every `next` receiver first; see the [paged-total rollout row](troubleshooting.md#the-first-page-worked-then-paging-broke)), and the stock profile never issues sorted links. See [Paging and continuations](server-paging.md). [Dispatcher][dispatch] · [Continuation tests][paging].

   **Before removing cached-reference support or its store**, stop admitting new searches (GET and form POST) on the draining pool. Keep its existing public base routed to that pool for `ct`-only next GETs and their successors, with the same shared store, keys and compatible configuration until the drain completes. Bring up the replacement on a distinct configured public base and ingress route so that its new searches **and their next GETs** stay on the replacement. Do not change the draining pool's public base or repoint its route during the drain; that would strand outstanding links.

   To disable Redis in place on a shared public base, stop admitting new searches on that base and route **all next GETs** only to the compatible enabled pool. Even an inline link can yield a cached successor. For either deployment layout, keep the draining pool and its continuation routes until the [drain deadline](server-paging.md#drain-deadline) of the affected chains has passed. Count it from first issuance, so let in-flight first pages finish or lose the ability to issue a token first; do not count from the admission cutoff, use the predecessor's retry grace, or substitute today's `AbsoluteLifetime` or its 60-minute default. If you cannot bound it, keep the pool and routes. Take the pool out of traffic for the change only once every affected chain has ended or the bound has elapsed. If the draining pool cannot be retained, affected clients must restart the original search; do not send its outstanding references to no-store receivers. [Cached HTTP tests][cached-paging].

[image]: ../../deploy/Dockerfile
[settings]: ../../src/Ignixa.Federation.Api/Search/SearchHostSettings.cs
[cold]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchColdHostTests.cs
[catalog]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrototypeCatalogBackendTests.cs
[routes]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs
[startup]: ../../src/Ignixa.Federation.Api/Program.cs
[signing]: ../../test/Ignixa.Federation.Tests.Integration/Search/SigningReadinessTests.cs
[metadata]: ../../src/Ignixa.Federation.Api/Metadata/MetadataEndpoints.cs
[state]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchState.cs
[dispatch]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[paging]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchContinuationTests.cs
[cached-paging]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCachedContinuationTests.cs
[auth]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchAuthorizationTests.cs
[entries]: ../../test/Ignixa.Federation.Tests.Integration/Responses/SearchsetResponseTests.cs
[reads]: ../../test/Ignixa.Federation.Tests.Integration/Reads/ProxiedReadEligibilityTests.cs
