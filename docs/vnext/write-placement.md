# Write placement

**Status:** Proposed contracts only. Production writes stay off. SQL, Blob, HTTP, enforceable dispatch fencing and crash verification are follow-on work.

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

1. Authenticate and authorize, validate the requested alias and profile, and check the scoped ledger key L for replay. For a new POST ignore the supplied resource ID and allocate a valid opaque ID once before placement. Keep that ID over preflight restarts; for replay recover the admitted one. Screen the resulting input against policy before any catalog read (gate 1).
2. Read a snapshot and resolve it.
3. On `Unassigned`, compute the seed proposal.
4. Before claiming, check that the caller is authorized for the proposed shard and that any requested shard of a qualified create equals the proposal (gate 2). A requested shard other than the proposal is `ShardMismatch`, rejected without claiming.
5. Claim the proposal inside a unit of work. The claim is provisional and private to that unit until it commits.
6. Re-read a fresh snapshot in the same unit, even when the claim wins, and resolve again. The winner may be another shard, and authorization is checked for whichever shard it resolves to. A missing assignment for an existing identity is `MissingAssignment`, not `Unassigned`.
7. Reserve the exact identity and stage `Claimed` in the same unit. Commit and seal admission. This does not authorize a send: [dispatch](#dispatch) needs its own committed and sealed unit.

The host maps each reject reason to one status before any dispatch. The mapping depends only on the reason, never on the HTTP verb:

| Status | Reasons |
|---|---|
| `400` | `UnsupportedType`, `KeyKindMismatch` |
| `404` | `UnknownRequestedShard` |
| `409` | `Occupied`, `KeyChanged`, `MissingIdentity`, `ShardMismatch` |
| `410` | `Retired`, after authorization |
| `503` | `SnapshotMismatch`, `UnknownShard`, `AmbiguousIdentity`, `MissingAssignment`, `AmbiguousAssignment`, `EpochMismatch`, `AssignmentShardDrift` |

`ShardMismatch` means a create or reservation destination is not the shard that owns the key. The caller chose the wrong owner, so it is a `409`. `UnknownRequestedShard` means a caller-supplied alias, the one a qualified replace or delete names or a create requests, is not registered, so it is a `404`. `UnknownShard` is different: a persisted assignment names a shard that is no longer registered, so it stays a `503`. The host rejects an unknown route alias before any catalog access, and the pure router returns `UnknownRequestedShard` independently. The numeric values are stable (`UnknownShard` = 3, `UnknownRequestedShard` = 15). `PlacementConflictException` accepts only `Occupied`, `KeyChanged`, `MissingIdentity`, `ShardMismatch` (`409`) and `Retired` (`410`); any other reason throws `ArgumentOutOfRangeException`, and each catalog method documents the narrower set it can raise. `AssignmentShardDrift` means an identity row, the one a replace or delete names or one already held at a create's destination, is on a shard other than the one its stored key is assigned to. The persisted rows disagree, so the write fails closed with a `503` and is never redirected. Inconsistent persisted rows never return `409` or `410`. Authorization failures still return `401` or `403` first.

A status is published only from sealed committed state. Read results, routing decisions, conflicts and mutations remain private until `CommitAsync` succeeds. A conflict after a mutation call might reflect provisional rows, for example a second reservation by the same unit. After failure publish `409` or `410` only from sealed committed rows; otherwise re-check in a fresh gated transaction or return `503`.

**Catalog.** `IPlacementCatalog` reads snapshots, claims assignments, reserves identities, and moves them from reserved to committed to retired. A claim with expected version `0` asserts absence. A present row always wins, and a positive expected version without a row is unavailable rather than an insert. A reservation owner is deterministic: the SHA-256 of the framed ledger kind and the keyed ledger lookup L (see [Identifiers and recovery](#identifiers-and-recovery)), never random and never a raw caller key. A reservation is insert-only, even for the same owner. A transition compares the full expected row and keeps the original owner. Under the mutation locks, before that comparison, the provider validates the persisted state itself, not only its counts. It requires exactly one current identity row for the expected identity, well formed (a defined lifecycle state, key, owner and epoch), and exactly one assignment for that row's stored key, also well formed, on a registered shard, whose alias and `placementEpoch` match the row. A missing, ambiguous, malformed or inconsistent row or assignment raises `PlacementUnavailableException` (`503`) before any comparison with the expected row, whether or not it matches, and never yields `Retired` or `Occupied`. Only a trusted row that differs from the expected row yields `Retired` (`410`) or `Occupied` (`409`). The catalog version is a watermark, not a compare-and-swap token.

## Commit

**SQL COMMIT chooses the canonical attempt. Its verified immutable seal permits publication. Neither evidence nor a stored permit ID lets recovery send.** Admission, dispatch authorization and completion each commit and seal separately. Every mutation borrows the same live `IPlacementUnitOfWork` as its enlisted ledger changes. Reject a null unit before mutation. Standalone reads open short transactions; unit reads see consistent committed state plus their own provisional rows.

### Lock order: F → K → C

1. **F, activation fence.** Every ordinary transaction, including reads, probes and single-attempt settlement, first takes shared F through transaction end. Require open, reconciled state and pinned registry, policy and generation. Require `Control.DatabaseName = DB_NAME() = external name` (binary ordinal `BIN2` and equal byte lengths) and `Control.Activation = external GUID`. Bind both expectations outside the store at provider construction. Missing values, a missing control row or a mismatch fail closed (`503`), even for an apparently open restored copy. Activation, closure and incarnation-wide recovery take exclusive F and check authorized source/destination pairs and gate state. A snapshot alone is not a fence.
2. **K, affected keys.** Take transaction-owned exclusive mutation locks over the unit's declared `PlacementLockSet`, including absent keys and every transaction entry, in canonical order: class (ledger, placement, exact identity, evidence head), then ordinal on the keyed identifier `Keyed` within each class. The applock name is `{class}:{Keyed}`; no raw or reversible identifier names a lock. Immutable assignment lookups need no exclusive lock. Read attempts, pending membership and preconditions **latest committed after acquiring K**. Restart a stale snapshot even if taken under F. Discovery of an undeclared key or pending membership restarts the whole unit through `PlacementUnitRunner` (see [Lock sets and restart](#lock-sets-and-restart)); never widen held locks or settle recursively. Disjoint keys proceed.
3. **C, transactional catalog counter.** Take exclusively only after durable precommit evidence and only for effective catalog mutations. C is always last. Hold through immediate COMMIT. Never do Blob I/O under C. Bound all Blob operations under SQL locks; abort the SQL transaction on timeout. No shard I/O under any SQL lock.

### Lock sets and restart

A mutation unit begins with `IPlacementCatalog.BeginAsync(PlacementLockSet locks, ...)`. `PlacementLockSet.Create` normalizes its keys: distinct, in canonical order, one identity-key lineage. The contract:

1. An empty set cannot authorize mutation; `Create` refuses it, as it refuses a null key or mixed `KeyId`s.
2. Lock order is class (ledger → placement → exact identity → evidence head), then ordinal on `Keyed`, replacing the old ordinal framed bytes. The immutable-assignment exemption stays. C is always last.
3. `BeginAsync` returns only after it has taken shared F, validated the activation and database, and taken all of K. A set whose `KeyId` does not match the configured identity-key lineage gets `503`.
4. The provider verifies coverage (`PlacementLockSet.Covers`) before every operation that needs a lock.
5. An undeclared dependency dooms the whole unit and rolls it back. `PlacementLockWideningRequiredException` carries `Locks ∪ discovered` and is raised before any write under the missing key. Discovery reads may run; under `READCOMMITTEDLOCK` they take only statement-duration row locks and never a K applock.
6. On restart `PlacementUnitRunner` disposes the unit (rollback and release of every lock), calls `BeginAsync` with the union and reruns the whole body. Every read, decision, authorization and provisional mutation runs again.
7. Caller-frozen values captured outside the body survive a restart: the fingerprint, allocated POST IDs and frozen transaction mappings. Snapshots, provisional results, locked-read proofs and attempt GUIDs never survive; each unit gets a new attempt GUID.
8. Widening and settlement share one budget: at most three restarts follow the first attempt, within the caller's deadline and cancellation; beyond that the runner throws payload-free `PlacementUnavailableException` (`503`). Only a widening or settlement request thrown by the live body restarts, only while `IPlacementUnitOfWork.CommitStarted` is false, and only after the unit's disposal succeeds; the runner reads the flag before disposing the unit, and `CommitAsync` sets it before any statement that could commit. A failure thrown by disposal, a widening or settlement request included, never settles or restarts; it propagates like any other failure. Once `CommitAsync` has begun, COMMIT may have been sent, so a widening or settlement request then also gets the payload-free `503` and goes to settlement by the caller, never here. Any other exception propagates without restart, and an uncertain COMMIT goes to [settlement](#single-attempt-settlement), never to restart.
9. Pending-seal discovery: before any write, the body throws `PlacementSettlementRequiredException` carrying the predecessor's attempt ID. The runner disposes the unit, releasing every lock, then calls its injected settle delegate (`IEvidenceRecovery.SettleAsync`), which takes the predecessor's complete manifest K in its own transaction. The runner checks cancellation before settling. The delegate returns the attempt's settled `AttemptOutcome`; only `CommittedSealed` or `ProvenRolledBack` lets the runner restart, with this unit's own lock set, never adding the predecessor's keys. Any other outcome (`Uncertain`, `CommittedPending`, `ExcludedAfterFence` or an undefined value) and a settle call that throws give the payload-free `503` at once, without spending the remaining budget; cancellation propagates. Settlement never returns, reissues or uses a permit.
10. The body does SQL and Blob evidence work only: no shard I/O, dispatch, publication or acknowledgement. It completes its unit through `CommitAsync`, with an empty evidence list when it made no effective change. Only a successful `CommitAsync` sets `IPlacementUnitOfWork.Outcome` to `CommittedAndSealed` or `NoEffectiveChange`; the body cannot set it. The runner reads it before disposing the unit and returns the body's result only for those two values. A body that returns with staged work it never committed, or that swallowed a commit failure, is a programming error: the runner throws `InvalidOperationException`, with no restart and no `503`.

The manifest and pending-seal membership persist the complete frozen `Locks` as `EvidenceManifest.AffectedKeys`, and settlement reacquires exactly that set.

### Freeze, append, commit, seal

1. Under F+K freeze the unit and copy `IReadOnlyList<EvidenceDraft>`. Match drafts one-to-one in dependency order to every winning assignment, reservation, transition and enlisted ledger change. Reject missing, extra, duplicate or mismatched stream, key, sequence, transition, target, writing activation or facts. A losing claim is not a change. An unchanged unit needs neither evidence nor versions. Give each changed frozen unit a fresh nonempty attempt GUID distinct from admission and permit IDs.
2. Drafts have no `PrevHash`. Bind each `EvidenceRecord` to the attempt and the actual locked canonical predecessor receipt or an earlier in-unit receipt, including adoption. Require consecutive positions, exactly 64 lowercase hex characters and 64 zeroes only at genesis (sequence 1, no predecessor). Otherwise use the predecessor's actual content hash. A missing or inconsistent link aborts. Append through `IEvidenceWriter` and stage each returned receipt before binding the next.
3. Append the complete manifest and await durability. In the same SQL transaction as the changes persist the attempt, exact manifest receipt, canonical receipts and per-key heads, and pending-seal membership indexed by **every** affected key. No precommit evidence carries a final watermark.
4. Under C take the current counter `v`, **not** the snapshot base. For `n` effective catalog mutations advance to `v+n`, persist `[v+1,v+n]` with `v+i` assigned to the i-th catalog member in manifest order, and immediately COMMIT once. Misses, losers, probes, rollback and ledger-only units consume no versions. Ledger-only units persist an explicitly empty range and map and still require a seal.
5. After confirmed COMMIT release transaction locks. In a fresh F+K transaction [settle](#recovery) the exact attempt. Only after verifying its seal and committing cleanup may `CommitAsync` succeed or any effects be acknowledged, dispatched or published.

Immutable WORM names under `attempts/{attemptId:D}/` (lowercase GUID):

| Object | Binding |
|---|---|
| `{stream}/{sha256hex(recordKeyBytes)}/{sequence:D10}.json` | Bound transition, attempt, writing activation, full target, predecessor hash, UTC and protected reversible replay facts. The logical position `(stream, recordKey, sequence)` survives attempts and activations. The record key is already keyed, so hashing it reveals nothing guessable; never hash a raw placement key or resource ID into a path. |
| `manifest.json` | Attempt, activation, unit binding, complete ordered changes with actual member and predecessor receipts binding semantic facts, prior manifest dependencies and the complete frozen keyed lock set. |
| `seal.json` | Attempt, activation, exact manifest name and SHA-256, committed interval and ordered mapping, both empty for ledger-only units. |

Each document above, the `DispatchEvidence` outcome record and the permit consumption record carry a top-level `formatVersion` inside the bytes their content hash covers. Writers emit `EvidenceFormat.Version` (1); readers check it with `EvidenceFormat.EnsureReadable` before decoding anything else and fail closed on an unknown version. A later format is added as a new version beside v1, and v1 documents stay readable.

Use create-only `If-None-Match: *`. On `412` verify primary bytes, path and hash. Adopt **only within the same attempt** for identical position, predecessor, transition, target, activation, binding and decoded allowlisted facts (including proof origins and ledger scope: the keyed fingerprint, `callerScope` and `grant` digests and the interaction kind), exact manifest membership and dependencies, or exact seal binding and mapping respectively. Keep the original UTC, canonical bytes and receipt even if candidate time or randomized protection differs. Otherwise fail closed. Never persist bodies, credentials or raw caller keys.

## Replay facts

Before any append, `CommitAsync` checks facts against frozen changes, except the actual audit receipt below. Rebuild immutable drafts to fill omitted derived facts, rerunning validation. Compare supplied facts ordinally after decoding protected values; never overwrite a conflict. The caller supplies what the unit cannot derive. Transition-specific rows add to the common requirements.

| Record | Required: unit fills or validates | Required: caller supplies, unit validates | Other allowlisted facts |
|---|---|---|---|
| Every record | `unitBinding`: the unit's stable ID, `EvidenceManifest.ComputeUnitBinding` over its ordered (stream, keyed record key, sequence, transition) membership | None | None |
| Placement `Assigned` | The placement key (protected), verified policy and registry pins | None | Allocation source |
| Placement `Reserved` | The exact identity, placement key and original reservation owner (protected), assignment link (per-key version and epoch) | None | None |
| Placement `Committed` | As for `Reserved`, keeping the original reservation owner | Reference to attributable create proof | None |
| Placement `Retired` | As for `Reserved`, keeping the original reservation owner | Reference to attributable delete proof | None |
| Ledger, every transition | `fingerprint`, `callerScopeHash`, and `interactionKind`, each nonempty, and the grant digest; the fingerprint, caller scope and grant digest are keyed identifiers (see [Identifiers and recovery](#identifiers-and-recovery)) | None | Owner and child links |
| Ledger `Claimed` | Fresh admission ID, assigned IDs, immutable identity/reference map, targets, reservations and expectations | None | None |
| Ledger `Dispatched` | Original admission, activation, unique one-use permit ID and dispatch ID, `permitCommitment`, sealed UTC `sendDeadline`, complete affected identity set and exact conditions | None | None |
| Ledger `Completed` | Exact original dispatch scope, durable consumption and `Finished` records, certified definite outcome, and the live holder's commitment match (`CompletionProof`) | Sanitized outcome, outcome proof reference and attributed ledger receipt | None |
| Ledger `Unknown` | No additional facts | None | Sanitized outcome and any available attributed receipt |
| Ledger `Resolved` | Exact original dispatch scope, attributable proof and matching fence plus drain evidence or certified original-holder late Applied proof | Sanitized outcome and outcome proof reference | None |

The unit verifies certified create or delete proof for the exact qualified identity. For `Completed`, the ledger receipt must attribute the recorded outcome to the same ledger key and operation. The ledger receipt, completion, and any corresponding identity transition commit together. This ledger receipt is distinct from the blob receipt returned by `IEvidenceWriter`.

`Unknown` preserves uncertainty after a possible send; it requires neither a receipt nor a reason. Only `Resolved` can follow it. Even for a ledger-only change, the unit verifies that the referenced proof matches the supplied outcome for the same ledger key and operation before any append. Certified proof kinds establish that outcome.

`CommitAsync` treats caller references as locators only. The unit obtains and authenticates the proof itself against the locked binding and original dispatch scope; it never accepts a caller's fence, completion or late-completion proof. For fence-backed `Resolved` it calls `IDispatchFence.VerifyAsync` on the durable egress and backend evidence. **Until a fence implementation exists, fence-backed `Resolved` fails closed.** For `Completed` and for late Applied the unit authenticates the durable consumption, dispatch-finished and certified outcome records by content hash and scope: a definite outcome for `Completed`, whole-operation success for late Applied. Those records do not prove possession: the unit must also verify the live holder's nonce against the [sealed permit commitment](#permit-commitment) in fixed time on the locked read. Without both guarantees these paths fail closed.

An `operatorAttestation` is attributable proof for `Resolved` only once A3 defines the admin-resolution record shape and its transition. Until then, `Resolved` backed by `operatorAttestation` is unavailable and fails closed. Once defined, the admin-resolution record is itself one of the unit's frozen effective ledger-stream changes. The record contains a keyed `principal` digest of the admin principal, the claimed outcome, the ledger lookup L, and the permit ID; L and the permit ID must match that exact ledger key and operation, so one attestation cannot resolve any other key. It carries the current writing activation, while the attested dispatch may come from a verified predecessor activation.

Before any append, the unit validates the audit record with every other change and checks the caller's proof reference against its ledger key and ledger-stream sequence. In the same `CommitAsync`, the unit appends or adopts the audit record, then rebuilds `Resolved` with the returned receipt (blob name and content hash) in its proof reference before appending it. An adopted record keeps its original time and bytes, so its hash can differ from the candidate's.

If a caller-supplied value conflicts with the returned receipt, `CommitAsync` throws `ArgumentException` and the doomed unit rolls back without sending COMMIT. This attempt appends no `Resolved` and makes no SQL state change. The audit record alone does not resolve the ledger key. Even an identical `Resolved` from a rolled-back attempt remains noncanonical.

For an `operatorAttestation`, the unit verifies only that an authorized operator attested the supplied outcome for that ledger key and permit, not that the backend produced it. Its proof kind remains in evidence, and the outcome is never reported as backend-confirmed. It never substitutes for the certified create or delete proof required for placement `Committed` or `Retired`, and it leaves the placement row unchanged: an unproven create stays `Reserved`, and an existing identity with an unproven delete stays `Committed`. It never makes the identity reusable or reassignable. When independently certified proof produces an identity transition, that transition commits in the same unit as `Resolved`. `backendIdempotencyLookup` and `certifiedReadBack` are reserved and stay disabled; neither is accepted under this contract until a later certified profile enables it, and a plain read-back never establishes an outcome. A3 defines the field names.

Every proof reference and attributed ledger receipt must match the frozen transition's target and carry the proof's origin activation. The record's `ActivationId` always identifies the current writing activation. The unit accepts proof originating under that activation or a predecessor in its verified activation lineage (see [Recovery](#recovery)).

If the caller omits a required caller-supplied fact, supplies one that does not belong to the transition, or contradicts a derived value, `CommitAsync` throws `ArgumentException` before any append. The one exception is the audit receipt bound into an attestation-backed `Resolved`, which is compared after the audit append but before `Resolved` is appended (see above). It also rejects a proof origin that is missing, is neither current nor a verified predecessor, or was fenced without reconciliation. The same applies to any fact outside the codec's allowlist for the stream and transition or inconsistent with the change. The unit rolls back without sending COMMIT and is doomed.

An existing record missing any required fact never adopts. In particular, `unitBinding` on every record, and the keyed `fingerprint` and `callerScopeHash` and the `interactionKind` on every ledger record, must be nonempty. The ledger rows are the minimum that A2 fixes; the ledger provider defines the remaining facts.

## Identifiers and recovery

Evidence and SQL indexes use stable keyed identifiers for lookup and authenticated encryption for anything recovery must reverse. Both are required.

**Keyed identifiers.** `IPlacementKeyProtector` derives every guessable identifier from the one federation identity key as `HMAC-SHA-256(key, frame(domain, keyId, [class,] input))`, 64 lowercase hex. Each purpose has its own versioned domain (`Ignixa.Federation/lockId/v1`, `/recordId/v1`, `/fingerprint/v1`, `/ledgerLookup/v1`, `/idempotencyKey/v1`), so purposes and lock classes never coincide over the same input. `HmacPlacementKeyProtector` is the pure reference implementation; it holds no custody logic.

- `PlacementLockKey.Keyed` is the single persisted lock index key everywhere: evidence heads, attempt keys, `OperationIdentity` and the identity record indexes.
- The idempotency token is a keyed `idempotencyKey` identifier (`ProtectIdempotencyKey`) over the raw `Idempotency-Key` header. Admission computes it once; the raw header is never a frame input and is never retained. The authenticated replay facts must carry the token (see Recovery). The token is a frame field, never an index or a lock name.
- The ledger lookup L is a keyed `ledgerLookup` identifier (`ProtectLedgerLookup`) over the canonical ledger frame (federation, stable caller, interaction kind, idempotency token). L, not the token, is the persisted ledger index and `AdmissionBinding.LedgerKey`. The `Ledger`-class applock `Ledger:{Keyed}` is `ProtectLock` over the same frame under `lockId`: a separate derivation, so the index value and the lock name never coincide.
- The evidence record key is a keyed `recordId` identifier over the chain frame (below), the same input as the `EvidenceHead` lock. It names the chain, so it excludes activation, attempt, sequence and transition, and every record in the chain shares it across attempts and activations. Providers derive or verify it against the frozen change's chain; a length check alone does not prove provenance.
- The admission fingerprint is a keyed `fingerprint` identifier over the canonical request before substitutions.
- The ledger record's `callerScopeHash`, the grant digest and the admin principal digest are keyed HMACs from `IPlacementKeyProtector`, each under its own versioned domain (`Ignixa.Federation/callerScope/v1`, `/grant/v1`, `/principal/v1`), never plain hashes. A value recovery or audit must read back, such as the effective grant or the audit principal, is carried only encrypted. These three purposes are not in code yet; they land with the fields that use them.
- Identifiers carry an authenticated key ID and format version, never key material.

**Canonical framed identities.** Every input below uses the placement framing (`PlacementFraming`; each field a big-endian `uint32` byte count followed by strict UTF-8 or raw bytes), with fields in the order listed, and holds only stable identity, never activation, attempt, sequence, transition, time or body. The class byte bound by `ProtectLock` separates the lock classes even if two frames had the same bytes.

| Lock class | `ProtectLock` input | Also the input to |
|---|---|---|
| `Ledger` | Ledger frame (`PlacementIdentityFrames.Ledger`): federation, stable caller, interaction kind, idempotency token (64 ASCII lowercase hex). Never the raw header. A V6 import derives the token from its deterministic chunk ID the same way, `ProtectIdempotencyKey(chunk ID)`; the raw chunk ID is never a frame input, and replay facts retain it only when it is known to contain no PHI, otherwise only its token. | `ProtectLedgerLookup` (L) |
| `Placement` | `PlacementKey` canonical bytes: `IPK1`, kind, scope and, for a resource key, type and id. | — |
| `Identity` | Exact identity frame: shard alias, resource type, resource id. | — |
| `EvidenceHead` | Chain frame (`PlacementIdentityFrames.Chain`): stream (`placement` or `ledger`), chain kind (`assignment`, `identity` or `ledger`), then the subject's frame from this table as one field: `PlacementKey` bytes for `assignment`, the exact identity frame for `identity`, the ledger frame for `ledger`. The kind fixes the stream. | `ProtectRecordKey` (record key) |

There is exactly one identity key, shared by every host and every activation in the recovery lineage. It is not per activation, database, process or deployment. There are never two active lock namespaces.

**Recovery.** HMACs cannot rebuild SQL rows. Encrypted replay facts must carry the qualified identities, placement keys, reservation owners, idempotency tokens, allocated IDs, mappings and expectations needed to recover from zero surviving SQL. Recovery decrypts them, recomputes the identifiers and rejects any disagreement. For each ledger record the facts must carry the stable caller, the interaction kind and the idempotency token; federation is never taken from the facts but from trusted configuration, the configured federation identity. Recovery rebuilds the ledger frame from those four fields, without the raw header, and recomputes L and the `Ledger:{Keyed}` applock. Replay facts never contain resource bodies, raw idempotency keys, credentials or permit nonces. The encrypted replay envelope is not defined yet; until it is, write profiles that depend on it stay disabled.

**Custody.** Keys and recoverable backups live outside SQL. Wrapping keys may rotate. Replay encryption keys use separate keys and may rotate, with old versions kept for the recovery lifetime. Replacing the identity key is not an online rotation and is prohibited until a migration protocol exists: closure, fence, drain, verified index migration and reactivation.

**Fail closed.** A missing or unreadable key fails closed. Never generate a key at startup, treat unreadable evidence as absent, or skip old evidence. A key ID that does not match the configured lineage is a configuration fault (`503` and the startup gate), not a rotation.

**Erasure.** FHIR DELETE is retirement, not erasure. Privacy erasure uses independently destroyable subject-scoped encryption keys, with an external destruction record. Different subjects in a multi-patient unit are encrypted separately. Do not destroy a key needed for mandatory recovery without a verified replacement baseline and an approved residual-tombstone policy; otherwise that deployment profile stays disabled. Stable HMACs are pseudonymous, not anonymous.

**Accepted costs:** correlation of opaque IDs, visible metadata, key-management cost, an outage while keys are unavailable, and possibly permanent inability to reactivate after unrecoverable key loss.

## Recovery

Before sending COMMIT, failure (including cancellation, broken chain or uncertain append) rolls back without observing caller cancellation. Invalid evidence raises `ArgumentException`. Cancellation outside commit raises `OperationCanceledException` and dooms any unit. Dispose rolls back an uncommitted unit, but cannot establish a sent COMMIT's outcome. Provider failure, lost fence, inconsistent data, uncertain COMMIT and failed sealing or cleanup surface as payload-free `PlacementUnavailableException` (`503`), never a miss. Never dispatch from a failed `CommitAsync`. A reservation without an assignment or a destination inconsistent with its own stored assignment aborts before occupancy or shard conflicts; do not retry the reservation.

### Single-attempt settlement

After releasing the discovering transaction, obtain K from the verified durable manifest's `AffectedKeys`, the complete frozen keyed `PlacementLockSet`, via `GetManifestAsync(attemptId)` or the original committer's own frozen set, and reacquire exactly that set. Never derive K from the SQL attempt row: it may still be invisible mid-COMMIT. `GetManifestAsync` returns null only for definitive primary absence; invalid, unreadable or unavailable manifests raise `PlacementUnavailableException`. Without a matching verified manifest, even with a frozen set, the only classification is `Uncertain`. Block conflicts; never lock an empty set and infer rollback.

`SettleAsync` acquires fresh shared F and the writer's transaction-owned exclusive K over the **entire immutable affected set** in canonical order, never C. If settler S took a snapshot under F before writer T committed X and released K, S must observe X after taking K or restart. Its earlier snapshot cannot prove absence. It never widens held locks: discovery of a wider set restarts as `PlacementUnitRunner` does (see [Lock sets and restart](#lock-sets-and-restart)). Bound Blob operations and abort SQL on timeout.

| Observation | Action |
|---|---|
| Committed SQL, absent seal | Verify the original manifest, dependencies, members, chains and SQL allocation. Automatically create the original seal. |
| Committed SQL, verified seal | Check exact binding and map, record seal receipt and clear pending in a bookkeeping commit. Concurrent settlers serialize on the full set; the second sees cleanup or adopts the identical seal. |
| Attempt absent **after** the transaction ended on the intact primary, no seal | Proven rollback. Leave immutable noncanonical debris. A fresh attempt may reuse logical positions, not paths. |
| Unknown SQL, contradictory evidence, invalid or unavailable seal | Block conflicting work. Timeout, failover and restore are not proof of rollback. Retry verification, not dispatch. Ordinary uncertainty is never exclusion. |

Unsealed evidence alone proves neither commit nor authorization, including ledger evidence. No settlement or reconciliation path returns a permit, sends, or recreates a capability from an identifier.

### Watermarks and lossy restore

`RoutingSnapshot.CatalogVersion` is an `ActivationVersion`: the comparable SQL committed base may include pending units, never projected versions. It cannot initialize or advance a `PublishedWatermark`. Only that separate prefix advances from genesis using verified seal receipts. Key-local sealed effects can proceed: if X commits 11 and stalls, disjoint Y can seal 12 but cannot certify 12 until 11 is accounted for. Require contiguous, nonoverlapping, fully verified ranges; verify ledger-only units, cross-key membership and dependencies separately. Neither per-key order nor Blob listing order proves completeness.

For restore, suspected loss or forced recovery, isolate a fresh database name and fresh external activation GUID. `ReconcileAsync` runs closed under exclusive F:

1. `ReconcileAsync` itself obtains `IDispatchFence.FenceActivationAsync(previousActivationId)` proof and authenticates its four durable records: old SQL closure, evidence writer revocation, all-instance egress revocation and backend drain. Irreversibly fence the entire old incarnation and drain outstanding work, **including accepted Blob requests and backend execution**, before fixing the final inventory. Never enumerate dispatch scopes to establish that fence. Changing the GUID or revoking SQL access alone cannot stop a paused writer sealing or an old holder sending after the cut. Without an implemented activation fence stay closed.
2. Verify protected genesis, checkpoints, retention, authoritative primary inventory, SQL prefixes and activation lineage. Complete every surviving committed obligation with its original seal.
3. Recover every valid sealed attempt including late seals through the final cut and the repairs above. Bind the final inventory digest to the activation proof in `RecoveryCut`. Verify surviving commits against the sealed manifests, their dependencies and the required high position against the contiguous published prefix. Replay whole units preserving provenance, original IDs, owners, deduplication, barriers and tombstones. Never rehash or reissue permits.
4. Only with that fence and drain, final inventory and surviving obligations settled, exclude an attempt with **neither** a seal nor surviving committed SQL if no sealed dependent references it and no required watermark gap remains. Record exclusion in the audited recovery cut; it is **not rollback**. Lost admission: nothing acknowledged or authorized, so its ID may be abandoned. Lost authorization: no send permitted; restore the preceding sealed admission. Lost completion: a backend effect may exist; retain sealed authorization and reservation, require attributable proof or audited `Unknown`, never resend.
5. Keep writes closed for any unproved condition, contradiction, missing dependency or gap, including irrecoverable 11 before sealed 12. Record verified lineage and reconciliation approval for one-time administrative activation of the new pair. Fencing alone does not prove lineage.

Restore the highest contiguous fully accounted **H** without a synthetic bump. The next effective mutation gets **H+1**. A lost unsealed version may be reused under the new activation; never reassign a sealed one. Qualify every externally comparable watermark, routing snapshot, cache entry and version or continuation token by activation GUID. Different activations are incomparable: reject old-generation tokens and cache hits. Preserve historical activation IDs in evidence.

`seal.json` is the only terminal object. If terminal abort evidence is ever introduced, both outcomes must share a single create-only `outcome.json`; never use separate terminal paths.

## Dispatch

1. **Admission.** Derive `L = ProtectLedgerLookup(ledger frame)` over the canonical ledger frame (federation, stable caller, interaction kind, idempotency token `ProtectIdempotencyKey(Idempotency-Key)`) and the keyed fingerprint of the original canonical request **before** gateway substitutions. The `Ledger:{Keyed}` applock is `ProtectLock(Ledger, ledger frame)`, a separate derivation. Look up L first under F+K, with the `Ledger:{Keyed}` applock in K. L names the ledger row and never a lock. Reauthorize replay. Bind the gateway-assigned POST ID to L and fingerprint; persist with admission, pinned target/epoch, keyed `callerScope` and `grant` digests, reservation and fresh admission ID. The effective grant itself, if recovery must read it back, is stored only encrypted. A retry never gets a new ID or reserves twice.
2. **Authorization.** Active duplicates get `409`. For an abandoned sealed `Claimed`, exclusively fence the prior claimant while holding the `Ledger:{Keyed}` applock and reauthorize, keeping the original admission, fingerprint, IDs, references, target and expectations. Recheck grant, profile, epoch and exact ownership or reservation. Only one conditional `Claimed → Dispatched` can succeed. Commit and seal it separately, including the permit ID, dispatch ID, `permitCommitment` and `sendDeadline`. Never take over a dispatched permit.
3. **Send once.** Only the original live authorization execution holds the matching one-use capability, inert until confirmed commit and verified seal. While authorized and unfenced, consume it once outside SQL locks. No retry, hedge, redirect, alternate owner or automatic resend. For POST require certified atomic create-if-absent at the exact reserved ID. Ordinary upsert and backend-allocating POST are insufficient. Disable unsupported profiles.
4. **Complete.** Only the original live holder completes. Under F+K the unit recomputes `permitCommitment` from the consumed capability's nonce and compares it in fixed time with the sealed value on the locked read; it also requires a durable `Finished` record and a certified definite outcome for the exact scope (see [Dispatch outcomes](#dispatch-outcomes)). Commit and seal `Dispatched → Completed`, sanitized outcome, attributable ledger receipt and independently certified placement transitions together. For proven create return `201` with validated `Location`. An indeterminate result never completes: the operation stays `Dispatched` until step 5. Recovery and other actors have no nonce and cannot complete; they go through `Unknown` and a fenced `Resolve`. A lost completion does not undo dispatch. A possible send without proof retains every reservation.
5. **Record uncertainty.** Strictly after sealed `sendDeadline` plus clock-skew margin, recovery may atomically move `Dispatched → Unknown` **without a fence**. Settle pending obligations first, reread authoritative state under F+K, commit and seal normally. This is indeterminacy, not holder loss or revocation: the original dispatch may still execute. Keep every binding, reservation, expectation and conflict barrier. No replacement permit, resend or release. Same-key retries get `409`.
6. **Resolve.** In this contract version, every `Unknown → Resolved`, including Applied or operator-attested outcomes, requires attributable evidence **and** a fence verified via `IDispatchFence` (fence plus drain), except the late success below. A later contract version may add other certified resolution proofs. An unfenced attestation is audit-only and leaves `Unknown` unchanged. Without a fence implementation do not declare holder loss or resolve through the fence.
7. **Late Applied only.** The original live holder's certified attributable final success must match the exact activation, admission, permit and dispatch. Its one-use capability must be irrevocably consumed and that dispatch conclusively finished. This counts as operation-specific fence and drain. Under F+K reread, conditionally commit and seal `Unknown → Resolved(Applied)` only if still Unknown. The first resolution wins. All other late results are refused and go to the operator path as evidence. This exception requires its own demonstrated guarantees.

**Cross-key barrier.** At admission the ledger persists an immutable `OperationIdentity` set as part of the binding, keyed by `(L, admissionId)`, one member per affected exact `(shard, type, id)`. Index it by identity so one seek finds any `Dispatched` or `Unknown` operation on that identity. The barrier is active exactly while its owner is in either state, not `Claimed`. Only the unit recording `Completed` or `Resolved` for that operation lifts it. Recovery never deletes it. Keeping operation state off `IdentityRecord` avoids bumping the catalog version on ledger transitions: ledger-only units have an empty version range.

A POST's barrier member is its gateway-allocated identity (allocated shard, type and assigned id)—the same identity row and the same identity-class lock as its Reserved identity. The barrier applies to any mutation that resolves to that exact (shard, type, id), regardless of interaction, including a PUT, DELETE, explicit-ID import or transaction entry.

Every mutation unit, regardless of interaction or ledger key, takes identity-class K over all its canonical exact identities before reading the barrier latest-committed. Follow ledger → placement → identity → evidence head, ordinal within each class. This includes ledger-only units, placement transitions, V6 import and transaction entries. Lock a transaction's entire identity set together. `Claimed → Dispatched` checks under that same K: if another `Dispatched` or `Unknown` operation overlaps any identity, refuse authorization with `409` for the whole transaction. Disjoint mutations proceed.

### Dispatch outcomes

The certified profile classifies each response for the exact activation, admission, permit and dispatch. Only a definite outcome ends the operation: from `Dispatched` as the live holder's `Completed`, from `Unknown` as a `Resolved` that, in this contract version, requires a fence verified via `IDispatchFence`.

- **Applied.** Certified attributable success, and only these: create `201` whose `Location` is exactly the reserved resource's full URL on its shard, `{fullUrl}` or `{fullUrl}/_history/{vid}` with a non-empty `vid` holding no `/`; update or delete `200` or `204`; transaction `200` whose response entries match the frozen entries one to one and in order, each with its own success: create `201` at its reserved full URL, update `200`, delete `200` or `204`; a count mismatch or any other entry status leaves the whole transaction indeterminate. Every other status is indeterminate, including create `200`/`204`, update `201`, transaction `206`/`207`, `202` for any interaction, and every `1xx` and `3xx`. Placement transitions use their existing certified proofs in the same unit: a create commits `Reserved → Committed`, a delete moves to `Retired`. The barrier lifts.
- **DefinitelyNotApplied.** An authenticated **whole-dispatch** fact, never a status alone. It needs a `WholeDispatchCertification` for the exact scope, on one of two bases: a certified end-to-end at-most-once guarantee (client library, intermediaries, proxies, queues and backend) plus an attributable rejection that precedes every effect, or independent certified evidence that no copy applied and none still can. The operation ends, the barrier lifts and same-key retries get the sanitized outcome replayed. A `Reserved` identity stays `Reserved`: it is never released, reallocated or committed without certified create or delete proof, and a new key gets a new ID. A certified create `409` at our reserved ID ends the operation this way but still goes to the operator/alert path, because someone occupies our ID out of band; the identity stays `Reserved`.
- **Indeterminate.** Anything else, including every rejection without that certification: create `409` or `412` at our reserved ID, update `412`, delete `404`, `410` or `412`, and any transaction rejection not established for the whole transaction. A retried, proxied or queued copy may have applied first, and a plain read-back does not exclude it. So are `5xx`, timeout, transport error, torn write and any status the profile does not certify. An indeterminate result never ends the operation. The operation stays `Dispatched`, keeps every reservation and barrier, is never resent, and moves to `Unknown` strictly after `sendDeadline` plus skew.

`DispatchOutcomeClassifier` maps (interaction, status, certification, corroboration) to these three results; the corroboration carries the create `Location` or the raw per-entry transaction outcomes, and is bound to the dispatch's `AdmissionBinding`: a create's reserved identity must be one of its identities, and the frozen transaction entries must name all of them exactly once. The create corroboration builds the expected full URL from the registry's canonical base for the reserved shard, compares scheme and authority case-insensitively and the path ordinally, and fails closed on a relative or prefixed reference, a foreign base, a query, a fragment, a trailing slash, an empty version or a `_history` segment in another case. The classifier's result is input to the unit's verification, never proof on its own: `DispatchEvidence` still binds it to the exact scope and refuses DefinitelyNotApplied without a matching certification. Write profiles that cannot prevent uncontrolled replay of a dispatch stay disabled.

A fenced `Resolve` accepts either definite outcome; in this contract version a negative resolution still needs a fence verified via `IDispatchFence` and the certified whole-dispatch proof. Late Applied (step 7) accepts only Applied; a late DefinitelyNotApplied is refused and goes to the operator path like any other late result.

### Dispatch state machine

This table is the contract for `DispatchState`; `DispatchStateMachineTests` checks it. A sealed admission starts at `Claimed`. Each transition is a candidate until a unit commits it conditionally under F+K after rereading the locked row, so only one competing transition from a state can commit.

| From | To | Method | Who may cause it | Evidence or proof required | Barrier after | Reservations and identities |
|---|---|---|---|---|---|---|
| `Claimed` | `Dispatched` | `Authorize` | The claimant, or a fenced continuation of an abandoned claim under the `Ledger:{Keyed}` applock | Unit-issued `ClaimAuthorization` for this exact locked `Claimed` read, with the original admission ID and fingerprint. Reauthorized grant, profile, epoch, target and reservations. No overlapping `Dispatched` or `Unknown` operation under K. | Active | All retained. Seals the permit ID, dispatch ID, `permitCommitment` and UTC `sendDeadline`. |
| `Dispatched` | `Completed` | `Complete` | The original live holder only | `CompletionProof`: the consumed nonce matches the sealed `permitCommitment` on this exact locked read (fixed time), a `Finished` record and a certified **Applied** outcome, all for the exact scope | Lifted | Certified create proof commits `Reserved → Committed`; certified delete proof moves to `Retired`, in the same unit. |
| `Dispatched` | `Completed` | `Complete` | The original live holder only | As above, with a **DefinitelyNotApplied** outcome backed by a `WholeDispatchCertification` for the exact scope. A rejection status alone (create `409`/`412`, update `412`, delete `404`/`410`/`412`, a transaction rejection) is indeterminate and cannot complete. | Lifted | No placement transition. A `Reserved` identity stays `Reserved`; never released, reallocated or committed. A certified create `409` at our reserved ID also raises the operator/alert path. |
| `Dispatched` | `Unknown` | `RecordUnknown` | Any unit or recovery | Strictly after the sealed `sendDeadline` plus skew. No fence and no holder proof. | Active | All retained. No release, resend or replacement permit. |
| `Unknown` | `Resolved` | `Resolve` | A fenced resolver | A freshly locked read of the `Unknown` row, and a `DispatchFenceProof` for the exact scope reverified through `IDispatchFence.VerifyAsync` in the same unit, plus attributable **Applied** or certified whole-dispatch **DefinitelyNotApplied** outcome for that scope. The fence is irreversible for the whole operation, so the proof may predate this read. | Lifted | Applied: certified create or delete proof gives `Committed` or `Retired` in the same unit. Otherwise unchanged; a `Reserved` identity stays `Reserved`. |
| `Unknown` | `Resolved` | `ResolveLateApplied` | The original live holder only | `LateAppliedProof`: the consumed nonce matches the sealed `permitCommitment` on this exact locked read, a `Finished` record and a certified **Applied** outcome for the exact scope | Lifted | As Applied above. |
| `Completed` | — | — | — | Terminal | Lifted | Unchanged. |
| `Resolved` | — | — | — | Terminal | Lifted | Unchanged. |

An indeterminate result, including an uncertified rejection, is not a transition: the operation stays `Dispatched` until `RecordUnknown` is due. The barrier is active exactly in `Dispatched` and `Unknown`.

Explicitly illegal; each throws and changes nothing:

- `Claimed → Completed`, `Unknown` or `Resolved`. No permit was sealed, so nothing can have been sent.
- `Dispatched → Resolved`. Only `Unknown` resolves; the live holder completes instead.
- `Dispatched → Claimed`. A dispatched permit is never reclaimed.
- `Unknown → Completed`. The holder's only path from `Unknown` is late Applied.
- `Unknown → Dispatched`. No replacement permit or resend.
- Any transition out of `Completed` or `Resolved`.
- Reissuing or taking over a permit. `Authorize` succeeds only from `Claimed`, and only one conditional `Claimed → Dispatched` commits.
- Any transition whose claim authorization or holder proof (`ClaimAuthorization`, `CompletionProof`, `LateAppliedProof`) was built on another locked read, and any transition whose proof names another scope or another permit issuance. A fence proof is the exception to the read binding: fencing is irreversible for the whole operation, so a `DispatchFenceProof` can outlive a reread, but `Resolve` still needs a freshly locked `Unknown` row and the proof reverified through `IDispatchFence.VerifyAsync` in the same unit.

After a restart a provider rebuilds the state with `DispatchState.Restore` from the authenticated, sealed ledger record it has verified. `Restore` checks only consistency: `Claimed` carries no scope, deadline or commitment; every later state carries all three, with a scope for the binding's own admission, a UTC deadline and a well-formed commitment. It returns state only and never a capability, nonce or proof. Authorizing a restored `Claimed` still needs a unit-issued `ClaimAuthorization`, and the holder paths still need the live holder's nonce to match the restored commitment. A restored `Dispatched` or `Unknown` keeps the barrier active.

### Permit commitment

At issuance the original live holder generates a fresh 32-byte nonce with a cryptographically secure random generator. Keep it only in that execution's memory. Never persist, log, transmit or include it in evidence, ledger records or diagnostics. On irreversible consumption transfer it once to `ConsumedCapability`; the consumption record's content hash is a separate reference, not the secret.

The unit derives `permitCommitment` on the sealed `Dispatched` record as the 64 lowercase hex characters of SHA-256 over six concatenated fields. Prefix **each** field with its byte count as a big-endian `uint32`. In order:

1. The exact UTF-8 bytes of `Ignixa.Federation/permitCommitment/v1` (no BOM or terminator).
2. Original activation GUID, admission GUID, permit GUID and dispatch GUID, each a separate 16-byte field in network order (`Guid.ToByteArray(bigEndian: true)`), not text.
3. The 32 raw nonce bytes.

Preserve the commitment unchanged through `Unknown` and recovery. Before late Applied, under F+K, the unit recomputes it from the original scope and the consumed capability's nonce and compares the digest bytes in fixed time with the authenticated sealed value on the locked read. Missing or mismatched inputs refuse resolution. Losing the live holder permanently loses this path: recovery has only the commitment, not the nonce, and in this contract version must obtain a fence verified via `IDispatchFence`. Recording `Unknown` requires neither.

### Dispatch fence and drain

In this contract version, resolving `Unknown` requires a fence verified via `IDispatchFence`. A later contract version may add other certified resolution proofs. `IDispatchFence.FenceAndDrainAsync` must prove both local egress drain and backend drain before declaring holder loss or resolving through the fence. `FenceActivationAsync` must meet the same guarantees across the entire old activation for restore, in addition to fencing SQL and evidence writers. Otherwise stay blocked (`409`/`503`), possibly indefinitely.

Every proof and evidence constructor (fence proofs, `CompletionProof`, `LateAppliedProof`, `ClaimAuthorization`, `WholeDispatchCertification` and `DispatchEvidence`) stays internal to Core, so nothing outside it can fabricate one. When the provider assemblies are created, Core grants `InternalsVisibleTo` only to those named assemblies; there are no public factories. Recovery, `Unknown` resolution and late Applied stay disabled until the follow-ups in https://github.com/brendankowitz/fhir-federation-service/issues/88 land (M3 fence-proof verification, M5 nonce zeroing, provider friend-assembly grants).

- Only egress holds the write credential and mutation client. Register `inflight[key, permit]` **before** checking the installed revocation set, then write. Deregister only after full write and response or connection teardown. Mid-write teardown is possibly sent; record Unknown when due. Installation prevents new sends, not execution of accepted work.
- Install revocation in every live instance, then wait for activation-qualified acknowledgements of installation **and** zero in-flight for the key. Unreachable, paused or partitioned instances are not drained without acknowledgement or platform-confirmed termination. Fence suspended instances and new joiners with activation-bound admission preventing stale re-entry. A lease timeout or last-moment check cannot close the pause-before-send race.
- Local zero after teardown or process termination proves nothing about backend drain. Require authoritative backend quiescence or equivalent proof. Identity rotation plus elapsed time suffices only with certified, enforceable upper bounds on credential acceptance and **all** accepted execution, including queued work: old credentials cannot renew or be accepted and prior mutations cannot commit later. Without proof stay closed.

## HTTP contract

`[base]` is the federation base. The first implementation exposes qualified writes only. A later capability may expose routed create at `POST [base]/[type]` for a type with a configured, unambiguous placement rule. It still does not expose unqualified instance writes or reads.

| Proposed request | Behavior after enablement |
|---|---|
| `POST [base]/shards/{alias}/[type]` | Ignore the client resource ID. The gateway assigns a valid opaque ID before placement. Only certified create-if-absent at that exact ID with attributable proof preserves public POST semantics. Qualified ID-hash POST is disabled; never sample IDs to hit the requested shard. |
| `PUT [base]/shards/{alias}/[type]/[id]` | Require a valid client-assigned ID and exact agreement with the body ID. Require `If-Match` on managed updates. Create at an unused ID only when the profile certifies atomic create-if-absent, the ID is not retired, and admission establishes the placement. |
| `DELETE [base]/shards/{alias}/[type]/[id]` | Delete the current resource on that shard. For a managed record, require `If-Match` with the current version. Leave managed DELETE disabled unless the profile certifies atomic enforcement of that header on DELETE. |
| Qualified type-level conditional interactions | `If-None-Exist` for POST, search-based PUT and DELETE. Defer until a profile proves strict predicates, one authorized placement, and atomic match plus action under concurrent mutations. |
| `POST [base]/shards/{alias}` | Single-shard `batch` or `transaction` where certified. A later opt-in `POST [base]` may accept routed cross-shard batches. Reject cross-shard transactions before any admission mutation. |
| PATCH | Not advertised in the first release. |

[FHIR R4 DELETE](https://hl7.org/fhir/R4/http.html#delete) does not define a version-aware DELETE equivalent to [R4 version-aware update](https://hl7.org/fhir/R4/http.html#concurrency). Requiring `If-Match` on managed DELETE is a federation contract, not a feature implied by R4 DELETE support. Search-based conditional delete is a separate interaction.

For conditional create, zero matches create, one returns the existing result without modifying it, and multiple return `412`. Conditional update can create on zero matches only with a certified safe ID rule. On one match, update only if the submitted ID is absent or matches the resource. Reject an ID mismatch with `400`. Multiple matches return `412`. For conditional delete, zero matches leave data unchanged, one match deletes, and multiple matches return `412`. The federation does not support deleting multiple matches. A predicate must prove exact placement and authorization before the backend evaluates it. Never use fan-out search followed by mutation or let `Prefer: handling=lenient` loosen admission. Return `400` for unsupported predicates in line with D7. See [V3](decisions.md#v3).

Conditional create can return the existing resource only if the caller also has the read grant. The initial mutation API returns minimal receipts. Representation and bundle read entries, if added later, require the same read authorization as v1. A conditional mutation also requires read authorization for every type used in its predicate.

Return `201` on create, `200` on replace, and `204` on delete. Normalize `Location` and bundle `entry.response.location` against the certified shard origin to `{shardBaseUrl}/{type}/{id}` with `/_history/{version}` when supplied. A bundle `entry.fullUrl`, when present for a returned resource, is the versionless shard URL. Preserve response bodies and valid backend ETags. Federation-generated operation URLs point to the federation. Reject a malformed or foreign backend location. If the request may have committed, report uncertainty and follow the [deadline and recovery rules](#dispatch) rather than imply failure before dispatch.

## Batch and transaction

Preflight the whole bundle before any dispatch. Validate entry methods, URLs, roles, references, profiles, and limits. Resolve transaction-local `urn:uuid` references inside the same shard transaction. Reject foreign origins and dependencies across independent batch entries. Group independent batch entries by shard, execute with bounded concurrency, and restore the original entry order in the `batch-response` Bundle. A batch has no atomicity, even when it targets one shard. A failed group cannot undo another group. Report uncertainty per affected entry, not overall success. Return a `transaction-response` Bundle only on a certified single-shard transaction success.

Preallocate every transaction POST ID, freeze the `urn:uuid` map and resolve references in preflight. Reject cross-shard plans with `422` and `OperationOutcome` `not-supported` before **any admission mutation**. Persist the map with admission. Certify the frozen single-shard transaction as a whole: one atomic operation, exact conditional semantics for every mutation, immutable identity and reference mappings, and attributable proof of the whole outcome. Block its entire identity set together. Keep unsupported profiles disabled. Compensation is not rollback. See [V3](decisions.md#v3).

V6 retains explicit import IDs and a sealed plan. Each chunk derives its idempotency token from its deterministic chunk ID with `ProtectIdempotencyKey`, frames it like any write's token, and finds its ledger row by `L = ProtectLedgerLookup(ledger frame)`; L, not the chunk ID, is the ledger key. The raw chunk ID is retained only when it is known to contain no PHI; otherwise only its token is. Require the same reservations, exact create-only guarantees and attributable proof. Explicit import IDs may already exist on the shard, so an identical existing resource never proves this import created it; the import needs an unused-ID baseline or a creation marker, which is an open design item. Seal each entry's definite outcome before advancing the checkpoint. An unresolved entry (`Dispatched` or `Unknown`) holds the checkpoint.

## Retries and consistency

Require `Idempotency-Key` for every submitted write or bundle. Scope the durable record to federation, stable caller identity, interaction kind, and key, looked up by the keyed ledger lookup L. Store the keyed `grant` digest (with the effective grant only encrypted, if it must be read back), a keyed fingerprint of the canonical request, target, epoch, state, and sanitized receipt. Do not store resource bodies in the ledger. A change of grant, placement epoch, or requested shard does not make the key new. Claim the key before dispatch and journal intent before network I/O. Distributed cache entries and expiring worker leases are not commit evidence.

Recheck authorization before returning a stored receipt. Reuse of a key with a different request fingerprint returns `422`. A concurrent retry of the same request returns `409`. These status choices follow [section 2.7 of the IETF Idempotency-Key Internet-Draft, revision 07](https://datatracker.ietf.org/doc/html/draft-ietf-httpapi-idempotency-key-header-07#section-2.7). The federation requires the header and uses `OperationOutcome` for errors. A completed duplicate returns the original status and a minimal receipt with the stable outcome and any locations. It does not invoke the backend. Record individual child receipts for a batch. Use separate mutation clients with automatic retries, hedging, and redirect following disabled.

Register each dispatch under the current placement epoch before sending to the backend. The move coordinator closes admission for the epoch before it counts pending dispatches. Dispatch, reconciliation, and cutover follow the same contract for individual writes, bundle entries, and import chunks. A bookkeeping lease never replaces the [backend fence](shard-rebalancing.md#move-state-machine).

On a timeout or crash after possible dispatch, preserve the original target and follow [Dispatch](#dispatch), including the deadline and skew rule. Accept only attributable whole-transaction receipts for transactions. Payload equality, resource absence and lease expiry prove neither attribution nor drain. Never retry with a new key to evade uncertainty, replay to another shard, or let a mover discard outstanding unknowns. Keep unresolved keys blocked and retain terminal deduplication records for at least the advertised retry window.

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
| Backend version precondition or conditional cardinality fails | `412`, `conflict` or `multiple-matches`, only for a certified whole-dispatch DefinitelyNotApplied. Without that certification a post-dispatch `412` is indeterminate and handled as uncertain below. |
| Ownership fenced, dependency unavailable, or ledger unavailable before dispatch | `503`, `transient`. Return `Retry-After` when known. |
| Post-dispatch deadline or uncertain transport | First response `504` or `502`, with a sanitized unknown-outcome diagnostic. The federation returns `409` for same-request, same-key attempts until it reconciles the result. |
| Backend authentication or profile drift | `502`, `exception`. Alert for the shard. Do not return caller `401` or `403`. |
| Retired qualified identity | Authorized federation callers receive `410`, never a redirect. |

## Provider obligations not yet demonstrated

Nothing in #76 demonstrates any of the following. Each is evidence required before writes are enabled, tracked by [#88](https://github.com/brendankowitz/fhir-federation-service/issues/88):

- **Key custody.** `IPlacementKeyProtector` keys held, versioned and rotated by a custodian outside the store.
- **Encrypted replay, and rebuild from zero SQL.** The encrypted replay envelope, and rebuilding the catalog and ledger from sealed evidence with no surviving SQL.
- **Physical locking.** F, K and C taken by a real provider with the ordering, coverage and restart behaviour specified in [Commit](#commit).
- **Certified drain.** An `IDispatchFence` implementation whose revocation and local and backend drain are certified (see [Dispatch fence and drain](#dispatch-fence-and-drain)).
- **Seal-before-send.** No dispatch, publication or acknowledgement before confirmed COMMIT and a verified seal.
