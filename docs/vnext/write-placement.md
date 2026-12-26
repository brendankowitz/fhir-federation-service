# Write placement

**Status:** Accepted (accepted by Astra as owner proxy, 2026-12-17). The HTTP admission contract is implemented with dispatch disabled; see [A1 implementation](#a1-implementation).

## Purpose and scope

Route each accepted mutation to one authorized FHIR R4 shard. Writes are opt-in and off by default. Disabling writes does not change read routes, credentials, capabilities, authorization, or error mapping. Search paging retains its v1 contract unless the separate topology-control switch is on. Neither enabling writes nor choosing a placement strategy adds shard-less reads, tenant isolation, SMART scopes, or distributed transaction atomicity.

See v1 [identity](../superpowers/specs/2026-11-19-fhir-federation-service-design.md#4-identity-and-references), [continuations](../superpowers/specs/2026-11-19-fhir-federation-service-design.md#74-continuation-tokens), [backend profiles](../superpowers/specs/2026-11-19-fhir-federation-service-design.md#92-backend-profiles), and [security](../superpowers/specs/2026-11-19-fhir-federation-service-design.md#10-security).

## Placement and routing

The qualified route names a physical shard. The router validates that choice against the operation's placement and authorization. For managed partitions, the default is a sticky directory keyed by a validated partition key. An unknown existing resource never falls back to a newly assigned shard. Before routing any legacy data, establish and verify a placement census. Keep v1 read fan-out. A placement assignment does not prove that a read can skip a shard.

| Strategy | Input and constraint |
|---|---|
| Tenant or partition key | Derive the key from authenticated configuration or a certified resource mapping. Never trust a body or header as proof of tenancy. A tenant key denotes a placement unit within one trust boundary. |
| Patient-compartment co-location | Use a certified R4 compartment mapping and resolve the patient in its shard context. Reject absent, conflicting, or multiple anchors unless an explicit validated policy can select one owner. Validate passthrough paths before commit. |
| ID hash | Hash the canonical type and case-sensitive ID into a fixed bucket map. Seed a new assignment, then persist it. Never rehash existing resources on shard-count changes. |
| Directory lookup | Look up an existing assignment in the snapshot by key or exact qualified identity. Never interpret a plain `type/id` as globally unique. A missing or ambiguous mapping fails closed. |

Proposal in `Ignixa.Federation.Core`:

```text
IShardRouter.Resolve(PlacementInput input, RoutingSnapshot snapshot) -> PlacementDecision
PlacementDecision = Target(shardId, generation, placementEpoch) | Reject(reason)
```

`PlacementInput` contains the validated interaction and scope, and any qualified identity, resource placement facts, or allocated ID. `RoutingSnapshot` contains the immutable registry generation, policy version, and the directory records used in this decision. The same inputs yield the same result. Resolve does not perform I/O or allocate IDs. An admission component reads the relevant records, claims a new key with compare-and-swap if needed, and re-resolves against the winning assignment. A new-key insert does not bump the topology generation. Reassignment requires the [move protocol](shard-rebalancing.md#move-state-machine). An update that changes a placement key returns `409`.

The [Ignixa Distributed Sharding investigation](https://github.com/brendankowitz/ignixa-fhir/blob/3aa193f245865f15a828e6175aa353733df8a318/docs/features/distributed-sharding/investigations/distributed-mode.md) describes separate read and write placement and patient-compartment co-location for database partitions. The federation applies those ideas to independent HTTP servers and does not depend on Ignixa's internal tenancy types. See [V1](decisions.md#v1) and [V2](decisions.md#v2).

## HTTP contract

`[base]` is the federation base. The first implementation exposes qualified writes only. A later capability may expose routed create at `POST [base]/[type]` for a type with a configured, unambiguous placement rule. It still does not expose unqualified instance writes or reads.

| Request | Behavior after enablement |
|---|---|
| `POST [base]/shards/{alias}/[type]` | Create on the selected owner. For native POST, the backend allocates the public ID. If placement needs a preallocated ID, use a certified atomic create-with-known-ID operation that preserves public POST semantics. Otherwise do not enable that route and policy combination. |
| `PUT [base]/shards/{alias}/[type]/[id]` | Require a valid client-assigned ID and exact agreement with the body ID. Require `If-Match` on managed updates. Create at an unused ID only when the profile certifies atomic create-if-absent, the ID is not retired, and admission establishes the placement. |
| `DELETE [base]/shards/{alias}/[type]/[id]` | Delete the current resource on that shard. For a managed record, require `If-Match` with the current version. Leave managed DELETE disabled unless the profile certifies atomic enforcement of that header on DELETE. |
| Qualified type-level conditional interactions | `If-None-Exist` for POST, search-based PUT and DELETE. Defer until a profile proves strict predicates, one authorized placement, and atomic match plus action under concurrent mutations. |
| `POST [base]/shards/{alias}` | Single-shard `batch` or `transaction` where certified. A later opt-in `POST [base]` may accept routed cross-shard batches. It must reject a transaction routed to more than one shard before dispatch. |
| PATCH | Not advertised in the first release. |

### A1 implementation

A1 ships admission only. Every admitted write is refused before dispatch, because the [ledger](#retries-and-consistency) that must claim the key and journal intent before any network I/O does not exist yet.

- **Switch.** `Federation:Writes:Enabled` is one boolean scalar: `true` or `false`, in any letter case, surrounding whitespace ignored. Only omitting it means off. Any other value, including an empty value, `1`, `on`, a value padded with NUL characters, an explicit JSON `null`, an empty object or a section with children, fails startup, whether or not `Federation:Host` is configured; it is never read as off. Enabling writes without `Federation:Host` also fails startup.
- **Disabled.** No write route exists and `WriteRoles` and `WriteAuth` are not read at all, whatever their shape (a `WriteAuth` field that is an object or an array is removed before the read view's settings are bound): stale or invalid write settings cannot stop startup, block the read view or change the registry version, and a `Federation:Host` section holding only `WriteRoles` does not make a host a read host (any read setting does, and must then be complete). Every write keeps its v1 refusal, below.
- **Grants.** `Federation:Host:WriteRoles:{role}` lists the types a role may write, independent of `Roles`. With writes enabled it must be an object of role names, each an array of resource types, granting at least one role: absent, an explicit `null`, an empty object or array, a scalar, a role whose types are not an array, a type entry that is not a single value, an invalid type, a role name of digits only (numeric role names are not supported for `WriteRoles`; an array of type arrays binds to role `0`), or a role also named in `Roles` fails startup with a path-only error, instead of enabling writes that every writer is refused. The overlap is checked against the read grants read admission actually registered when the host was built, not a later copy, so a configuration reload in between cannot let a role read and write. `Roles` keeps its v1 parsing.
- **Credentials.** `Federation:Shards:{n}:WriteAuth`, same shape as `Auth` and never the same principal: two system-assigned managed identities, or one client id (managed identity or app, compared case-insensitively, whatever the tenant spelling), fail startup however their audience or secret reference differs. With writes enabled every pair is checked at startup from configuration alone, so a cold host (no view yet) refuses a bad pair too; no credential is acquired. Where a read transport is registered (catalog mode), its registry is built when the host is built and the policy copy later, at start, so with writes enabled the copy's shards must be exactly the transport's: built with the transport's own profiles, the copy's registry must have the transport registry's version (each shard's id, alias, canonical base URL and link aliases, profile and ordinal), and, because the version leaves `Auth` out, each shard's read `Auth` must name the same principal as the transport's. Any difference (a reload between the two captures that swaps, renames, adds, removes or reorders shards, or changes a base URL, profile, link alias or read identity) fails startup, before any owner call or credential acquisition, with one path-only message: `Federation:Shards does not match the shards the read transport was built with, for example because configuration changed during startup.` Once it holds, the copy's `Auth` is the identity the transport reads each shard as, so the one `WriteAuth`-against-`Auth` comparison above covers the transport too. That registry is resolved only when the write switch is valid and on; with writes off the startup check resolves nothing, as in v1. Its admission probes run before any view is prepared, so this startup check is what keeps the transport from sending any request as a write identity. The authoritative check is per view: the registry version leaves `Auth` out, so with writes enabled every view (the seed at startup, a published view, a proof-backed admission) is checked before it is installed, comparing each shard's `WriteAuth` with that view's own read `Auth` for the shard. A view that reads as a write identity is refused with a path-only error and is not installed: at startup the host fails to start, and later whatever was serving keeps serving. With writes off no view is checked. A `WriteAuth` that is present must be an object with its settings: a scalar, an explicit `null` or an empty object fails startup rather than reading as absent. Each of its credential fields that is present (`Type`, `Resource`, `ClientId`, `TenantId`, `SecretName`) must be one non-blank value; an object, array, `null`, empty or blank value fails startup. Only omitting a field leaves it unset, so a system-assigned write identity is configured by omitting `ClientId`. An unknown field fails startup, as for `Auth`. A shard without `WriteAuth` answers `405` `Allow: GET` to an authenticated write. Only the write admission sees it: the read transport's registry carries none.

The refusal of each write before routing, from the request line alone (FHIR `OperationOutcome`, issue code `not-supported`). `shards/{alias}/…` changes only when writes are enabled; the alias is never looked up here.

| Request | Writes disabled (v1) | Writes enabled |
|---|---|---|
| `POST`, `PUT`, `PATCH` or `DELETE [base]/[type]`, or `[base]/metadata` | `405` `Allow: GET` | Unchanged |
| `POST`, `PUT`, `PATCH` or `DELETE [base]/[type]/[id]` | `405` `Allow: GET` | Unchanged |
| `PUT`, `PATCH` or `DELETE [base]/[type]/_search` or `[base]/shards/{alias}/[type]/_search` | `405` `Allow: POST` | Unchanged |
| `POST [base]` with a non-empty `application/fhir+json` body | `501` (batch or transaction) | Unchanged |
| `POST [base]/shards/{alias}/[type]` | `405` `Allow: GET` | Admitted (see below) |
| `PUT`, `PATCH` or `DELETE [base]/shards/{alias}/[type]` | `405` `Allow: GET` | `405` `Allow: GET, POST` |
| `PUT` or `DELETE [base]/shards/{alias}/[type]/[id]` | `405` `Allow: GET` | Admitted (see below) |
| `POST` or `PATCH [base]/shards/{alias}/[type]/[id]` | `405` `Allow: GET` | `405` `Allow: GET, PUT, DELETE` |

- **Admission order.** Authentication and the caller's write grant come before anything about the shard or the request, so a caller who may not write gets one `401` or `403`, the same status, body and headers whatever else is wrong (no `Allow` reveals a shard's capability). In order: authentication (`401`), the write grant for the type (`403`), the alias (`404`), the shard's `WriteAuth` (`405`), the id (`400`), `Idempotency-Key` (`400` `required` when absent; `400` `invalid` unless exactly one RFC 8941 string of 1 to 255 printable characters), the preconditions `If-Match`, `If-None-Match`, `If-Modified-Since`, `If-Unmodified-Since`, `If-Range` and `If-None-Exist`, and any query string (`400` `not-supported`: none is certified), `application/fhir+json` with at most a `charset` parameter that is `utf-8`, quoted or not, in any letter case (`415`), at most 1 MiB (`413`), and one JSON object, valid UTF-8 throughout, whose top-level member names and `resourceType` and `id` values decode to valid Unicode (no escaped lone surrogate), with exactly one `resourceType`, the route type, and, on `PUT`, exactly one `id`, the route id (`400`). A body of unknown length is read at most one byte past the limit. The buffer starts at the declared length plus one byte, or 16 KiB when the length is unknown, grows only as the body arrives; validation reads that buffer in place (no copy), and admission clears it on every outcome, including refusal, the `503`, an exception and cancellation.
- **Outcome.** An admitted write returns `503` `transient`, "mutation ledger is not configured". No write credential is acquired, no shard client is built and no backend request is sent.
- **Before dispatch (missing proof).** Admission validates the body as UTF-8 throughout but decodes only its top-level member names and the `resourceType` and `id` values, so an escaped lone surrogate in a nested string passes admission. That is accepted only while nothing decodes or reserializes the body and no write is dispatched. Dispatch (A3), and any code that decodes, rewrites or reserializes nested content, must revalidate it first.
- **Location.** `ShardWriteLocation` normalizes a backend `Location` to `{canonical shard base}/{type}/{id}[/_history/{vid}]` and rejects foreign or malformed values, including any empty path segment (`…/fhir//Patient/p1`) before the base is canonicalized. It is unit-tested, and is applied once dispatch exists.

[FHIR R4 DELETE](https://hl7.org/fhir/R4/http.html#delete) does not define a version-aware DELETE equivalent to [R4 version-aware update](https://hl7.org/fhir/R4/http.html#concurrency). Requiring `If-Match` on managed DELETE is a federation contract, not a feature implied by R4 DELETE support. Search-based conditional delete is a separate interaction.

For conditional create, zero matches create, one returns the existing result without modifying it, and multiple return `412`. Conditional update can create on zero matches only with a certified safe ID rule. On one match, update only if the submitted ID is absent or matches the resource. Reject an ID mismatch with `400`. Multiple matches return `412`. For conditional delete, zero matches leave data unchanged, one match deletes, and multiple matches return `412`. The federation does not support deleting multiple matches. A predicate must prove exact placement and authorization before the backend evaluates it. Never use fan-out search followed by mutation or let `Prefer: handling=lenient` loosen admission. Return `400` for unsupported predicates in line with D7. See [V3](decisions.md#v3).

Conditional create can return the existing resource only if the caller also has the read grant. The initial mutation API returns minimal receipts. Representation and bundle read entries, if added later, require the same read authorization as v1. A conditional mutation also requires read authorization for every type used in its predicate.

Return `201` on create, `200` on replace, and `204` on delete. Normalize `Location` and bundle `entry.response.location` against the certified shard origin to `{shardBaseUrl}/{type}/{id}` with `/_history/{version}` when supplied. A bundle `entry.fullUrl`, when present for a returned resource, is the versionless shard URL. Preserve response bodies and valid backend ETags. Federation-generated operation URLs point to the federation. Reject a malformed or foreign backend location. If the request may have committed, record an unknown result rather than imply failure before dispatch.

## Batch and transaction

Preflight the whole bundle before any dispatch. Validate entry methods, URLs, roles, references, profiles, and limits. Resolve transaction-local `urn:uuid` references inside the same shard transaction. Reject foreign origins and dependencies across independent batch entries. Group independent batch entries by shard, execute with bounded concurrency, and restore the original entry order in the `batch-response` Bundle. A batch has no atomicity, even when it targets one shard. A failed group cannot undo another group. Report uncertainty per affected entry, not overall success. Return a `transaction-response` Bundle only on a certified single-shard transaction success.

A transaction is atomic only inside one certified backend transaction. A cross-shard transaction returns `422` with `OperationOutcome` `not-supported`, before any mutation. A saga exposes intermediate state and compensation is not rollback. Two-phase commit requires participant protocols that REST does not provide and is excluded by v1 section 13. See [V3](decisions.md#v3).

## Retries and consistency

Require `Idempotency-Key` for every submitted write or bundle. Scope the durable record to federation, stable caller identity, interaction kind, and key. Store the effective grant, a keyed fingerprint of the canonical request, target, epoch, state, and sanitized receipt. Do not store resource bodies in the ledger. A change of grant, placement epoch, or requested shard does not make the key new. Claim the key before dispatch and journal intent before network I/O. Distributed cache entries and expiring worker leases are not commit evidence.

Recheck authorization before returning a stored receipt. Reuse of a key with a different request fingerprint returns `422`. A concurrent retry of the same request returns `409`. These status choices follow [section 2.7 of the IETF Idempotency-Key Internet-Draft, revision 07](https://datatracker.ietf.org/doc/html/draft-ietf-httpapi-idempotency-key-header-07#section-2.7). The federation requires the header and uses `OperationOutcome` for errors. A completed duplicate returns the original status and a minimal receipt with the stable outcome and any locations. It does not invoke the backend. Record individual child receipts for a batch. Use separate mutation clients with automatic retries, hedging, and redirect following disabled.

Register each dispatch under the current placement epoch before sending to the backend. The move coordinator closes admission for the epoch before it counts pending dispatches. Dispatch, reconciliation, and cutover follow the same contract for individual writes, bundle entries, and import chunks. A bookkeeping lease never replaces the [backend fence](shard-rebalancing.md#move-state-machine).

On a timeout or crash after possible dispatch, preserve the original target and mark the result unknown. Accept certified transaction receipts or a backend idempotency lookup as proof. A PUT read-back is proof only when a certified precondition, exclusive writer, and operation attribution tie the observed version to the intent. Payload equality alone is not proof. A generic POST timeout without a receipt can stay unresolved. Absence of the resource or expiration of a lease does not prove that the backend cannot still commit. Never retry with a new key to evade uncertainty, replay to another shard, or let a mover discard outstanding unknowns. Keep unresolved keys blocked until reconciled and retain terminal deduplication records for at least the advertised retry window.

After a successful write, the qualified read can use the recorded shard. A read-your-writes guarantee is advertised only for a profile certified to provide it. New searches reflect the freshness of the backend indexes. A continuation captures routing and cursor state over live data, not a read snapshot. A write may change later pages or remove the seek key, which returns `410` per v1. A vNext topology-generation change also returns `410` under [V8](decisions.md#v8). See [V4](decisions.md#v4).

## Credentials and failure modes

Keep v1 read-only per-shard credentials unchanged. Use separate per-shard identities for mutations. Give each identity only the required operations and use a separate administrative identity for moves. Role policies authorize interaction, type, and placement before dispatch. Do not enable a grant that the backend cannot enforce independently. Reject SMART tokens as in v1. Use the same exact HTTPS origin and base-path policy for every backend hop. Never forward caller tokens or follow redirects. Block other writers to managed resources through backend authorization, including direct writes at URLs published by D1. Audit caller, operation, placement, epoch, correlation ID, and outcome to a protected sink. Exclude payloads, credential material, and raw idempotency keys.

| Failure | Response or action |
|---|---|
| Invalid ID, body, key, or unsupported conditional parameter | `400`, `invalid`, `required`, or `not-supported` as applicable. |
| Caller authentication missing or grant insufficient | `401` or `403`. Do not reveal external placement or resource existence. |
| Route disabled or operation unsupported | `405` with `Allow` where applicable, or `501` for an unimplemented operation. Do not fetch mutation credentials. |
| Collision, placement mismatch, or same-key request still in flight | `409`, `conflict`. |
| Key reused with a different request fingerprint | `422`, `invalid`. |
| Backend version precondition or conditional cardinality fails | `412`, `conflict` or `multiple-matches`. |
| Ownership fenced, dependency unavailable, or ledger unavailable before dispatch | `503`, `transient`. Return `Retry-After` when known. |
| Post-dispatch deadline or uncertain transport | First response `504` or `502`, with a sanitized unknown-outcome diagnostic. The federation returns `409` for same-request, same-key attempts until it reconciles the result. |
| Backend authentication or profile drift | `502`, `exception`. Alert for the shard. Do not return caller `401` or `403`. |
| Retired qualified identity | Authorized federation callers receive `410`, never a redirect. |
