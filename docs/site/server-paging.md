---
title: Paging and continuations
description: Operate inline and cache-backed federation next links across replicas and diagnose paging failures.
sidebar_position: 10
---

# Paging and continuations

**Stock paging is inline by default; Redis is opt-in.** With Redis configured, the same search route can issue a short reference when the replay state outgrows the inline budget. If the gateway cannot issue a required next link, it fails the whole page rather than returning a successful Bundle without `next`. [HTTP implementation][route] · [Redis registration][stock-redis] · [cached HTTP tests][cached-http].

## Follow a page, not a shard cursor

For an admitted paged search, follow the Bundle link whose `relation` is `next`. Send an authenticated **GET to the returned URL unchanged**, even if the first page came from a form `POST …/_search`. The URL is built from the federation public base, the original resource type and a single opaque `ct` parameter. Inline and cached links use the same client contract. Do not add `_count`, repeat the filters, or POST the token. If a successful Bundle has no `next`, stop. For client examples see [Follow opaque search pages](client-paging.md); for executable search shapes see the [search support matrix](status.md). [Dispatcher and Bundle construction][route] · [HTTP continuation tests][http-tests] · [cached HTTP tests][cached-http].

The token saves **how to resume**, not the results. The protected state includes the original query and method, effective streams and rewrites, page size, replay cursors and their last emitted resource keys, plus dependency revisions. The endpoint replans the saved query, checks today's grants and stream compatibility, then reissues backend requests and resumes after the saved anchor. Resolved distributed-chain rewrites are reused rather than rerunning witness discovery. There are no buffered FHIR resource bodies between requests. Retrying the same inline link does not consume it, but replay against changing shard data is **not** a point-in-time read: a missing anchor means restart, not “skip ahead.” [Search route][route] · [snapshot codec][codec] · [replay tests][http-tests] · [design §§7.3–7.4][spec].

## What protects the link?

- **Encryption and integrity:** For inline links, the issuer protects a versioned binary envelope with ASP.NET Core Data Protection under the purpose `Ignixa.Federation.Continuations.Inline.v1`, then encodes the ciphertext as canonical unpadded Base64Url. Cached links protect the reference and the stored envelope separately. Neither format is a JWT or a plaintext payload with a separate signature. The protector documents the framework default packaging (AES-256-CBC plus HMAC-SHA256); the code calls `IDataProtector`, not a hard-coded cipher or a separately configured continuation signing secret. The bearer token authenticates the HTTP request; its signing key is not the continuation key. [Protector][protector] · [cached token service][cached] · [authentication and host registration][host].
- **Caller binding:** A SHA-256 digest binds the validated issuer, subject, object ID (or client ID if no object ID), and ordinally sorted role values. The digest is inside the protected envelope; it is not its signature. Role order does not matter, but changed roles or identity can give 403. Possession of the link is not authorization: the endpoint also rechecks current grants on redemption. [Binding format][binding] · [dispatcher][route] · [authorization and replay tests][http-tests].
- **Handling:** Treat full next URLs as sensitive. Redact `ct`, query strings and authorization headers in proxies, traces, tickets and synthetic checks. The snapshot contains query and replay data even though it does not carry resource bodies or bearer credentials. Record the endpoint, status, time since issue and issuing/redeeming replica instead. [Protector data boundary][protector] · [query frame and replay][route]. See [Security](security.md).

### Replica and rollout checklist

