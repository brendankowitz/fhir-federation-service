---
title: Recover from an outage
description: Detect, ride out and recover from a lost continuation store, a caller signing-key rotation or discovery outage, a lost or restored continuation key ring, and a failing shard, with the times measured in the drills.
sidebar_position: 16
---

# Recover from an outage

Each scenario below has been drilled against the real host: the drills in [`test/Ignixa.Federation.Tests.Integration/Drills`][drills] run in the ordinary test suite. Each gives its detection signal, what callers see, the operator's steps, how to verify, and the times the drill measured.

**About the times.** Every measured time comes from **in-process replicas, one machine, not a production RTO**. Replicas are in-process hosts, and the store, shards and identity provider are test fixtures. Where the gateway's own schedule dominates (refresh intervals, the breaker's break, the key-ring check), the drill ran that schedule on a simulated or shortened clock, and the table says so. Azure timings (a Redis restart, Azure Files restore, Entra key rollover, pod restarts) are **not measured**.

For the alert rules themselves, see [observability](observability.md#alerts-and-runbook) and [`alerts.yaml`][alerts]. Prometheus does not run in the drills. Each drill asserts the metric or readiness series an alert reads, and the promtool fixtures in [`alerts.test.yaml`][alerts-tests] prove the rules fire on such series.

## What to back up

| Item | Back up? | Why |
| --- | --- | --- |
| The continuation key ring directory (`Federation:KeyRing:Path`), **with its marker** `ignixa-keyring.id` | **Yes** | The only gateway state. A link is redeemable only while a replica holds the key that protected it. Without the marker, a restored directory is never written to. |
| The revocation record (`Federation:KeyRing:RevocationsPath`) | **Separately from the ring, or not at all** | It keeps keys revoked after the ring is restored from an older backup. A copy restored with the ring, or an older copy restored on its own, loses the revocations made since it was taken. |
| The private keys of `Federation:KeyRing:Certificate` and every `PreviousCertificates` entry | **Yes** | The key files are encrypted to them. A ring restored without its certificate is a lost ring (drilled). |
| Gateway configuration (`Federation` settings, shard rows, role grants, and the names of the secrets and environment variables they reference) | **Yes** | Needed to rebuild a replica. The secrets themselves belong to their own store (Key Vault, mounted secrets). |
| The continuation store (Redis) | **No** | A cache. Losing it costs outstanding cached links only. |

> **Whoever can read the backup (the key files and the certificate's private key) can forge continuation links for any caller, and read their contents.** Restrict the backup to backup operators, as you restrict the live ring. Where you can, store the certificate's private key apart from the key files. See [security](security.md).

## A2 Continuation store (Redis) lost

**Detection.**
- `FederationContinuationStoreDown` pages: `federation_health_check_status{check="continuation-redis"} < 2` on a replica for 5 minutes.
- The `continuation-redis` check is **Degraded** on every replica that uses the store, and `/health/ready` stays **200**: the replicas stay in rotation ([#132](https://github.com/brendankowitz/fhir-federation-service/issues/132)). The probe runs on demand, so the check reports the outage at once; the published gauge lags it by up to one publication period (30 s).
- `FederationNoReadyReplicas` does not fire, and `FederationReplicaDegraded` raises no second ticket for this check. Readiness alone doesn't show the outage: look at the check or the alert.

**Impact.**
- Following a cached link (`ct=r1.…`) is **503 `transient`**. It is never a 400 or a 500, and never another caller's page.
- A new search whose `next` link must be cached is 503 `transient`.
- Another caller presenting someone else's link is still **403 `forbidden`**: the binding is checked from the reference, before the store is asked.
- Reads, and searches whose link fits inline, with their `next` links, keep working, including behind a load balancer that honours `/health/ready`.
- If the store fails part-way through a redemption (its read, the successor's write, or the predecessor's shortening), that attempt is 503 `transient`. This holds whether the store operation never happened or its response was lost. Retry the same link promptly while it is still valid: in the drill, a retry served the page, with no entry duplicated or skipped across the whole chain, for every step in both forms, with a second caller's chain interleaved. A retry is not guaranteed to work later: if the shortening happened but its reply was lost, the link's entry has at most 60 s left, and no entry ever outlives its original deadline.
- An **unreachable** store answers 503 `transient`: retry later. A **reachable** store without the entry (expired, one whose shortened TTL has expired, or lost with the store's data) answers **410 Gone** (`not-found`): retrying won't help, so restart the search.

**Operator's steps.**
1. Restore the store as a standalone, unreplicated Redis server: restart it, restore it from its own persistence, or fix the network path. Do not fail over to a replica: the stock adapter refuses a replicated server, including a promoted replica that keeps its replication history, so cached paging would stay failed ([Server paging](server-paging.md#configure-stock-redis-paging) excludes failover). Do not restart gateway replicas; they need nothing, and the check turns Healthy on its own once the store answers. Do not flush keys by hand.
2. If the store came back **with its data** (from its persistence), outstanding links whose entries are still within their lifetimes redeem as before. An entry past its own deadline (by default 15 minutes sliding and 1 hour absolute, set by `Federation:Tokens`), or one whose shortened TTL has expired (a redemption whose reply was lost shortens the entry to 60 s), has lapsed: its link answers **410 Gone** (`not-found`), and the caller restarts the search.
3. If it came back **empty**, outstanding cached links answer **410 Gone** (`not-found`). Callers restart their searches. Nothing else is needed.

**Verification.**
- `continuation-redis` is Healthy and publishes 2 on every replica, and `FederationContinuationStoreDown` resolves.
- `federation_continuations_total{store="cache",outcome="unavailable"}` stops increasing.
- A synthetic search with a long query (so its link is cached) drains to its last page across replicas.

**Measured** (in-process replicas, one machine, not a production RTO; every run):

| Step | Time |
| --- | --- |
| Store down to `continuation-redis` Degraded on both replicas (`/health/ready` stays 200) | 2–30 ms |
| Store down to the published `continuation-redis` series reading 1 | 195–829 ms, with the publication period shortened to 1 s. Shipped: up to 5 s at start, then 30 s; the alert then waits `for: 5m`. |
| Store restored with its data to the first successful page of an outstanding link | 6–36 ms |
| Store restored empty to the first successful page of a restarted search | 8–26 ms |
| Mid-redemption failure: a retry of the same link to its page | 11–51 ms |

**RPO.** None for gateway state: the store is a cache. If the store loses its data, outstanding cached links are lost, and the caller restarts the search.

## A3a Caller signing keys: rotation, retirement, discovery outage

The gateway attempts to fetch the authority's discovery document and JWKS at start and every 5 minutes, and a token signed by a key it hasn't fetched triggers an attempt, at most once every 30 seconds. That schedule governs **attempts** only. The key set it holds is trusted for 1 hour from its **last successful** fetch. Failed attempts after that fetch don't shorten or extend the hour. See [authentication](authentication.md).

**Detection.**
- Rotation and retirement raise no alert and need none.
- If discovery stays down past the hour, the `caller-signing` check becomes Unhealthy and `/health/ready` is 503. `FederationReplicaNotReady` fires (`check="caller-signing"`) after its 5 minutes. Replicas that fetched together expire together, so `FederationNoReadyReplicas` may follow.
- Before that hour, each failed attempt logs the warning `Caller signing configuration refresh failed.` and counts in `federation.caller_signing.refresh_failures`, and `federation.caller_signing.last_success` stops moving. `FederationCallerSigningRefreshFailing` tickets about 17 minutes after the last success (its condition is over 15 minutes, then 1 minute pending), and `FederationCallerSigningKeysExpiring` pages at about 42 minutes, about 18 minutes before the replica turns not ready ([#133](https://github.com/brendankowitz/fhir-federation-service/issues/133)). That lead time holds only while the replica's clock agrees with Prometheus's: a replica clock running N minutes ahead delays both alerts by N.

**Impact.**
- **New key, published ahead.** The issuer publishes a second key in its JWKS, and the gateway picks it up at its next scheduled fetch. Tokens signed with the new key are then accepted at once, without a restart, and the old key's tokens keep working.
- **New key, signed with before the gateway fetched it.** Its tokens are 401 until the triggered refetch, at most 30 s later. [SigningReadinessTests][signing] covers this.
- **Old key retired.** While fetches succeed, its tokens are **still accepted until the gateway's next scheduled fetch** (up to 5 minutes), then refused with 401 and a `Bearer` challenge. The 5-minute window is kept by design ([#133](https://github.com/brendankowitz/fhir-federation-service/issues/133)), and the drill fails if it grows. While fetches fail, the window grows to the **maximum key age: 1 hour** from the last successful fetch, after which no token is verified at all (below). A key the gateway already knows never triggers a refetch.
- **Discovery unavailable for less than the hour.** Tokens under keys the gateway already holds keep working, but no key change reaches it: a newly published key's tokens stay **401**, and a retired key that is already loaded stays **accepted until the hour from the last successful fetch ends**. The "up to 5 minutes" above holds only while fetches succeed.
- **Discovery unavailable past the hour.** Every authenticated request is **503 `transient`**, before any shard call. No token is verified on stale keys, including tokens that would have been valid.

**Operator's steps.**
1. **Planned rotation.** Publish the new key at least 5 minutes before signing with it; Entra ID does this itself. Nothing to do on the gateway.
2. **Retiring a key urgently** (for example, the issuer's key is compromised). Retire it at the issuer, then restart the replicas so they fetch at once instead of within 5 minutes. A restart fetches at start, but the drill did not measure that path. A restart helps only while discovery is reachable. If it isn't, a restarted replica comes up not ready (it has no keys), and the replicas that kept their loaded keys accept the retired key for up to an hour from their last successful fetch: take the affected replicas out of rotation, or block their traffic, while you restore discovery.
3. **Discovery unavailable.** Restore the replicas' egress, DNS or TLS path to the authority (`Federation:Host:Authority`). The gateway retries every 30 s; no restart is needed. Do not disable token validation.

**Verification.**
- `caller-signing` is Healthy and `/health/ready` is 200, and `federation.caller_signing.last_success` is within the last 5 minutes.
- A synthetic search with a token from the current key is 200, and one with a retired key's token is 401.

**Measured** (in-process replicas, one machine, not a production RTO). These times are the gateway's schedule, run on a simulated clock; the real time of each step was under 1 s:

| Step | Time |
| --- | --- |
| New key published to the gateway holding it | 300 s simulated (the 5-minute scheduled fetch) |
| Old key retired to its tokens refused | 300 s simulated (the next scheduled fetch) |
| Discovery down to not ready | 55–61 min simulated: 1 hour from the last successful fetch, which preceded the outage by up to 5 minutes; the drill steps 1 minute at a time. The exact boundary (ready at 59:59; at 60:00 not ready, and a search authenticated a second earlier is 503 before any shard call) is [SigningReadinessTests][signing]' `SnapshotThatExpiresDuringAuthentication_FailsClosedBeforeShardWork`. |
| Discovery restored to ready | 30 s simulated (the retry cadence) |

**RPO.** No gateway state; the keys come from the issuer.

## A3b Continuation key ring: rotation, revocation, backup and restore

See [configure the key ring](server-paging.md#configure-the-key-ring) for the settings, the marker and the lock.

**Detection.**
- Rotation raises no alert. A replica creates the successor 3 days before the current key expires, and every replica issues under it once it becomes current.
- A lost, unreadable or unprovisioned ring makes the `continuation-keys` check Unhealthy (or Degraded while a loaded key is still valid). `FederationReplicaNotReady` fires with `check="continuation-keys"`.
- A ring call that hangs (a share that stops answering) is bounded: 10 s per call, 30 s for a check's ring work. The check then ends as in an outage, and the `continuation-keys` description names the call that didn't answer ("reading its keys", "taking its lock", ...). The record is still read and written meanwhile. After 10 minutes one replacement call may be made, and at most two calls are ever outstanding. **Restart the replica** once the share answers if the description still says calls are stuck. A key creation or revocation already issued may still finish when the share answers; see [A hung share call](server-paging.md#keep-a-revocation-record-outside-the-ring).
- A revocation record (`RevocationsPath`) that a replica can't read (marker missing or without an id, unreadable, or not answering within 5 s) before it has completed a check that read both the record and the ring, or that holds a file starting `revoked-` whose name can't be read as an entry, or an entry dated beyond the clock, makes the check Unhealthy; one it can't read after that is Degraded. A damaged entry (content unreadable or not matching its name) is Degraded and named. The health description names the record's setting and, for an entry, the file.
- A search or `next` GET that needs the key ring while it has no usable key answers **503 `transient`**; only a link under a revoked key is 400.
- Clients start getting 400 `invalid` on `next` links that worked before.

**Impact.**
- **Rotation.** Links protected under the old key keep redeeming on every replica while that key is retained and not revoked.
- **Revocation.** A revoked key's links are **400 `invalid`** on every replica, within one check of the ring (60 s shipped).
- **Lost ring (no backup).** A replica on a new, provisioned, empty ring creates a key and is ready. **Every outstanding link is 400**; new searches work.
- **Restored ring missing a key.** Links under the missing key are 400. Links under keys it holds still redeem, and new searches work. If the restored keys are still valid, the replica uses them and creates none.
- **Restored ring holding only an expired key.** The replica creates a new usable key under the ring's lock and is ready, and new searches work. Links under the expired key **still redeem** while their own continuation deadline holds: Data Protection decrypts with expired keys, and only revocation or removal stops them.
- **Restored ring without its certificate.** Every key is undecryptable, so this is a lost ring: all outstanding links are 400 and a new key is created. That replica took 5–6 s to become ready, against under 0.5 s for the others.
- **Restored from a backup taken before a revocation.** With a [revocation record](server-paging.md#keep-a-revocation-record-outside-the-ring) kept outside the ring's backups, the revoked key **stays refused**: every running replica refuses it throughout, a replica that starts on the restored ring refuses it from its first check, and a replica revokes it on the share again. A replica that hasn't read the record since it started isn't ready until it has. The record can't catch a revocation made and rolled back by the restore before any replica's next check (about 60 s), or, for a replica that can't read the record at the time, before that replica's next check; nor, on Linux, an entry whose name a power loss right after it was written lost, if the ring is restored and the replicas restart before anyone notices. **Without a record** (no `RevocationsPath`), the backup reinstates the revoked key and its links redeem again on the restored replica.

**Operator's steps.**
1. **Compromise.** Follow the [compromise procedure](server-paging.md#configure-the-key-ring): a new directory and a new certificate, then restart every replica.
2. **Revoking one key.** Revoke it on the share (Data Protection's `IKeyManager.RevokeKey`, as a peer would). Every replica refuses its links within one check. Keys are never deleted.
3. **Restoring from backup.**
   1. Restore the directory **with its marker**. Leave the revocation record as it is: don't restore it with the ring.
   2. Supply the certificate, and any `PreviousCertificates`, the keys were encrypted to.
   3. **Repeat every revocation made since the backup was taken.** The record covers every revocation a replica saw, but not one made and rolled back before any replica's next check.
   4. Start replicas. If the restored keys are all expired, revoked or undecryptable, one replica creates a new key under the lock and the others take it.
4. **No backup.** Provision a new directory and its marker, and start the replicas. Tell clients to restart their searches.
5. **Removing a mistaken revocation record entry.** Running replicas write a deleted entry back, which is the safe direction. To remove one: stop every replica, delete the entry file (`revoked-<key id>.json` or `revoked-before-<ticks>.json`), then start them. If the key was also revoked on the share, that revocation stays. The same steps are all anyone needs, so **whoever can write the record's directory can remove a revocation before a restart**: keep it writable by the gateway's user only where the storage allows (replicas warn once when it isn't).
6. **Revocation record unreadable** (marker missing or without an id, storage unmounted, denied or hung). Running replicas stay ready (Degraded), keep refusing what they know and keep reading the ring; a replica that restarts meanwhile stays not ready. Restore access to the record; usually no restart is needed. A call that never returns (a hung mount) keeps the record unavailable: after 10 minutes one replacement call is made (logged), but never more than two calls are outstanding, so if that one hangs too the record stays unavailable until one of them returns. A read hung at one file still has every entry's name refused (names are read before any file), but entries peers write after it began are not seen until it returns or the replacement reads them. **Restart the replica** once the storage answers if it stays Degraded, and not before: a revocation it saw but couldn't record yet lives only in the running replica. A file starting `revoked-` whose name can't be read as an entry (another extension such as `.jsn` included), or an entry dated beyond the clock, makes every replica not ready until it is removed or renamed and the record is read cleanly again; an outage meanwhile doesn't lift it. A revoke-all in the ring dated beyond the clock leaves every replica without a usable key, creating none, until it is removed or the date passes.
7. **A damaged revocation record entry.** The `continuation-keys` description names the file, for example `revoked-3f2c…json`. The replica honours it from its name (that key, or every key created before that date, stays refused) and leaves it alone. If its content is only unreadable to the gateway's user (access denied, an I/O error on that file), give that user read access back; the next check reads it. Rebuild its content from its name rather than deleting it: while any replica runs, a deleted entry it remembers is written back anyway.
   - `revoked-<key id, 32 hex digits>.json` holds `{"v":1,"key":"<the same key id with hyphens, for example 3f2c0a1e-…>","seen":"<a UTC time, for example 2026-12-28T00:00:00.0000000Z>"}`.
   - `revoked-before-<ticks>.json` holds `{"v":1,"before":"<the ticks as a UTC time>","seen":"<a UTC time>"}`, the time written with 7 fractional digits and a `Z`; in PowerShell, `[DateTime]::new(<ticks>, 'Utc').ToString('o')`.
   - Write it to a temporary name in the same directory and rename it over the damaged file. The next check reads it, and the replica turns Healthy.
   - If its content names a different key or date, the replica refuses that too. Before you repair or remove the entry, revoke on the ring any key the entry was meant to revoke. Such an entry naming the key in use can leave the replica Unhealthy until it is repaired (#163).
   - Delete the file instead only after confirming that the key or date it names is revoked on the share or no longer matters, and then with every replica stopped (step 5).

**Verification.**
- `continuation-keys` is Healthy on every replica, and `/health/ready` is 200.
- A link issued by one replica redeems on another.
- A link under a revoked key is 400, including after a restore.

**Measured** (in-process replicas, one machine, not a production RTO; every run):

| Step | Time |
| --- | --- |
| Successor written to both replicas issuing under it | 182–242 ms (whole phase) |
| Revocation written to refused on both replicas | 111–200 ms, with the ring check shortened to 100 ms. Shipped: within one 60 s check. |
| Fresh replica on a ring restored from backup, start to ready | 198–409 ms |
| Replica on a new empty ring (ring lost), start to ready | 256–280 ms |
| Replica on a restore missing a key, start to ready | 225–335 ms |
| Replica on a restore holding only an expired key, start to ready (creates a key) | 240–377 ms |

**RPO.**
- **With a backup:** links protected under keys created after the backup are lost. A link lives at most `Federation:Tokens:AbsoluteLifetime` (1 hour by default).
- **Without a backup:** every outstanding link is lost.

Either way the caller restarts the search; no data is lost.

## A4 Shard slow, flaky, down, or refusing the gateway's credential

**Detection.**
- `FederationShardBreakerOpen` fires on 3 or more opens of one replica's breaker in 10 minutes, with the state above zero, for 2 minutes.
- `FederationShardErrorRatio` fires on shard-caused failures (`timeout|throttled|server_error|transport|malformed`) above 5% of sent calls, with at least 100 calls in 10 minutes.
- `FederationShardAuthFailing` fires on 3 or more `auth_failure` calls, or `credential_unavailable` unsent calls, in 15 minutes.
- `federation_search_shard_failures_total{shard}` names the failing alias.

**Impact.**
- A search that needs the shard is a whole-request failure that names only the shard's alias. It is **never a partial bundle presented as complete**:

  | Shard state | Answer |
  | --- | --- |
  | Slow, past `Federation:Timeouts:BackendCall` | 504 `timeout`, "did not respond in time" |
  | Down | 502 `exception`, "failed" |
  | Circuit open | 503 `transient`, "temporarily unavailable", and nothing is sent to the shard |
  | Credential unavailable or refused | 502 `exception` |

  Drilled with `_total=accurate` and with `_include` over a failing owner: both are 502, with no total and no partial entries.
- **Flaky.** A failed GET is retried once. In the drill, east failed the first attempt of each of two searches with a 503 and answered the retry. Both searches returned complete bundles, with the breaker still closed. Each such search is still a failed attempt in the breaker's window (and the error ratio), so a shard failing every other call is absorbed only while the breaker's window holds enough successes. Once at least half of 5 or more attempts in 30 s have failed, the breaker opens, and searches get 503 until a probe succeeds.
- A first page that needs only healthy owners is served with its `next` link. That link is a whole-request failure once it needs the failing shard.
- Requests that don't need the shard still succeed, for example a qualified read of another owner.
- **Readiness stays 200.** A replica is not taken out of rotation for one shard.
- The breaker is per replica: 5 or more attempts in 30 s with half failing open it for 15 s. The first attempt after the break is the probe, and its success closes the breaker.

**Operator's steps.**
1. Map the alias to the shard (`Federation:Shards:{n}:Alias`) and check the shard itself: its health, the network path, and throttling.
2. For `FederationShardAuthFailing`, check the gateway's identity for that shard: the managed identity's role assignment, or the client secret's expiry and mount (`Auth`).
3. Do not restart gateway replicas for a shard outage. Restarting only resets each replica's breaker and sends traffic to a shard that is still down. Once the shard answers, each replica's next attempt after its 15 s break closes its breaker.

**Verification.**
- On each replica whose breaker opened (`federation_shard_breaker_state` above zero during the outage), `federation_shard_breaker_transitions_total{to="closed"}` increases and the state returns to 0. A replica whose breaker never opened records no transition: a short outage, a replica that didn't call the shard, or credential failures, which leave the breaker closed.
- `federation_shard_calls_total{outcome="ok"}` resumes on every replica that calls the shard. For a credential outage, `auth_failure` calls and `credential_unavailable` unsent calls also stop increasing.
- A synthetic search that spans the shard returns every owner's matches.

**Measured** (in-process replicas, one machine, not a production RTO; every run):

| Step | Time |
| --- | --- |
| Shard fully down (every call dropped) to its breaker open | 1.3–4.5 s. With six of the shard's failures already in the 30 s window (from the flaky, down and slow steps, each run with the breaker closed), the first search refused unsent was the 5th search of the outage, in all three runs. Each outage search costs an attempt and a retry, about 0.2 s apart. |
| Shard recovered to the first complete search (callers searching every 250 ms) | 15.1–15.5 s (the 15 s break, then one probe) |
| Credential fixed to the first complete search | 134–589 ms |

The drill sets the shard call deadline to 2 s; the shipped default is 10 s. Credential token caching in the managed-identity and client-secret providers was not drilled: a fixed role assignment may take effect only when a cached token expires.

**RPO.** No gateway state; the shard holds the data.

[drills]: ../../test/Ignixa.Federation.Tests.Integration/Drills
[alerts]: ../../deploy/observability/alerts.yaml
[alerts-tests]: ../../deploy/observability/alerts.test.yaml
[signing]: ../../test/Ignixa.Federation.Tests.Integration/Search/SigningReadinessTests.cs
