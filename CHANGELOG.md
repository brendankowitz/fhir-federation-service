# Changelog

All notable changes to Ignixa Federation are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The version is set once, in
[`Directory.Build.props`](Directory.Build.props); every assembly and the release image report it.

## [Unreleased]

### Added

- **Placement.Sql: the activation gate's schema, closed on upgrade (vNext A3.4a-1).** `unit/0004_activation_gate` adds
  the gate version, the global pins, the seal key floor, the active recovery and phase, the approval and the incarnation
  to `[unit].[Activation]`, and creates the insert-only `[unit].[GateTransition]` history and an empty
  `[unit].[Publication]`. It closes an `Open` activation (`GateVersion` + 1, one `MigrationClose` transition), leaves a
  `Closed` one and an empty table unchanged, and adds `CK_Activation_Open`, which refuses `Open` without every pin, the
  floor, the incarnation and a live approval, or with a recovery active; three more CHECKs keep the recovery and its
  phase, the approval's id and digest, and the incarnation's two columns present or absent together. **A migrated database stays `Closed` until
  A3.4c**; upgrade offline, with writers drained (see placement-sql.md, "Upgrading to the activation gate"). No runtime
  grant changes. A new build gate refuses any migration script, procedure bodies included, that writes `GateState`
  anything but the literal `'Closed'`.

- **Reusable evidence-writer contract suite (vNext D1).** `EvidenceWriterContract` holds the behaviour every
  `IEvidenceWriter` must show, written against the interface alone so another implementation can link it and run the
  same tests; the in-memory fake runs it in CI. `IEvidenceWriter.AppendSealAsync` now documents its precondition (the
  caller has already read the manifest back) and `EvidenceFormat` no longer lists deleting an evidence blob as an
  erasure mechanism: evidence is WORM, so only crypto-shredding of key segments erases.