1. Provision a **durable, access-controlled key ring shared by all replicas of this gateway**: set `Federation:KeyRing` as in [Configure the key ring](#configure-the-key-ring), or configure Data Protection in your own host. Keep the fixed application discriminator `Ignixa.Federation`. Do not share the ring across unrelated environments. [Host setup][host] · [cross-instance and wrong-ring tests][http-tests] · [shared-ring tests][ring-tests].
2. Rotate by adding keys while retaining the decryption keys needed by outstanding links. Do not delete the ring on pod replacement. A missing key, different discriminator or wrong purpose fails authentication of the envelope (400), even when the caller presents a valid bearer token. Sticky sessions can hide this mistake until a pod is drained. [Protector][protector] · [redemption tests][redemption].
3. Before draining replica A, obtain a next link on A and follow it through B using the same caller and public URL. Repeat after a restart and across a key rotation. Synchronize clocks and deploy compatible shard registries, definitions, token size limits and effective page sizes. Shared keys solve decryption, **not** replay against a different search plan. [Cross-instance, revision and page-size tests][http-tests] · [protector bounds and clock checks][protector]. See [Deployment and replicas](deployment.md).
4. **Sorted links need every serving replica upgraded.** Shared keys are necessary, not sufficient. Certify privately, then roll out publicly: the stock profile never issues a sorted link, so bring up two **upgraded** replicas outside public traffic, an issuer A and a non-issuer B, with the same sort-certified configuration, the shared key ring and the same caller. Issue a sorted first page on A and redeem its next link on B with the path and `ct` unchanged, through a private route to B that applies the same path handling as the public ingress (the link is built on the public base, so sent unchanged it reaches the public ingress, and sent straight to port 8080 it fails if the base includes `/fhir`). Then upgrade **every** replica that can receive a next GET, and only then admit public sorted traffic. An unsorted token passing step 3 does not prove sorted compatibility. If you isolate sorted traffic to a dedicated upgraded pool instead, give that pool its own configured public base so that both its searches and the next GETs it emits stay on the pool: the next link is only `{public base}/{type}?ct=…` and carries no `_sort`, so routing on `_sort` strands continuations. [Sorted continuation redemption][route] · [sorted snapshot codec][sorted-codec].
5. **Roll back with sorted links in mind.** A binary without the sorted decoder cannot read a sorted link. For an inline token, the older replica's protector answers first: 400 for a wrong ring or tampered token, 403 for a different caller, 410 for a link outside its validity window or whose saved dependency revision changed; a sorted link that passes all of those, including one whose plan or anchor drifted (visible only after decoding), gets 400 `invalid` without calling any owner, whereas on an upgraded replica 410 means the proof, plan or anchor genuinely changed (or the link expired). Before rolling back to one, drain sorted chains. Stop admitting sorted first pages, both `GET /{type}?_sort=…` and form `POST /{type}/_search` carrying `_sort`, but keep serving `ct`-only next GETs, including the successors they issue, on upgraded replicas whose sort certification, public base, compatible configuration and keys are unchanged; if the ingress cannot reliably tell a sorted first page from an unsorted one (`_sort` may be percent-encoded, and a POST may carry it in its URL or its body), let only continuation GETs (`?ct=…`) reach the draining pool. Keep that routing until the [drain deadline](#drain-deadline) of the sorted chains has passed. It is not a fresh `AbsoluteLifetime` counted from the cutoff or from today: a first page admitted just before the cutoff issues its first token after its shard fetches, and that chain's deadline runs from that issuance. Removing sort certification instead makes those links 410 at once. The older route refuses a sorted search, so after rollback affected clients must restart without that sort unless an upgraded pool still serves them. Ordinary unsorted **inline** links without a requested total stay compatible in both directions; links that request a total need every `next` receiver upgraded first (see the [paged-total rollout row](troubleshooting.md#the-first-page-worked-then-paging-broke)), and cached references have separate rollout requirements below. The stock profile never issues sorted links, because it does not certify a stable `_lastUpdated` order; the checklist applies once a certified profile is enabled. [Search support matrix](status.md) · [Sorted endpoint tests][sorted-tests].

## Configure the key ring

Every replica that can receive a next GET must hold the key that protected the link. Choose the ring with `Federation:KeyRing`; the `continuation-keys` readiness check reports which one the host found ([design §7.4.1][spec]).

| Settings | Ring | `continuation-keys` |
| --- | --- | --- |
| `Path` | A directory every replica mounts | Healthy; Degraded when read-only, a certificate is near expiry, `RevocationsPath` isn't set, or the revocation record can't be read after the replica has reconciled it; Unhealthy (not ready) without a usable key, or until the revocation record has been read since start |
| `Mode` = `Ephemeral` | In memory, one replica | Healthy. Links die with the process. |
| None, and your host configures Data Protection itself | Yours | Healthy |
| None | Data Protection's per-replica defaults | Degraded, with a startup warning: another replica, or a restart, answers 400 |

The gateway can't tell that several replicas all run `Ephemeral` or the defaults: each one sees only itself, so that is on you. `Path` or `Mode` together with your own Data Protection setup refuses startup.

A shared directory, encrypted at rest with a certificate (PKCS #12, RSA, with its private key):

```json
{
  "Federation": {
    "KeyRing": {
      "Path": "/keys/continuation",
      "RevocationsPath": "/revocations/continuation",
      "Certificate": {
        "Path": "/certs/keyring.pfx",
        "PasswordEnvironmentVariable": "FEDERATION_KEYRING_CERT_PASSWORD"
      }
    }
  }
}
```

### Provision the directory once

**Create the directory and the marker `ignixa-keyring.id` on the shared storage, once.**
- Without the marker a replica never writes there. It stays not ready, and `continuation-keys` names the missing marker and the setting.
- The marker is what stops a share that isn't mounted, which leaves an empty but writable mountpoint, from silently becoming a private, per-replica ring.
- The image runs as the .NET images' non-root `app` user (`APP_UID`, 1654 in current images). The directory must belong to it, mode `0700`.

| Platform | One-time step |
| --- | --- |
| Docker Compose (named volume `keyring`) | `docker run --rm -v keyring:/keys busybox sh -c 'mkdir -p /keys/continuation && touch /keys/continuation/ignixa-keyring.id && chown -R 1654:1654 /keys/continuation && chmod 0700 /keys/continuation'` |
| AKS (Azure Files or another RWX volume mounted at `/keys`) | `kubectl exec deploy/ignixa-federation -- sh -c 'mkdir -p /keys/continuation && touch /keys/continuation/ignixa-keyring.id'`, with the volume's mount options giving uid and gid 1654 and directory mode `0700` |
| Azure Container Apps (Azure Files share mounted at `/keys`) | `az storage directory create --account-name <account> --share-name <share> --name continuation && az storage file upload --account-name <account> --share-name <share> --path continuation/ignixa-keyring.id --source ./ignixa-keyring.id` (any file content) |

If the marker disappears later, for example because the share was unmounted, replicas keep serving with the keys they loaded (Degraded) and never write a key until it's back.

### Keep a revocation record outside the ring

A ring restored from a backup taken before a revocation holds the revoked key unrevoked. `RevocationsPath` names a second directory, the **revocation record**, where replicas record every revocation they see in the ring, so a restore can't bring a revoked key back ([#134](https://github.com/brendankowitz/fhir-federation-service/issues/134)).

- **Provision it once, like the ring:** create the directory and, once, the marker `ignixa-revocations.id` in it, holding a **random id** (for example a GUID: `uuidgen > ignixa-revocations.id`), owned by the gateway's user, mode `0700`. A missing marker, or one with no id in it, means the record isn't provisioned: a replica never writes there and never mistakes an unmounted path for an empty record.
- **Keep it out of the ring's backups.** Startup refuses a `RevocationsPath` that is the ring directory or anywhere inside it, at any depth, proved by comparing the two paths with every link and junction in them resolved. A marker holding the record's id found in the ring (searched up to 8 levels deep, without following links or junctions inside it) is refused too, which catches what paths can't show, such as a bind mount. A link inside the ring that leads to the record isn't followed: a backup normally stores the link, not its target. Nothing is judged while the ring isn't provisioned (an empty mountpoint shows nothing): until it is, the record isn't read and the replica isn't ready.
- **Separate storage.** On the same storage as the ring it is allowed, with a startup warning: restoring that whole share rolls the record back with the ring and defeats it. On Linux "same storage" means the same device in `/proc/self/mountinfo`, or the same SMB `//server/share` or NFS source; on Windows, the same volume or UNC share root as written, so a mapped drive and the UNC path it maps to count as different storage: give the ring and the record in the same form. A snapshot of one backing volume exposed as two shares can't be detected from the replica.
- **Not set:** a shared ring without `RevocationsPath` is Degraded, with a startup warning, and a restored backup reinstates revoked keys. The ring's own warnings (a successor waiting on the lock, a read-only ring, an expiring certificate) are still reported alongside.
- **Entries:** one file per revocation, `revoked-<key id>.json`, or `revoked-before-<UTC ticks>.json` for a revoke-all (Data Protection's `RevokeAllKeys`, which revokes every key created strictly before its date). An entry is known by its **name**. Each is written owner-only (`0600`) to a temporary file, flushed to disk, and renamed into place only if no file of that name exists, so replicas writing the same revocation agree and a damaged file is never overwritten. The directory itself isn't flushed after the rename: on Linux a power loss right after an entry is written can lose its name, and if the ring is then restored and the replicas restart before anyone notices, that revocation is lost (a replica still running writes a lost entry back). Entries hold only key ids and dates, so who can read them doesn't matter (on SMB the mount fixes every file's mode anyway). The gateway refuses an entry that is itself a symbolic link. It warns once per process when the directory or an entry can be written by users other than its own: **whoever can write the record can remove a revocation before a restart.** The record's directory may be reached through a link.
- **Bounded:** each record read is abandoned after 5 seconds, and all the record writes of one check share one 5-second budget, done after the ring's own work (revoking on the share, creating a key), so slow record storage never delays a key rotation; writes that don't fit wait for the next check. No call starts while another is still running, except that one stuck for 10 minutes gets a single replacement (logged); at most two calls are ever outstanding, the startup check included, and past that the record stays unavailable until one returns or the replica restarts. A record read reads every entry's name before it opens any file, and what it has found is kept as it goes: one that hangs at a file (a stuck share, or a named pipe under an entry's name) still has every key its names give refused within that check, and once it returns late, whatever else it found (a key a damaged entry's content names, say) is refused too; such a read never counts as a clean one, so nothing is written back on its strength. **While a record read is stuck, entries written after it began are not seen** until it returns or is replaced at the 10-minute ceiling.

What each check does with it, before the ring is read and before readiness is decided:

- **Read the record.** A replica that hasn't yet completed a check that read both the record and the ring, and finds the marker missing or without an id, the directory unreadable, an entry that is a link, or no answer in time, is **not ready** and refuses every link: it can't know which keys a restored ring has reinstated. It retries every 2 seconds. Reading the record alone doesn't count; the same check must read the ring too. Entries a read had already taken in before it failed are kept and refused.
- **After that**, the same failures are an outage: the replica stays ready (**Degraded**), keeps refusing every key it already knows is revoked, and still reads the ring in the same check, so it learns new revocations there. Revocations it can't record yet are retried every check.
- **A damaged entry** (empty, not valid JSON, content that doesn't match its name, or content the replica can't read: access denied or an I/O error on that one file) is honoured **from its name**: `revoked-<key id>.json` refuses that key, and `revoked-before-<ticks>.json` every key created before that date. If its content is a valid entry for another key or date, that is refused too, but never recorded or revoked on the share on the strength of a damaged file. The replica stays ready, **Degraded**, naming the file; it never repairs it. See [recovery A3b](recovery.md#a3b-continuation-key-ring-rotation-revocation-backup-and-restore) to rebuild it.
- **A file that starts `revoked-` but whose name can't be read as an entry** (not a key id or a date, or another extension such as `.jsn`), or an entry that revokes every key created before a date more than 5 minutes beyond the replica's clock, makes every replica **not ready** with the gate closed: whatever it revokes is unknown. That stands until a complete, clean read of the record; a record outage meanwhile doesn't lift it. Remove or rename the file. One bad file never makes a replica forget anything: every file in the record is still read, and every revocation one names that stands on its own is refused (from a readable name, as an entry; from content naming something else, refused but never recorded), whatever else the record holds; only a revoke-all dated beyond the clock is left out. An entry that is a symbolic link is never followed, and one whose file can't be inspected (a stale handle, an I/O error) is skipped; either makes the record unavailable, names the file, and what its name says is refused meanwhile. A name is judged before its file is touched.
- **A ring that can't be read whole** (a file that can't be read, a revocation Data Protection can't parse) fails the check, as before, but every revocation that read did find is refused at once and recorded: a file that fails doesn't hide what the others revoke. A share call that hangs is bounded ([#176](https://github.com/brendankowitz/fhir-federation-service/issues/176)): see **A hung share call** below.
- **A hung share call** ([#176](https://github.com/brendankowitz/fhir-federation-service/issues/176)). Every call a check makes to the ring (checking its marker, the exposure scan, the write check, reading its keys, taking its lock, revoking or creating a key, expiring Data Protection's cached ring, each probe) waits at most 10 s, within 30 s for the whole ring part of a check; reading the keys may use all of the 30 s that is left, so a slow but working share is still read. A call that overruns is left running and the check ends there, as in an outage: the loaded key and any known lag stand (Degraded while that key is valid, not ready once it expires), the health description names the call (never a path), the record is still read at the start of every check and still written at its end, so a peer's recorded revocation is refused within a check and a revocation seen before the hang is recorded. While that call is outstanding no other ring call is made; after 10 minutes one replacement may be (logged), and never more than two are outstanding: past that the ring isn't called until one returns or the replica restarts.
  - A ring read that hangs part-way doesn't lose what it read: every revocation it found, before or after it was given up on, is refused at the next check and recorded. Nothing else of it is used: not its keys, not their creation dates, and it decides nothing (no state, no key). A revoke-all such a read finds, if within the clock skew window, is kept like the ring's: it is applied to every key whose creation date a whole read has shown or later shows, and recorded; a key no whole read has shown yet can't be judged by it until one does.
  - A ring write already issued can finish late: that can't be recalled. A late key creation adds a valid key, which the next read adopts as it would a peer's; a late revocation only revokes. While such a write may still land, the ring lock stays held (it is released when the write returns), and no other ring write is made.
  - Data Protection's own background refresh, and a request that finds no cached ring, read the share outside this bound; a request that can't be served meanwhile answers 503 `transient`, as before.- **Refused keys** are every key the ring shows revoked, every key its revocation elements revoke one by one (present in the ring or not), every key created before a revoke-all in the ring or the record, and every recorded key. A recorded key is refused as soon as the record is read, a recorded revoke-all for every key whose creation date the replica has seen, even while the ring can't be read. **Once a replica has seen a revocation, no later read, outage or restore makes that key acceptable there**, and because what it sees is recorded, a restarted replica refuses it too. If the key Data Protection serves becomes refused that way, the replica is not ready until the ring gives it another key, including when the record read that showed it then failed part-way.
- **Record** each revocation the ring shows that the record lacks, from the ring's own revocation elements: a key revoked one by one even if its key file is gone, and a revoke-all even if it covers no key the ring holds now. This takes no ring lock, so a replica whose ring is read-only records too. If the record can't be written (whatever error its storage gives), the key is still refused, the write is retried every check, and the check reports it: Degraded, or named alongside whatever else keeps the replica not ready. It never fails the check or hides the ring's own failure. Every check whose record read is usable ends with this capture, whatever happened to the ring (unmounted, a key found exposed, a failed check), so a revocation seen while the record was down is recorded as soon as the record answers, even while the ring is still unmounted.
- **Write back** an entry that disappears from the record: a running replica remembers every entry it has read.
- **Revoke again on the share** each recorded key the ring holds unrevoked, under the ring lock, after checking the ring is still mounted. A lock that stays busy for 3 checks is reported Degraded. A replica whose ring is read-only skips this and only refuses the key itself. A failure is logged and retried; it never makes the key acceptable.
- If the key Data Protection serves is recorded as revoked, the replica creates a successor under the lock, or is not ready and refuses every link if it can't. It never issues a link under a revoked key: a search that would need one answers **503 `transient`** until the successor loads.
- **A revoke-all dated in the future.** One dated up to 5 minutes ahead (within the allowed clock skew) counts as now: it is lasting and recorded, and removing it later doesn't un-revoke the keys it covered. One dated further ahead is taken as a mistake: the keys only it revokes are refused while it stands, but it is never recorded and those keys are never revoked on the share, so once it is removed they redeem again. Either way, while any revoke-all is dated after the replica's clock (one in the ring or the record, or one within the window that this replica saw in the ring and remembers after it is gone), every key created now would be revoked at once, so the replica creates none, neither a first key nor a successor (checked again under the ring lock), and names the date. Remove it, or fix clock synchronisation.

Restarting and restoring are the same path: a replica that starts on a ring restored from before a revocation finds the entry, refuses the key from its first check, revokes it on the share again, and isn't ready until it has read the record.

**Limits of the record:**

- **Capture window.** A revocation that is made and then rolled back by a ring restore before any replica's next check (about 60 seconds) is never recorded. Keep the runbook step: repeat every revocation made since the backup.
- **Record outage.** While a replica that has already read the record can't read or write it, a revocation made and then undone by a ring restore before that replica's next check is missed in the same way. A revocation a replica has seen but couldn't record yet (the record failed right after) lives only in that running replica: if the ring is restored meanwhile, restart replicas only once the record is back and they report it recorded (Healthy), or a restarted one won't know it.
- **A revoke-all recorded during a ring outage** is applied at once to every key whose creation date the replica's own checks have read; a key Data Protection loaded on its own just before the outage, which no check has read yet, is judged once the ring can be read.
- **A hand-deleted entry** is written back by any running replica that read it, but a replica that never saw it (one started after the deletion, with no other replica running) can't tell it was there. Whoever can write the record's directory can do this.
- **A mistaken entry can't be removed while any replica runs**, because the running replicas write it back. That is the safe direction. To remove one: stop every replica, delete the entry file, then start them.
- **Restoring the record itself** to an older copy loses the entries made since. Back it up separately from the ring, or not at all.
### What the gateway enforces

- **Certificate:**
  - Startup refuses a certificate it can't load, that has no usable RSA private key, or that fails an encrypt-and-decrypt round trip.
  - A certificate that has expired or expires within 30 days only warns and reports Degraded: it still decrypts, and a restart must not fail.
- **Rotating the certificate takes two phases.** A replica can't read a key written with a certificate it doesn't have:
  1. Add the new certificate to `PreviousCertificates` (each with `Path` and the optional `PasswordEnvironmentVariable`) on **every** replica, and roll that out.
  2. Make the new certificate `Certificate` and move the old one to `PreviousCertificates`. Keep it there until no key encrypted to it is still needed.
  - Doing step 2 first breaks every replica not yet updated as soon as a key written with the new certificate becomes the default. That replica turns not ready and answers 503 `transient` to links protected with that key (an upgraded replica redeems them).
- **Unencrypted keys:** `"AllowUnencryptedKeys": true` replaces the certificate, and every start logs a warning.
- **File permissions (Linux):**
  - The gateway writes every key and the lock file owner-only (`0600`) whatever the umask.
  - It refuses to start while a plaintext key file, whatever the current certificate setting, is readable by other users. That is judged on the key file alone, so a 0644 key is refused even under a private parent directory. It warns when the group can read one.
  - On an SMB mount, where the mount options fix file modes, use a `file_mode` with no "other" access (for example `file_mode=0600`), or a certificate.
  - It also refuses a key file that is itself a symbolic link.
  - If the check can't complete at startup, the replica stays not ready until the cycle completes it.
- **Locking:**
  - Data Protection's own key generation is off. A replica creates the first key, and each successor 3 days before the current key expires, only while it holds the OS lock on `ignixa-keyring.lock` in the directory. Windows enforces that lock as a share mode, and .NET on Linux as `flock`.
  - A killed holder releases the lock with its process.
  - A successor that can't take the lock for 3 checks in a row reports Degraded, with the current key's expiry. One miss is a peer creating it.
  - The storage must enforce the lock across hosts. **Tested:** local disk. **Not tested:** SMB/Azure Files and NFS v4, which are expected to enforce it. For an SMB share mounted on Linux, check that your kernel's client sends `flock` to the server rather than keeping it local.
  - NFS mounted with `nolock` or `local_lock=all` doesn't enforce it. The gateway can't detect such a mount, and replicas on it can each create a first key and refuse each other's links for up to a day. [Ring][ring].
- **Starting together:**
  - Replicas can start in any order. A replica without a usable key stays not ready and retries every 2 seconds, and creates no key outside the lock.
  - A ring left with only expired, revoked or undecryptable keys, for example after restoring an old backup, gets one new key the same way.
  - A ring whose only candidate key was created more than 5 minutes after a replica's clock makes that replica Unhealthy, with the clock named. Fix time synchronisation; the replica won't create a competing key. A pending successor doesn't count, so revoking the current key gets a new one at once.
- **Outages and readiness:**
  - Each check reads the directory every 60 seconds, or every 2 while not ready. It also confirms which key Data Protection actually serves with, from the key id in a probe's payload. Only that key's expiry keeps the replica ready, so a replica that has seen the current key, but whose provider hasn't loaded it within a few seconds, is not ready: peers already issue links under that key and it can't redeem them. It keeps redeeming links under the key it still serves until that key ends, and is not ready at once if the key it serves has been revoked. At rotation the successor is preferred from 5 minutes before it activates, and each check waits a few seconds for Data Protection's background refresh, so readiness doesn't drop across the handover. Readiness reports the cached result plus the time the loaded key stays usable, and probes never touch the share.
  - If the share becomes unreadable, holds a malformed file, or a call to it hangs, replicas keep running and retrying. They stay ready (Degraded) while the key they already loaded is valid, and become not ready the moment it expires. A hung call is bounded and named in the health description; see the revocation record's **A hung share call**.
  - A replica that can't read the share doesn't see a rotation either, so while it stays Degraded it can't redeem links its peers issue under a new key. A normal successor is written 3 days before the current key expires, so a replica misses it only if its outage began before the successor was written and lasts until peers start issuing under it, 5 minutes before the handover. The shorter case is a key revoked and replaced during the outage: peers issue under the replacement at once. Degraded raises `FederationReplicaDegraded` after 15 minutes, so an operator is told long before a normal rotation is at risk; fix the share, or take the replica out of rotation, when it fires. A replica that has seen the new key but hasn't loaded it is not ready, as above.
  - Neither startup nor shutdown waits for a hung share call: Data Protection's own startup loader is replaced by the background check.
- **Revocation:** a key revoked on the share stops working on every replica within one check, about 60 seconds. The gateway refuses a link under a revoked key itself, from the key id in the link, whatever ring Data Protection has cached, so a share outage or a failed Data Protection refresh doesn't bring it back. With a [revocation record](#keep-a-revocation-record-outside-the-ring), restoring the ring from an older backup doesn't bring it back either. While a replica has no usable key at all, for example because its only key was revoked and no replacement can be written, it is not ready and refuses every link itself: a link under a revoked key with **400 `invalid`**, any other link, and any search that needs a new one, with **503 `transient`**, so clients retry rather than discard a link that may still be good.
- **Rotation and backup:**
  - Keys are never deleted.
  - Back up the directory, including its marker, together with every certificate's private key. Restrict who can read both: anyone who holds them can forge continuation links for this deployment.
  - Don't back up the revocation record with the ring.
- **Compromise:**
  1. Replace the directory with a new, provisioned one, and the certificate with a new one.
  2. Restart every replica.
  3. Expect every outstanding next link to get 400, and clients to restart their searches.
  - Without the restart, a replica that hasn't run its next check yet (up to 60 seconds) can refuse links protected with the replacement key.
- **Known limits:**
  - Locking on live SMB and NFS shares hasn't been tested.
  - A follow-up issue tracks it.

## Size and expiration

| `Federation:Tokens` setting | Default | Operational meaning |
| --- | --- | --- |
| `MaxInlineTokenBytes` | 2,048 bytes | Limit on **plaintext envelope**, including metadata, dependencies and framed query/snapshot; not the URL length. The protector allows 256 additional protected bytes when bounding input, hence at most `ceil(4 × (2048 + 256) / 3) = 3072` token characters by default. The gateway checks query length and Kestrel's HTTP/1.1 request-line limit. [Protector][protector] · [dispatcher][route] · [bounds tests][bounds]. |
| `SlidingLifetime` | 15 minutes | Each **successor issued** gets a fresh sliding deadline. Reading a predecessor does not extend it. [Token defaults][options] · [lifetime tests][lifetime]. |
| `AbsoluteLifetime` | 60 minutes | Hard deadline measured from the **first token issued** in the chain; no successor can extend it, and a later setting change does not move it (see the [drain deadline](#drain-deadline)). The earlier deadline wins; equality is expired. [Token defaults][options] · [protector][protector] · [lifetime tests][lifetime]. |

For example, if the first inline link is issued at 10:00 UTC, it expires at 10:15. A successor issued at 10:12 expires at 10:27; the first link still expires at 10:15. If the client keeps paging in time and receives another successor at 10:55, that link expires at **11:00**, not 11:10. Cached links have the same token deadlines, but the store can expire a predecessor sooner, as described below. The host also checks the next link's deadline before returning a staged Bundle. [Lifetime rules][protector] · [boundary tests on the HTTP route][http-tests].

The gateway does not validate a proxy's limits, an extra public base-path prefix, or HTTP/2 header limits. For sizing, follow a returned next link through the **actual ingress**, using the deployed protocol, longest public base path and realistic chain rewrites. A 2,100-byte plaintext envelope misses the default **inline** limit before encryption, regardless of how few matches the client asked for. Narrow the original search or its resolved key set first. If you raise the inline limit, verify the complete next GET on every hop; increasing it alone cannot raise a proxy's request-line ceiling. See [Limits and budgets](limits.md) and [Configuration binding](binding.md). [Size decision][protector] · [link and ingress checks][route].

### Drain deadline

A rollback or cutover that must keep outstanding links redeemable (sorted links, disabling Redis, paged totals, and the `_has` mode change in [status](status.md#changing-a-_has-paths-resolution-mode)) waits for a **drain deadline**. It is not a fresh `AbsoluteLifetime` counted from now, from the admission cutoff, or taken from the default.

- **Per chain.** A chain's deadline is the time its **first** token was issued plus the `AbsoluteLifetime` the issuing replica used at that moment. Successors carry it forward unchanged, and neither a later change to the setting nor a receiver's shorter `AbsoluteLifetime` moves it.
- **Drain deadline.** The latest such deadline among the affected chains that may still be live. Sliding expiry is distinct: it can end an individual link sooner, but it does not extend or shorten the chain's deadline, so do not use it as the drain deadline.
- **When it is known.** Only once in-flight first issuance has ceased: every in-flight first page has finished or can no longer issue a link, and retry grace does not count. A first page admitted just before the cutoff issues its first token later.
- **Conservative bound.** If you cannot read each chain's deadline, use the last possible first issuance plus the longest `AbsoluteLifetime` originally applicable to any possibly live affected chain. Today's value, or the 60-minute default, is enough only if no issuer used a longer one.
- **If it cannot be bounded,** retain compatible routing until it can. Establishing a bound that is still in the future is not a reason to switch; switch only after it has passed.

Illustration, in seconds: a chain first issued at +2 under a 120 s lifetime ends at +122, and a chain first issued at +3 under a 60 s lifetime ends at +63. The exact drain deadline is +122. The conservative bound is the last first issuance (+3) plus the longest lifetime (120), which is +123.

<a id="where-redis-fits-and-where-it-does-not"></a>

## Configure stock Redis paging

Omit `Federation:Continuations:Redis` for inline-only paging: no store or Redis readiness check is registered. With it, a Redis outage makes `continuation-redis` Degraded: the replica stays ready, reads and inline links keep working, creating or following a cached link answers 503 `transient`, and `FederationContinuationStoreDown` pages. There is no setting to make the outage take the replica out of rotation. To opt in on a configured search host, merge the following settings into its configuration and have your secret manager inject `FEDERATION_PAGING_REDIS_PASSWORD` into the gateway process environment:

```json
{
  "Federation": {
    "Continuations": {
      "Redis": {
        "Host": "paging.internal.example",
        "Port": 6380,
        "PasswordEnvironmentVariable": "FEDERATION_PAGING_REDIS_PASSWORD"
      }
    }
  }
}
```

These are the only accepted keys in the section. Set `Host` to one DNS name or IP address, not a connection string. `Port` is optional (default **6380**). `PasswordEnvironmentVariable` names a variable containing the nonblank password for Redis's `default` user; there is no username setting. The gateway reads the password at startup. To rotate it, have Redis accept both passwords if supported, update the injected secret, then restart replicas one at a time. Verify that each replica's `continuation-redis` check is Healthy before admitting traffic to it; readiness alone isn't enough, because a store the replica can't authenticate to only makes it Degraded, which is still ready. Retire the old password on Redis only after every replica's check is Healthy with the new one. If the passwords cannot overlap, schedule maintenance to change both sides together. Do not print the environment to verify rotation. [Startup binding][stock-redis].

With stock Redis enabled, set `Federation:Tokens:MaxInlineTokenBytes` no higher than the cached plaintext ceiling of **262,144 bytes (256 KiB)**. The gateway rejects a larger inline budget at startup, before connecting to Redis. This ceiling does not apply to inline-only paging.

Use a **Redis 7+ standalone, unreplicated primary**. Provision a Redis server certificate with a DNS or IP subject alternative name that matches the configured `Host`. The stock gateway delegates validation of the certificate chain and the configured peer name to the platform TLS stack, which uses the OS trust store. The gateway presents no client certificate, so an endpoint that requires mutual TLS (mTLS) is incompatible. It requests online revocation checking; behavior depends on the platform and issuer.

Before authenticating to Redis, the gateway sends an unauthenticated `PING` over TLS and requires the Redis error `NOAUTH Authentication required.` in reply. A single two-second deadline covers the TLS handshake, the `PING` write and the reply read together. It starts after the socket connects; it is not a general connection timeout or a separate allowance for each step. [TLS connection][redis-tls].

The `default` user must be allowed to run the adapter's scripts, including their `INFO` checks for server version and replication state, and their key operations in database 0. Cluster, Sentinel, replicas and failover are not supported topologies. [Server checks][redis-guard] · [adapter constraints][redis-tests].

- **Format choice:** Even with Redis enabled, the route issues inline links when the plaintext envelope fits the inline budget. When it exceeds that budget, the route can protect a reference (`r1.`) to a separately protected envelope in the shared store. The cached plaintext envelope ceiling is **256 KiB**. The resulting URL must still fit the gateway's limits: an inline link rejected for URL length is **not** retried as a cached reference. [Token service][cached] · [cached issuance tests][cache-tests] · [cached HTTP tests][cached-http].
- **Replica compatibility:** A cache-enabled replica can redeem compatible inline tokens without consulting the store. A receiver on an older binary without cached-reference support, or a current receiver without a store registered, rejects a reference with **400 `invalid`** before calling any owner, even with the right keys. A cache-enabled receiver with the right keys but a different, empty store gets a miss (**410**), not a format error. Before issuing references, verify that every receiver on the public base can redeem them using the same store and keys. See [Deployment and replicas](deployment.md). [HTTP dispatcher][route] · [cached HTTP tests][cached-http].
- **Retry grace:** Reading a link never refreshes its lifetime. When a cached predecessor yields a servable page with an accepted successor link, the gateway shortens the predecessor's remaining store TTL to **at most 60 seconds**. This applies whether the successor is inline or cached; a cached successor must be stored first. A terminal page, an unservable page, or a rejected successor URL does not shorten the predecessor. The grace allows a prompt retry after a lost response, not a guaranteed minute: shortening never extends or recreates an entry, and the original token deadline still applies. An inline predecessor is not shortened. [Cached successor tests][successors] · [cached HTTP tests][cached-http].

### Prove cached replay across replicas

1. Use a private test pool with the same public base and ingress path handling, shared Data Protection ring, compatible search configuration and **the same Redis store on every receiver**. Use only synthetic records and suppress URL, query, header and body logging throughout the smoke test.
2. Pin a first-page GET to A. Use an admitted multi-shard search with more matches than fit on one page and enough replay streams to exceed the inline budget. In the client, parse the Bundle's `next` URL **in memory** and assert that its `ct` value starts with `r1.`. Record only pass/fail. A successful page with an inline link does not exercise Redis: increase the synthetic fan-out and repeat. Obtain a second confirmed reference from a form `POST …/_search` on A.
3. Stop A. Route each unchanged next URL to B through the test ingress, using an authenticated **GET** with the same caller in both cases. Assert a 200 Bundle with the expected next synthetic matches, not a repeat of page one. Record replica labels, status and assertion results only; never record a link, token, payload or secret.

A coordinator ran this demonstration outside the repository with two gateways and 50 synthetic owners. Both GET and form POST references replayed after the issuing gateway exited. A separate outage/recovery observation saw readiness change with Redis availability; since [#132](https://github.com/brendankowitz/fhir-federation-service/issues/132) an outage makes the check Degraded and the replica stays ready. These observations do not establish deployability, high availability, durability or failover support.

The [committed interoperability fixture][redis-interop] is a separate, opt-in single-gateway test. It uses a loopback Redis process and trusts its self-signed server certificate directly. It exercises authentication failures and the check's degradation and recovery, not cross-gateway replay or issuer-specific revocation behavior.

## Triage a failed next GET

| Symptom | What to check first |
| --- | --- |
| **400 invalid**, especially after switching pods | Ensure the client followed the original GET with just `ct` and the correct type. Check URL truncation and key-ring continuity. Wrong ring, malformed or tampered token have the same public result; do not ask for a production token to distinguish them. An **older replica** that receives a newer **sorted** link answers first in that order: the wrong-ring or tampered 400 above, 403 for a different caller, 410 for a link outside its validity window or whose saved dependency revision changed; a sorted link that passes all of those, including one whose plan or anchor drifted (visible only after decoding), also gets 400 invalid, without calling any owner, because it cannot read that snapshot version; a compatible binary's 410 means the proof, plan or anchor genuinely changed (or the link expired). Finish upgrading every replica, or keep sorted searches and their next GETs on the upgraded pool, before treating it as a client fault. [HTTP tests][http-tests] · [protector][protector] · [sorted redemption][route]. |
| **401 / 403** | Authenticate the request first. For 403, compare the caller binding and current read grants, including any witness types. Refreshing credentials is useful only if the caller still has the required identity and access. [Auth and grant checks][route] · [binding tests on the route][http-tests]. |
| **410 `not-found`** | Restart the original search, not the failed next URL. Compare clocks and elapsed time, then check relevant revision/plan drift or a missing replay anchor. For cached links, check for a missing or evicted entry, including expiration after predecessor shortening. An unrelated definition change alone does not invalidate the link. Do not splice a restarted result set onto an old one as if they were a single snapshot. When the owners a sorted page needs fail differently, registry order, not timing, decides: the calls of one fetch batch are all joined and then examined in registry order, and the first unsuccessful slot decides, whether its call failed or its reply was invalid (a missing anchor is such a reply), regardless of which call finished first. A request-wide deadline that has passed (504) or a recorded budget breach (400) overrides those outcomes, whereas a fetch the page's allowance refuses is never sent and is just an unsuccessful slot, giving 400 only if it is the first one. No partial page is returned. A 410 on a sorted link is therefore final even if a later owner in that batch was also failing, while an owner's transport failure, timeout or open circuit (502, 504 or 503 naming that shard) may be retried with the same link while it remains valid. [HTTP replay tests][http-tests] · [cached HTTP tests][cached-http] · [sorted precedence tests][sorted-tests]. |
| **503 `transient`: cannot link next page** | Without a store, the next state may exceed the inline limit. With or without a store, the resulting URL may fail the gateway's query or request-line check. Check the saved query size, rewrites and public path. There is no partial or successful last page. [Issuance and `NextTooLarge`][route]. |
| **503 `transient`: continuation store unavailable** | Check the `continuation-redis` readiness check and store access. A failed or unconfirmed read, write or predecessor shortening is not a cache miss. An unchanged retry may work after recovery if the link is still valid; a failed response does not prove that the store made no change. [Token service][cached] · [cached HTTP tests][cached-http]. |
| **500 `exception`: continuation storage limit** | The required replay state exceeds the cache-enabled route's 256 KiB ceiling; the page is withheld. Narrow the original search or its rewrites; retrying the same request does not raise the ceiling. [Dispatcher][route] · [cached HTTP tests][cached-http]. |

[route]: ../../src/Ignixa.Federation.Api/Search/PrimarySearch.cs
[host]: ../../src/Ignixa.Federation.Api/Search/PrimarySearchEndpoints.cs
[spec]: ../superpowers/specs/2026-11-19-fhir-federation-service-design.md
[http-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchContinuationTests.cs
[ring-tests]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/ContinuationKeyRingTests.cs
[ring]: ../../src/Ignixa.Federation.Api/Continuations/ContinuationKeyRing.cs
[cached-http]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchCachedContinuationTests.cs
[codec]: ../../src/Ignixa.Federation.Api/Continuations/UnsortedSnapshotCodec.cs
[sorted-codec]: ../../src/Ignixa.Federation.Api/Continuations/SortedSnapshotCodec.cs
[sorted-tests]: ../../test/Ignixa.Federation.Tests.Integration/Search/PrimarySearchSortedTests.cs
[protector]: ../../src/Ignixa.Federation.Api/Continuations/ContinuationProtector.cs
[binding]: ../../src/Ignixa.Federation.Api/Continuations/ContinuationBinding.cs
[redemption]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/ContinuationRedemptionTests.cs
[options]: ../../src/Ignixa.Federation.Core/Configuration/TokenOptions.cs
[lifetime]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/ContinuationLifetimeTests.cs
[bounds]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/ContinuationBoundsTests.cs
[cached]: ../../src/Ignixa.Federation.Api/Continuations/ContinuationTokenService.cs
[cache-tests]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/CachedContinuationIssuanceTests.cs
[successors]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/CachedContinuationSuccessorTests.cs
[redis-tests]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/RedisContinuationCache.md
[stock-redis]: ../../src/Ignixa.Federation.Api/Continuations/StockRedisContinuations.cs
[redis-tls]: ../../src/Ignixa.Federation.Api/Continuations/StockRedisTlsEndpoint.cs
[redis-interop]: ../../test/Ignixa.Federation.Tests.Integration/Continuations/StockRedisInteropTests.cs
[redis-guard]: ../../src/Ignixa.Federation.Api/Continuations/StockRedisDatabase.cs
