# Write placement

**Status:** Proposed. Pending maintainer review.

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

### Placement catalog contract (proposed)

The contract lives in `Ignixa.Federation.Core.Placement`. It contains pure types and I/O interfaces only. No catalog implementation, host wiring, or HTTP route uses it yet.

**Policy.** `PlacementPolicy` is a versioned allowlist that maps a resource type to one rule. `Partition` places every resource of the type by its scope. `IdHash` places each resource by its own identity. `PlacementPolicy.Screen` checks a write against the policy using only the input. It rejects a type that is not listed (`UnsupportedType`) and a key whose kind does not match the type's rule (`KeyKindMismatch`). Admission calls it before it reads the catalog, so these writes are rejected before any directory read. The router repeats the same checks first. Patient-compartment co-location is deferred. It needs a certified compartment extractor and proof that the anchor read is safe before any type can use a patient key.

**Keys.** A `PlacementKey` is a persisted compatibility encoding, compared by its bytes. The bytes are length-prefixed fields, each a big-endian `uint32` byte count followed by strict UTF-8: `IPK1`, the kind (`partition` or `resource`), the scope, and, for a resource key, the type and the case-sensitive ID. A scope is 1 to 64 ASCII letters, digits, `.`, `_`, or `-`. An encoded key is at most 256 bytes. Its string form is lowercase hex. Logs show only the kind, never the key.

**Seeding.** `PlacementSeed` proposes a shard only for a key that has no assignment. The proposal is a rendezvous hash. The first two bytes of SHA-256 over the key bytes select one of 65,536 buckets. Each shard in the full pinned registry scores SHA-256 over the framed fields `IPS1`, the big-endian bucket, and the alias. The highest unsigned score wins, and a tie goes to the ordinally smallest alias. Adding a shard moves only the keys that the new shard wins. The proposal is not an assignment. Admission claims it only after the second admission gate passes, and a present row always wins, so existing resources are never rehashed.

**Decisions.** `Resolve` is pure. It returns `Target(shardAlias, generation, placementEpoch)` only for a persisted assignment. It checks in this order, and the first failure wins:

