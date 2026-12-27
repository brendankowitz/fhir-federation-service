# Changelog

All notable changes to Ignixa Federation are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The version is set once, in
[`Directory.Build.props`](Directory.Build.props); every assembly and the release image report it.

## [Unreleased]

### Added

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
  but they are compared only when the settings copy is created, which can be before startup validation (the request
  pipeline resolves it): a change to them in between is not yet detected (#95). Stop the reload churn and restart.
- **Startup validation is the freeze point.** The settings captured and checked when startup validation succeeds are
  what the host serves. Any later change, even one made before the first request, changes nothing for `Federation:Host`
  (including `Roles` and `WriteRoles`), `Federation:Writes:Enabled` or any `Federation:Shards` row, or for any other
  setting the copy holds: restart the host to apply it.
- **Trust boundary.** These checks cover the settings the stock host reads. Code that registers its own read transport
  (its own `ShardRegistry` or `IShardClientFactory`) or publishes its own capability views is trusted: it controls the
  credentials it reads with. With writes enabled, the host still requires a registered registry to describe exactly the
  configured shards, read as the same principals, and checks each view's read credentials against `WriteAuth` before
  installing it, but it cannot see how such code acquires or uses credentials.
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
  a source that fails on such a field no longer stops registration. Every `Auth` field is still read and checked.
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