- **Caller signing-key refresh metrics and alerts (#133).** Each replica exports
  `federation.caller_signing.refresh_failures`, one per failed fetch of the authority's discovery document or JWKS, from
  zero, and `federation.caller_signing.last_success`, the time of its last successful fetch. `FederationCallerSigningRefreshFailing`
  tickets when that is over 15 minutes old (firing at about 17), and `FederationCallerSigningKeysExpiring` pages when it
  is over 40 (at about 42), about 18 minutes before the replica's keys reach their 1-hour maximum age and it refuses every
  caller. The alerts compare the replica's wall clock with Prometheus's, so the lead time holds only while they agree. The A3a drill bounds the
  retired-key window at 5 minutes while fetches succeed and the maximum key age at 1 hour while they fail. The 5-minute
  interval is unchanged.
- **High-availability drills A2, A3 and A4, and the recovery runbook.** `test/Ignixa.Federation.Tests.Integration/Drills`
  runs, in the normal suite, a lost and restored continuation store, a caller signing-key rotation and discovery
  outage, a continuation key-ring rotation, revocation, backup and restore, and a slow, flaky, down or unauthorised
  shard, each against in-process replicas, asserting what callers see and the series the alerts read, with a timed log.
  [Recover from an outage](docs/site/recovery.md) is the operator's runbook built from them, with the measured times
  and what to back up.
- **Alerts per deployment, and first bursts in the ratio alerts (#98).** `OTEL_RESOURCE_ATTRIBUTES` may set a validated
  `service.namespace`, which Prometheus's OTLP receiver puts in `job`, and every shipped alert rule is evaluated per
  `job`: deployments sharing one Prometheus no longer hide or dilute each other. A new bounded counter,
  `federation.requests.results` {`route`, `result`: `ok`, `server_error`, `client_caused`}, drives `FederationErrorRatio`.
  It starts at zero, as do every shard call outcome and continuation outcome the ratio alerts count, so a first burst
  after startup is counted.
- **Shared continuation key ring (#96).** `Federation:KeyRing:Path` puts the Data Protection keys in a directory every
  replica mounts, encrypted with `Certificate` (or, explicitly, `AllowUnencryptedKeys`). Every key is created under an
  OS lock in that directory, so replicas starting together, or after restoring a ring with no usable key, share one key
  instead of refusing each other's links for up to a day. The directory must carry an operator-created
  `ignixa-keyring.id` marker, so an unmounted share never becomes a private ring; keys are written owner-only;
  readiness follows the loaded key's validity without touching the share. `Mode` = `Ephemeral` acknowledges a single in-memory ring.
  A new `continuation-keys` readiness check is Degraded, with a startup warning, when no ring is configured, and
  Unhealthy while a shared ring has no usable key. A link under a key revoked on the share is refused within one check
  on every replica, from the key id in the link, whatever ring Data Protection still has cached.
- **Continuation key ring revocation record (#134).** `Federation:KeyRing:RevocationsPath` names a provisioned directory
  (marker `ignixa-revocations.id`) outside the ring and its backups. Each ring check reads it first, refuses every key the
  ring or the record revokes, records the ring's new revocations (one owner-only file per key, or per revoke-all), writes
  back an entry that disappears, and revokes a recorded key on the share again, so restoring the ring from a backup taken
  before a revocation no longer brings the key back. A replica is not ready until it has read the record since start;
  later, an unreadable or hung record is Degraded (every record call is bounded) and a corrupt, misnamed or future-dated
  entry is Unhealthy. The record's marker holds a random id: startup refuses a record whose marker is found in the ring,
  and warns when it shares the ring's storage; a shared ring without one is Degraded with a startup warning. Recording
  needs no ring lock; only re-revoking on the share does. While the ring has no usable key, searches and `next` GETs
  answer 503 `transient` instead of 500 or 400, except a link under a revoked key (400). An entry is known by its name:
  damaged content is honoured from the name (Degraded, naming the file, never repaired); only a `revoked-*` file whose
  name can't be read closes the gate, until a clean read. Once a replica has seen a revocation, in the ring (including a
  key revoked while its key file is absent, and a revoke-all covering no current key) or the record, no later read,
  outage or restore makes the key acceptable there, and it is recorded for restarts. Record writes come after the ring's
  own work under one per-check budget, entries are flushed to disk before their rename, and at most two record calls are
  ever outstanding. One bad file never makes a replica forget a revocation: every record file is read, a name is judged
  before its file is touched (a file that can't be inspected is honoured from its name), and a ring read that fails
  still refuses and records every revocation it found. A directory, or a link of any kind, with an entry's name is
  honoured from its name and never followed (the record is unavailable, naming it).
- **vNext write admission ([V1](docs/vnext/decisions.md#v1), A1), off by default.** `Federation:Writes:Enabled`,
  independent `Federation:Host:WriteRoles` grants and a per-shard `WriteAuth` that must name a different principal from
  `Auth`; while writes are disabled both are ignored, so stale write settings cannot affect a read-only host. Enabled,
  `POST /shards/{alias}/[type]` and `PUT`/`DELETE /shards/{alias}/[type]/[id]` are authenticated, authorized and
  validated (including a required `Idempotency-Key`), then refused with 503 `transient`: no write is dispatched and no
  write credential is acquired until the mutation ledger exists. Disabled, every write keeps the v1 405.
- **`Ignixa.Federation.Placement.Sql` (vNext; not wired into the host).** Forward-only migration and verify runner for
  the placement store: embedded per-set scripts, a `MigrateAsync` serialized by an applock, and a read-only
  `VerifyAsync`. Both refuse drift, an ahead or broken history, READ_COMMITTED_SNAPSHOT off and character columns that do
  not compare exactly. See [placement-sql](docs/vnext/placement-sql.md).
- **Placement.Sql: `VerifyAsync` compares the schema shape with a clean-install manifest (#97).** The binary embeds
  `schema-manifest.json`, generated from a clean install: every object in each registered schema with its columns,
  keys, indexes and their behavioural options, constraints, module text and types. Verification refuses any difference
  in the compared properties, such as a column dropped or an index added by hand, with the new
  `PlacementSchemaFailure.SchemaShapeMismatch`, naming the first differences; the properties it does not compare are
  listed in placement-sql.md. The manifest records each set's last script and a hash over all its scripts, and the
  catalog refuses to load a stale or malformed one with `MigrationCatalogException`; a container test fails when it is
  out of date, regenerates it on request, and in CI publishes the regenerated one as an artifact. A new
  `placement/0001_placement_schema` script creates the `placement` schema, so the runtime identity now also needs
  `GRANT VIEW DEFINITION ON SCHEMA::[placement]`, and a table added to it is refused like any other. A rule or a
  standalone default (`sp_bindrule`, `sp_bindefault`) bound to a registered column is refused wherever it lives and
  whether or not the identity can resolve its name. Reading
  fails closed: a value the identity cannot resolve (such as an alias type, rule or default it cannot see) reads as an
  `(unresolved ...)` marker and is refused, schemas are matched by id and their spelling compared, so a re-created
  `[Placement]` is refused on a case-insensitive catalog, objects flagged as shipped are verified like any other, and a
  backstop refuses a gap between the catalog's object and column counts and what the read placed. The history table's
  decoded columns are compared before its rows are read, so drift there is a `SchemaShapeMismatch` rather than a failed
  query, while a missing or hidden history table still reads as `Pending`. The check detects accidental drift, not
  objects hidden from it: the verifying identity must hold no object-level `DENY` in a registered schema, because an
  extra object hidden by one passes and an expected one is refused as drift. CI's container tests now run whenever the
  build succeeds, so a migration PR whose unit tests fail on a stale manifest still gets the regenerated one as an
  artifact.
- **Placement.Sql: refuses a script that ends the runner's transaction and begins another.** After each script the
  runner also compares `CURRENT_TRANSACTION_ID()` with the id it read when it began the transaction, and refuses a
  change with `ScriptChangedSession`. Before, `COMMIT; BEGIN TRAN;` passed the count check and failed only at commit,
  with an `InvalidOperationException`. A script whose `EXEC` or called procedure changes the transaction count (SQL
  Server error 266) is refused with `ScriptChangedSession` too, rather than a raw `SqlException`, and either refusal
  says the work may be committed whenever the runner's transaction ended. A ScriptDom unit-test gate keeps shipped
  scripts from controlling their transaction, session or applock at all.
- **Placement.Sql gate: refuses every session SET statement, `SETUSER`, `EXECUTE AS` and `REVERT`, at top level and
  inside `EXEC` literals, outside procedure bodies.** A session setting outlives the script: `SET ROWCOUNT 1` would
  truncate the runner's non-`BIN2` column check, so a column it should refuse commits with its history row, and
  `EXECUTE AS` would run the check as another principal. The whole class is refused, including `SET XACT_ABORT` and
  `SET LOCK_TIMEOUT`, each statement labelled by its keyword, with an empty allow-list; `SET @variable` and any of the
  class inside a procedure body stay allowed. A unit test enumerates ScriptDom's statement types named `Set…`, every
  `SetOnOffStatement` subtype, and `EXECUTE AS` and `REVERT`, and fails if a parser upgrade adds one there that the
  gate neither refuses nor allows.
- **Placement.Sql: `MigrateAsync` and `VerifyAsync` require the connection string to name an application database.**
  They throw `ArgumentException` before opening any connection when `Initial Catalog`/`Database` is missing, empty or
  blank, which would run against the login's default database, possibly another application's, or names `master`,
  `model`, `msdb` or `tempdb` (in any case, with brackets or surrounding whitespace). Both also force `Enlist=false`, so
  the runner never joins a caller's ambient `TransactionScope` and its rollback cannot undo applied scripts.
- **Placement.Sql: refuses a system database by the server's answer, not only the caller's spelling.** The
  connection-string check compares `Initial Catalog` ordinally, but SQL Server resolves names by the instance
  collation, so an accent- or width-equivalent spelling of `master` passed it. Straight after the connection opens, and
  before the applock, any check or any DDL, `MigrateAsync` and `VerifyAsync` now run `SELECT DB_NAME()` and refuse
  `master`, `model`, `msdb` and `tempdb` with the new `PlacementSchemaFailure.SystemDatabase`.
- **Placement.Sql: rechecks the applock and the session after the history inserts (closes #103).** A trigger on the
  history table runs inside the runner's `INSERT`, outside the build gate, and could release the applock before the
  runner committed. The runner now repeats the transaction, database and transaction-id check and the `APPLOCK_MODE`
  check after the inserts and immediately before the commit; a lost lock rolls the script and its history rows back and
  fails with `LockLost`, and a disturbed session fails with `ScriptChangedSession`. The checks before the inserts stay.
- **Placement.Sql gate: refuses every procedure call and trigger in a migration script.** A call runs a body the gate
  never checks inside the runner's transaction, including a procedure an earlier migration created, so `EXEC` of a
  named or variable procedure, a bare procedure name and `INSERT … EXEC` are refused outside a procedure body, except
  `sp_executesql` with a literal statement (checked recursively) and an allow-list of system procedures, empty today.
  `CREATE`, `ALTER` and `ENABLE TRIGGER`, at table, database and server scope, are refused outside a procedure body; a
  procedure body is not analysed, so one that would create a trigger passes (a follow-up). The runtime check stays the
  second line for procedures and triggers that exist outside the migrations.
- **`PlacementFrame` and `EvidenceChainKind` (Core; vNext placement).** `PlacementFrame` is a public sealed, opaque
  type: it is built only through its public static builders `Exact`, `Ledger`, `Placement` and `Chain`, and its bytes
  and kind are not public. The public `EvidenceChainKind` enum names the evidence chain a `Chain` frame is built for. See
  [write-placement](docs/vnext/write-placement.md).
- **Reserved control id namespace (vNext, dispatch still disabled).** Resource ids starting `ixfed-`, in any letter
  case, are reserved for gateway control identities (create sentinels and shard lineage markers) and refused with
  `400` `invalid` on qualified writes, the same answer as any other invalid id.
- **Backend lineage, recovery-order and shard alias binding contracts (vNext, dispatch still disabled).** Core
  contracts for an external lineage register, the six-step shard recovery order with its witness cross-check, and the
  per-activation alias-to-shard-id binding that refuses renaming or reusing an alias. A restore runs only between
  exclusion and the generation advance, a later one needs a new recovery that supersedes the open one, and a
  backend-dependent proof must match the dispatch's and the register's current lineage exactly; these are documented
  obligations. Contracts only: no register, observer or lineage marker exists yet.
- **Sentinels stay reserved, and the reserved root stays out of the catalog (vNext, dispatch still disabled).**
  `IdentityRecord` throws `ArgumentException` for any identity in the `ixfed-` root other than a canonical create
  sentinel in the `Reserved` state, so a sentinel can never be committed or retired, and a lineage marker or any other
  reserved id is never a catalog identity. The catalog contract refuses every transition of a sentinel and reads a
  stored row that breaks the rule as unavailable (`503`), never as occupied or retired.
- **A create reserves its target and its sentinel as one pair (vNext, dispatch still disabled;
  [#113](https://github.com/brendankowitz/fhir-federation-service/issues/113)).** `IPlacementCatalog.ReserveCreateAsync`
  replaces `ReserveIdentityAsync`: it takes the create target and a `SentinelId`, reserves both or neither, and returns
  a `ReservedCreate` whose constructor refuses any pair that is not both `Reserved` under one owner, placement key and
  placement epoch with the sentinel beside the target. `IdentityRecord` lets a sentinel row, and only a sentinel row,
  carry its target's resource key (its own type and the target's id, never a reserved-root id). That id never
  identifies the target: a pair is identified only through the admission binding's frozen sentinel map, and for a
  resource key the sentinel's key must also equal the target's. A reserved-root target is refused. An existing pair is
  `Occupied`, or `Retired` for a retired target, only when it is complete: the target and its sentinel, `Reserved` with
  the target row's key, owner and epoch. A half pair, such as a sentinel without its target or a same-owner target
  without its sentinel, is unavailable (`503`) ahead of every conflict and is never repaired; so is an unregistered
  shard. Another owner's half pair cannot be seen from the call's sentinel, but its target is still refused. Neither
  row references the other, so reconciliation must find orphaned halves from the ledger. Contract only: no provider
  implements it yet.
- **Control stages M and E, dispatch epochs and process incarnations (vNext, dispatch still disabled).** Core
  contracts for the membership stage M and per-shard dispatch-epoch stages E, taken in the order F → M → E → K → C
  and never held while awaiting egress acknowledgement, drain, shard I/O or any other process; the only I/O under
  them is the unit's own bounded SQL and Blob evidence work
  ([freeze, append, commit and seal steps 1–4](docs/vnext/write-placement.md#freeze-append-commit-seal)), which aborts
  the transaction on timeout, as under K. `PlacementControlStages` fixes their modes for
  dispatch authorization, membership change and fence initiation; `IPlacementCatalog.BeginAsync` gains an overload
  that takes them. A body that discovers it needs an extra or stronger stage raises
  `PlacementLockWideningRequiredException` with the stages it needs, and `PlacementUnitRunner` restarts with the
  union of the held and required stages, never dropping or weakening one. `DispatchEpoch` and
  `ProcessIncarnation` are added as values. Contracts only: no provider takes M or E yet. See
  [write-placement](docs/vnext/write-placement.md).
- **Single-version (V2) permit commitment bound to the whole dispatch authority (vNext, dispatch still disabled).**
  `DispatchState.PermitCommitment` is now a `PermitCommitment` carrying an explicit `permitCommitmentVersion` beside
  its digest. The only valid version is `2`: `PermitCommitment.Parse` refuses every other value, including `0` and
  `1`, and the v1 frame is removed. The digest binds a new `PermitBinding` (the `DispatchScope` with its permit ID,
  the dispatch epoch, the process incarnation, the backend lineage and the frozen dispatch digest) to the holder
  nonce, so a change to any of them fails verification. `DispatchState.Authority` holds the binding;
  `DispatchState.Restore` takes the commitment and authority instead of a scope and refuses one without the other,
  and both `Restore` and `Authorize` refuse an authority for another admission or shard. See
  [write-placement](docs/vnext/write-placement.md#permit-commitment).
- **Dispatch fences by procedure, egress membership and termination evidence (vNext, dispatch still disabled).**
  Core adds `ShardDispatchFence` (a shard's current epoch and the fence closing it), `EgressMember` (a process
  incarnation's join or removal, with the termination evidence hash it was removed on), `FenceProcedure` (the fence
  ID, the activation, each fenced shard's prior epoch and the membership snapshot), `EgressAcknowledgement` (a
  member's installed epoch on one shard and its dispatch IDs as not sent or possibly sent) and `TerminationEvidence`
  (an AKS container or a VMSS instance, the VMSS one with an operator approval). `DispatchFenceProof` now holds a
  procedure, acknowledgements, terminations and the backend drain hash, and refuses a snapshot member that is
  missing, accounted for twice or outside the snapshot. `IDispatchFence.FenceAndDrainAsync` takes a `FenceProcedure`
  and still throws, and `DispatchState.Resolve` accepts any proof that covers the row: its activation, on a fenced
  shard, at or below that shard's prior epoch, once `IDispatchFence.VerifyAsync` has reverified it in the same unit.
  Lease expiry is never termination. See [write-placement](docs/vnext/write-placement.md#dispatch-fence-and-drain).
- **Seal-gated control changes and atomic fence reopen (vNext, docs and XML only, dispatch still disabled).** A
  membership change, fence initiation or fence reopen persists pending-seal membership under reserved control keys
  (key classes 5 and 6, never mutation locks or `PlacementLockClass` values) in its own transaction, and dispatch
  authorization reads them only after taking its stages, settling an unsealed control attempt rather than refusing.
  A shard reopens only in its own unit under `ForFenceInitiation` stages, and only while `ClosedByFence` and
  `Current` still name the reopening fence; a retry of a sealed reopen returns its recorded result, meaning the reopen
  happened, not that the shard is open. A control change's manifest records its control keys beside
  `AffectedKeys`, and settlement requires pending membership to be exactly both. See
  [write-placement](docs/vnext/write-placement.md#commit), [Dispatch](docs/vnext/write-placement.md#dispatch) and
  [Dispatch fence and drain](docs/vnext/write-placement.md#dispatch-fence-and-drain).

- **Monotonic installed egress epoch (vNext, docs and XML only, dispatch still disabled).** Each egress process's
  in-memory installed epoch per shard never decreases: it changes only under the send-registry lock, a fence message
  installs its epoch only when higher, a reopen or fence-record read opens a shard only at the installed epoch, and
  stale or repeated fence, reopen and join-initialization messages are ignored. A starting, joining or restarted
  process stays closed until it reads each shard's fence record after its join. An `EgressAcknowledgement` reports
  the epoch actually installed, so a stale fence message never counts as acknowledged. See
  [Dispatch fence and drain](docs/vnext/write-placement.md#dispatch-fence-and-drain).

- **Core placement: `PlacementDeadlockVictimException` (vNext A3.2; public, payload-free).** A placement store raises it
  when it chose a unit's transaction as a deadlock victim before COMMIT was sent, after rolling back.
  `PlacementUnitRunner` restarts on it from `BeginAsync` (nothing held) or from the live body (after disposal), under
  the same lock set and control stages (the widened ones after a widening), within the budget of three restarts it
  shares with widening and settlement, and never once `CommitStarted` is set.

- **Core evidence: `EvidenceReceipt.ForRecord` (vNext A3.3a; public).** Builds a record's receipt from its typed
  position (attempt, stream, 32-byte record key, sequence, content hash) through the one blob-name formatter the writer
  uses, and refuses an empty attempt, an undefined stream, a key of another length, a sequence below 1 or a malformed
  hash with `ArgumentException`. `EvidenceReceipt.Chain` and `Sequence` are now public. A receipt grants no authority:
  it is a claimed reference until the evidence store reads and verifies the bytes it names.
- **Core ledger: counted replay-fact sealing (vNext A3.3b; public).** `ReplayFactSealing` reserves blocks of encryption
  counts from an `IEncryptionCounter` (`EncryptionReservation` reports granted, limit reached or missing) and hands each
  request an `EncryptionAllotment` whose protector seals only within it; `Opener` opens and never seals. Replay facts are
  capped at 2^28 encryptions per key version. New metrics `federation.ledger.encryption.reserved` and
  `federation.ledger.encryption.refusals`, with the alert rules `FederationLedgerEncryptionRotationDue` and
  `FederationLedgerEncryptionRefused`.
- **Placement SQL: a database that forces delayed durability is refused (#141).** With `DELAYED_DURABILITY = FORCED`
  a crash could lose commits the gateway already acted on. `VerifyAsync` and the migrator refuse such a database
  (`PlacementSchemaFailure.DelayedDurabilityForced`); a placement unit's fence check and an encryption-counter
  reservation refuse it at run time (503), each in a statement it already sends. `DISABLED` and `ALLOWED` are accepted.
  `EncryptionReservationStatus.DurabilityForced` (public) is refused with the new reason `durability`, which
  `FederationLedgerEncryptionRefused` pages on; every refusal reason now starts at 0 per key version (#131).
  `ReplayFactSealing` refuses a take its last-seen capacity cannot cover before any refill, and a taker whose refill
  failed takes an allotment returned meanwhile.
- **Placement SQL: the catalog schema and `SqlPlacementCatalog` (vNext A3.3b; not wired into the host).** The new
  migration `placement/0002_catalog` creates `[placement].[Assignment]`, `[Identity]`, `[CreatePair]` and
  `[CatalogCounter]`, and inserts the counter's one seed row; the embedded schema manifest is regenerated for it.
  `SqlPlacementCatalog` implements `IPlacementCatalog`. It reads standalone (shared F, one snapshot per statement, no lock
  hint) or enlisted in a unit (latest-committed), and claims, reserves a create pair or transitions an identity only
  enlisted. Each write is decided from its locked read and confirmed by the keys its `OUTPUT` returns, never a row
  count, and any failure after the decision dooms the unit. Every read checks pending membership on each key it
  decides on, found or not, and asks for an unsealed attempt's settlement rather than return its rows. The runtime
  identity needs `SELECT` and `INSERT` on `Assignment`, `Identity` and `CreatePair` and `UPDATE ([State])` on
  `Identity`. `[placement].[CatalogCounter]`: runtime: SELECT only; it advances the counter through EXECUTE on the
  catalog advance procedure, added in A3.3c. Catalog commits stay refused (C1): a unit with an effective catalog change
  rolls back at commit with a payload-free 503 until A3.3c allocates the catalog version range its seal needs. See
  [placement-sql](docs/vnext/placement-sql.md).
- **Core ledger: protected claim facts for update and delete claims (part of #118).** `ClaimFacts` (public) holds what a
  claim froze beyond its replay facts: the identity map, each entry's pinned target and each entry's expectation, sealed
  once per attempt as the payload of the claim's `ClaimFacts` evidence record, under associated data that excludes the
  record's time and fact strings. `LedgerIntent.Create` takes them, `LedgerReplayFacts` carries `ClaimFactsHash`, and a
  restored `LedgerRecord` exposes them. A claim spends two counted encryptions per body run, appends `ClaimFacts` before
  `Claimed`, and a read requires the stored payload hash to match both `Claimed` and the replay facts, or it is 503.
  Creates stay refused before any encryption. `ReplayFactSealing` takes a `refillTimeout`: the shared refill's own deadline.
  Every ledger read feeding a replay is `READCOMMITTEDLOCK`, so a claim in flight is waited for (bounded by the command
  timeout, then 503), never read as absent, and every command sets its own timeout, so a connection string's
  `Command Timeout` (`0` included) is never used. The ledger's read connection
  never enlists and is closed before any evidence read. A read requires the Claimed record's admission, fingerprint,
  caller scope, grant digest, interaction kind and target, and the ClaimFacts record's target, to match the replay facts
  and the row; any difference is 503. Since #152 (below), a claim can be rebuilt from its sealed evidence alone if SQL is lost.
  `SqlMutationLedger` takes an `evidenceTimeout` (default 30 s) bounding each evidence read once the store returns its
  task (`IEvidenceWriter` implementations must return promptly, never block first); an abandoned read is observed. Only
  the caller's cancellation is cancellation, anything else (a protector cancelling itself included) is 503. `ClaimFacts`
  lists are read-only. The identity map is capped at 1,000 elements in total, references included; dispatch must refuse
  a larger request with a client error. Replay-fact sealing and opening clear the final encoded buffer, the opened
  buffer and the canonical check's re-encoding; the per-field arrays and the decoded values are not cleared.
  `PlacementTimeouts` (Core, public) is the one bound on the lock, evidence and refill timeouts (more than zero, at most
  ten minutes), checked at construction: the units' lock and evidence timeouts, the ledger's evidence timeout and the
  refill timeout. The refill's deadline runs from before the counter call, and a grant completing after it is refused
  with its block counted. The ledger's claim and read and the encryption counter map their failures alike: the caller's
  cancellation propagates, any other cancellation and SqlClient's failures are 503 (SqlClient's at
  `PlacementSqlBoundary`), anything else passes through. A decoded claim-facts list count above 1,000 is refused before
  its items are parsed.
- **Core: the catalog range and create pairs (vNext A3.3c-1; public; catalog commits still refused).**
  `EvidenceManifest.CatalogMutations` is the manifest's Placement-stream members, n, derived from the manifest;
  `CommitSeal.FromCommitted` builds the seal only when a committed range covers exactly them, and the SQL settler uses it,
  so any other range leaves the attempt pending. `ReservationOwners.OfLedgerEntry` derives a ledger entry's reservation
  owner, and `CreatePairs.MatchAtFreeze` matches a unit's reserved create pairs to its winning claims at freeze (Addendum 9
  R3); a SQL unit aborts with 503 on a mismatch.
- **Placement SQL: the freeze-time catalog read-back (vNext A3.3c-2b; catalog commits still refused).** At freeze,
  before the create pair match and before any evidence append, a unit reads back every catalog row it wrote. That covers
  assignment inserts, identity rows from reservations and transitions, and create pair rows. It reads on its own
  transaction under F and K, seeking each row by primary key (`READCOMMITTEDLOCK, FORCESEEK`), in batches of at most
  2,000 keys. The seek avoids scanning unrelated rows; SQL Server chooses the lock granularity, so page or table locks,
  or lock escalation, can still make it wait, up to the command timeout, which is then a 503. Each row must be exactly what
  the catalog recorded when it wrote, under the keyed ids it already held, so no protector call is added. The recorded
  writes must also be exactly the unit's Placement-stream changes. A trigger that alters a stored row while `OUTPUT`
  still reports its key, a missing, extra or duplicate row, a row written twice in one unit (so reserve-then-transition
  is refused), or an unrecorded write rolls the unit back with a payload-free 503 and nothing appended. No migration and
  no grant change. See [write placement](docs/vnext/write-placement.md#a33c-2b-implementation-freeze-time-catalog-read-back-refusal-kept).
- **Placement SQL: index seeks on the multi-key reads (#178; catalog commits still refused).** The settlement barrier,
  the catalog's owner probe and identity read, the chain head read's `Receipt` join, the latest-attempt reads (a unit
  opening, a ledger read), the ledger's claim-receipt read, the ledger's identity reads (a claim's read-back and a replay
  read) and settlement's membership, receipt and position reads now read `WITH (READCOMMITTEDLOCK, FORCESEEK)`. Unhinted, CI showed the barrier, the `Receipt` join and the
  claim-receipt read scanning nearly empty tables and waiting on another unit's uncommitted, unrelated rows, which can
  block or deadlock two units with disjoint keys. A seek by key does not scan unrelated rows; SQL Server still chooses
  the lock granularity, so page or table locks, or lock escalation, can still make a read wait, up to the command
  timeout, which is then a 503; nor does an unnamed `FORCESEEK` rule out a seek on a shorter key prefix. Reads of one row
  by primary key stay unhinted (the catalog's enlisted branches share one hint), and so do standalone catalog reads,
  which read a snapshot. A unit test requires every statement naming a `[unit]`, `[placement]` or `[ledger]` table to be
  classified as sought or exempt. No migration and no grant change. See
  [write placement](docs/vnext/write-placement.md#178-implementation-index-seeks-on-the-multi-key-reads).
- **Placement SQL: the attempt insert procedure (vNext A3.3c-2a; catalog commits still refused).** Migration
  `placement/0004_insert_attempt` adds `[placement].[InsertAttempt]`, the runtime's only way to insert a `[unit].[Attempt]`
  row: it inserts the attempt with an empty range and, for a catalog count of at least 1, allocates its range in the same
  call through `[placement].[AdvanceCatalogCounter]`, so no committed attempt can be given a range. It returns the
  attempt's sequence and first version as `OUTPUT` parameters, reads the row back, and refuses 51011-51015 and every
  refusal of the advance. **Grant change:** the runtime gets `EXECUTE` on `[placement].[InsertAttempt]` and loses `INSERT`
  on `[unit].[Attempt]` and `EXECUTE` on the advance, and must never hold `ALTER` or `CONTROL` on a `[unit]` or `[placement]` table.
  Upgrade offline: drain writers, migrate, grant and revoke together, then start writers. An old build refuses the
  migrated database (`Ahead`), so rolling back after migration needs a compatible forward fix or a planned database
  restore and recovery, not a redeploy of the previous build (see
  [placement-sql](docs/vnext/placement-sql.md#permission-sets); #167 tracks the write-activation check). A unit now
  inserts its attempt through the procedure with n from its manifest, holding C from that insert through COMMIT, and the
  catalog commit refusal moves to just before COMMIT: a refused catalog unit leaves orphan evidence, noncanonical, and
  consumes no version on the verified schema, which has no DML triggers (the procedures' read-backs are defense in depth
  against triggers, not a guarantee; `VerifyAsync` reports any trigger as schema drift). A unit with an effective change
  but no evidence is refused at freeze. The embedded schema
  manifest is regenerated for the migration.
- **Placement SQL: the catalog advance procedure (vNext A3.3c-1; catalog commits still refused).** Migration
  `placement/0003_advance_catalog_counter` adds `[placement].[AdvanceCatalogCounter]`, the runtime's only way to advance
  `[placement].[CatalogCounter]` or change an attempt's catalog range, inside a unit's transaction, in one round trip,
  returning the first version in its `@catalogFirst` OUTPUT parameter, never as a result set (a caller uses
  `ExecuteNonQuery`, treats `NULL` as a failure and ignores any result set a trigger returns)
  (the runtime's `INSERT` on `[unit].[Attempt]` can still set a range; an insert procedure that fixes 0 and `NULL`,
  A3.3c-2, must replace it before the catalog commit refusal lifts). It refuses a call outside a transaction, a count
  below 1, a missing counter row and an attempt that is missing, sealed or already has a range, and reads back the
  counter and the range after both writes, with locking reads, before it trusts its `OUTPUT` (an `INSTEAD OF` trigger can
  make `OUTPUT` report an update that never happened, and a trigger on the attempt could move the counter); any refusal
  or difference rolls the whole transaction back. A committed but unsealed ledger-only attempt cannot be told apart from
  a fresh one, so it is not refused; the procedure is serialized against settlement, which now reads the attempt's range
  with an update lock held through its seal insert, so an advance waits and then refuses the sealed attempt. **New grant:** the runtime needs `EXECUTE` on the procedure, and still no `UPDATE` on the
  counter or the attempt's range; `[placement]` and `[unit]` must keep one owner (`dbo`). No unit calls it until A3.3c-2.
  The embedded schema manifest is regenerated for it. A unit's evidence call abandoned at its bound is now observed, so
  a late fault never surfaces as an unobserved task exception; the unit and the ledger's evidence reads share one
  bounded evidence-call helper. The catalog now records each create pair it reserves, so the unit's freeze-time match sees
  it; no create claim could be won then, so a unit with a reservation was refused at that match (since #164 a single
  standalone create can be claimed, and its own pair passes the match). A ledger claim in a unit of another key lineage is documented as what it is since #154,
  a foreign unit (`ArgumentException`, not doomed).
  - **Placement SQL: tests for the remaining create reservation rules (#190; tests only).** Five rules that were
    implemented but had no tests now do:
    - a reserve whose K misses either identity or either chain head asks to widen and dooms the unit before any write;
    - a complete pair with a retired target is a `Retired` conflict and writes nothing;
    - a stored retired sentinel reads as unavailable, never as retired;
    - a stored sentinel at `sentinel.For(target)` whose resource key names another id is a `503` at reserve, never
      `Occupied`;
    - a sentinel transition is refused as an argument error naming the expected row, for every next state and both key
      kinds, even when the offered row exactly matches the stored sentinel and its chain head.

    No product code changes.
- **Placement.Sql: bootstrap and close the activation gate (vNext A3.4a-2).** `unit/0005_bootstrap_activation` and
  `unit/0006_close_activation` add `[unit].[BootstrapActivation]`, which creates the activation row `Closed` at
  `GateVersion` 1 with the platform incarnation, and `[unit].[CloseActivation]`, which closes the gate under a new
  recovery by compare-and-set on `GateVersion` and clears the approval. Both take exclusive F first, run only inside the
  caller's transaction, record a `GateTransition` keyed by a caller-chosen `TransitionId`, and resolve a lost reply only
  by an exact match of that transition. A recorded `RecoveryId` never closes again. Only the recovery identity holds
  `EXECUTE` on them; the runtime and the publisher get nothing. Neither opens the gate.
- **Placement SQL: freeze-time placement coverage, genesis-only settlement and the reservation's epoch pin (vNext
  A3.3c-2c-1; catalog commits still refused).**
  - **Coverage at freeze.** A unit's placement geneses must be exactly what the pairs its winning claims owe derive,
    by the rule `RebuildUnit` applies (`PlacementCoverage.Match`, now public). The check runs at freeze, after the pair
    match and before any append or attempt insert. Otherwise the unit is a payload-free 503 with
    `RefusedAt = PlacementCoverage`, so a standalone assignment claim is now refused there instead of at R2.
  - **Settlement.** An attempt with a placement member after its chain's genesis is `Uncertain`: settlement neither verifies,
    adopts nor writes an evidence-store seal for it, and inserts no SQL seal row.
  - **Registering a later `Assigned`** dooms the unit and throws `ArgumentException`.
  - **Epoch pin.** `IPlacementCatalog.ReserveCreateAsync` takes the placement epoch the create's claim pinned (a public
    Core interface change). A reservation whose key's assignment is at another epoch is a 503 before anything is
    recorded, ahead of `ShardMismatch`.
  - **Plumbing.** `SqlPlacementUnits` takes the key protector in place of its key id.
  - **Protector calls.** The coverage derives 2P + K + A record keys under F and K (P owed pairs, K distinct keys among
    them, A `Assigned` geneses): 4 for a standalone create of a new key, none for a unit that owes no pair (#159).

  No migration and no grant change; R2 stays.
- **Placement.Sql: re-key, re-pin and raise the seal key floor (vNext A3.4a-3).** `unit/0008_rekey_activation`,
  `unit/0009_repin_activation` and `unit/0010_raise_seal_key_floor` add `[unit].[RekeyActivation]`, which moves a
  restored copy, `Open` or `Closed`, to a fresh activation under its fresh database name from an exactly matched source
  pair and leaves it `Closed`, `[unit].[RepinActivation]`, which sets the R4 pins, and `[unit].[RaiseSealKeyFloor]`,
  which raises the floor. Each takes exclusive F first, refuses forced delayed durability and the wrong database before
  a retry, compares the expected `GateVersion`, clears the approval, and records a `GateTransition` whose
  `EvidenceDigest` binds the request: re-key's caller-supplied authorization digest, or a SHA-256 the procedure computes
  over a versioned tag and the big-endian values. A lost reply resolves only on an exact match. Re-pin and the floor act
  for the active recovery only and never lower a value; re-key may replace the active recovery only with a fresh id.
  `unit/0007_gate_transition_predecessor` adds `[unit].[GateTransition].[PredecessorActivationId]`, set exactly on a
  `Rekey` transition, so the history keeps the whole lineage and re-key never reuses an activation id, the first one of
  an upgraded pre-gate row included. Only the recovery identity holds `EXECUTE` on them. None opens the gate.
- **Core ledger: a claim rebuilds from its sealed evidence alone (#152; evidence format v1 still NOT FROZEN).** A
  claim's `ClaimFacts` payload now embeds the image of its replay facts (`ILRI`: their encoding without
  `claimFactsHash`), so the stable caller and idempotency token survive the loss of SQL. `ClaimEvidence.Rebuild` (Core,
  public) restores a `Claimed` update or delete claim from the unit's verified manifest and seal and the claim's two
  records, with no SQL, no I/O and no encryption. It checks the seal and membership, genesis, activation, unit binding
  and target, `claimFactsHash`, the canonical admission, both record keys (rebuilt from the image, which gives L), both
  records' common ledger facts and the manifest's lock coverage, then finishes through `LedgerRecord.Restore` at version 0. Any
  disagreement is a payload-free 503. So is an opener or key protector that cancels its own work during a rebuild, which
  takes no token: the cancellation is never the caller's, and it leaves no message or inner exception. The claim-facts
  associated data binds the activation instead of L, because a
  rebuild cannot know L before opening; the record key fixes L instead. `ClaimFacts.Seal` takes the activation and the
  replay facts whose image it embeds, and `ClaimFacts.Open` takes the activation and returns the claim facts with the
  image. The ledger's derivations (`ClaimEvidence`: frame, record keys, chains, `ClaimLocks`) and `ClaimedFactNames`
  move into Core, where `SqlMutationLedger` uses them. A read also requires the embedded image to match the row's
  replay facts (`LedgerReplayFacts.IsImageOf`, public). `EvidenceRecord.CanAdopt` never adopts a record, stored or
  candidate, in either stream, without a nonempty `unitBinding` (`EvidenceRecord.UnitBindingFact`), nor a ledger record
  that lacks a common ledger fact (fingerprint, caller scope hash, grant digest, interaction kind).
  **The v1 payload shape changes (no production evidence exists):** `protectedPayload` is an array of segments
  (`scope`, `keyId`, `keyVersion`, `ciphertext`; addendum 11) instead of a two-member object. This build writes and
  reads only one `service` segment and refuses a reserved `subject` segment or any other profile as unsupported.
  `claimFactsHash` is the SHA-256 of the whole canonical payload, not of the ciphertext alone. Each segment's
  associated data appends its frame (scope, key id, key version, index, count), and so does the SQL copy of the replay
  facts (no schema change). A claim still spends two counted encryptions, one per segment of each copy (SQL and
  evidence). The erasure gate (Unapproved by default) and its enforcement belong to the admission and recovery PRs.
  A SQL container test now proves the acceptance end to end: an update and a delete are claimed and sealed through
  `SqlMutationLedger`, every row each claim inserted is deleted (the encryption counter it advances and the activation
  it reads remain), and each rebuilds from the evidence store's bytes and the protector to the same encoded replay
  facts, claim facts, L, identity keys and locks.
  See [Claim facts](docs/vnext/write-placement.md#claim-facts).
- **Core ledger: `IMutationLedger` is read-only (vNext A3.3a).** `TryClaimAsync` is removed: a claim is written only
  enlisted in a placement unit of work and sealed with it, never committed on its own connection.
- **Core placement: dispatches settle by holder NotSent and drained history (vNext; dispatch still disabled).**
  DispatchState: DefinitelyNotApplied comes only from the holder's NotSent proof or a covering fence plus drained
  history; SucceededNoChange reserved. `NotSentProof` (public, internal constructor) and `DispatchState.ResolveNotSent`
  are new; a rejection status is never negative evidence on any profile.
- **Core placement: monotonic resolution is gated on certified write capabilities (vNext; dispatch still disabled).**
  Write profiles (`WriteProfileManifest`) declare capability status, and everything ships Candidate; update outcomes
  need attributable new-version evidence; the classifier never returns DefinitelyNotApplied and attributes a delete
  success only under a certified `Delete` capability; monotonic resolution (`DispatchState.Resolve` with a
  `MonotonicDispatchProof`) needs a Certified capability on the authorized, current lineage.
- **Core placement: externally deleted identities are quarantined and suspend shard mutation (vNext; contract only).**
  `IdentityState.Quarantined` keeps a committed identity's barrier and owner after an unexpected external delete and
  is left only by the audited operator procedure (`QuarantineCleared` evidence, to Committed or Retired).
  `ShardRouter` refuses replace, delete and a create whose requested or owner destination is quarantined with
  `PlacementRejectReason.Quarantined` (`503`, payload-free, no `Retry-After`), ahead of `ShardMismatch`; the catalog's
  conflicts are unchanged. `MutationSuspension` names the shard-scoped
  suspension (`ExternalDelete`, `LineageMismatch`, `LineageUnavailable`). Managed DELETE needs a certified `Delete`
  capability, which neither declared profile has. No census, operator procedure or suspension store exists yet.

- **Core evidence: `ProtectedPayload` and the ledger `ClaimFacts` transition (vNext #118 codec; no write path).** The
  claim-facts envelope record, sequence 1 on its own ledger chain, is the one evidence record with a body:
  `EvidenceDraft.Payload`, ciphertext and key version, required on and allowed only on that record, which must be at
  sequence 1. The only public construction is `ProtectedPayload.Seal`, through `IReplayFactProtector`; reading a
  stored record goes through an internal decoder of the canonical `protectedPayload` member, which checks the canonical
  text itself, down to the bytes between tokens (the content hash proves the bytes are the ones hashed, not that they
  are canonical), and whose every failure is one
  fixed `InvalidDataException`; the key version's token is bounded to ten digits before it is parsed. `WriteTo` writes
  the member value's exact canonical bytes whatever the writer's encoder, and refuses an indented writer before writing
  anything. Plaintext is at most 1,048,576 bytes, checked before sealing; the protector may add at
  most 256 bytes of seal overhead, checked on write, and ciphertext is at most their sum, checked on read before
  decoding. `Ciphertext` is a read-only span, never a memory over the payload's own array; it is a view, not
  isolation (`MemoryMarshal.GetReference`, unsafe by convention but callable without an `unsafe` context, can still
  reach and mutate the bytes), so a caller that needs isolation copies with
  `ToArray()`. `ToString`, the debugger display and exceptions are redacted; a protector failure in `Seal` or `Open`
  surfaces as a `CryptographicException` with a fixed message and no inner exception, and only cancellation passes
  unchanged. The record's content hash covers the
  ciphertext and key version. The payload is sealed once, before the freeze, and every retry within the attempt
  writes those frozen bytes; resealing requires a new attempt. The `Claimed` record's `claimFactsHash` is the SHA-256
  of the frozen `ClaimFacts` draft's canonical payload, and the unit checks that equality before the first append. The SQL unit carries the payload the
  provider registered on its `UnitChange` through `Bind` to the appended record, refusing a draft whose payload differs
  byte for byte, and its read-back of each durable record compares the payload bytes too, never decrypting. In
  addition to every condition of the general adoption rule, `ProtectedPayload.CanAdoptClaimFacts` lets the payload of
  an existing blob adopt after a create-only conflict only when it equals the candidate (the same key version and
  byte-identical ciphertext) and the SHA-256 of its canonical payload matches the expected hash; differing ciphertexts never adopt,
  adoption decrypts nothing, and the stored bytes and receipt are kept. The writer takes the expected hash
  from the candidate it is appending (`record.Payload.ComputePayloadHash()`), which equals the frozen `Claimed`
  draft's `claimFactsHash`, so
  a resealed candidate never adopts a frozen blob. A resealed candidate that is created would break the binding to
  `Claimed`, which is why resealing within an attempt is forbidden; replay refuses that mismatch. Evidence format v1
  is now marked NOT FROZEN pending the owner's erasure decision; no production evidence
  is written until then, freezing v1 before any shard is write-activated or any `IEvidenceWriter` ships is listed as a
  provider obligation, and after the freeze a shape change ships as v2. See
  [Protected claim-facts payload](docs/vnext/write-placement.md#protected-claim-facts-payload).
- **Census and import placement contract, `Registered`, `Administered` and the evidence sequence rule (#169).** Two
  evidence transitions join the closed sets: placement `Registered`, a census genesis that enters an identity already on
  the shard directly as committed with no sentinel (named and decodable; nothing writes it yet), and ledger
  `Administered`, the census claim's terminal. The census kind and `Administered` go together both ways:
  `AdministeredClaims.AgreeAtFreeze` refuses, at freeze before any append, a census claim not administered in its own
  unit and an `Administered` on any other kind (refusal stage `AdministeredAgreement`, `503`); `DispatchState.Restore`
  refuses `Administered`, so it can never be authorized. `census` and `import` claims stay inadmissible.
  `EvidenceDraft`, and so the decoder, now refuses placement `Reserved` and `Registered` after sequence 1, placement
  `Committed`, `Retired`, `Quarantined` and `QuarantineCleared` at sequence 1, and `Administered` anywhere but sequence
  2; `Assigned` is exempt, because rebalancing moves an assignment on its existing chain. write-placement.md records
  Addendum 12 (census runs as chunked ledger entries, and the separate census-owner derivation is retired), the tag 2
  `Register` and tag 3 `ReserveExplicit` bodies with the genesis-coverage and count rules as contract only, and the
  two-part completion: the outer evidence format becomes a stable candidate,
  the claim-facts plaintext layout completes once the census and import codecs exist, and both harden together in one
  final freeze before any production evidence. Until both parts have passed and the final freeze is explicitly recorded,
  v1 may change only by an explicit design ruling accompanied by an impact assessment, updated canonical vectors
  and passing compatibility and recovery tests.
- **A whole committed unit rebuilds from sealed evidence with no SQL (#164).** `ClaimEvidence.RebuildUnit` (Core) takes
  a unit's stored manifest, its receipt, its stored seal and every member as stored (`StoredMember`), and returns a
  `RebuiltUnit`: every claim at version 0, single creates included, the assignments and reserved pairs the creates
  derive, each catalog member's version from the seal's range, and the counter floor that range sets. The unit's
  placement geneses must be exactly the ones its `CreatePair` entries explain, each once, and its affected keys must
  cover their locks. Unsupported operations fail closed with the payload-free `PlacementUnavailableException`: any
  `Registered` member, the census chain (any `Administered`, any `census` claim), any ledger or placement record after
  genesis, an `Assigned` after sequence 1, and a transaction or batch claim. So do a unit binding other than the one its
  members compute in manifest order, and two claims sharing an admission id, which `[ledger].[Intent]` cannot hold.
  `ClaimEvidence.Rebuild` now refuses any unit with a catalog member. write-placement.md and `EvidenceFormat` carry
  Astra Addendum 13: evidence format v1 has two stabilization milestones (Part 1, the outer-format candidate; Part 2,
  the claim-facts plaintext layouts and their recovery) and one final compatibility freeze, the structural sequence
  rules (`Assigned` structurally legal at any positive sequence, accepted only at 1), and the open producer that must
  fit or be excluded before the final freeze (#181); control evidence (#187) is mandatory for that freeze.

- **Internal Azure Blob evidence writer (vNext D2, #113).** `Ignixa.Federation.Evidence.Blob` implements
  `IEvidenceWriter` over an operator-provisioned Blob container: every append is a conditional create
  (`If-None-Match: *`), a conflict (including an immutability-policy or legal-hold 409) adopts only what the evidence
  writer contract allows and refuses everything else with the stored bytes untouched, nothing is deleted or
  overwritten, and the container is never created. A stored blob over its document's size cap is refused without its
  content being read, and every store failure leaves the writer as the payload-free
  `PlacementUnavailableException`, a truncated body included; only the caller's own cancellation propagates, and a
  token already cancelled sends nothing. Every call returns its task before doing any work. The container client must
  read from the primary only. Every type is internal and no host references it, so nothing can register it; a Core
  unit test and the writer's test project guard that. The production erasure profile (#157) still blocks production
  evidence. `.github/workflows/evidence-blob.yml` runs the contract suite and the writer's race, oversized-blob and
  missing-container tests against Azurite, and its stub-transport tests.

- **Control-bearing units are excluded from the Part 1 candidate; control evidence is a prerequisite of the final v1
  freeze (Addendum 14, #180, #187).** A ruling and its contract text, no behaviour change and no golden vector changed.
  Evidence format v1 stays NOT FROZEN: the Part 1 candidate excludes control-bearing units, so it carries no control
  keys, the pending-membership `CHECK` stays at key classes 1-4 and `SqlPlacementCatalog` still refuses control stages M
  and E (the message now names the ruling). The manifest reserves an optional `controlKeys` member, after `affectedKeys`
  and before `dependencies`, omitted when empty, for classes 5 and 6; the Part 1 decoder refuses it wherever it occurs,
  an empty array included, and now has tests pinning that and the refusal of a class 5 or 6 lock key. Control evidence
  (#187), with the `CHECK`-widening migration, is mandatory before the final v1 freeze and before any provider takes
  stages M or E. Production dispatch stays off until then, and Joined is required for every backend send, a
  single-replica preview included. See
  [the ruling](docs/vnext/decisions.md#v4-ruling-control-evidence-and-the-final-v1-freeze-addendum-14-180).

- **Manifest dependency accounting closed, bound retained at 64 (vNext
  [#181](https://github.com/brendankowitz/fhir-federation-service/issues/181), Astra Addendum 15; docs and tests
  only).** `docs/vnext/write-placement.md` now states the accounting: a manifest's dependencies are one canonical set
  in which an attempt counts once however many references reach it, an external predecessor attempt is mandatory but
  does not count against `MaxReliedOnDependencies` (64), and a producer checks the bound before its first append and
  refuses an over-bound unit without appending. The catalog reliance exemption is conditional on recovery proving
  completeness independently ([#193](https://github.com/brendankowitz/fhir-federation-service/issues/193), required
  before production writes), recovery must not exclude a named dependency, and the control producers' capacity proof
  is tracked by [#187](https://github.com/brendankowitz/fhir-federation-service/issues/187) before the final freeze.
  No constant, vector or source change. New tests pin that references to one attempt count once, that predecessor
  attempts consume no allowance (70 predecessors plus 64 others is accepted, 65 refused, through the constructor and
  the decoder), that a dependency on the manifest's own attempt is refused, and that recovery refuses to exclude an
  attempt a sealed unit names as a relied-on dependency.

- **Sealed fence initiation and lineage read under the stages (vNext #127, docs and XML only, dispatch still
  disabled).** `IDispatchFence.VerifyAsync` refuses a proof until the fence's initiating control attempt is settled
  and its seal verified, and a resolution records that sealed attempt as an evidence dependency. Besides its own
  evidence work, a dispatch authorization unit may do one bounded lineage-register read under the control stages
  (`CurrentAsync`, or `FindRecoveryAsync` while a recovery is open); a lineage read taken before the stages or outside
  the unit is not acceptable, because a recovery can advance between that read and the commit. The unit-body contracts
  (spec "Lock sets and restart" item 10 and the `PlacementUnitRunner` remarks) and the stage-contract XML
  (`IPlacementCatalog`, `PlacementControlStages`) state the same exception in the same
  words: the read is authorization-only, and if it times out the unit's transaction aborts and the unit rolls back.
  Whether the stages exclude an advance is still open: nothing yet ties lineage recovery's closure to exclusive E or
  exclusive F. Holder completion and resolution hold only F+K, which alone does not exclude an advance between their
  lineage read and COMMIT, so backend-dependent completion and resolution stay fail-closed until
  [#139](https://github.com/brendankowitz/fhir-federation-service/issues/139) specifies the exclusion. See
  [Dispatch fence and drain](docs/vnext/write-placement.md#dispatch-fence-and-drain).

- **Core placement: a committed activation closure excludes lineage advances (vNext
  [#139](https://github.com/brendankowitz/fhir-federation-service/issues/139); docs and XML only, writes still
  disabled).** This settles the question the #127 bullet above leaves open. The register records a recovery's
  `Closed` step only on authenticated evidence of a closure of the activation committed under exclusive F, and every
  ordinary unit holds shared F, so no lineage advance lands between a backend-dependent decision's register read and
  its COMMIT. That read is one bounded `CurrentAsync` read inside the unit, for dispatch authorization, holder
  completion and monotonic, physical and late-Applied resolution alike; `FindRecoveryAsync` is for recovery only,
  never for ordinary authorization. The register also requires, before `Excluded`, that the closure still holds and
  that SQL fencing, evidence-writer revocation, egress exclusion and backend drain are authenticated, and before
  `GenerationAdvanced`, in v1, authenticated completion of an authorized restore, replacement or route re-point after
  verified exclusion, with no authority for any of them outstanding; a witness mismatch alone never permits
  advancement, marker repair or reopening, and the shard keeps its closure, reservations and barriers; SQL opens
  only after the confirmed `Reopened`. A `Closed` step names the recovery it supersedes, or none when no recovery is
  open. Backend-dependent completion and resolution are now admissible by contract but stay
  unreachable until a provider meets the new **Lineage exclusion** obligations, and writes stay disabled. See
  [Lineage exclusion](docs/vnext/write-placement.md#lineage-exclusion).

- **Core placement: addendum 9 rulings carried in the #139 PR, catalog obligations for pending membership, doom,
  the counter after a restore, the commit refusal, pruned keys and the create pair's expected owner (vNext
  [#139](https://github.com/brendankowitz/fhir-federation-service/issues/139); docs and XML only).**
  Every read, standalone or enlisted, checks pending membership for every dependency it consumes, immutable
  assignments outside K included. Any failed catalog operation dooms its unit, including cancellation and failures
  between SQL execution and change registration. While the A3.3c refusal is in force, every catalog mutation, a
  compare-and-set included, records the effective-change refusal before any mutation SQL runs, and the unit rolls
  back without COMMIT whatever the outcome. Once A3.3c lifts it, a mutation decided at the locked read records after
  that decision and before the write, a loss decided there records nothing, and a compare-and-set known only at
  execution records only after a confirmed win taken from what was written (`OUTPUT` or a read-back, never a row
  count alone); an unconfirmed or ambiguous outcome dooms the unit. After a restore only the recovery
  identity, under closed F and exclusive C, sets the catalog counter to the fully accounted H, never decrements it,
  and keeps recovery closed when the counter is above H or H is below a verified watermark; the next mutation gets
  H+1. The catalog commit refusal stays until every enabled transition can bind, protect, seal, reopen and verify its
  replay facts, recovery from zero surviving SQL included. After authorization, reuse of an authenticated tombstoned
  (pruned) key returns `422` `invalid` with its own message, whatever the submitted fingerprint, without `Retry-After`,
  admission or dispatch, and never as a fingerprint mismatch; until authenticated tombstone reads exist, or if one does
  not verify, the answer is a payload-free `503`. The owner a create's reservation is given is provisional: at freeze,
  before evidence append, every newly reserved pair is matched bijectively to its create entry in the unit's winning
  `Claimed` binding and checked against the owner derived from that entry, and a missing, ambiguous or differing
  binding aborts the unit; a restore rebuilds pairs from the frozen sentinel map, never by grouping rows with equal
  owners, and create commits may not be enabled until this is implemented. A reservation owner names one create for
  this target. The pre-send check and the pair inventory count only admissions whose commit is confirmed, so durable
  evidence of an attempt excluded from the recovery cut needs no pair; that exclusion is not a rollback. See
  [Placement catalog contract](docs/vnext/write-placement.md#placement-catalog-contract-proposed) and
  [Provider obligations not yet demonstrated](docs/vnext/write-placement.md#provider-obligations-not-yet-demonstrated).

- **Core placement: addendum 10 rulings carried in the #139 PR, reconciliation under a Closed gate and absence that
  stays uncertain (vNext [#139](https://github.com/brendankowitz/fhir-federation-service/issues/139); docs and XML
  only).** In v1 an absent attempt row stays `Uncertain`: nothing proves an intact primary, so `ProvenRolledBack`
  stays unreachable, and being left out of the recovery cut is not a rollback and never authorises an ordinary
  restart. `ReconcileAsync` runs under a durable Closed gate, holding exclusive F per SQL batch only, and every batch
  validates the active recovery ID, activation, phase and `GateVersion`; no SQL lock spans the fence, the drain or
  inventory I/O. Suspected placement loss requires a fresh activation and an isolated fresh database name, while
  backend-only recovery with established placement continuity keeps the activation. See
  [Watermarks and lossy restore](docs/vnext/write-placement.md#watermarks-and-lossy-restore).

- **Core placement: the admission binding freezes the request's top-level interaction (vNext
  [#139](https://github.com/brendankowitz/fhir-federation-service/issues/139)).** `AdmissionBinding` takes a required
  `DispatchInteraction` (now public) and refuses a shape the interaction cannot have: a standalone update or delete
  binds one identity and no sentinel, a standalone create one identity and its sentinel, and a transaction one or
  more identities. An update binding is update-only, never an upsert. Monotonic resolution with
  `IfMatchUpdateApplied` now requires a standalone update, so a transaction holding a single update entry no longer
  passes as one; the restored state rechecks the frozen interaction. `LedgerRecord.Restore` takes the interaction from
  the stored kind by an ordinal match on `update` or `delete`, the only kinds a claim admits, and the SQL ledger's read
  reports any other stored kind as unavailable (`503`). `LedgerIntent.Create` refuses a binding whose interaction is
  not the claimed kind, through the same mapping, so no claim can read back as another interaction. Because the
  restored binding must have that interaction's shape, a stored update or delete row carrying more than one identity
  now reads as a payload-free `503`; this is intended, as no claim can write one. Writes stay disabled. See
  [Capability status](docs/vnext/write-placement.md#capability-status).

### Changed

- **Core ledger: claim facts gain a `placements` list, in place in format v1 (#164).** `ClaimFacts` now holds, after the
  expectations and before the replay-fact image, a counted list of placement facts. Each fact starts with a one-byte
  tag. The only tag defined is `CreatePair` (1): the entry (u32, big-endian), the reservation sentinel (canonical ASCII)
  and the placement key (its canonical bytes), each one framed field. A create claims exactly one `CreatePair`, for an
  entry whose expectation is absent and whose identity the key names. A create names exactly one entry; references are
  later positions of that entry. An update or delete claims none. The decoder
  refuses any other tag, count or entry as malformed. Tag 2 is reserved for `Register` (an identity already on the
  shard, census) and tag 3 for `ReserveExplicit` (an import chunk's explicit id); both are refused until their codecs
  exist (#169).
  `ClaimFacts.FormatVersion` stays 1 and the associated-data label `Ignixa.Federation/claimFacts/v1` is unchanged: the
  layout changed in place because evidence format v1 is not frozen: no create claim was ever sealed (the ledger
  refused creates), but an update or delete claim's payload sealed before this change no longer decodes, so reading or
  rebuilding that claim is `503`. Discard pre-release ledger evidence and SQL rather than carry it across. The
  constructor takes the list as a new last parameter (breaking; only tests call it). The placement key can name a
  resource such as a patient (`Patient/123`). It is held only inside the sealed, encrypted claim facts payload, which
  links that patient to the created resource in evidence we keep, so the erasure profile covers it (#157).
  `LedgerIntent.Create` now admits the interaction kind `create` and requires the binding's sentinel to be the
  placement's, and `ClaimEvidence.Rebuild` refuses a claim with placements (`503`): rebuilding a create from evidence
  alone is #164's next part. See [Claim facts](docs/vnext/write-placement.md#claim-facts).
- **Placement: the freeze-time create match compares the whole pair (#164).** `CreatePairs.MatchAtFreeze` takes the
  unit's winning `LedgerIntent`s instead of their admission bindings, and each reserved pair must equal, in target,
  shard alias, sentinel, placement key, placement epoch and owner, the pair its claim facts' `CreatePair` names
  (`CreateEvidence.PairsOf`). It matched sentinel and owner only before. A reservation under another epoch, or for
  another key, is now refused at freeze (`503`). `SqlPlacementCatalog` derives a create's lock keys, keyed ids and
  genesis records through Core's `CreateEvidence` instead of inline copies; the rows and records it writes are
  unchanged.
- **Placement ledger: a single standalone create can be claimed (#164).** `SqlMutationLedger` now admits a claim whose
  binding's frozen interaction is create, as well as update and delete. The create's claim facts carry its one
  `CreatePair` in the `placements` list added in place to claim facts format v1 (above), so evidence sealed before
  that change does not decode. A transaction, which may create more than one resource, is still refused before any SQL
  (#170). Nothing with a create commits yet. A unit that does not reserve exactly the pair its claim names is refused
  at the freeze-time match, before anything is appended. One that does has a catalog change: it appends its evidence
  and inserts its attempt, allocating its catalog range, and the catalog commit refusal then refuses it just before
  COMMIT, leaving its appended records and manifest as noncanonical orphans. Both roll back with `503`, leave no SQL row
  and consume no catalog version.
- **Placement: the facts of transitions after genesis are pinned, contract only (#168).**
  [Write placement](docs/vnext/write-placement.md#replay-facts) pins, as a contract only (not implemented), the
  plaintext facts each placement transition after genesis must carry: `Committed` names its create proof's ledger
  receipt and origin activation, `Retired` its delete proof, `Quarantined` its census evidence, and
  `QuarantineCleared` its operator, attestation and a required `resultingState`. Identity, key, epoch and owner are
  bound through the chain back to the genesis rather than sealed again. Today every such transition still seals no
  facts, and the catalog commit refusal refuses any unit that makes one.
- **Core ledger: `IMutationLedger.ReadAsync` reads by frame (breaking; only tests call it).** It takes the stable
  caller, interaction kind and idempotency token instead of L; the store derives L and the frame's ledger lock with its
  own configured federation and key protector, as a claim does. `SqlMutationLedger` now takes the `SqlPlacementUnits` it
  reads through (instead of a connection string): a read opens through their one open-and-fence path, so it holds F with
  every check F makes (a wrong activation or database, a closed gate or a missing activation row is 503 with nothing
  read), then takes that lock shared, in a short read transaction released before any evidence read, so a replay waits
  for a claim in flight instead of reading it as absent. Each wait is bounded by the units' lock timeout and ends in
  503. The standalone read never decides an admission, which happens under F and K.
- **A continuation store outage keeps the replica ready (#132).** With stock Redis paging configured, a Redis outage now
  makes `continuation-redis` Degraded instead of Unhealthy, so `/health/ready` stays 200: reads and searches whose
  links fit inline keep working, and only creating or following a cached link answers 503 `transient`. There is no
  setting to restore the old behaviour. `FederationContinuationStoreDown` now fires on anything short of healthy, so the
  outage still pages, and `FederationReplicaDegraded` no longer raises a second ticket for this check. Load the updated
  `FederationContinuationStoreDown` and `FederationReplicaDegraded` rules before upgrading any replica: with the old
  rules an upgraded replica's store outage pages nothing, and the new ones also match older replicas. Readiness alone no longer shows that a
  replica can reach Redis (for example after a password rotation): check `continuation-redis` itself.

### Fixed

- **A hung key ring share no longer holds up the whole check (#176).** Every call a check makes to the ring (its marker,
  the exposure scan, the write check, reading its keys, its lock, a key revoked or created, expiring Data Protection's
  cached ring, each probe) waits at most 10 s, within 30 s for the check's ring work; reading the keys may use all of the
  30 s left, so a slow but working share is still read. A call that overruns is left running and the check ends as in a
  ring outage, naming the call: the loaded key and any lag stand (Degraded, then not ready once the key expires), and the
  revocation record is still read and written every check, so a peer's recorded revocation is refused within a check and
  a revocation seen before the hang is recorded. No other ring call is made while one is outstanding; one replacement after
  10 minutes, never more than two outstanding. A ring read that hangs part-way still has every revocation it found refused
  and recorded; nothing else of it is used. Releasing the ring lock is bounded too, and after a stall or failure under the
  lock it is released in the background without waiting; an exposure scan startup gave up on counts towards the two
  outstanding calls. Each read of the ring's keys (at most 4 per check) gets a fresh 30 s budget, shared with the small calls
  after it, and only the time spent waiting for ring calls is spent from a budget; the record's read and writes and the
  settle wait for Data Protection to load a new key are outside it. A check thus waits at most 150 s for ring calls (30 s
  before the first key read, 4 x 30 s after), plus 5 s of settle wait and the record's own 5-second bounds. A call's limit
  includes its wait for a thread-pool thread: a badly starved replica can end a check as an outage, stays ready while its key
  is valid, and recovers at the next check. A probe's key id reaches the check as
  soon as its Protect returns, so a hung Unprotect still reports a lag. A write held back by this replica's own outstanding
  call names that call in health, not the lock, and counts as no lock miss. Without a revocation record, a failed or hung
  read's revocations are still refused until the next whole read. A revocation record read now reads every entry's name before any file, so one
  that hangs at a file still has every name's key refused within the check, and what else it found is taken in when it
  returns late (never as a clean read); a problem it finds counts once, when first seen. A revoke-all a stuck ring read
  showed dated beyond the clock stays transient however often the read is taken in again. Entries written while a record
  read is stuck are seen once it returns or is replaced. A write that hangs under the ring lock keeps the lock until it returns. A ring
  read that revokes the key Data Protection serves makes the replica not ready before any write under the lock.
- **Background loops end quietly when the host stops (#106).** Since .NET 10 a background service's loop runs on the
  thread pool, so a failure can reach it after shutdown has begun. Once stopping is requested, any failure now ends the
  capability publication worker, the shard capability refresher, the shard startup probes, the caller-signing worker and
  the continuation key ring successfully; before, a failure the loop did not expect then (or, for the key ring and the
  startup probes, the cancellation itself) faulted or cancelled the service, and the host's stop reported it. A failure
  while running is unchanged. The caller-signing worker also treats a backchannel the container has already disposed as
  a failed refresh rather than a fault, and no longer disposes a backchannel the host supplied when its loop ends, and
  the key ring records a failed cycle even once the container is disposed.
- **Placement SQL: foreign units, command timeouts and read cleanup (#154).** A ledger claim refuses a unit its own
  placement units did not open (`ArgumentException`, unit not doomed). The units' session-settings and `XACT_STATE`
  commands and the encryption counter's reserve now set their own command timeouts, so `Command Timeout=0` in a
  connection string never applies to them. The ledger read's transaction and connection cleanup runs inside
  `PlacementSqlBoundary`, and the read derives every key from its frame before any SQL and opens the sealed facts only
  after releasing F and K, so no protector call runs under them. A unit's own settle-before-any-write signal no longer
  dooms the unit when a ledger claim or an enlisted catalog operation meets it, so the unit keeps repeating it, its
  commit included.
- **Ledger claim-facts follow-ups (#118).** The ClaimFacts record carries the common ledger facts (fingerprint,
  caller-scope hash, grant digest, interaction kind), so a writer can adopt it on 412. `ClaimExpectation` no longer
  prints its version id. A unit's K lock refuses a missing `sp_getapplock` result instead of reading it as acquired. A
  claim derives its locks inside the scope that dooms the unit and maps failures, so a key provider cancelling itself is
  503. `PlacementTimeouts` is described as bounding the lock, evidence and refill timeouts.
- **The caller-signing worker never touches a disposed container.** Its refresh loop runs on the thread pool and read
  its backchannel settings, and since #133 its meter, from the service container, so a loop that first ran after the host
  had been disposed failed with "Cannot access a disposed object" and was logged as a failed background service. It now
  takes both while the host starts it, and a loop cancelled by the host stopping ends quietly. (Found while investigating
  #140, which this does not close: the refusal reported there happens before this worker starts.)

### Upgrade notes

Configuration hardening (#77). Each item below is a deliberate change: a configuration that used to start now fails
startup with the path-only message shown, which never echoes a value. Fix the configuration as described.

- **Unknown `Auth` field.** Used to start, ignoring the field (for example a `Comment`). Now fails:
  `Federation:Shards:{n}:Auth: must hold only Type, Resource, ClientId, TenantId and SecretName.` Remove the field. With
  writes enabled the same applies to `WriteAuth`; with writes disabled `WriteAuth` is still not read.
- **`Auth` field written as `null`, `""`, whitespace, `{}` or `[]`.** Used to start, reading the field as unset; a
  `null` or blank `ClientId` silently selected the host's system-assigned managed identity. Now fails:
  `Federation:Shards:{n}:Auth:{Field}: must be a single non-blank value; omit it to leave it unset.` Omit the field to
  leave it unset, or give it a value. This is checked by the catalog backend's reader and by the settings copy a
  seeded host binds.
- **`Auth` written as `null` or `{}` on a host that starts cold without the catalog backend.** Used to start, failing
  only when a view was prepared. Now fails at startup: `Federation:Shards:{n}:Auth: must be an object holding the
  credential's settings.` Write `Auth` as an object with its settings. (Every other non-object `Auth` already failed
  startup and now reports this message.)
- **`Federation:Host:Roles` of another shape.** Used to start in these cases, either granting nothing or granting from a
  misread shape: `Roles` written as a single value, `""`, `[]`, `null` or `{}`; an array of type arrays (`[["Patient"]]`,
  which granted a role named `0`) or any role name of digits only; a role written as an object with named keys
  instead of an array; and, from providers with flat keys, a value alongside nested settings at `Roles`, a role or a
  type entry, or a type index that is not ASCII digits. Now fails: `Federation:Host:Roles is missing or invalid.` Write
  `Roles` as an object of role names, each an array of resource types. An absent `Roles` still starts and grants
  nothing.
- **A layered override that clears a grant or credential section.** With several configuration sources (for example
  `appsettings.json` plus `appsettings.Production.json`, or a file plus App Configuration), a higher-priority source that
  sets `Federation:Host:Roles`, `Federation:Host:WriteRoles`, `Federation:Shards:{n}:Auth` or
  `Federation:Shards:{n}:WriteAuth` itself to `null`, `""` or `[]` used to start with the lower source's grants or
  credential still in force. The override now wins and fails startup with the section's message:
  `Federation:Host:Roles is missing or invalid.`, `Federation:Host:WriteRoles is missing or invalid.` (writes enabled),
  or `Federation:Shards:{n}:Auth: must be an object holding the credential's settings.` (`WriteAuth`: "write
  credential's", writes enabled). To replace a section, give the override its own settings; to remove grants, remove
  `Roles` from every source. An override with settings of its own still merges as before, but never revives settings
  from below a clear: a clear in a middle source fails the same way even when a source above it supplies settings. The
  rule applies at every node under these sections, not only the section: a higher-priority `null`, `""` or `[]` at a role
  (for example `Federation__Host__Roles__Reader` over an inherited `Reader__0=Patient`), a type entry or a credential
  field fails startup the same way instead of keeping the inherited grant or setting. A source that supplies children
  at such a node above a source that sets it to a value, above a source with children there, fails startup with the
  node's message whatever that value is (a valid-looking client id included), instead of starting with it.
  The stock host applies this rule to the catalog backend's `Auth` too. A host that registers the catalog backend itself
  through `AddPrototypeShardBackend(IServiceCollection, IConfigurationSection)` gets merged values: a section does not
  expose its sources, so that overload cannot see a higher-priority clear, and such a host must handle provider-aware
  clearing itself (for example by not clearing credentials in an override).
- **Repeated type index in a role.** `Roles` or `WriteRoles` entries whose indexes are the same number, such as
  `Federation__Host__Roles__Reader__1=Patient` and `Federation__Host__Roles__Reader__01=Observation`, used to start, with
  the two in an unstable order. Now fails: `Federation:Host:Roles is missing or invalid.` (or `WriteRoles`). Give each
  type a distinct index.
- **A configuration reload while the host starts.** Used to start with the read host, the shard rows and credentials, the
  catalog transport's `Timeouts:BackendCall` and `Limits:MaxResponseBytes`, or the stock Redis
  `Tokens:MaxInlineTokenBytes` taken from one configuration and the rest of the settings from a later one; with writes
  disabled, a catalog transport could even read a shard as a different identity from the one the settings named. The
  security settings (`Federation:Host`, `Federation:Writes:Enabled` and every `Federation:Shards` row) are now captured
  once, when search is composed, and everything is built from that capture. They are read again during startup
  validation, before the server accepts any request, and a change to any of them since the capture (a reload, or a
  configuration source added after composition) now fails:
  `<path> changed during startup; restart the host once its configuration is stable.` for `Federation:Host`,
  `Federation:Writes:Enabled` or `Federation:Shards`. The catalog transport's `Timeouts:BackendCall` and
  `Limits:MaxResponseBytes` and the stock Redis `Tokens:MaxInlineTokenBytes` fail the same way
  (`Federation:Timeouts:BackendCall`, `Federation:Limits:MaxResponseBytes`, `Federation:Tokens:MaxInlineTokenBytes`),
  and since #95 they are compared again during startup validation, however early the settings copy was resolved (the
  request pipeline resolves it), so a change to them in between also fails startup, including a defaulted limit reloaded
  into an object (a child such as `Federation:Limits:MaxResponseBytes:Nested` appearing), which now fails with the
  limit's own path instead of being bound as the default. The security settings and those limits are read again in one
  reload-token window and retried together, so a reload of a grant or credential signalled while the limits are read
  fails startup instead of leaving the earlier grants or credentials in force. Only the limits the host captured are read
  again: a host without the stock Redis continuations no longer rereads `Tokens:MaxInlineTokenBytes`, and a host without
  the catalog transport no longer rereads the other two, so a change to one of them no longer fails startup. Stop the
  reload churn and restart.
- **Repeated shard indexes** (#95). Two `Federation:Shards` keys naming one index (`0` and `00`) used to be refused only
  with writes enabled or by the catalog transport; with writes off on another host, both rows were bound as two shards.
  They now fail startup with `Federation:Shards: must not repeat an index.` in both write modes, before the list is bound
  or a host-supplied registry is resolved. Fix: give each row its own index.
- **Policy failures before a host-supplied registry** (#95). An invalid policy setting (such as
  `Federation:Limits:MaxPageSize` above its maximum) is now reported before a registered `ShardRegistry` is resolved,
  and the registry is not resolved at all, so its factory can neither mask the policy's path-only message nor run first.
  The same holds for a captured limit that changed before the settings copy was taken: its `… changed during startup`
  message is reported and the registry is not resolved.
- **Startup validation is the freeze point.** The settings captured and checked when startup validation succeeds are
  what the host serves. Any later change, even one made before the first request, changes nothing for `Federation:Host`
  (including `Roles` and `WriteRoles`), `Federation:Writes:Enabled` or any `Federation:Shards` row, or for any other
  setting the copy holds: restart the host to apply it.
- **Trust boundary.** These checks cover the settings the stock host reads. Code that registers its own read transport
  (its own `ShardRegistry` or `IShardClientFactory`) or publishes its own capability views is trusted: it controls the
  credentials it reads with. The host still requires, with writes on or off, a registered registry to describe exactly the
  configured shards read as the same principals, and every view to read each shard as the principal its configured
  `Auth` names (with writes enabled, each view's read credentials are also checked against `WriteAuth`), but it cannot
  see how such code acquires or uses credentials.
- **A custom read transport or view that reads a shard as another principal** (#95). Used to start with writes disabled:
  only with writes enabled was a registered `ShardRegistry` compared with `Federation:Shards`, and a view's read
  credentials compared with `WriteAuth`. Now, with writes on or off, a registered registry that does not describe the
  configured shards read as the same principals fails startup with `Federation:Shards does not match the shards of the
  registered read transport, which was built from other settings.`, before any owner call or credential use; and a view
  (seeded, published or admitted) that reads a shard as a different principal from the shard's configured `Auth` is
  refused with `Federation:Shards: the view reads a shard as a different principal from the shard's configured Auth.` (at
  startup the host fails to start; later the serving view keeps serving). The same principal under another audience is
  accepted. Read as the same principal means: both system-assigned managed identity; the same user-assigned client id;
  or, for client credentials, the same client id in the same tenant (a tenant named by GUID in one place and by domain
  in the other is treated as different and refused), because a multitenant app is a different service principal in
  each tenant. Who: hosts that register their own `ShardRegistry` or publish their own views. Fix: build them from the
  configured shards and credentials.
- **A host-supplied registry factory now runs at startup** (#95). A registered `ShardRegistry` is resolved during startup
  validation to compare it with `Federation:Shards`, so a factory that throws, or that needs services only available
  later, now stops the host instead of failing on first use. This also applies when the container cannot say whether a
  `ShardRegistry` is registered (no `IServiceProviderIsService`): the configured shard rows get the checks that need no
  profile, then the container is asked and only a registry it returns is compared. A cold host with no shards starts as
  before; one with shard rows that fail those checks now fails startup even if it registers no registry, because the
  container cannot say so without running a factory. The message names the row and setting and says why, for example
  `Federation:Shards:0:Profile: must name a supplied backend profile (checked at startup because the service container
  cannot report whether a read transport is registered).` This applies only to a container without
  `IServiceProviderIsService`; every v1 shape still starts on the stock host and any container that implements it, either
  as a service or on the provider itself. Fix:
  correct the named setting, or use such a container.
- **A custom read transport with an invalid shard** (#95). With a host-supplied `ShardRegistry` registered, a shard that
  fails a check needing no backend profile (an over-long id, a malformed base URL or alias, an unsupported credential
  type) used to reach the registry's factory, which could fail first with its own error, or be reported as
  `Federation:Shards does not match the shards of the registered read transport ...`. The factory is now not resolved:
  startup fails with the shard's own path-only message. An omitted or blank `Profile` is one of these checks
  (`Federation:Shards:{n}:Profile: must name a supplied backend profile.`); that the profile exists is still checked
  after the factory runs. A section overlay under a shard row whose key is not a decimal
  index now fails with the shard-list message, which never echoes the key, instead of the overlay message naming it.
- **Nested configuration.** A configuration added as a source (`AddConfiguration`) used to be read as one merged source,
  so a clear inside it (`null`, `""` or `[]`) could leave a lower grant or credential in force. A nested configuration
  root is now expanded into its own sources, in their own order and recursively, and the clear wins as for any other
  source; an explicit `null` at a leaf in it (such as `Auth:ClientId: null`) wins over a lower value instead of reading
  as absent.
- **Grants or credentials from a section overlay.** Shape: `AddConfiguration(otherConfiguration.GetSection(...))`, a
  configuration source over a section rather than a root, supplying anything at or below `Federation:Host:Roles`,
  `Federation:Host:WriteRoles`, `Federation:Shards:{n}:Auth` or `Federation:Shards:{n}:WriteAuth` (a value, `null`, an
  empty value or an empty parent marker). Who: custom hosts that compose configuration with `AddConfiguration` over a
  section; the stock host, image and compose file do not. Used to start, with any clear inside the overlay ignored. Now
  fails: `<path>: grants and credentials must come from a root or directly added configuration source, not a section
  overlay (AddConfiguration over a section); add them directly or chain the root instead.` Fix: add those settings
  directly, or `AddConfiguration` the root instead of a section. Overlays elsewhere in configuration still work, and with
  writes disabled `WriteRoles` and `WriteAuth` are not read, so an overlay supplying only them still starts.
- **Public API.** The `AddPrototypeShardBackend(IServiceCollection, IConfigurationRoot)` overload added earlier in this
  release is removed; the stock host registers the catalog backend from its security capture. The
  `AddPrototypeShardBackend(IServiceCollection, IConfigurationSection)` overload reads merged values once.
- **Unread shard fields in the catalog backend's section reader.** `AddPrototypeShardBackend(IServiceCollection,
  IConfigurationSection)` records a shard row field it does not use (anything other than `Id`, `Alias`, `BaseUrl`,
  `Profile`, `Auth`, `LinkBaseAliases` and `WireLimits`, including `WriteAuth`) by presence alone and never reads it, so
  a source that fails on such a field no longer stops registration. Every `Auth` field is still read and checked. The
  reader also captures the shard rows only when the section's reload token did not fire during the capture, retrying
  up to three times: a reload in between used to be able to mix two generations' credential fields (the old fields with
  a new `Resource`, selecting a system-assigned identity). A section that keeps reloading now refuses registration with
  `Federation:Shards changed while it was being read; register the backend once its configuration is stable.` A source
  that changes without signalling its reload token is not detected.
- **Write-only settings with writes disabled.** With `Federation:Writes:Enabled` off, `Federation:Host:WriteRoles` and
  each shard's `WriteAuth` are now recorded only as present and never read. No shape error fired for them with writes
  off before either, so none is lost; but a configuration source that failed, or kept signalling reloads, when they were
  read used to fail startup, and now does not. With writes enabled they are read and checked as before.
- **`POST [type]/_search` with a quoted charset.** `Content-Type: application/x-www-form-urlencoded; charset="utf-8"`
  used to be refused with 415 and is now accepted like `charset=utf-8`. Any other charset is still 415.

## [1.0.0] - Unreleased

The first release: one read-only FHIR R4 search endpoint in front of several FHIR servers (shards). It keeps each
result's owning shard, refuses rather than returns a partial answer, and admits a search shape only when every shard
has proved it can answer it.

### Added

- **Foundation.** .NET 11 solution, shard registry contract (`Id`, `Alias`, `BaseUrl`, `Profile`, `Auth`,
  `LinkBaseAliases`), resource identity types, options validation, health endpoints, telemetry, and CI (#4).
  `Federation:Version` selects the FHIR release through a version-neutral search specification; R4 is the only
  certified release (#22).
- **Search planning in Core.** In-memory R4 planner, parameter classifier and rewriter, and reference classifier (#10,
  #12).
- **Execution in Core.**
  - Unsorted primary page executor (#9).
  - Sorted `_lastUpdated` page executor (#16).
  - Exact federated count (#14).
  - Forward `_include` after the page cut, with a request-size check before fetch (#13, #31).
  - Depth-one distributed reverse chains (`_has`) (#15).
  - Distributed forward chains and `_revinclude` pages (#18).
- **HTTP API.** Authenticated read-only FHIR R4 search (GET and form POST), `/metadata`, owner-qualified reads, and
  inline continuation tokens (#17). FHIR `OperationOutcome` responses for unsupported interactions (#37). The
  `/metadata` CapabilityStatement's `software` names `Ignixa Federation` and the host's release version, without any `+` build metadata. Over HTTP:
  - certified `_lastUpdated` sorts (#35);
  - distributed forward chains and the default reverse-include resolver (#36, #38);
  - certified forward `_include` (#40);
  - certified paged totals (#42);
  - passthrough depth-one `_has`, including repeats of the same `_has` (#44, #45).
- **Continuations.** Cache-backed HTTP continuations when a shared store is registered (#39), and opt-in shared Redis
  paging (#41). Unsorted continuations whose owner profile changed in place are refused (#47).
- **Verified HTTPS shard backend.** Shard configuration, managed-identity and client-credential authentication, and
  strict-handling probes (#19). The call deadline is judged by elapsed time, not timer delivery (#32).
- **Prototype catalog backend.** The stock host wires the shard backend under opt-in
  `Federation:Backend:Mode=PrototypeCatalog`, admitting owners only against pinned prototype profiles (#33).
  - Patient `name` search (#48).
  - `Observation.subject:Patient` reference paths (`_revinclude` and the distributed forward chain), certified by
    witnessed collisions on every owner (#58).
  - Token OR lists of at most three alternatives, which restore `_include` and the distributed `_has` (#62).
  - Include declarations: each owner must explicitly declare the typed `Observation:subject:Patient` or the untyped
    `Observation:subject` include, which qualifies for the typed one; a wildcard (`*`, `Observation:*`) never does.
    Both pinned images declare the untyped form, so the stock prototype certifies token OR lists of up to three values,
    `_include` and `_has` on them, and the CI container oracle's reference scenario certifies at N=3 on real
    containers (#67).
  - Image pins for the published Ignixa and Microsoft FHIR Server images, alongside the source-build pins (#65).
- **Sample client** for federated search, with a developer guide and collision walkthrough (#8, #11).
- **Differential testing.**
  - Oracle fixtures and an observed-page comparator (#5, #7).
  - Native reference and token seeds with receipts (#60, #66).
  - A CI differential oracle that runs the stock gateway against real Microsoft FHIR Server and Ignixa containers
    (#65).
  - Hardened timing-sensitive tests and rig teardown (#63).
- **Documentation.**
  - The design spec (#1) and the vNext proposals for writes, bulk jobs and rebalancing (#3).
  - The README (#20).
  - The documentation site (#21, #23, #30).
  - Measured all-shard search success and latency (#43).
  - Paging drain guidance (#46).
  - Sample client wording (#34), and a client guide walkthrough of included and chained results on two native owners
    (#61).
- **Release.** A release image workflow that builds `ghcr.io/brendankowitz/fhir-federation-service` on pull requests
  and publishes it, with provenance and an SBOM, only from this repository's `v<version>` tag, pushed or manually
  dispatched with the same version, where `version` is the stable version `Directory.Build.props` builds. Releases
  publish one at a time, and `:X.Y` and `:latest` move only to a version at least the highest `v*` tag and what they
  point at in the registry. A release tag fixes the image's build inputs: both .NET base images are pinned by digest,
  and the shipped projects restore in locked mode from committed `packages.lock.json` files. Byte-for-byte identical
  image digests across rebuilds (which also carry provenance and an SBOM) are not verified.
  When a release run is repeated, it reuses an already published `:X.Y.Z` only after checking it first. The check
  reads the registry directly, by digest, within size limits, and verifies each manifest and blob against its digest.
  It also requires the SPDX 2.3 document fields. A pull request's dry run must show that the check accepts the real
  build and refuses altered copies of it (#70).
- **Metrics and alerts.** Instruments for shard calls, latency and breaker state, requests by route, status and issue
  code, budgets, paging and readiness (healthy, degraded or unhealthy, overall and per check), with labels from closed
  sets only. OTLP export of metrics only, off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set, with no exemplars and only
  the service name, version and instance id as resource attributes; an unreachable collector never delays startup,
  readiness or a request, and shutdown waits about 5 s for it. Prometheus alert rules with `promtool` unit tests in CI, and a runbook in
  [Observability](docs/site/observability.md). New packages: `OpenTelemetry.Extensions.Hosting` 1.22.0 and
  `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.22.0.

### Security

- **Behavior change:** caller admission limits are enabled by default. Searches, continuation pages, proxied reads and, when
  writes are enabled, qualified writes (`POST`, `PUT`, `DELETE`) share 1,200 requests/minute, burst 100 and four concurrent requests per principal per replica. Each replica admits 16
  concurrent requests overall. Previously successful unpaced workloads may receive 429 or 503. Honor `Retry-After`,
  otherwise use bounded backoff with jitter, and retry the same `next` URL. A refusal does not consume the continuation
  or extend its lifetime. Clients sharing a service principal share its budget. Review and tune
  `Federation:Limits:Callers` before deployment. The principal is the issuer plus the token's `oid`, or `sub`; a token
  with neither is refused with 403. Over a principal limit the gateway answers 429 `throttled` (with `Retry-After` for
  the rate limit); a full replica answers 503 `transient`. Limits are per replica and in memory, and the counter
  `federation.caller.rejections` reports refusals by reason. A replica tracks at most 10,000 principals; a new principal beyond that
  gets 503 `transient` (reason `principal_capacity`). A proxied read needs only the admission key, so it now gets 403 for a
  token with a repeated or blank `oid`, or with no `oid` and a blank `sub`; client-identifier claims and a `sub` beside a
  valid `oid` are not checked for a read. Search keeps its v1 claim requirements. Admission follows authentication and the
  caller's grant for the route's resource type; a search with a chain or `_has` through a type the caller may not read is
  refused after admission, so it spends a token and gets 403 within the limits, or 429 or 503 beyond them. A write is admitted after authentication and its write grant and before its
  body is read, keyed as a read is; a refused write's body is not read. One request is still not one unit of work for
  future bundles or import. A response that holds a caller's permits must be taken within one more
  `Federation:Timeouts:Request` period after it starts, or the connection (or HTTP/2 stream) is aborted: very slow
  downloads are now cut off. This mitigates, but does not eliminate, M-1.

- Whole-product v1 audit ([docs/security/v1-audit.md](docs/security/v1-audit.md)): no Critical or High findings. The
  Medium finding M-1 (one caller can open a shard's shared circuit breaker) is partly fixed: a probe that proves
  nothing no longer holds the circuit open. The initial trip is an accepted v1 risk, listed under Known limitations
  (#64).
- `Microsoft.Bcl.Cryptography` pinned to 10.0.16 for GHSA-jhxf-6qff-p2jg (#59).
- The gateway never writes to a shard. Backend credentials go only to their own shard, redirects are not followed, and
  attribution comes from the registry entry for the shard that answered, never from `fullUrl` or resource content
  (#17, #19).

### Known limitations

These are documented in the [search support](docs/site/status.md), [limits](docs/site/limits.md) and
[security](docs/site/security.md) guides and the [v1 security audit](docs/security/v1-audit.md).

- **Shared circuit breaker (M-1, mitigated, not eliminated).** Each shard has one circuit breaker shared by every
  caller. One authorized caller can trip it with timeouts or 429s, and other callers then get 503 for that shard until
  a recovery probe succeeds. The built-in caller admission limits bound how much load one principal can generate, but a
  caller within its limits can still trip a breaker. The limits are per replica and reset on restart.
- **Token OR lists are capped at three alternatives.** Where the catalog certifies token OR lists, a list of four or
  more alternatives (a client predicate, a chain terminal or a `_has` terminal) gets 400 `too-costly` with no owner call.
  Where it does not (an owner without a qualifying include declaration, below, or without a complete token witness
  set), every token list of two or more values gets 400 `not-supported`; a single value is always sent. Where the reference paths are certified, reference lookups have the
  same bound: a `_revinclude` page with more than 3 matches, or a distributed forward chain with more than 3 witnesses,
  gets 400 `too-costly`, so use `_count` of 3 or less with `_revinclude`.
- **Chains are depth one.** One distributed forward hop, which cannot be combined with another chain, include, sort,
  count or paged total. `_has` is depth one. Deeper chains are not supported.
- **Read-only.** Recognized writes return 405 with `Allow`. A batch or transaction posted to the base, system-level
  search, shard-scoped search, history, vread and `$` operations return 501. No shard is contacted for any of them.
- **FHIR R4 and JSON only.**
  - *Response format:* responses are always `application/fhir+json`, chosen only by `_format`; the `Accept` header is not
    consulted. On search, read and `/metadata`, `_format` must be `json`, `application/json` or `application/fhir+json`,
    and any other value (such as `xml`) gets 415.
  - *Search form body:* `POST /[type]/_search` must send `Content-Type: application/x-www-form-urlencoded`, with no
    parameter other than `charset=utf-8`, or it gets 415. The body must also be valid UTF-8 (otherwise 400) and at most
    32 KiB (otherwise 413).
  - Wildcard and `:iterate` includes, `_elements` and non-count `_summary` are not supported, and unsupported parameters
    are never forwarded as best effort.
- **Sorting and totals.** Only `_lastUpdated` sorts, and only when every shard profile certifies stable order. A paged
  total is served only on an ordinary unsorted search and is not a snapshot. The pinned prototype profiles certify
  neither, so the stock catalog host refuses both with 400.
- **The stock backend is an opt-in prototype.** The shard backend is registered only under
  `Federation:Backend:Mode=PrototypeCatalog`, and owners are admitted only against the pinned prototype profiles
  (Ignixa `2f07ac8` and Microsoft FHIR Server `release/5.2.84`, as source builds or their published images). It is not
  a certified production backend.
- **Admission is all or nothing.** One shard that fails a probe leaves the whole federation cold (searches get 503).
  Reference paths are certified only for `Observation.subject:Patient`, and witnesses are read from at most the first
  64 Patients and 64 Observations of each owner.
- **Include declarations must be explicit.** An owner that declares only a wildcard include (`*` or `Observation:*`),
  rather than the typed or untyped `Observation:subject` one, keeps the host at the reference view: token lists,
  `_include` and `_has` get 400 `not-supported`.
- **Deployment.** The release workflow targets only linux/amd64; no 1.0.0 image has been published. The container
  serves plain HTTP on port 8080, so terminate TLS at ingress. Only the release image is
  pinned: the Compose placeholder shards use the `busybox:stable` tag, and the test projects have no lock files. The
  stock host does not configure Data Protection key persistence; operators must persist and protect the key ring
  shared by replicas.
- **Credentials.** The container runs use synthetic shard credentials with shard authorization disabled, so stock Azure
  credential acquisition (managed identity or client credentials) is not verified against a live identity provider.
- **Capacity.** The 16- and 50-shard measurements use synthetic loopback owners. They are not capacity targets and do
  not cover native backends, cold starts, large-result paging, chains or includes.

[1.0.0]: https://github.com/brendankowitz/fhir-federation-service/releases/tag/v1.0.0