| Step | Check | Reject reason |
|---|---|---|
| 1 | The type is in the policy. | `UnsupportedType` |
| 2 | The input key kind matches the type's rule. | `KeyKindMismatch` |
| 3 | The snapshot was read for this input, registry version, generation (fixed at 1), and policy version. | `SnapshotMismatch` |
| 4 | For replace or delete, the identity alias is in the registry, and the snapshot has exactly one exact identity row for it. That row is trusted (see below). Only then: the row is committed, and a replace keeps its stored key. | `UnknownRequestedShard`, `MissingIdentity`, `AmbiguousIdentity`, then `MissingAssignment`, `AmbiguousAssignment`, `UnknownShard` (the stored key's assignment), `AssignmentShardDrift`, `EpochMismatch`, then `Occupied` (reserved), `Retired`, `KeyChanged` |
| 5 | For create, any requested alias is registered. The key has at most one assignment, and for an assigned key the owner is registered. Then every row at the requested destination and at the owner destination is trusted. Only then: a requested alias matches the owner, and the exact destination identity has no row. | `UnknownRequestedShard`, `AmbiguousAssignment`, `UnknownShard` (the owner), then `AmbiguousIdentity`, `MissingAssignment`, `AmbiguousAssignment`, `UnknownShard` (a destination row's stored key), `AssignmentShardDrift`, `EpochMismatch`, then `ShardMismatch`, `Occupied`, `Retired` |
| 6 | A create for a key that has no assignment goes to admission. | `Unassigned` |

A row is *trusted* when its own stored key has exactly one assignment, on a registered shard, that names the row's shard and epoch. The stored key can differ from the input key, so a create snapshot also holds the assignments of each destination row's stored key. A row that is not trusted fails closed with `MissingAssignment`, `AmbiguousAssignment`, `UnknownShard`, `AssignmentShardDrift`, or `EpochMismatch` before its state, its key, or its occupancy can produce `Occupied`, `Retired`, `KeyChanged`, or `ShardMismatch`. Every exact destination the input reads is checked in one pass before any of those, so a wrong requested shard cannot mask an untrusted owner row, and an untrusted row at either destination cannot be masked by the other. Lookups stay exact `(shard, type, id)`, so a row for the same type and ID on an unrelated shard is never read or judged.

`Unassigned` is never returned to a caller. A committed claim is sticky, and a later rejection cannot undo it, so admission runs in this order:

1. Screen the input against the policy before any catalog read (gate 1).
2. Read a snapshot and resolve it.
3. On `Unassigned`, compute the seed proposal.
4. Before claiming, check that the caller is authorized for the proposed shard and that any requested shard of a qualified create equals the proposal (gate 2). A requested shard other than the proposal is `ShardMismatch`, rejected without claiming.
5. Claim the proposal inside a unit of work. The claim is provisional and private to that unit until it commits.
6. Re-read a fresh snapshot in the same unit, even when the claim wins, and resolve again. The winner may be another shard, and authorization is checked for whichever shard it resolves to. A missing assignment for an existing identity is `MissingAssignment`, not `Unassigned`.
7. Reserve the exact identity in the same unit, then commit the unit with its evidence. Dispatch only after that commit is confirmed.

The host maps each reject reason to one status before any dispatch. The mapping depends only on the reason, never on the HTTP verb:

| Status | Reasons |
|---|---|
| `400` | `UnsupportedType`, `KeyKindMismatch` |
| `404` | `UnknownRequestedShard` |
| `409` | `Occupied`, `KeyChanged`, `MissingIdentity`, `ShardMismatch` |
| `410` | `Retired`, after authorization |
| `503` | `SnapshotMismatch`, `UnknownShard`, `AmbiguousIdentity`, `MissingAssignment`, `AmbiguousAssignment`, `EpochMismatch`, `AssignmentShardDrift` |

`ShardMismatch` means a create or reservation destination is not the shard that owns the key. The caller chose the wrong owner, so it is a `409`. `UnknownRequestedShard` means a caller-supplied alias, the one a qualified replace or delete names or a create requests, is not registered, so it is a `404`. `UnknownShard` is different: a persisted assignment names a shard that is no longer registered, so it stays a `503`. The host rejects an unknown route alias before any catalog access, and the pure router returns `UnknownRequestedShard` independently. The numeric values are stable (`UnknownShard` = 3, `UnknownRequestedShard` = 15). `PlacementConflictException` accepts only `Occupied`, `KeyChanged`, `MissingIdentity`, `ShardMismatch` (`409`) and `Retired` (`410`); any other reason throws `ArgumentOutOfRangeException`, and each catalog method documents the narrower set it can raise. `AssignmentShardDrift` means an identity row, the one a replace or delete names or one already held at a create's destination, is on a shard other than the one its stored key is assigned to. The persisted rows disagree, so the write fails closed with a `503` and is never redirected. Inconsistent persisted rows never return `409` or `410`. Authorization failures still return `401` or `403` first.

A status is published only from committed state. Everything derived inside a unit of work is private to that unit until it commits: read results, routing decisions, and conflicts as well as mutation results. A success is published only after `CommitAsync` succeeds. A conflict that arises inside a unit after its first mutation call can come from the unit's own provisional rows. For example, a second reservation of an identity the unit already reserved reports `Occupied`. When a unit rolls back or fails, the host returns a `409` or `410` only for a conflict decided from committed rows: one from a standalone read, or one raised in a unit that had made no earlier mutation call. Otherwise it re-checks in a fresh gated transaction or returns `503`.

**Catalog.** `IPlacementCatalog` reads snapshots, claims assignments, reserves identities, and moves them from reserved to committed to retired. A claim with expected version `0` asserts absence. A present row always wins, and a positive expected version without a row is unavailable rather than an insert. A reservation owner is deterministic: the SHA-256 of the framed ledger kind and opaque ledger key, never random and never a raw caller key. A reservation is insert-only, even for the same owner. A transition compares the full expected row and keeps the original owner. Under the mutation locks, before that comparison, the provider validates the persisted state itself, not only its counts. It requires exactly one current identity row for the expected identity, well formed (a defined lifecycle state, key, owner and epoch), and exactly one assignment for that row's stored key, also well formed, on a registered shard, whose alias and `placementEpoch` match the row. A missing, ambiguous, malformed or inconsistent row or assignment raises `PlacementUnavailableException` (`503`) before any comparison with the expected row, whether or not it matches, and never yields `Retired` or `Occupied`. Only a trusted row that differs from the expected row yields `Retired` (`410`) or `Occupied` (`409`). The catalog version is a watermark, not a compare-and-swap token.

**Units and evidence.** Every catalog mutation (claim, reserve, transition) requires a live `IPlacementUnitOfWork`; a null unit is rejected before any work, and a mutation never runs in a transaction of its own. Only reads may pass no unit, which runs them in a standalone short read transaction that sees committed rows only. A mutation's result is provisional and private to its unit until the unit commits. `CommitAsync` is the only place a unit's evidence is appended and its transaction committed, in this order:

1. Freeze the unit, so it accepts no further operations and its set of effective changes is fixed. An effective change is a row the unit inserted or changed: a winning claim, a reservation, each transition, and each change another provider such as the ledger makes through the unit. A claim that returned an existing assignment is not one.
2. Copy the supplied evidence list and match it one to one against the frozen changes before any append. Each change has exactly one record with the same stream, key, sequence, transition, and target, carrying the unit's `ActivationId`. A missing, extra, duplicate, or mismatched record is rejected and dooms the unit, so a mixed unit cannot commit a reservation while submitting only its ledger record. A header match is not enough, so the unit also checks each record's replay facts (see below).
3. Append each record through `IEvidenceWriter` in dependency order, awaiting its durable receipt before the next. The caller supplies each record's chain position, but the unit owns its `PrevHash`. Before encoding a record, the unit rebuilds it with `PrevHash` set to the content hash of its predecessor's actual durable receipt: the receipt returned earlier in the same commit, appended or adopted, or else the receipt already recorded for that key, read under the unit's lock. An adopted predecessor keeps its original time and bytes, so its hash can differ from the candidate's, and a value fixed in advance could be wrong. A missing predecessor, a sequence that does not follow it, or a receipt that does not match its record's position is a broken chain, and the unit aborts rather than commit it.
4. Record each returned receipt, its blob name and content hash, in the same SQL transaction, so receipts commit with the rows or not at all.
5. Send COMMIT.

**Replay facts.** Before any append, `CommitAsync` checks every record's facts against the frozen changes, except the audit receipt bound into an attestation-backed `Resolved` (see below). The unit fills each omitted required fact it can derive by rebuilding the immutable record. This reruns validation, just as rebinding `PrevHash` does. If the caller supplies a derived fact, the unit compares it ordinally with the derived value (after decoding protected facts). It never overwrites a conflict. The caller must supply the required facts the unit cannot derive. Transition-specific rows add to the requirements for every record and, for ledger records, every ledger transition.

| Record | Required: unit fills or validates | Required: caller supplies, unit validates | Other allowlisted facts |
|---|---|---|---|
| Every record | `unitBinding`: the unit's stable ID, the digest of its ordered expected (stream, key, sequence, transition) set | None | None |
| Placement `Assigned` | The placement key (protected), the policy and registry pins the unit verified, and the catalog watermark after the claim | None | Allocation source |
| Placement `Reserved` | The exact identity and placement key (protected), the reservation owner (protected), the assignment link (version and epoch), and the catalog watermark | None | None |
| Placement `Committed` | As for `Reserved`, keeping the original reservation owner | Reference to attributable create proof | None |
| Placement `Retired` | As for `Reserved`, keeping the original reservation owner | Reference to attributable delete proof | None |
| Ledger, every transition | `fingerprint`, `callerScopeHash`, and `interactionKind`, each nonempty, and the grant digest | None | Owner and child links |
| Ledger `Claimed` | The fresh admission ID | None | None |
| Ledger `Dispatched` | The one-use permit ID | None | None |
| Ledger `Completed` | No additional facts | Sanitized outcome and sanitized, attributed ledger receipt | None |
| Ledger `Unknown` | No additional facts | None | Sanitized outcome and any available attributed receipt |
| Ledger `Resolved` | No additional facts | Sanitized outcome and reference to attributable proof of that outcome, including `operatorAttestation` | None |

The unit verifies certified create or delete proof for the exact qualified identity. For `Completed`, the ledger receipt must attribute the recorded outcome to the same ledger key and operation. The ledger receipt, completion, and any corresponding identity transition commit together. This ledger receipt is distinct from the blob receipt returned by `IEvidenceWriter`.

`Unknown` preserves uncertainty after a possible send; it requires neither a receipt nor a reason. Only `Resolved` can follow it. Even for a ledger-only change, the unit verifies that the referenced proof matches the supplied outcome for the same ledger key and operation before any append. Certified proof kinds establish that outcome.

An `operatorAttestation` is attributable proof for `Resolved` only once A3 defines the admin-resolution record shape and its transition. Until then, `Resolved` backed by `operatorAttestation` is unavailable and fails closed. Once defined, the admin-resolution record is itself one of the unit's frozen effective ledger-stream changes. The record contains an admin principal hash, the claimed outcome, the ledger key hash, and the permit ID; the key hash and permit ID must match that exact ledger key and operation, so one attestation cannot resolve any other key. It carries the current writing activation, while the attested dispatch may come from a verified predecessor activation.

Before any append, the unit validates the audit record with every other change and checks the caller's proof reference against its ledger key and ledger-stream sequence. In the same `CommitAsync`, the unit appends or adopts the audit record, then rebuilds `Resolved` with the returned receipt (blob name and content hash) in its proof reference before appending it. An adopted record keeps its original time and bytes, so its hash can differ from the candidate's.

If a caller-supplied value conflicts with the returned receipt, `CommitAsync` throws `ArgumentException` and the doomed unit rolls back without sending COMMIT. This attempt appends no `Resolved` and makes no SQL state change. The audit record alone does not resolve the ledger key. Recovery adopts a durable `Resolved` with no corresponding SQL commit only for an identical decision under the `IEvidenceWriter` rules, including a matching `fingerprint`, `callerScopeHash`, and `interactionKind`.

For an `operatorAttestation`, the unit verifies only that an authorized operator attested the supplied outcome for that ledger key and permit, not that the backend produced it. Its proof kind remains in evidence, and the outcome is never reported as backend-confirmed. It never substitutes for the certified create or delete proof required for placement `Committed` or `Retired`, and it leaves the placement row unchanged: an unproven create stays `Reserved`, and an existing identity with an unproven delete stays `Committed`. It never makes the identity reusable or reassignable. When independently certified proof produces an identity transition, that transition commits in the same unit as `Resolved`. `backendIdempotencyLookup` and `certifiedReadBack` are reserved; neither is accepted under this contract until a later certified profile enables it. A3 defines the field names.

Every proof reference and attributed ledger receipt must match the frozen transition's target and carry the proof's origin activation. The record's `ActivationId` always identifies the current writing activation. The unit accepts proof originating under that activation or a predecessor in its verified activation lineage (see **Activation** below).

If the caller omits a required caller-supplied fact, supplies one that does not belong to the transition, or contradicts a derived value, `CommitAsync` throws `ArgumentException` before any append. The one exception is the audit receipt bound into an attestation-backed `Resolved`, which is compared after the audit append but before `Resolved` is appended (see above). It also rejects a proof origin that is missing, is neither current nor a verified predecessor, or was fenced without reconciliation. The same applies to any fact outside the codec's allowlist for the stream and transition or inconsistent with the change. The unit rolls back without sending COMMIT and is doomed.

An existing record missing any required fact never adopts. In particular, `unitBinding` on every record, and `fingerprint`, `callerScopeHash`, and `interactionKind` on every ledger record, must be nonempty. The ledger rows are the minimum that A2 fixes; the ledger provider defines the remaining facts.

The commit has two phases. Before COMMIT is sent, every failure, including cancellation, invalid evidence, a broken chain, and a failed or uncertain append, rolls back without sending COMMIT. The rollback ignores the caller's cancellation, and the failure surfaces as `PlacementUnavailableException` (`503`), or `ArgumentException` for invalid evidence. After COMMIT is sent, an unconfirmed outcome is unknown, not a rollback, and also surfaces as `PlacementUnavailableException`. The exception is payload-free, so the caller treats both phases as possibly committed. It does not dispatch from the failed attempt, and recovery reads the original ledger key and its receipts in a fresh gated transaction. Evidence already appended stays durable and proves a decision, never a commit. Disposing a unit rolls back a transaction known not to have committed: one on which `CommitAsync` was never called, or a doomed one. After a failure before sending, the commit has already rolled back. After an unconfirmed COMMIT, disposal proves nothing. Cancelling a read, a mutation, or `BeginAsync` raises `OperationCanceledException`; those calls never commit, and the unit is doomed. Expected conflicts raise `PlacementConflictException` with a reject reason. Provider failure, inconsistent data, a lost fence, or an unknown commit raise a payload-free `PlacementUnavailableException`, which is `503` and is never treated as absent. A reservation whose key has no assignment is inconsistent data, not a conflict. The caller aborts the unit and does not retry the reservation. So is an existing row at the reserved identity that disagrees with its own stored key's assignment: the provider checks it before reporting any conflict, and it takes precedence over `Occupied`, `Retired`, and `ShardMismatch`.

**Activation.** A catalog provider is bound at construction to an externally configured expected activation GUID and expected database name, and never reads either from the store. Every transaction, including standalone reads and short ones, first locks the singleton control row before any other work and holds that lock until the transaction ends. A unit takes it exclusively, and a standalone read takes it shared. Both modes conflict with every activation, closure, and recovery change, so a stable snapshot is not enough on its own. Under the lock, the transaction requires `Control.DatabaseName = DB_NAME() = expectedDatabase` and `Control.Activation = expectedActivation`. Names compare exactly, by binary ordinal (`BIN2`) with equal byte lengths, so a control row copied into another database fails. A mismatch, a missing control row, or a missing or null value fails closed with `PlacementUnavailableException` (`503`), and nothing is read or written. The unit exposes the verified activation as `ActivationId`. Every evidence record it commits carries that value, and a record that does not is rejected before any append.

Every restore, suspected loss, or forced disaster recovery requires a fresh database name and a fresh externally issued activation GUID. Writes stay closed until reconciliation replays evidence against SQL and an administrator activates the new pair once. Before activation, reconciliation establishes the verified activation lineage and records that predecessor chain as evidence. Fencing alone does not establish lineage. A new record can then cite proof of a dispatch under a verified predecessor while retaining the current `ActivationId`. The reconciliation slice defines how to persist the chain.

## HTTP contract

`[base]` is the federation base. The first implementation exposes qualified writes only. A later capability may expose routed create at `POST [base]/[type]` for a type with a configured, unambiguous placement rule. It still does not expose unqualified instance writes or reads.

| Proposed request | Behavior after enablement |
|---|---|
| `POST [base]/shards/{alias}/[type]` | Create on the selected owner. For native POST, the backend allocates the public ID. If placement needs a preallocated ID, use a certified atomic create-with-known-ID operation that preserves public POST semantics. Otherwise do not enable that route and policy combination. |
| `PUT [base]/shards/{alias}/[type]/[id]` | Require a valid client-assigned ID and exact agreement with the body ID. Require `If-Match` on managed updates. Create at an unused ID only when the profile certifies atomic create-if-absent, the ID is not retired, and admission establishes the placement. |
| `DELETE [base]/shards/{alias}/[type]/[id]` | Delete the current resource on that shard. For a managed record, require `If-Match` with the current version. Leave managed DELETE disabled unless the profile certifies atomic enforcement of that header on DELETE. |
| Qualified type-level conditional interactions | `If-None-Exist` for POST, search-based PUT and DELETE. Defer until a profile proves strict predicates, one authorized placement, and atomic match plus action under concurrent mutations. |
| `POST [base]/shards/{alias}` | Single-shard `batch` or `transaction` where certified. A later opt-in `POST [base]` may accept routed cross-shard batches. It must reject a transaction routed to more than one shard before dispatch. |
| PATCH | Not advertised in the first release. |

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

On a timeout or crash after possible dispatch, preserve the original target and mark the result unknown. Accept certified transaction receipts as proof. A backend idempotency lookup (`backendIdempotencyLookup`) and a certified read-back (`certifiedReadBack`) are reserved; neither is accepted under this contract until a later certified profile enables it. Such a profile may accept a PUT read-back only when a certified precondition, exclusive writer, and operation attribution tie the observed version to the intent. Payload equality alone is not proof. A generic POST timeout without a receipt can stay unresolved. Absence of the resource or expiration of a lease does not prove that the backend cannot still commit. Never retry with a new key to evade uncertainty, replay to another shard, or let a mover discard outstanding unknowns. Keep unresolved keys blocked until reconciled and retain terminal deduplication records for at least the advertised retry window.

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
