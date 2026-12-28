# Ignixa Federation — Design

**Status:** Draft v4 — two review rounds by GPT-6.2 Astra (FHIR semantics, algorithms) and Claude Fable 5.2 (scope, architecture, security, operability), then owner decisions D1–D7 (§18). Awaiting final approval.
**Date:** 2026-11-19
**Repo:** `brendankowitz/fhir-federation-service`
**Supersedes:** ADR 2506 "Fanout Broker Query Service" (`microsoft/fhir-server`, branch `personal/bkowitz/copilot/broker`) and its prototype (`brendankowitz/fhir-server#55`, branch `copilot/fix-53`).

Items marked **[call]** are author decisions informed by the reviews, for the owner to check.

---

## 1. Intent

Present **N FHIR servers as shards behind one read-only FHIR search endpoint**. Clients issue ordinary searches in the federation's selected FHIR release; it fans out to the shards, resolves `_include`/`_revinclude` and chained / reverse-chained (`_has`) search across shards, merges the results, and returns one `searchset` Bundle. R4 is the only certified release initially. Every entry's `fullUrl` is the resource's real URL on its shard, so entries from different shards are always distinguishable and a client can follow `fullUrl` to fetch the resource from its server.

Long term this layer is one half of the petabyte-scale story: per-server storage work (search-parameter filtering, defrag, schema optimisation, raw-resource split) raises how much each shard holds; the federation multiplies shards and removes the single-write-primary ceiling. Write placement is the v2 bridge (§13).

### Why rebuild instead of reviving the prototype

The 2025 prototype (≈14.5K LOC) proved the execution patterns but was coupled to `Microsoft.Health.Fhir.Core`, re-serialised parsed expression trees back into query strings (its main defect class — `ab7f9d0ae` "Fix inconsistent _has query reconstruction"), and never defined identity, ordering, totals, failure or authorisation semantics.

## 2. Goals, non-goals, anti-goals

### Goals (v1)

1. Type-level FHIR search (`GET [base]/[type]?…`, `POST [base]/[type]/_search`) across N shards in one selected, certified release (initially R4).
2. Cross-shard `_include` / `_revinclude` with explicit parameters; forward chains and `_has` at depth 1, resolved distributed (default) or passthrough (operator-asserted).
3. Global `_sort=_lastUpdated` (asc/desc) with retryable paging; unsorted search as the default.
4. `fullUrl` = the resource's URL on its shard; optional federation-proxied read for clients that cannot reach the shards.
5. A CapabilityStatement that advertises only what the federation guarantees.
6. Fail-closed semantics: no silently incomplete or over-broad result.
7. Differential tests against an oracle (§15).

### Non-goals (v1)

- Writes of any kind; transactions; batch; conditional operations; `$operations`.
- A shard-less logical identity (`[base]/Patient/123` meaning "wherever it lives") — see §4.
- System-level search (`[base]?_type=`), shard-qualified search, `_history` lists, vread.
- `_sort` on anything other than `_lastUpdated`; multi-key sort.
- `_elements` and `_summary` other than `count` (400).
- Multi-level chains, `_include:iterate`, wildcard includes, include-overflow paging, canonical-reference includes/chains, chains through contained resources.
- SMART on FHIR authorisation of any kind (§10.1); partial-results opt-in.
- Custom SearchParameter reconciliation across shards (base-spec parameters only).
- Mixed FHIR releases or conversion between releases; every shard must use an accepted version of the selected release.

### Anti-goals

- Silently incomplete or over-broad results (a dropped filter, a skipped shard, a capped chain, a truncated include) presented as correct.
- Backend credentials visible to clients, or sent to any host other than the shard they belong to.
- The federation's service credential letting a caller read data the caller's own role does not allow (confused deputy).
- Unbounded backend work, memory or cost from one client request.

## 3. Constraints

