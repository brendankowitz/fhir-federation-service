# vNext decisions

**Status:** Accepted (accepted by Astra as owner proxy, 2026-12-17). V1 is implemented with dispatch disabled (A1); V2 to V10 are accepted and not implemented.

## Purpose and scope

Record the accepted defaults and where each is implemented. PR names describe slices, not existing pull requests. Nothing here changes the [v1 owner decisions](../superpowers/specs/2026-11-19-fhir-federation-service-design.md#18-owner-decisions-resolved-2026-11-19) or enables a feature in a v1 deployment. Review disagreements and failed backend certification should lead to an updated proposal or a disabled operation, not a silent fallback.

## V1

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). **Implemented (A1), dispatch disabled.** How do writes enter the federation?

- **Default:** Keep writes off unless explicitly enabled. Expose qualified operations with independent write roles and credentials.
- **Rationale:** Qualified routes let the federation validate an exact shard without changing v1 reads.
- **Alternatives rejected:** Default-on writes, caller-token forwarding, and unqualified instance writes.
- **Consequences:** Operators provision and rotate separate credentials. Clients must know the shard alias.
- **v1 impact:** None. D1, D2, and D4 hold.
- **Implementing PR:** **Write API and credentials**. See [HTTP contract](write-placement.md#http-contract) and [A1 implementation](write-placement.md#a1-implementation).
- **Evidence (A1):** writes off unless `Federation:Writes:Enabled` is exactly `true` (`QualifiedWriteTests`); only the owner-qualified create, update and delete routes exist, unqualified writes stay `405`; `Federation:Host:WriteRoles` grants are independent of `Roles`, a role in both fails startup, a read grant never writes and a write grant never reads (`CallerAccessTests`, `QualifiedWriteTests`); each shard's `WriteAuth` must name a different principal from `Auth` (not merely another audience or secret reference; checked at startup when writes are enabled, even on a cold host), is excluded from the registry version and never reaches the read transport (`ShardRegistryTests`, `WritesDisabledReleaseCheckTests`); with writes disabled, stale or invalid `WriteRoles` and `WriteAuth` are not read, so startup, the read view and the registry version are unchanged (`QualifiedWriteTests`, `WritesDisabledReleaseCheckTests`); every precondition header is refused at admission; `Idempotency-Key` is required at admission; backend `Location` normalization is unit-tested (`ShardWriteLocationTests`); with a write identity configured on every owner, the v1 search, authorization, paging and proxied-read corpus acquires no write identity and owners only see the federation's own token (`WritesDisabledReleaseCheckTests` and every `CatalogBackendRig` test).
- **Missing proof (recorded):** no write is dispatched. Every admitted write returns `503` `transient` "mutation ledger is not configured" until the V4 ledger (A3) can claim the key and journal intent, so no write credential is ever acquired and `Location` normalization is not yet applied to a live response. Before dispatch: certify create, update and delete and their preconditions (`If-Match`) per backend profile, implement write-credential acquisition and the protected write audit sink, and lift the `400` `not-supported` refusal of conditional parameters only where certified.

## V2

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What decides ownership?

- **Default:** Use a sticky, versioned directory keyed by a validated placement key. Use certified patient co-location or hashing to choose new assignments, not to move existing ones.
- **Rationale:** An assignment persists across topology changes.
- **Alternatives rejected:** `hash % shardCount`, caller-asserted tenant identity, and fan-out guessing for existing IDs.
- **Consequences:** The directory is a stateful readiness dependency for routed writes. Operators must census existing data before enabling those writes.
- **v1 impact:** No query pruning or identity change.
- **Implementing PR:** **Placement directory and router**. See [placement and routing](write-placement.md#placement-and-routing).

## V3

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). How much atomicity is supported?

- **Default:** Allow certified single-shard transactions. Batch entries are independent. Conditional interactions require proof of strict predicates and an atomic action within one placement.
- **Rationale:** A successful FHIR transaction promises atomicity, including under retries and races.
- **Alternatives rejected:** Saga compensation as transaction semantics, two-phase commit on generic REST, and federation-side search-then-mutate.
- **Consequences:** Clients must keep atomic work on one shard and handle partial batch results. Backends without certified conditional semantics cannot expose those operations.
- **v1 impact:** None. D7 and v1 section 13 still apply.
- **Implementing PR:** **Single-shard interactions and routed batches**. See [batch and transaction](write-placement.md#batch-and-transaction).

## V4

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What may retry a mutation?

- **Default:** Key durable intents and receipts by federation, stable caller identity, interaction kind, and idempotency key. Store the request fingerprint and original placement epoch as record fields. A new epoch never makes the same key new. Keep unknown outcomes unresolved until certified evidence settles them.
- **Rationale:** Retries must not create data twice or dispatch to a new owner after a move.
- **Alternatives rejected:** Blind retry, a stream cache as a write ledger, and lease expiry as proof that a write did not commit.
- **Consequences:** Clients must supply `Idempotency-Key` and keep it across retries. Clients without that support cannot write. Operators must keep the durable ledger available and reconcile unknown writes before moving affected data.
- **v1 impact:** D5 still applies to reads. Write retries do not use the v1 search snapshot store.
- **Implementing PR:** **Mutation ledger and reconciliation**. See [retries and consistency](write-placement.md#retries-and-consistency).
- **Progress:**
  - A3.1 (merged, #107) adds the ledger contract, the sealed replay facts seam and the `unit` and `ledger` schemas with a claim-and-read SQL store. Production replay key custody awaits a ruling; until then no ledger store starts.
  - A3.2 (merged, #114) adds the shared SQL unit of work: F on the activation row, K application locks in canonical order, and deadlock, widening and settlement restarts within one budget. It commits only units with no effective change.
  - A3.3a (in review) commits and seals ledger-only units: evidence and manifest through `IEvidenceWriter` before COMMIT, attempt bookkeeping in the same transaction, then single-attempt settlement; units settle a key's unsettled attempt before any write. The standalone claim is retired. The `Claimed` evidence is not complete (#118), no create, or interaction that may create, can be claimed until the catalog slice, and the store refuses to start without a real evidence writer.
    - #164 (PR1, in progress) admits a single standalone create to the ledger. `ClaimFacts` carries the create's one `CreatePair`, so the create can be claimed. Its unit must reserve exactly that pair; the match is checked at freeze, and R2 then refuses the catalog change. Creates inside a bundle or transaction wait for #170.
  - A3.3b (in progress) counts every replay-fact encryption before it happens: blocks reserved from `[ledger].[EncryptionCounter]` (2^28 hard limit, rotation alert at 2^27), per-request allotments taken before the unit runs, and no uncounted sealing path.
  - Catalog changes, the counter C and complete `Claimed` evidence (#118) follow, then recovery and dispatch in A3.4 to A3.7.

### V4 ruling: control evidence and the final v1 freeze (Addendum 14, [#180](https://github.com/brendankowitz/fhir-federation-service/issues/180))

**Accepted** (Astra, delegate ruling, 2026-12-29). Control-bearing units are excluded from the Part 1 candidate, not "from v1". Control evidence is mandatory for the final v1 freeze, and is designed with the A3.5 and A3.6 slices. The earlier option to defer control-bearing manifests to a later format is withdrawn. The follow-up is [#187](https://github.com/brendankowitz/fhir-federation-service/issues/187).

- **Default:** Part 1 refuses control evidence. The final v1 freeze needs three completion areas: census registration and administrative completion; explicit import reservation and reconstruction; and membership and dispatch-fence control evidence (stream, chain identity, transitions, manifest representation, pending-seal membership, settlement and evidence-only reconstruction).
- **Rationale:** A `controlKeys` member alone cannot represent a control unit: v1 has no stream, chain kind or transition for a join, a removal, a fence initiation or a reopen. Freezing half a representation before its producers exist would freeze a shape no code has exercised. Joined membership is essential even with one replica. Replica A is authorized and pauses; the platform replaces it with B under the same activation; B fences and believes it covers every sender; A resumes and sends. An activation-scoped issuer cannot tell A and B apart.
- **Alternatives rejected:** Adding `controlKeys` to the candidate with an unfinished entry grammar; deriving control keys from member records, which makes settlement open protected records; deferring control-bearing manifests to v2.
- **Consequences:** No production backend dispatch before #187. A synthetic sender or a non-dispatching harness may proceed without Joined membership.
- **Part 1 exclusion:**

  > The Part 1 outer-format candidate excludes control-bearing units. Its manifest encoder emits no `controlKeys` member, and its decoder refuses that member wherever it occurs, including an empty array. Membership and dispatch-epoch control keys are not placement lock keys and never appear in `affectedKeys`. Until control evidence is implemented, the SQL pending-membership constraint accepts classes 1–4 only, control-stage operations remain unavailable, and settlement and recovery fail closed on unsupported control evidence or unexplained membership.

- **Reserved extension:**

  > The v1 candidate reserves the optional manifest member `controlKeys`, immediately after `affectedKeys` and before `dependencies`. It is omitted when empty. Its future entries use class 5 for membership control and class 6 for dispatch-epoch control, in ascending class order and then ordinal keyed-identifier order, without duplicates and within one identity-key lineage. An existing manifest without that member denotes no control changes. Introducing the member shall not change the canonical bytes, hashes or interpretation of existing non-control documents. The entry grammar and numeric bound are completed with the control producers.

- **Final v1 freeze obligation:**

  > Control evidence is a mandatory v1 producer and must be implemented before the final compatibility freeze. Membership join, membership removal, dispatch-fence initiation and dispatch-fence reopen require defined evidence streams, chain identities, transitions, replay facts and manifest control keys. Their SQL changes and pending membership commit atomically. Settlement verifies that the recorded control keys correspond exactly to the control changes and that pending membership is exactly the union of the manifest's affected keys and control keys. Control-only units consume no catalog versions and require a verified seal.
  >
  > Recovery from zero surviving SQL must reconstruct membership history, removals, dispatch epochs, fence procedures and their open or closed state from verified evidence. Reconstructing historical membership never grants a process fresh execution authority. The supported bounds must accommodate the largest declared atomic control operation without splitting its safety boundary.

- **Dispatch prerequisite:**

  > Every backend write dispatch, including a single-replica preview, requires a sealed Joined membership for the issuing process incarnation and the authenticated current dispatch epoch of the target shard. An activation identifier, configured replica count, lease or heartbeat is not a substitute for membership or verified exclusion. No production backend dispatch is enabled before the control evidence and fencing obligations are demonstrated.

- **Scope clarification:**

  > Activation, activation-gate transitions, incarnation-wide recovery and restoration of the catalog counter do not acquire manifest control keys merely because they exercise administrative authority. Their existing fencing and evidence obligations remain unchanged.

- **Impact:**
  - No golden vector changes: the manifest and seal known-answer bytes and hashes are as before. A manifest without `controlKeys` never explains a control change, and one may not invent control keys unrelated to its members.
  - The `[unit].[PendingMembership]` CHECK stays at classes 1–4 until #187. A later migration widens it, now before the final freeze.
  - Production dispatch waits for #187. The numeric bound for `controlKeys` stays open.
  - Rowan's A3.4 is unchanged. A3.4c treats a class 5 or 6 row, or a manifest it cannot decode, as unproved and keeps the gate closed.
  - Control-only units consume no catalog versions but still need a manifest, pending membership and a verified seal.
- **Implementing PRs:** [#180](https://github.com/brendankowitz/fhir-federation-service/issues/180) records the exclusion and pins it with refusal tests; [#187](https://github.com/brendankowitz/fhir-federation-service/issues/187) implements control evidence. See [Control pending-seal keys](write-placement.md#commit).

## V5

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What constitutes a successful export?

- **Default:** Publish a complete shard-tagged manifest from pinned public membership. Use direct grants for file downloads.
- **Rationale:** Relative references require provenance. Clients can download large files without sending the bytes through the federation API.
- **Alternatives rejected:** Best-effort partial success, API byte proxy, and signed bearer URLs.
- **Consequences:** A failed shard can fail the job. Operators administer storage grants and expiry. Clients must request a token for the storage audience, which stock Bulk Data clients may not support.
- **v1 impact:** No partial search or response-shape changes. D2 and D4 still apply.
- **Implementing PR:** **Federated export coordinator**. See [federated export](import-export.md#federated-export).

## V6

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). How does import avoid overwrites and replay?

- **Default:** Use immutable, bounded create-only chunks with exact placement, create proof, and durable receipts. Start with fresh or exclusively fenced targets.
- **Rationale:** Native upserts and unknown submissions make retries unsafe.
- **Alternatives rejected:** Cross-shard atomicity, implicit ID reassignment, and fallback to upsert.
- **Consequences:** Operators provision staging storage and reserve a write window when a target needs a fence. Clients supply explicit, non-colliding IDs and handle committed partial progress.
- **v1 impact:** None. D1 identity and relative-reference rules still apply.
- **Implementing PR:** **Federated import planner and worker**. See [federated import](import-export.md#federated-import).

## V7

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). How are new and copied shards made visible?

- **Default:** Append empty shards. Stage copies outside public membership and certify same-URL replacement first.
- **Rationale:** Membership excludes copies before joins, counts, and reads.
- **Alternatives rejected:** Resource tags, post-merge filtering, and uncertified live-target migration.
- **Consequences:** Replacements need extra capacity and controlled ingress. Clients can see a pause at cutover even when the real shard URL stays the same.
- **v1 impact:** No automated migration. D3, D4, and D6 still apply.
- **Implementing PRs:** **Versioned topology control**, then **Offline-backed shard replacement**. See [operations and admission](shard-rebalancing.md#operations-and-admission).

## V8

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What expires cursors after topology changes?

- **Default:** Keep v1's content hash inputs and add a monotonic generation, backing epochs, and stable ordinals. Return `410` for valid vNext continuations from a different generation.
- **Rationale:** The same `BaseUrl` does not prove that the backend can redeem a previous cursor.
- **Alternatives rejected:** Moving ordinal positions, stream-only invalidation in topology-control mode, and unbounded leases.
- **Consequences:** Operators must maintain the generation and lease store. Each topology change makes clients restart every open search, including those unaffected by the changed shard.
- **v1 impact:** Sections 4.2 and 7.4 remain unchanged when topology control is off. Explicit ordinals and whole-generation invalidation apply only when enabled. D5 still applies.
- **Implementing PR:** **Versioned topology control**. See [registry and token contract](shard-rebalancing.md#registry-and-token-contract).

## V9

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What makes cutover reversible?

- **Default:** Fence backend writes. Drain affected jobs and readers, publish ownership once, verify read-only, and then open writes.
- **Rationale:** A job lease does not fence an accepted backend request.
- **Alternatives rejected:** App-only fencing, dual writes, and rollback to a stale source after destination writes.
- **Consequences:** Operators need a maintenance window and proof that pending writes stopped. Clients must wait for writes to reopen. Unresolved receipts can delay cutover indefinitely.
- **v1 impact:** No change. Moves are off by default.
- **Implementing PR:** **Move orchestration and fencing**. See [move state machine](shard-rebalancing.md#move-state-machine).

## V10

**Accepted** (accepted by Astra as owner proxy, 2026-12-17). What happens when a real URL changes?

- **Default:** Block moves that cannot prove reference closure. Suppress only proven private replicas. Retain tombstones that return `410` to authorized callers without a redirect.
- **Rationale:** D1 distinguishes resources on different shards. D4 rules out rewriting response content.
- **Alternatives rejected:** Serving a destination body under the old `fullUrl`, HTTP forwarding, and deduplication by `type/id` or timestamp.
- **Consequences:** Operators must check references and retain tombstones. Clients with old URLs must find the resource again where their authorization permits.
- **v1 impact:** None when moves are disabled. Enabled moves preserve v1 merge keys.
- **Implementing PR:** **Identity-changing split, merge, move, and drain**. See [identity, duplicates, and references](shard-rebalancing.md#identity-duplicates-and-references).

## Design principles applied

| Principle | Proposal that applies it |
|---|---|
| Foundational thinking | [V2](#v2) and [V8](#v8) define identity, placement, and immutable snapshots before routing. |
| Make operations idempotent | [V4](#v4), [V6](#v6), and [V9](#v9) reconcile mutations from persisted evidence before retry. |
| Separate before serializing shared state | [V5](#v5) and [V9](#v9) separate job checkpoints and serialize only ownership publication. |
| Model the domain | [V9](#v9) uses explicit transitions and ownership states instead of independent flags. |
| Boundary discipline | [V1](#v1), [V3](#v3), and [V5](#v5) validate grants, request shape, and origins before dispatch. |
| Minimize reader load | [V7](#v7) and [V10](#v10) give public reads one authoritative copy and one identity rule. |

## Release checks

| Case | Required evidence |
|---|---|
| Features disabled | Replay the v1 search, authorization, paging, and proxy-read corpus without acquiring write credentials. |
| Mutation times out after dispatch | Retry the same key on two instances, once after a grant change. No second request reaches a backend without certified proof. |
| Export fails or authorization changes | One failed child cannot publish any download grant. Revoking the grant for a completed job stops future downloads within the documented delay. |
| Import worker loses its receipt | A replacement worker reconciles the original shard job and does not resubmit unknown chunks. |
| Two moves overlap | Exactly one owns the reservation. After cutover, a stale token fails with `410` before any backend call. |
| The source and destination both hold a replica | Search, counts, includes, chains, and export each see only one authoritative copy. Two unrelated same-ID resources remain distinct. |

If certification leaves a case unproven, keep the affected capability disabled and record the missing proof in the implementing PR.