- .NET 11, ASP.NET Core Minimal APIs, central package management, warnings-as-errors, nullable, xUnit + Shouldly + NSubstitute — Ignixa conventions (`brendankowitz/ignixa-fhir` `AGENTS.md`).
- Ignixa consumed **only via published NuGet** (`0.6.82` at time of writing): `Ignixa.Abstractions`, `Ignixa.Specification`, `Ignixa.Serialization`, `Ignixa.Search`, `Ignixa.FhirPath`. `Ignixa.Api`, `.Application`, `.Domain`, `.DataLayer.*` are not published and must not be depended on. (`Ignixa.Search` references `Microsoft.AspNetCore.Http.Abstractions`; acceptable.)
- Shards are standard FHIR REST servers over HTTPS using the federation's selected release. `Federation:Version` (`Federation__Version` in environment variables) selects it at startup; omission defaults to R4. Invalid or uncertified releases fail startup, without fallback. The explicit certified-release allowlist initially contains R4 only; adding a release requires review and tests, not merely an available schema. **v1 certified backends: Microsoft FHIR Server / Azure Health Data Services (primary), then Ignixa** (D3). Each certified backend has a verified `BackendProfile` (§9.2) and a compatibility run.
- **Size envelope (D6):** 16 shards is the soft, configurable design limit, not a hard cap. The §15 load test has been run at 16 and 50 shards against synthetic loopback owners (3–8 ms delay, a 1-in-1,000 failure per request), not native backends. 187 of 192 searches succeeded at 16 shards and 186 of 192 at 50; every unsuccessful search returned 502, and none returned a partial result. p95 latency was 44.9 ms and 89.5 ms. These are the figures of that one workload ([measured all-shard searches](../../site/limits.md#measured-all-shard-searches)), not capacity targets or service-level objectives. As the shard count grows, all-shard queries need more backend calls and are more likely to encounter an unavailable shard. At 99.9% availability per shard, assuming independent failures, modeled all-shard availability is about 98.4% at 16 shards and 95.1% at 50. Four 128 TB shards provide 512 TB of raw storage; sixteen provide 2.048 PB (decimal), or about 1.82 PiB, before allowing for indexes, headroom and replicas. Reaching 1 PiB of raw storage takes at least nine 128 TB shards or eight 128 TiB shards. These figures describe physical storage, not usable FHIR payload capacity or query throughput. One federation per deployment; no multi-tenancy.

## 4. Identity and references

### 4.1 Model: server-scoped identity, FHIR-standard references (D1)

- **A resource's identity is `(shard, type, id)`**, expressed as its absolute URL on the shard: `{shardBaseUrl}/{type}/{id}`. Ids need not be unique across shards; two `Patient/123`s on different shards are two resources with two `fullUrl`s. There is no duplicate detection because duplicates are not an error.
- **References follow standard FHIR semantics:**
  - a **relative** reference (`Patient/123`) inside a resource on shard A refers to `Patient/123` **on shard A**;
  - an **absolute** reference to a known shard base (`https://fhir-west.internal/Patient/123`, or a `LinkBaseAliases` form) refers to that resource on that shard;
  - any other absolute reference is foreign and is never resolved by the federation.
- **Data-loading requirement (documented):** a resource referenced relatively must exist on the referencing shard. Shared reference data (Practitioner, Organization, Location, Medication) is either present on each shard that references it, or referenced by absolute URL. Patient-compartment placement fits naturally.
- This makes includes **targeted** (each reference names exactly one shard) and keeps resource content untouched.

### 4.2 Shard registry

```jsonc
"Federation": {
  "Version": "R4",
  "ProxyReads": true,
  "ChainResolution": {
    "Default": "Distributed",
    "Passthrough": [ "Observation.subject:Patient", "Encounter.subject:Patient", "Condition.subject:Patient" ]
  },
  "Shards": [
    { "Id": "east", "Alias": "k7q2", "BaseUrl": "https://fhir-east.internal/", "Profile": "MicrosoftFhirServer",
      "Auth": { "Type": "ManagedIdentity", "Resource": "https://fhir-east.internal" },
      "LinkBaseAliases": [] },
    { "Id": "west", "Alias": "p9xm", "BaseUrl": "https://fhir-west.internal/", "Profile": "MicrosoftFhirServer",
      "Auth": { "Type": "ManagedIdentity", "Resource": "https://fhir-west.internal" } }
  ]
}
```

- `BaseUrl` is client-visible (it forms `fullUrl`). `Alias` is a short, stable, URL-safe name used in the federation-proxied read route, the `source-shard` extension and logs. Once writes have been activated on a shard, its alias is bound to its `Id` for good: the activation's persisted bindings refuse renaming it or reusing the alias for another `Id`, even after the shard is removed. Renaming means registering a new shard, with a new lineage.
- `LinkBaseAliases` lists other base forms the shard is known by (custom domain, private-link host); references and backend links in any listed form are normalised to `BaseUrl`.
- Shard **ordinal** = registry position; it defines unsorted emission order and the sort tie-break.
- Registry version = content hash of `(Id, Alias, BaseUrl, LinkBaseAliases, Profile, ordinal)` **[call]**. Static configuration in v1.

## 5. Request surface

| Request | v1 behaviour |
|---|---|
| `GET [base]/metadata` | Federated CapabilityStatement (§9). |
| `GET [base]/[type]?…` | Federated search. |
| `POST [base]/[type]/_search` | Federated search (form body). |
| `POST [base]/[type]` | 405 — this is *create*. |
| `GET [base]/shards/{alias}/[type]/[id]` | Federation-proxied read on one shard, when `ProxyReads` is enabled (§5.1). |
| `GET [base]/[type]?ct={token}` | Next page. Any other search parameter alongside `ct` → 400. |
| `GET [base]/[type]/[id]` | 400 — ambiguous without a shard; OperationOutcome points at `fullUrl` or the proxied route. |
| `[base]?_type=…`, `[base]/shards/{alias}/[type]?…`, vread, `_history` | 501 with OperationOutcome (v2). |
| PUT / PATCH / DELETE / `$op` | 405 / 501 with OperationOutcome. |
| `POST [base]/shards/{alias}/[type]`, `PUT`/`DELETE [base]/shards/{alias}/[type]/[id]` | vNext [V1](../../vnext/decisions.md#v1), off by default: 405 as above. Enabled, admitted with a write role and the shard's write credential, then 503 `transient` until the mutation ledger exists ([A1](../../vnext/write-placement.md#a1-implementation)). An `{id}` in the reserved control namespace (`ixfed-`, any case) is `400`, as `.` and `..` are, before any reservation ([reserved ids](../../vnext/write-placement.md#reserved-id-namespaces)). |

JSON only in v1 (`application/fhir+json`); `_format=xml` → 415 **[call]**.

### 5.1 Proxied read

For clients that can reach the federation but not the shards (network or credentials). `GET [shard]/[type]/[id]` with the federation's credential, after the caller's role authorises the type (§10.1). The response body is returned unmodified, with `Content-Location` set to the resource's shard URL (its `fullUrl`); relative references in it therefore resolve against the shard, as they should. Disabled with `ProxyReads: false` for deployments where every client reads shards directly.

## 6. Search planning

### 6.1 Principle: plan on the parse tree, execute on raw parameter occurrences

- **Analysis** uses `Ignixa.Search` (`QueryParameterParser` → `SearchOptionsBuilder`; `ParameterTrace` gives per-parameter key syntax, chain segments and modifiers) against the **federated parameter set** to classify each occurrence: plain, chain, `_has`, include, revinclude, sort, result-control, unsupported.
- **Execution** never serialises an expression tree. A `QueryRewriter` keeps, drops or adds **raw parameter occurrences** of the client request. Untouched occurrences are forwarded with their original key text and original (still-encoded) value text.
- **Alignment risk (riskiest assumption):** the parser URL-decodes values, drops empty ones, and `ParameterTrace.Ordinal` counts search parameters only. The rewriter must align each raw occurrence to its trace entry independently of the parser's normalisation. Retired first, in Phase 0 (§16).
- **Result controls are owned by the federation**, not by `SearchOptionsBuilder` (which clamps `_count=0` to 1 and rejects `_total=estimate`): `_count`, `_sort`, `_total`, `_summary`, `_elements`, `_include`, `_revinclude`, `ct`.
- **Unsupported parameters or modifiers → 400 regardless of `Prefer: handling` (D7).** The federation never silently ignores a predicate. `Bundle.link[self]` lists exactly the predicates applied.

### 6.2 Backend strictness (fail closed on dropped filters)

- **Guard:** every backend search carries `Prefer: handling=strict`. Both certified backends honour it (Microsoft FHIR Server via `SearchOptionsFactory`; Ignixa via its `UnsupportedParams` handling) and return 400 rather than dropping a parameter.
- **Startup probe:** each shard is probed with an unknown parameter under strict handling and must return 400; otherwise it is not-ready.
- **Tripwire:** on initial searches the shard client compares the decoded parameter multiset sent with the backend's `self` link; a missing occurrence is a shard failure (§8). This catches only backends or intermediaries that ignore `Prefer`; continuation pages are not compared.
- **Semantic certification:** the compatibility corpus (§15) includes data where dropping either of two AND occurrences, a modifier, or one OR alternative changes the answer. That, not `self`, is the evidence that a backend applies what it echoes.

### 6.3 Stages

```text
1. Classify + admission check        (federated parameter set, role authorisation, budget)
2. Resolve chains / _has              (sub-queries → per-shard key sets → per-shard rewritten params)
3. Primary search                     (per-shard streams → merge → page cut)
4. Includes / revincludes             (from this page's matches only; targeted by reference)
5. Shape                              (fullUrl, links, outcomes, total, token)
```

## 7. Execution

### 7.1 Primary search and emission order

- **Unsorted (default):** emission order = shard ordinal, then the backend's order within the shard. Query the **first unexhausted shard alone** with `_count` = remaining page size; if it does not fill the page, query **all remaining unexhausted shards in parallel** and emit in ordinal order. Results from shard *k* are never emitted before shards *< k* are exhausted. A shard's failure fails the request **only if emission reaches it**; a speculative call that fails after the page is filled is discarded. Broad queries usually touch one or two shards; selective ones cost two rounds and depend on all shards.
- **`_sort=_lastUpdated` / `-_lastUpdated`:** all shards in parallel (bounded concurrency, default 16); k-way merge (§7.3).
- Backend requests carry the shard's rewritten parameters, the federation's `_count` per stream, and never `_include`/`_revinclude` (resolved by the federation, §7.6).
- `_elements`, and `_summary` other than `count` → 400 in v1.
- **`_total`:** `none`/absent → omitted. `accurate` or `estimate` → parallel count-only request to **every** shard, summed only if every shard's profile certifies exact counts for the query shape; otherwise 400 `not-supported`. Any count failure fails the request.

### 7.2 Count-only

`_count=0` and `_summary=count` normalise to one count-only plan: `Bundle.total`, no entries, no paging links. Total = sum of per-shard counts (identities are server-scoped, so shards never double-count), only when every shard's profile certifies exact counts for the query shape; otherwise 400 `not-supported`. Chains resolve first.

### 7.3 Merge (sorted)

- A **stream** is one backend request sequence for one shard; v1 has exactly one stream per shard (no split requests, §7.5).
- Per-stream fetch size `F = min(N, max(⌈2N/K⌉, 20))` for page size `N` and `K` streams, with lazy further fetches **[call]**. Federation `_count` max 100, default 20.
- The merge needs a **head or proof of exhaustion from every active stream** before emitting each result; short or empty backend pages are followed via `next`.
- **Total order:** `(lastUpdated, shardOrdinal, positionInStream)`. Within a shard, the backend's order is authoritative.
- **Order certification:** ordering is certified per backend profile (§9.2), including returned-instant precision and tie stability across backend pages. Microsoft FHIR Server's SQL provider derives `_lastUpdated` from the resource surrogate id and pages by keyset (`(sort value…, ResourceSurrogateId)` in `ContinuationToken`), which is what certification relies on. At runtime each stream's returned instants must be monotone; a violation is a backend contract failure (§8).
- **No buffered resources are kept between requests** (§7.4).

### 7.4 Continuation tokens

Goal: retry-safe and scale-out-safe without a page cache, distributed locks, or resource content at rest.

- **Snapshot:** each token is an immutable, Data-Protection-encrypted snapshot: format version, issued-at, binding hash, effective plan (classified parameters, rewritten parameters per shard, resolved chain key sets), page size, registry hash, hash of the parameter definitions the query resolved, and per stream `(replayable backend request, lastEmittedKey, exhausted)`. `lastEmittedKey` = `(lastUpdated, type/id)` for sorted streams, `type/id` for unsorted.
- **Redemption is re-execution:** re-issue each stream's backend request, skip entries up to and including `lastEmittedKey`, continue. Redeeming twice performs the same computation. If `lastEmittedKey` is no longer on the re-fetched backend page → 410 "restart the search" **[call]**.
- **Replayable backend requests are required** and certified per profile. Microsoft FHIR Server's keyset `ct` is stateless and replayable. A stream's `next` links are redeemed according to how the stream started and the profile's `NextLinkRedemption` policy (`BackendProfile.RedemptionFor`); the result is fixed in every cursor of that stream:
  - **Started with GET:** follow `next` with GET, whatever the policy.
  - **Started with POST `_search`, policy `FollowGet`:** follow `next` with GET. A profile declares this only for query shapes whose GET `next` links it certifies as usable (within the backend's request-line limit).
  - **Started with POST `_search`, policy `RepostToSearch`:** after the origin check, re-POST the parameters of the backend's `next` link to `[type]/_search`, because certified backends render `next` as a GET URL carrying every parameter (≈45 KB for 1,000 chain keys, past Kestrel's 8 KB request-line default).

  A profile can declare `RepostToSearch` only if it supports POST `_search`.
- **Storage:** snapshots ≤ `MaxInlineTokenBytes` (2 KB) travel in the token — no server state. Larger ones (chain key sets) are stored encrypted in `IDistributedCache` under a random id; they hold ids and timestamps only. On successor issue, the predecessor's TTL drops to 60 s.
- **Binding:** hash of (`iss`, `sub`, `oid`/`client_id`, sorted role claims). Mismatch → 403.
- **Lifetime:** 15 min sliding, 60 min absolute **[call]** (D5). Expired or missing → 410. Unprotect failure → 400.
- **Invalidation:** only if a shard in this token's streams changed, or a parameter definition this query resolved changed.
- **Scale-out:** multi-instance deployments need a shared Data Protection key ring (fixed application name); chain tokens additionally need a shared `IDistributedCache`, which is then a readiness dependency.

#### 7.4.1 Continuation key ring (#96)

Every replica that can redeem a link must hold the key that protected it. Settings under `Federation:KeyRing` choose one of four ring sources; the host reports which one it found through the `continuation-keys` readiness check.

| Source | Selected by | Check |
| --- | --- | --- |
| **Shared directory** | `Path` (absolute) | Healthy, Degraded or Unhealthy, as below |
| **Ephemeral** | `Mode = Ephemeral` | Healthy. Keys live in memory: links die with the process and no other replica can redeem them. |
| **Host-supplied** | No `Federation:KeyRing` settings, and the host configured its own Data Protection key repository or registered its own provider | Healthy. The host owns storage, protection and rotation. |
| **Unconfigured** | None of the above | Degraded, with a startup warning. Data Protection's defaults apply: each replica keeps its own ring, so a link issued on one replica fails with 400 on another or after a restart. |

- **Ambiguity:**
  - `Path` or `Mode = Ephemeral` together with a host-supplied Data Protection setup fails startup.
  - A host-supplied setup is any of: a provider registered before or after the gateway's own, a different key repository, a different key encryptor, or key generation turned back on.
  - `Path` with `Mode = Ephemeral`, or a `Mode` other than `Ephemeral`, also fails startup.
  - With no `Federation:KeyRing`, any of those means the host owns the ring, including a key encryptor configured on its own.
- **Not detectable:** the gateway can't tell that several replicas all run Ephemeral or Unconfigured; each one sees only itself. The deployment guide says so.

Shared directory:

- **Provisioning:**
  - The operator creates the directory (owner-only, `0700`, owned by the gateway's user) and, once, a marker file `ignixa-keyring.id` in it on the shared storage.
  - Without the marker the gateway never creates the directory, a key or the lock file. This is how a share that isn't mounted, leaving an empty but writable mountpoint, is kept from becoming a private ring.
  - Without the marker the replica stays Unhealthy and retries, naming the missing marker and the setting, not the path. The lock holder checks for the marker again before creating a key.
  - If the marker disappears later, the replica treats it as a storage outage (below).
- **At rest:**
  - `Certificate:Path` (PKCS #12) and the optional `Certificate:PasswordEnvironmentVariable` encrypt new keys with the certificate's RSA key.
  - `PreviousCertificates` (each with `Path` and the optional `PasswordEnvironmentVariable`) only decrypt.
  - Without a certificate, startup fails unless `AllowUnencryptedKeys = true`, which logs a warning on every start. A certificate together with `AllowUnencryptedKeys` is refused as contradictory.
- **Certificate checks at startup:**
  - A certificate that can't be loaded, has no private key, isn't RSA, or fails an encrypt-and-decrypt round trip refuses startup. The same applies to each previous certificate.
  - One that has expired, or expires within 30 days, starts with a warning and a Degraded check. A restart must not fail while the certificate still decrypts.
- **Certificate rotation is two-phase**, because a key written with the new certificate can't be read by a replica that doesn't have it:
  1. Add the new certificate to `PreviousCertificates` on **every** replica.
  2. Then make it `Certificate` and keep the old one in `PreviousCertificates` until no key encrypted to it is still needed.
  - Making it primary first breaks any replica not yet updated as soon as a key written with it becomes the default. That replica reports Unhealthy and refuses the links protected with that key.
- **Files and permissions (Linux):**
  - The gateway writes every key and its lock file owner-only (`0600`), whatever the process umask, and publishes a key under its final name in one step.
  - Startup refuses a plaintext key (one stored unencrypted, whatever the current certificate setting) whose file mode lets other users read it. It is judged on the key file alone, wherever it sits: directory permissions and symbolic links in the path aren't used to excuse it. The files are enumerated through the configured path as given, which is the path the repository reads.
  - A plaintext key at 0644 under a private parent is therefore refused. SMB mounts, where the mount fixes file modes, need a `file_mode` with no "other" access (for example `0600`), or a certificate.
  - Startup warns when the group can read a plaintext key.
  - Encrypted keys, revocations and malformed files are not judged here.
  - If the check can't run (an I/O error, or 10 seconds without an answer), startup carries on. The cycle repeats the check before the replica becomes ready, and reports Unhealthy while a key is exposed.
- **Key creation is locked:**
  - Data Protection's own key generation is off. Every key, first or successor, is created by the gateway while it holds an OS lock on `ignixa-keyring.lock` in the ring directory: a handle opened with `FileShare.None`, which Windows enforces as a share mode and .NET on Linux as `flock`.
  - The lock ends with its holder's process, so a killed holder never blocks the others.
  - After taking the lock, the gateway reads the ring again and creates a key only if one is still needed.
  - The storage must enforce that lock across every replica that mounts it. A mount without cross-host locking isn't supported, and the gateway can't detect it. Examples are NFS with `nolock` or `local_lock=all`, or a Linux SMB client that keeps `flock` local.
- **When a key is needed:**
  - **First key:** needed when the ring has no usable default key, as Data Protection's resolver decides at the current time. That covers an empty ring and one holding only expired, revoked or undecryptable keys, for example after restoring an old backup.
  - **Successor:** a ring whose default key expires within 3 days (Data Protection's 24-hour refresh plus its 2-day propagation window) and has no later key also needs one. The successor activates when the current key expires.
    - A successor that can't take the lock for 3 consecutive cycles reports Degraded, naming the current key's expiry. A single miss is ordinary contention with a peer that is creating it.
  - **Clock skew:**
    - With no usable default key, a ring that holds an unrevoked key *created* more than 5 minutes (Data Protection's allowed clock skew) after this replica's clock came from a replica whose clock is ahead. This replica creates nothing, reports Unhealthy and names the clock.
    - Data Protection itself accepts smaller skew.
    - A pending successor activates in the future but was created in the past, so it doesn't count: a ring whose current key was revoked gets a new key at once.
- **Start and readiness:**
  - Startup never waits for the ring, and shutdown never waits for a cycle: each cycle runs off the start path and is abandoned at shutdown, so a hung share call blocks neither.
  - A background cycle runs at once, then every 60 seconds while the ring has a usable default key, and every 2 seconds while it doesn't.
  - Data Protection loads and caches its ring at startup, possibly before the first key exists, and keeps a cached ring for up to a day. So whenever the cycle sees a key appear or a revocation change, it expires that cache, through the key manager's cache-expiration token, on every path through the cycle. A key revoked on the share therefore stops working on every replica within one cycle.
  - **Revoked keys:** after every successful read of the ring, the cycle hands the gate the ids of the revoked keys, as one set replaced whole. The gate reads the key id from a link's payload header and refuses a revoked one before calling Data Protection, for every purpose, and refuses to issue a link whose payload names one. A payload without a readable header goes to Data Protection, which rejects it. A failed read never replaces the set, so an outage can't shrink it. A ring that Data Protection's failed refresh puts back from before the revocation therefore can't honour the revoked key, whether or not it was the default.
  - Once the ring has a usable default key, the cycle loads the ring with one protect-and-unprotect round trip. Until then the check is Unhealthy, so the replica isn't ready.
  - **Usable until:** the cycle's probe protects through the serving Data Protection provider and reads the key id from the payload header: a 4-byte magic value, then the key id. Only that key, looked up in the ring and not revoked, sets the deadline, to its expiry. The cycle publishes that time with each result.
    - When the probe's key is older than the assessed default, the cycle expires the provider's cache. Data Protection refreshes an expired ring in the background and serves the old one meanwhile, so the cycle re-probes for up to 5 seconds, off the request path and ended at shutdown. If the provider still holds the older key (its refresh stalled, failed or is slow), the replica has seen the current key that peers already issue links under but can't redeem them, so it is Unhealthy, and retries every 2 seconds. The gate stays open until the older key it still serves ends, for the links it can redeem. An outage in which the ring can't be read saw no handover and stays Degraded; once a replica is known to lag, only a probe that shows it has caught up clears that, and a failed or unprovisioned cycle never does. Readiness and the gate's deadline both come from one decision over what the cycle knows (the loaded key's deadline, known lag, the last outcome, warnings), published to the gate in one write and decided again at the current time on every readiness probe. A replica that can't read the share at all doesn't see a rotation either: it stays Degraded while its loaded key is valid, even if peers already issue links under the successor. If the key the provider serves is missing from the ring, revoked or expired, the replica is Unhealthy and the gate closes at once, whatever other usable keys the ring holds.
    - At rotation, Data Protection's resolver already prefers the successor from 5 minutes before it activates. The 60-second cycle therefore always confirms the successor before the old key ends, and, with the 5-second re-probe absorbing the background refresh, readiness doesn't drop across the handover.
    - Readiness probes read only that published state and the clock, never the share. A cycle stuck on the share therefore leaves the replica ready while its loaded key is valid, and Unhealthy from the moment it expires.
  - A replica that can't create a key never falls back to an unlocked one: protecting a link fails instead (500), and the check stays Unhealthy while the cycle retries.
  - While the latest assessment finds no usable key, or a key positively exposed, or the loaded key's usable-until time has passed, the gateway refuses to protect or redeem a link itself, without consulting Data Protection. The gate holds the same usable-until time that readiness publishes, so the two can't disagree. During a share outage with a loaded, unexposed key, both stay open (Degraded).
- **Read-only ring:** a ring that can be read but not written (a probe file can't be created, or the lock file can't be opened for writing) is Degraded while it still has a usable default key, because the next successor can't be written. Without one it's Unhealthy.
- **Storage outage:**
  - When a cycle fails, the host keeps running and retries. Failures include an unreachable share, a missing marker and a malformed element in the ring.
  - It reports Degraded while the keys it last loaded are usable, because Data Protection still serves from that ring. A share outage therefore doesn't take every replica out of readiness at once.
  - Otherwise it reports Unhealthy.
- **Revocation record (#134):** `RevocationsPath` names a directory outside the ring and its backups whose marker `ignixa-revocations.id` holds a random id (empty = not provisioned); startup refuses it when it is the ring or inside it (component-resolved path comparison, unbounded) or a marker with that id is found in the ring (bounded search for aliases), nothing is placed while the ring is unprovisioned, it warns when it shares the ring's storage, and a shared ring without one is Degraded (alongside the ring's own warnings); entries are known by name (`revoked-<key>.json`, `revoked-before-<ticks>.json`; damaged content is honoured from the name and Degraded, never repaired; a `revoked-*` name that can't be read closes the gate until a clean read); invariant: once a replica has seen a revocation in the ring or the record, no later read, outage or restore makes the key acceptable there, and what it saw is recorded (the ring's own revocation elements, including absent keys and revoke-alls covering no current key); a revoke-all up to clock + 5 min counts as now, one later is refused but never recorded, and no key is created while any is in the future; record reads are bounded (5 s), writes share one per-check budget after the ring's own work, at most two calls ever outstanding; re-revocation on the share takes the ring lock; a replica is not ready until one check has read both record and ring since start; while the ring has no usable key, issuing and redeeming answer 503 `transient`, except a link under a revoked key (400); behaviour and limits in the paging guide.
- **Rotation, backup and compromise:**
  - Keys are never deleted, so outstanding links stay redeemable until they expire.
  - Back up the directory and every certificate's private key together. Anyone who can read both can forge continuation links for this deployment.
  - On compromise, replace the directory (with a new marker) and the certificate, then restart every replica. Every outstanding link then fails with 400 and clients restart their searches.
  - After a live key is revoked, or the ring is replaced without a restart, a replica that hasn't run its next cycle yet (up to 60 seconds) can refuse links protected with the replacement key.
- **Known limits:**
  - SMB and NFS locking haven't been tested on live shares; only local disks have been.
  - A follow-up issue tracks it.
- **Blob or Key Vault storage** is out of scope for v1; a follow-up issue tracks it.

### 7.5 Chains and `_has` (depth 1)

Each chain occurrence is an **independent existential test**; two occurrences of the same chain parameter may be satisfied by different targets.

**Resolution mode.** Both modes send the primary search to every shard; they differ in **where the join happens**.

- **`Passthrough`** — *join inside each shard.* The chain parameter is forwarded unchanged; each shard resolves it against its own data; results are merged. One call per shard, no sub-queries, no key cap. Exact **only** if every reference on that path stays on the shard; a cross-shard absolute reference on a Passthrough path is a silently missed match.
- **`Distributed`** — *join in the federation.* Sub-query the target on all shards, then send each shard a rewritten query with its **own-side forms** for its own keys and **registered-base absolute forms** for other shards' keys (below). Exact for same-shard and cross-shard references; costs an extra round, the `MaxChainKeys` cap and large request bodies.

**Mode is chosen per reference path, not per deployment**, because placement is usually path-specific: with patient-compartment placement `Observation.subject → Patient` never leaves the shard, while `Observation.performer → Practitioner` may. Configuration (`ChainResolution`):

- `Default`: `Distributed` (the safe mode).
- `Passthrough`: a list of `SourceType.referenceParameter:TargetType` paths the operator asserts are shard-local (e.g. `Observation.subject:Patient`). A path is matched exactly; a chain whose hop is not listed is Distributed.
- The same list governs `_has`: `Patient?_has:Observation:subject:code=X` uses Passthrough when `Observation.subject:Patient` is listed.
- Every Passthrough path is verified by the patient-co-located oracle run, including a negative control that shows what a cross-shard reference on that path would miss (§15).

Examples, with Sarah as `Patient/p1` on shard A and `Patient/p2` on shard B:

| Query | Mode | Backend calls |
|---|---|---|
| `Observation?subject:Patient.name=Sarah` | Passthrough (`Observation.subject:Patient` listed) | every shard gets the query unchanged |
| same | Distributed | `Patient?name=Sarah` on all shards → A: `Observation?subject=` own-side form(s) of `p1` plus the registered-base absolute form of `p2` on B (e.g. `https://B/Patient/p2`); B: `Observation?subject=` own-side form(s) of `p2` plus the registered-base absolute form of `p1` on A (see *Search-value forms*) |
| `Patient?_has:Observation:subject:code=X` | Passthrough | every shard gets the query unchanged |
| same | Distributed | `Observation?code=X` on all shards → resolve each `subject` to its owning shard → `Patient?_id=…` only on owning shards |

**Search-value forms.** A backend matches search values against the references it *stores*; a relative value such as `Patient/p1` does not by itself restrict a match to the local shard.

- **Own-side forms** are the search values used to select keys owned by the shard being queried. The backend profile must prove that the values match all supported local reference encodings (relative, canonical absolute, and approved aliases) without matching a foreign-base reference with the same type and id. This proof is specific to the path and query shape. A relative search value can be used only if proven safe; the own-absolute form (`{BaseUrl}/Type/id`) on Microsoft FHIR Server is a **candidate**, not certified, until the compatibility run (§15) passes. If a rewrite needs own-side forms and lacks this proof, reject the request with 400.
- **Foreign keys** use proven absolute search forms drawn from the owning shard's canonical `BaseUrl` and approved `LinkBaseAliases` (§4.2), never an authority taken from the caller's request (Host or forwarding headers). The emitted forms must cover every supported stored form for that owner without matching local or other-owner references with the same type and id. Certify the emitted forms and stored coverage together for the exact typed path, rewrite operation, queried shard, and current registry; emitting a canonical absolute alone is sufficient only if that coverage is proven.

**Admission rules:**
- Target type unambiguous per hop (explicit type modifier or single-target reference parameter); else 400 asking for a type modifier.
- Terminal modifiers preserved intact. `:missing` on a chain terminal and `:not` across a chain → 400.
- Only on a **certified chain-path allowlist** (known reference forms, witnesses cannot be contained resources).
- Canonical-reference chains and nested `_has` → 400.
- A distributed `_has` needs no native `_has` advertisement: the federation sends the source sub-query and the targeted `_id` primary, its count, or both (see Transport in §7.5). The stock prototype catalog admits it only in its certified full view (§9.2).

**Distributed forward chain** — `Observation?subject:Patient.name=Sarah`:
1. Sub-query `Patient?name=Sarah&_elements=id` on all shards in parallel, paging to exhaustion → set of `(shard, Patient, id)`.
2. Cap `MaxChainKeys` = 1000 distinct keys (exactly 1000 valid; proven overflow → 400 `too-costly`). Zero keys → empty result.
3. **Per-shard rewrite.** For backend shard X, replace the occurrence with one occurrence whose OR-list holds the proven **own-side** form(s) for keys on X and the proven **absolute** form(s) for keys on other shards (see *Search-value forms*), for example `subject=<own-side form of a>,https://fhir-west.internal/Patient/b`. Each shard therefore receives a different rewritten query. AND with other occurrences is preserved.

   **Forward-chain transport exception.** For each shard's completed primary rewrite, form-decode each key and value once and compare them case-sensitively. If any two pairs have the same key and value, use GET even when the shard supports POST. Preserve every occurrence's raw spelling and position.

**Distributed reverse chain** — `Patient?_has:Observation:subject:code=1234-5`:
1. Sub-query `Observation?code=1234-5` on all shards, fetching the elements the reference parameter's FHIRPath expression depends on (full resources when not provably a single element) **[call]**.
2. Resolve each extracted `Patient` reference with the classifier (§7.7): relative → the Observation's shard; known absolute → the named shard; foreign → ignored.
3. Bounded by `MaxChainSourceRows` (5000 scanned) and `MaxChainKeys`; overflow → 400 `too-costly`.
4. **Targeted primary:** query only shards that own at least one resolved Patient, each with `_id=` its own ids. Shards with no keys are not queried.

**Transport:** rewritten requests use `POST [shard]/[type]/_search` when the profile allows, else GET. A request whose form-decoded key/value pairs repeat uses GET, because a Microsoft form POST collapses the repetition in its self link; the raw spelling of every occurrence is kept. The method is chosen before sending, is used for both the primary and the count, and binds the cursor. GET is not assumed to fit an arbitrary URL: once witness discovery is complete, the host's side-effect-free size check measures every generated request each surviving owner will be sent, in its selected method against the registered base, before any target call. The primary is measured at the page size that owner is sent: the plan's, capped by the owner profile's `MaxCount`. Count-only plans check only the count, `_total=none` generates no count, and a requested total checks both. Any request that does not fit → `too-costly`, not a backend failure, with no re-encoding, deduplication or retry. No split requests (split OR-lists overlap; split ANDs need a cross product). Sub-query timeout 15 s (as in the Cosmos provider) within the request deadline.

**Certified alternatives bound:** a path certification may record `MaxReferenceAlternatives`, the longest generated reference OR-list (alternatives counted as sent, each key in each form) the owner was proven to honour arm by arm; a fresh distributed forward search, or any `_revinclude` page (first or continued, each compiled anew), whose list for that owner has more alternatives is refused with 400 `too-costly` before it is sent, never split or truncated; a saved forward rewrite that the current bound no longer admits is not rebuilt, so its continuation returns 410 Gone and the client repeats the original search, which then gets 400 if it is still over (the stock prototype catalog certifies 3).

**Certified token alternatives bound:** a shard's search certification may record `MaxTokenAlternatives`, the longest token OR-list (`code=a,b`, `_id=a,b`; alternatives counted as written, comma-separated) the shard was proven to honour arm by arm; unset means lists of any length, as before, but only on a shard that proves token alternatives at all: a shard that does not is sent no token list of two or more values, whatever bound it once had, and a single value is no OR list. It holds every token list a shard is sent. A caller's token predicate, and a chain terminal of token type (sent unchanged as a forward chain's witness sub-query, a reverse chain's source sub-query, or inside a passthrough chain), with more alternatives than the smallest bound of any shard is refused at planning with 400 `too-costly` and no backend call. A distributed reverse chain's generated `_id` list for an owner holds the distinct target ids its source-side sub-queries witnessed, so its length cannot be known before they run; it is refused with 400 `too-costly` when it is longer than that owner's bound, before any primary or count request is measured or sent. The source-side sub-queries have been sent by then. They are the reverse chain's ordinary witness search, with no budget of their own: every call is charged to the request's existing backend-call allowance and response-byte budget and runs under its deadline and the 15 s sub-query timeout, bounded by `MaxChainSourceRows` and `MaxChainKeys` (§7.8, §8). A plan may outlive the view it was made under, so every executor holding the current capabilities rechecks, before its first call, each token list the plan sends unchanged (a kept token predicate, a chain terminal, a reverse chain's terminal sub-query) against the current bound of every shard it is sent to: the reverse-chain resolver refuses with `too-costly` before any sub-query, and a count before any count call. A count given a generated list over an owner's current bound is refused the same way. None of these is split or truncated. A saved reverse-chain `_id` list longer than the owner's current bound is not rebuilt, so its continuation returns 410 Gone, and a saved query whose token list no longer plans returns 410 on redemption; the client repeats the search. An include's `_id` fetch is the one list that is split (§7.6).

### 7.6 Includes and revincludes (targeted, per page)

- Computed from **this page's matches only**, after the page cut. Includes never consume `_count` or a match cursor; a resource included on page 1 is included again on page 3 if it belongs there.
- **`_include=Observation:subject[:Patient]`:** extract references (§7.7) and group authorized, routable non-match targets by `(shard, type)`. For each nonempty group reached, request all its distinct ids with one `_id` search, by POST if supported, otherwise GET; when the owner certifies `MaxTokenAlternatives` (§7.5), request them as consecutive `_id` lists of at most that many, in discovery order, each followed to its end before the next. The ids are distinct and `_id` matches by identity, so the lists select disjoint resources and, fully drained, hold exactly one list's; they are emitted in list order, then each backend's order, which need not be the order of one unsplit search, so under overflow the retained includes are the first in that order. No continuation carries include state, so no cursor changes. Before each list's first fetch, the host fit predicate checks the exact POST form body or GET request-target with `_count = min(ids in the list, owner MaxCount, MaxIncludesPerPage − retained + 1)`. A request that does not fit refuses the whole search with 400 `too-costly`, without identifiers, partial results, further splitting, retry or verb switch. Overflow proven in one list stops the group and every later list and group. Optional target type honoured. The stock prototype catalog admits only the typed `Observation:subject:Patient`, in its certified full view; a shard's untyped `Observation:subject` declaration counts toward that certification (§9.1, §9.2), while a client's untyped request stays refused.
- **`_revinclude=Observation:subject[:Patient]`:** for page matches owned by shard X, query X with its proven own-side forms and every other shard with its proven registered-base absolute forms of X (`subject=https://X/Patient/a,…`), in parallel. See *Search-value forms* (§7.5).
- `MaxIncludesPerPage` = 1000. On overflow: emit what was fetched, add `search.mode=outcome` (`code=incomplete`, "included resources truncated").
- Dedup per page by `(shard, type, id, versionId)`; a resource that is a match is not repeated as an include.
- For forward includes, filling the limit exactly is not truncation. Only a further distinct, validated resource proves overflow: keep the retained resources, add one `incomplete` warning and stop without measuring or fetching any later group.
- Versioned references (`Patient/p/_history/2`): v1 includes the **current** version and adds an outcome warning **[call]** (vread includes are v2).

### 7.7 Reference classifier (shared)

Used by chains, includes and revincludes. Classifies each `Reference.reference` literal (kept verbatim) relative to the shard the containing resource came from: relative `type/id` (→ same shard), relative versioned (→ same shard, version retained), absolute matching a shard `BaseUrl`/`LinkBaseAliases` (→ that shard), foreign absolute (ignored), contained `#id` (ignored), identifier-only (ignored). Ids are case-sensitive. Extraction evaluates the search parameter's FHIRPath expression over `ResourceJsonNode.Parse(…).ToElement(schema)`, using the same selected schema as search planning (`Ignixa.Serialization` / `Ignixa.FhirPath`).

### 7.8 Runtime budget

Live, not estimated: a per-request counter decremented on every backend call (including retries and `next` follows), plus caps on response bytes, buffered matches/includes and elapsed time. Defaults `40 × shardCount` calls, 64 MB, 30 s **[call]**. Exhaustion → 400 `too-costly` (deterministic) or 504 (time). Non-progressing or cyclic `next` links are a shard failure.

## 8. Failure semantics

| Situation | Behaviour |
|---|---|
| Needed shard errors / times out / returns malformed Bundle | 502 / 504 with OperationOutcome naming the shard alias. Retriable with the same `ct`. |
| Backend dropped a parameter (§6.2) or violated sort order (§7.3) | 502, `code=exception`, names shard and parameter. |
| Circuit breaker open for a needed shard | 503 fast-fail. |
| Backend 4xx on an advertised parameter | 502 (capability drift) + health signal. |
| Backend 401/403 (federation credential problem) | 502 + health signal; never forwarded as the caller's 401/403. |
| Budget exhausted | §7.8. |

Deadlines: request 30 s; backend call 10 s; chain sub-query 15 s — all within the request deadline. Cancellation propagates. Resilience via `Microsoft.Extensions.Http.Resilience`: per-shard circuit breaker, one retry on idempotent GET within budget, no hedging, no redirect following. Partial results are not offered in v1.

**Shared breaker (accepted v1 risk).** Each shard's breaker is shared by every caller. A timed-out call, or a 408, 429 or 5xx response, counts against it whoever caused it. One authorised caller can therefore trip a shard's circuit, so other callers get 503 for that shard. That needs admitted searches that outlast the backend-call deadline, or enough volume that the shard throttles the federation's credential. The first attempt after the break, from any caller, is the single recovery probe. Only a probe failure that counts against the backend extends the break. A probe that proves nothing, because its caller cancelled or the request's meter or credential refused it, makes the next attempt the probe. Results stay fail-closed, and no data is exposed. v1 keeps timeout and 429 counting for fast-fail. The gateway's caller admission limits (§10.4) bound how much of that load one principal, and one replica, can generate; they mitigate the risk but do not remove it, because a principal within its limits can still trip a breaker. See the security audit, [docs/security/v1-audit.md](../../security/v1-audit.md), finding M-1.

## 9. Capabilities

### 9.1 Federated CapabilityStatement

- Fetched from each shard at startup and every 10 min; a failed refresh keeps the last-known-good statement and raises a health signal; a shard never fetched makes the service not-ready.
- Resource types: those every shard supports `search-type` for.
- Search parameters: base-spec parameters for the selected release that every shard advertises (by `definition` canonical, or code + type), intersected with the federation's support matrix. Each immutable capabilities snapshot is bound to the same search specification used by the planner. The specification wraps Ignixa's selected-release base definitions; parser and builder instances are created per compilation.
- The published FHIR version comes from the selected schema. Each shard's reported version must match the specification's exact, ordinal accepted-version allowlist; R4 accepts `4.0.0` and `4.0.1`. A mismatch refuses the shard rather than converting or silently falling back.
- `searchInclude` / `searchRevInclude`: intersection of explicit values; no wildcards. One narrow exception, for the stock prototype catalog's full view only (§9.2): a shard whose Observation `searchInclude` explicitly lists the untyped `Observation:subject` counts as declaring `Observation:subject:Patient`. Values compare ordinally. Wildcards (`*`, `Observation:*`, `Observation:subject:*`), other paths, other target types and other spellings never count. The view publishes only `Observation:subject:Patient`, never the untyped value, and a client's untyped `_include=Observation:subject` stays refused: `subject` is polymorphic and `Patient` is its only certified target. Each shard's raw declarations and the generic intersection are unchanged.
- `_sort`: `_lastUpdated` only. Interactions: `search-type`, and `read` only via the proxied route when `ProxyReads` is on.
- Modifier support comes from the backend profile, not `/metadata`.

### 9.2 Backend profiles

A `BackendProfile` per certified server type declares: `self`-link normalisation; POST `_search` support, size limits and `NextLinkRedemption`; max `_count`; exact-count support by query shape; `_lastUpdated` ordering (precision, tie stability); replayable `next`; supported modifiers per parameter type; certified chain paths; next-link and reference base forms.

- **Verified, not asserted:** at startup the profile must match `CapabilityStatement.software` name and version range, and the shard must pass probes — unknown parameter under strict → 400; `_sort=_lastUpdated&_count=1` → monotone; `next` redeemed twice → same entries. A mismatch makes that shard, and so the service, not-ready.
- Modifier and chain-path matrices are **generated from the compatibility run** and checked in.
- **Prototype full view:** the stock prototype catalog widens its certified reference view to `_include=Observation:subject:Patient`, distributed `_has` on `Observation.subject` and token lists of at most 3 only when every owner, independently, declares `Observation:subject:Patient` or `Observation:subject` (§9.1; mixed declarations across owners are fine). The declaration grants nothing by itself: whichever form it declares, every owner passes the same proofs — the reference-path certification, complete inventories, discriminating token witnesses for Patient `_id`, Observation `_id` and Observation `code`, exact paged answers to every prefix of one to four arms in both comma spellings, full-view planning, and the gateway's own include and distributed reverse-chain resolvers on every witness pair in both directions. No native `_has` advertisement is required, because the federation performs the reverse join. A missing qualifying declaration or missing witnesses keep the reference view; a failed proof after complete discovery leaves the host cold. This does not extend to `Passthrough`.
- Profile order: `MicrosoftFhirServer` first (Phase 0), `Ignixa` second (Phase 5). Uncertified backends are rejected in v1.

## 10. Security

### 10.1 Caller authorisation (D2)

- The federation is an OAuth2 resource server (Entra ID; issuer/audience = federation).
- **Authorisation is by role claims only** (Entra app roles, as Microsoft FHIR Server uses), mapped in configuration to readable resource types. **Tokens carrying any SMART scope (`patient/`, `user/`, `system/`, `launch*`) are refused with 403** in v1; `.well-known/smart-configuration` is not served.
- vNext [V1](../../vnext/decisions.md#v1): write grants are a separate `WriteRoles` map; a role is either a read or a write grant, never both, and a write grant reads nothing.
- **Confused-deputy rule:** backends see only the federation's read-only credential. A role mapped to a type means "may read all data of that type on all shards"; operators must only grant such roles to callers entitled to that.
- Enforced at every stage: primary search, chain sub-queries and their witnesses, include/revinclude types, proxied reads, every continuation. A chain or `_has` through an unauthorised type → 403, decided after caller admission (§10.4) because a POST search carries its chains in the body; an include of an unauthorised type is omitted with an outcome.
- v2: SMART support via backend compartment search (`Patient/{id}/[type]`) plus local membership verification with Ignixa's compartment definitions.

### 10.4 Caller admission limits

Every search, proxied read and, when writes are enabled, qualified write (`POST`, `PUT` or `DELETE` on an owner-qualified route) is admitted only after authentication and the caller's grant for the route's resource type (for a write, its write grant) succeed, and before any body read, continuation, ledger, store or shard work. A caller refused at that point gets exactly the refusal it got without limits and spends nothing; a refused write's body is never read. Authorisation that needs the query itself comes after admission, because a POST search's parameters are in its body and the same search must behave the same by either verb: a chain or `_has` through an unauthorised type (§10.1) spends one token and holds its permits until its response completes, and is refused with 403 while the caller is within its limits, or 429 or 503 when it is not. `/metadata` and the health probes are not limited.

- **Principal:** the admission key is a SHA-256 digest of the pinned issuer and exactly one non-blank `oid`, or, when the token has no `oid`, exactly one non-blank `sub`. Roles and client identifiers are not read, so changing them never widens a budget, and no claim value is kept or emitted. Continuation binding (§7.4) derives the key the same way and keeps its own stricter v1 requirements for a search (exactly one `sub`; client-identifier forms agreeing; without an `oid`, a client identifier). A read or a write needs only the key, so one identity has one budget across searches, reads and writes: a repeated or blank `oid`, or no `oid` and no single non-blank `sub`, is refused with 403 (a repeated or missing `sub` already fails token validation with 401).
- **Limits** (`Federation:Limits:Callers`, all positive, validated at startup, enabled by default): `MaxConcurrentRequests` per principal (default 4); one continuously refilled token bucket per principal of `RequestsPerMinute` (default 1200, 20 a second) with `Burst` (default 100); and `MaxConcurrentRequestsTotal` across all callers (default 16). Every authenticated search (GET or POST) whose route type the caller may read, continuation redemption, owner-qualified proxied read and qualified write spends one token and holds one principal and one replica permit from that one bucket on admission, whatever its outcome; a repeated redemption of the same `next` link, inline or cached, is charged each time, because each does real backend work. Backend calls, retries and includes stay under the per-request budgets (§7.8), not extra tokens. The burst is not a page ceiling: the bucket refills while a client pages, so a full-speed drain at the measured 31.6 ms a page gets about 270 pages before a refusal, and at 77.3 ms a page its demand stays below 20 a second. A qualified write is one request and one token whatever its body. One HTTP request is still not assumed to be one unit of work for future bundles or import, which will need their own accounting.
- **Order and refusal:** principal concurrency, then process concurrency, then one rate token. A refusal is immediate (no queueing), keeps no permit, spends no token and never touches a breaker: 429 `throttled` when the principal is over a limit, with `Retry-After` in whole seconds (rounded up) for the rate limit; 503 `transient` when the replica is full. An admitted request holds its permits until it completes, fails or is cancelled. A permit is released when the server finishes with the response, which can be slightly after the client has received it, so a client running at exactly its concurrency limit can occasionally get 429 and should retry. Release does not mean the client has received the data. A refused continuation is not redeemed: it is not consumed and its lifetime is not extended, so a client retries the same `next` URL after `Retry-After`.
- **Transmission:** a response that holds permits (search, continuation page, proxied read, write) is passed to the server in slices of at most 64 KiB, each awaited, so the permits are held, and released only when the response is disposed, until the server has accepted the last slice, not until the client has received it; a slow client's backpressure therefore keeps them held. Data the server, the transport or anything between it and the client still buffers after that point is outside the replica limit. Once the response starts, the client has one more `Federation:Timeouts:Request` period to take it; then the connection (or HTTP/2 stream) is aborted and the permits come back. The deadline is disposed with the response, and once disposed it never aborts the connection. Kestrel alone cuts off neither a stalled nor a slow reader: measured on loopback with its default minimum data rate, a 32 MiB response to a client that stopped reading was still being sent after 45 s over HTTP/1.1, and an HTTP/2 stream stays blocked on its flow-control window. A reader that keeps up within the period gets the whole response; a very slow download is cut off. The replica limit is load shedding, not fairness: four busy principals can fill it.
- **Refill:** the bucket refills continuously at exactly the configured rate, a fraction of a token at a time, measured on the monotonic clock read inside the admission lock (a wall-clock step grants or withholds nothing, and a bucket's refill mark never moves backward); nothing is rounded up, so 601 a minute admits 601 a minute. `Retry-After` is the exact wait rounded up to whole seconds (computed directly, not through a 100 ns `TimeSpan`), so the same request, retried after it, succeeds when nothing else used the bucket.
- **Scope:** limits are in memory and per replica, so N replicas admit up to N times each limit, and a restart resets them. A replica tracks at most 10,000 principals (a constant, not a setting). A principal is forgotten only when the table is full and it has nothing in flight and a full bucket, which is the state of a principal never seen, so forgetting never restores a spent budget. Each idle principal has exactly one entry in a set ordered by when its bucket becomes full, removed when it is admitted again, so finding one to forget inspects one entry however large the table and however often principals come and go. A new principal that finds the table full of active or depleted principals gets 503 `transient` (reason `principal_capacity`); known principals continue. That check comes first, and only for a principal not yet tracked; nothing is allocated for a principal until it is admitted.
- **Telemetry:** the counter `federation.caller.rejections`, tagged only by `reason` (`principal_rate`, `principal_concurrency`, `process_concurrency`, `principal_capacity`).

### 10.2 Backend credentials

Per-shard managed identity or client credentials with a **read-only** role. No caller-token passthrough in v1. A vNext per-shard `WriteAuth` must name a different principal, not merely another audience or secret reference; it is read only when writes are enabled, reads never use it, and in A1 nothing acquires it. Credentials are attached only to requests whose scheme, host, port and base path match the shard's `BaseUrl` or a `LinkBaseAliases` entry; any other backend link is a shard failure. Redirects are not followed.

Clients that follow `fullUrl` directly authenticate to the shard with their own identity, so the shard enforces its own authorisation on those reads.

### 10.3 Data handling (D4)

- Backend base URLs are **client-visible by design** (`fullUrl`); hiding topology is not a goal. Resource content is never modified, so signatures and backend `ETag`s stay valid.
- Federation-generated links (`next`, `self`, proxied-read `entry.link`) point at the federation.
- **Audit:** per request — caller (`iss`, `sub`/`oid`, roles), full parameter list, shards touched, counts, outcome — to a protected sink, no resource content. `traceparent` and `X-Federation-Caller` (opaque caller id) are forwarded to backends for correlation.

## 11. Response shaping

- **`entry.fullUrl = {shardBaseUrl}/{type}/{id}`** — the resource's real URL. Relative references inside the entry resolve against its shard, matching §4.1, so `_include`d targets (same-shard or cross-shard by absolute reference) resolve in-Bundle by exact `fullUrl` match.
- **`entry.link`** `relation=alternate`, `url=[base]/shards/{alias}/{type}/{id}` — present only when `ProxyReads` is on, for clients without shard access.
- **`entry.extension[source-shard]`** `valueString = alias` (`http://ignixa.io/federation/StructureDefinition/source-shard`; a stable identifier that need not resolve, defined as one constant in Core).
- `search.mode` = `match` / `include` / `outcome`; `search.score` dropped.
- Resources returned byte-for-byte as the shard returned them.
- `Bundle.link`: `self` (applied predicates), `next` (`[base]/[type]?ct=…`). No `previous`/`last`.

## 12. Architecture

```mermaid
flowchart LR
  C[Client] --> API[Minimal API endpoints]
  API --> AUTH[AuthN + role policy]
  AUTH --> PLAN[Planner<br/>Ignixa.Search classify, rewrite]
  PLAN --> CHAIN[Chain / _has resolver]
  CHAIN --> EXEC[Stream executor + merge]
  EXEC --> INC[Include resolver<br/>targeted by reference]
  INC --> SHAPE[Shaper + token]
  SHAPE --> C
  CHAIN & EXEC & INC --> SC[IShardClient<br/>strict, tripwire, link-origin check]
  SC --> S1[(Shard 1)]
  SC --> SN[(Shard N)]
  CAP[Capability aggregator<br/>last-known-good] --> PLAN
  STATE[(IDistributedCache<br/>chain snapshots)] --- EXEC
  C -. follows fullUrl .-> S1
```

### 12.1 Projects

```text
Ignixa.Federation.slnx
src/
  Ignixa.Federation.Core/      # immutable shard registry and IShardClient contract (Core.Shards), parameter occurrences (Core.Search), planner, rewriter, reference classifier, merge, budget, token snapshot model
  Ignixa.Federation.Shards/    # IShardClient HTTP implementation, backend profile definitions, auth handlers, resilience, capability fetch
  Ignixa.Federation.Api/       # host: minimal APIs, authN/Z, shaping, DI, OpenTelemetry
test/
  Ignixa.Federation.Core.UnitTests/
  Ignixa.Federation.Shards.UnitTests/
  Ignixa.Federation.Tests.Integration/   # federation + backend containers + oracle
  Ignixa.Federation.Tests.Compatibility/ # certified backend profile runs
```

`IShardClient` is defined in Core (`Ignixa.Federation.Core.Shards`): it takes parameter occurrence lists and returns entries plus an opaque stream cursor. Shards implements it over HTTP. No mediator.

The host composes one immutable `IFederationSearchSpecification` per federation view from the selected Ignixa schema and base search-parameter manager. The specification supplies release-specific resource and parameter definitions, compilation and reference classification; request lexing and trace alignment remain release-independent. Search capabilities, planning and reference extraction share that composition. This is a per-view choice, not a per-shard provider or a global version switch.

## 13. Extension path (v2+)

1. **Write placement + routing** (`IShardRouter`, e.g. by patient compartment with a placement registry): writes, targeted searches, and — if the router guarantees uniqueness — an optional shard-less logical read. This is the petabyte path.
2. SMART on FHIR (§10.1 v2 path).
3. More sort parameters via certified sort profiles; multi-level chains; include paging; partial results (`Prefer: federation-partial=allow` + `Preference-Applied`); `_elements`/`_summary`.
4. An in-process Ignixa partition as a shard implementation behind `IShardClient`.

No 2PC / system partition.

## 14. Observability

OpenTelemetry metrics on the `Ignixa.Federation` meter: shard call attempts sent over the network, each once, by alias, stage and outcome, with each attempt's latency from its own send (by `ok`/`failed` only, to bound series), and calls none of whose attempts was sent counted apart, by reason, so they move neither a shard's error ratio nor its latency (the series the alerts count with `increase()` or `rate()` start at zero for every configured shard, for every outcome the alerts count); breaker state and transitions; requests by route, status, issue code and how they ended (completed, request deadline, transmission deadline, client closed, failed), each recorded once when its response has been written or aborted, with latency and charged shard calls, and by route and a closed result (`ok`, `server_error`, `client_caused`) whose every combination starts at zero; budget exhaustion by resource; shard failures; include truncation; continuation redemptions by the store the token names and their outcome, decided with the request's end (the outcomes the paging alert counts start at zero); caller signing-key refreshes, each failure counted from zero, and the wall-clock time of the last success, so a replica whose keys are aging toward their one-hour bound is alerted on before it turns not ready; and readiness, overall and per check (healthy, degraded, unhealthy). Every label value comes from a closed set (configured aliases, route names, statuses, host-chosen issue codes, fixed outcome names); no label carries a caller identity, resource id, query text or token. Each instrument tagged with a shard alias has its series limit sized for twice the configured shards, so no shard's series fold into the SDK's untagged overflow series. Export is OTLP, metrics only (this meter, ASP.NET Core hosting and Kestrel, the .NET runtime), with no exemplars and a resource of exactly `service.name`, `service.version`, `service.instance.id` and an optional `service.namespace` (an operator may set only the last two, validated; the namespace names the deployment, and every shipped alert rule is evaluated per deployment), and off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set; traces are not exported, because framework spans carry URLs with search values. A collector that is down or slow never delays startup, readiness or a request. The `shard {stage}` activity (alias and stage only) remains for in-process listeners. Health: readiness per replica from capability, signing, store and shard-capability checks; the readiness gauges are published every 30 s, and only when export is configured, so a default host runs no extra readiness cycle. Alert rules and their runbook ship in `deploy/observability/` and the operator documentation; their thresholds start from the measured load figures and are tuned on real traffic. Write-ledger, catalog and evidence-store signals are added with those components.

## 15. Testing

1. **Unit:** rewriter alignment and round-trip corpus (modifiers, prefixes, escaping, `+`, empty values, repeated keys, comma ORs, chains, `_has`, per-shard relative/absolute OR expansion); reference classifier relative to source shard (versions retained); merge with short/empty pages and exhaustion; key-based skip including the vanished-key → 410 path; budget; token binding, expiry, double redemption; capability intersection; role admission and SMART refusal.
2. **Differential oracle:**
   - *Unique-id corpus:* synthetic data with ids unique across shards. Oracle = one server holding the union with all references relative; shards hold a partition where same-shard references are relative and cross-shard references absolute. Federation results are mapped `(shard, type, id) → (type, id)` and compared with the oracle: set equality with multiplicity over the **concatenation of all pages**, per-page include membership, and for `_lastUpdated` sorts equal sort-key sequences with set equality within tie groups. Seeding preserves `meta.lastUpdated`, or `_lastUpdated` cases assert invariants only.
   - *Colliding-id corpus:* the same ids on several shards. Expected = the tagged union of each shard's own answer to the per-shard rewritten query.
   - Placements: random, and patient-co-located. Each configured `Passthrough` path runs under patient-co-located placement and must equal the oracle; a negative-control dataset adds one cross-shard absolute reference on that path and asserts the Passthrough result misses it while Distributed finds it, documenting exactly what the operator's assertion covers.
   - Backends: Microsoft FHIR Server R4 containers on SQL Server containers (Testcontainers); Ignixa containers (`ghcr.io/brendankowitz/ignixa-fhir`) in Phase 5. Must run in CI without Azure.
3. **Fault injection:** fake shard that delays, 5xx's, drops parameters from `self`, returns out-of-order pages, foreign-host or cyclic `next` links, malformed Bundles.
4. **Compatibility:** each certified profile runs the query corpus and the semantic-certification datasets (AND occurrences, modifiers, OR alternatives) against a real instance; generates the modifier and chain-path matrices. The prototype full view (§9.2) is certified against each pinned backend's own `searchInclude` declarations, typed, untyped or both, and asserts that `/metadata` publishes only `Observation:subject:Patient`. Offline coverage adds typed, untyped and mixed declarations across owners, qualifying values beside wildcards, and non-qualifying declarations (wildcard-only, missing, other path, other target, other case) that keep the reference view.
5. **Multi-instance paging:** pages alternate across two instances sharing the key ring (and Redis for chain tokens); an instance is killed between issue and redemption; the same token is redeemed concurrently on both — all yield the same page.
6. **Load:** 16 and 50 shards with synthetic latency; memory and deadline bounds hold; document the measured all-shard availability and latency.

## 16. Phases

| Phase | Scope | Exit criteria |
|---|---|---|
| 0 | Scaffold; `IShardClient` (strict, tripwire, link-origin check, re-POST redemption, tracing); `MicrosoftFhirServer` profile + verification probes; capability aggregation; **rewriter + classifier spike, no execution** | Chain / `_has` / include / modifier corpus classified and rewritten correctly against `ParameterTrace`; MS FHIR Server passes probes |
| 1 | AuthN + role policy + SMART refusal; unsorted search; shaping; token snapshots; proxied read; failure semantics | Oracle set equality (both corpora); token tests; multi-instance paging incl. kill and concurrent redemption |
| 2 | Targeted includes / revincludes | Oracle with includes, per-page membership |
| 3 | Chains and `_has` (depth 1), distributed and per-path passthrough; live budget | Oracle with chains in both modes, incl. Passthrough negative controls; `too-costly` cases |
| 4 | `_lastUpdated` merge; `_total`; count-only | Ordered oracle equality |
| 5 | `Ignixa` profile; load at 16 and 50 shards; audit | Ignixa compatibility green; bounds hold |

## 17. Left to the builder

Config key names; token envelope wire format; exact default limits within the stated intent; Testcontainers layout; logging schema; the wrapping parameter-definition manager; untyped-chain detection details.

## 18. Owner decisions (resolved 2026-11-19)

| | Decision |
|---|---|
| D1 | Identity is server-scoped: `fullUrl` is the shard URL, which differentiates same-id resources; references follow standard FHIR semantics (relative = same shard). Replaces the asserted-unique `Global` model. |
| D2 | Reject SMART for now: role-claim authorisation only. |
| D3 | Microsoft FHIR Server primary; Ignixa second. |
| D4 | Backends are not hidden: `fullUrl` is the real backend URL; no content rewriting; proxied read is an optional convenience. |
| D5 | Retryable best-effort pages over live data; mostly stateless tokens. |
| D6 | 16 shards is a documented soft limit; load-test targets are 16 and 50 shards. |
| D7 | Unsupported parameters → 400 even under lenient handling. |

## 19. Review log

| Finding (reviewer) | Resolution |
|---|---|
| Patient-id injection unsound; restricted grants (Astra C1, Fable C2; round 2 `user/` and roles) | §10.1 role-only, SMART refused (D2) |
| Backends silently drop params under lenient handling (Fable C1; round 2 N1) | §6.2 guard + probe + tripwire + semantic certification |
| Merge can emit a wrong first page; sort contract vs real backends; instant precision (Astra, Fable H1) | §7.1, §7.3 `_lastUpdated` only, backend order authoritative, profile-certified |
| Offset re-fetch skips/duplicates; single-use links; crash between consume and cache; page cache = PHI (Astra, Fable M2/N4) | §7.4 immutable snapshots, re-execution, key-based skip, replayable links required |
| POST-initiated streams get huge GET `next` links (Fable N2) | §7.4 re-POST redemption |
| `fullUrl` vs in-Bundle reference resolution (Astra H4, Fable H3) | Resolved by D1: shard `fullUrl` + standard reference semantics + data-loading rule (§4.1); cross-shard references are absolute and match exactly |
| Duplicate identity / retroactive re-qualification (Astra) | Moot under D1 (duplicates are distinct resources) |
| Split OR-lists overlap; AND splits (Astra H5, Fable H5) | §7.5 POST or `too-costly` |
| Chain semantics; contained witnesses (Astra H6, round 2) | §7.5 admission rules, certified allowlist |
| Reference forms: versions, absolute, canonical (Astra H7, round 2) | §7.7 classifier relative to source shard; §7.5 per-shard OR expansion |
| Passthrough includes attach to backend pages (Astra H8, Fable M1) | §7.6 includes always federation-resolved, targeted |
| `_count=0` / `_summary=count`; ordinary `_total` (Astra H9, round 2) | §7.1, §7.2 |
| Projection ≠ parameter names (Astra M10) | `_elements`/`_summary` out of v1 |
| Ignixa builder clamps/throws on result controls; parser decodes (Astra M11, Fable Q1) | §6.1; Phase 0 spike |
| Estimated cost doesn't bound work (Astra M12, Fable M3) | §7.8 live budget |
| Token replay across auth contexts (Fable H2) | §7.4 binding |
| Capability refresh kills sessions (Fable H4) | §7.4 invalidation, §9.1 last-known-good |
| Fail-closed × all-shards availability; lookahead (Fable H6, N3) | §7.1 first shard then parallel; §3 D6 envelope |
| Backend credentials to foreign hosts (Fable H7) | §10.2 |
| Oracle feasibility (Fable H8) | §15 containers, two corpora |
| 300 / 409 on logical read (Fable M4) | Logical read removed (D1) |
| Audit (Fable M5) | §10.3 |
| Profiles asserted, not verified (Fable N5) | §9.2 |
| Distributed-only chains too costly (Fable round 2) | §7.5 `Passthrough` |
| Deployment-wide chain mode doesn't match path-specific placement (owner, 2026-11-19) | §7.5 per-path `Passthrough` list, `Distributed` default |
| Standalone vs Ignixa-hosted (Fable) | Standalone: Ignixa's seam hands over `SearchOptions.Expression`, reintroducing expression→string serialisation; Application layer unpublished |
| Topology hiding & content rewriting (Astra, Fable) | Dropped by D4 |
| Rename (2026-11-20, Forge) | Rename-only: product Ignixa Federation, .NET 11, Ignixa.Federation.* projects, source-shard extension URL; no design change |
| Registry and IShardClient contract placement (2026-11-20, Forge/Astra) | §12.1: the shard registry and IShardClient contract (Core.Shards), ParameterOccurrence (Core.Search) and options (Core.Configuration) are in Core; Shards holds the HTTP implementation and concrete profiles; v1 behaviour unchanged |
| Next-link redemption by start method (2026-11-20, Forge, review R5/R5b) | §7.4: GET starts follow GET; POST starts follow GET or re-POST per the profile's `NextLinkRedemption`; re-POST requires POST `_search` support. Matches `BackendProfile.RedemptionFor` |
| Version-neutral search specification (VP1) | §§2, 3, 7.7, 9.1 and 12.1: select one certified release per federation view, default R4, and share its schema and definitions across planning, publication and extraction. No mixed releases or conversion. |
| Pinned natives declare only the untyped `Observation:subject` include, so in the run on the two pinned native servers before this change the stock prototype catalog never certified its full view; scripted owners that declared the typed include already certified it (2026-12-15, Astra ruling a) | §9.1 narrow exception: an explicit untyped declaration counts as `Observation:subject:Patient` for the prototype full view, which publishes only the typed value; §9.2 unchanged proofs; wildcards never count. Also amended: §7.5 (a distributed `_has` needs no native `_has` advertisement and is admitted only in the certified full view), §7.6 (the stock catalog admits only the typed include, a shard's untyped declaration counts toward that certification, and a client's untyped request stays refused) and §15 item 4 (the full view is certified against each pinned backend's own declarations, and offline coverage adds typed, untyped, mixed and non-qualifying declarations) |

## 20. Prior art

ADR 2506 and prototype PR `brendankowitz/fhir-server#55`; Microsoft FHIR Server Cosmos provider (`FhirCosmosSearchService.PerformChainedSearch`, `PerformIncludeQueries`) and SQL `ContinuationToken`; Ignixa investigations (`docs/features/multi-tenancy/investigations/partitioning-modes.md`; `dev/distributed-sharding` branch); FHIR R4 search, bundle, references and http pages.
