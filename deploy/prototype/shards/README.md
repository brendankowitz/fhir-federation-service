# Native prototype shards

One foreground command starts two **stock, unmodified** FHIR R4 servers natively on Windows, loads the
committed collision corpus (`test/fixtures/federation-oracle/seeds/collision/{east,west}.json`) and then the
reference supplement (`test/fixtures/federation-oracle/seeds/reference/{east,west}.json`, see
[Reference supplement](#reference-supplement)), and prints their real base URLs:

| Shard | Server                          | Database                                              |
|-------|---------------------------------|-------------------------------------------------------|
| east  | stock Ignixa R4 (`Ignixa.Web`)  | private LocalDB instance, catalog `Prototype_east`    |
| west  | stock Microsoft FHIR Server R4  | fresh GUID-named catalog on the local SQL Developer instance |

This is a prototype aid for exercising the federation service against two real engines. It is **not** a
deployment, and it makes **no statement about any container image**.

## Prerequisites

- Windows, Python 3 (tested with 3.12), `sqlcmd` and `SqlLocalDB` on `PATH`, the Windows `curl.exe` in `System32`.
- A local SQL Server 2025-class **Developer** edition instance with vector support, reachable over shared memory
  (`lpc:localhost`), with your Windows login allowed to create and drop databases. The pinned Microsoft schema
  (migration 119) creates `vector(1536)` columns; the launcher does not infer a version number, it probes the type.
- A `dotnet.exe` with the runtimes both hosts need (.NET 10 and .NET 11 runtimes).
- A development HTTPS certificate trusted for your user (`dotnet dev-certs https --trust`).
- Built stock artifacts (you build them; this folder does not):
  - Ignixa: `brendankowitz/ignixa-fhir` at `main` commit `2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7`, SDK
    10.0.401 (roll-forward to a later 10.0 feature band), `dotnet build src/Application/Ignixa.Web -c Release`
    → `…/bin/Release/net10.0/Ignixa.Web.dll`.
  - Microsoft: `microsoft/fhir-server` at `release/5.2.84`, commit
    `2a67597a015b957066822b0d54f2ccc46971c14e`, SDK 11.0.100 (its `global.json`),
    `dotnet build src/Microsoft.Health.Fhir.R4.Web -c Release`
    → `…/bin/Release/net11.0/Microsoft.Health.Fhir.R4.Web.dll`.
  - Both build commands above were replayed independently by the coordinator, not by this launcher or its tests,
    in fresh detached checkouts at those pinned commits: Ignixa with SDK 10.0.404 (325 warnings, 0 errors) and
    Microsoft with SDK 11.0.100 (0 warnings, 0 errors). That is source-build evidence only, not acceptance of
    the launcher.

Before it creates anything the launcher checks: Windows, `dotnet.exe`, `sqlcmd`, `SqlLocalDB`, `curl.exe`,
the committed corpus and supplement files, that both `.dll`s are built hosts whose runtimes are installed, and (read-only, in
`master`) that `lpc:localhost` answers, is a Developer edition and accepts `declare @probe vector(1536);`. A failure
there, including an instance without vector support, exits `2` with a bounded `prerequisite: …`
message on stderr, having started and created nothing.

Not checked in advance: the Python version, your permission to create and drop databases, and certificate
trust. A refused `create database` fails the launch (exit `1`) and anything already created is removed. An
untrusted development certificate makes every HTTPS probe fail, so the launch fails only after the
300-second startup budget.

## Run

```powershell
python -B deploy\prototype\shards\start.py `
  --dotnet <path-to-dotnet.exe> `
  --ignixa-dll <path-to-Ignixa.Web.dll> `
  --microsoft-dll <path-to-Microsoft.Health.Fhir.R4.Web.dll>
```

Startup takes roughly half a minute. When both shards are up, seeded and verified, exactly one JSON line is
printed to stdout (progress and diagnostics go to stderr):

```json
{"east": "https://localhost:<port>/tenant/1", "west": "https://localhost:<port>"}
```

The process then stays in the foreground. **Ctrl+C or Ctrl+Break** stops both servers and removes every
resource the launcher created. Pressing it during startup does the same for whatever exists by then, and
exits `130`. A press is recorded the moment it arrives and acted on at the next safe point in the launcher (after each
resource is registered for cleanup, before each child start, and on every readiness or run-loop pass), so it can never
interrupt a resource halfway between being created and being registered. While a tool such as `sqlcmd` is running, the
launcher acts on the press once that tool returns, at most its own timeout later. Repeated presses are harmless. While
cleanup runs, presses are ignored. Setup and cleanup helpers such as `SqlLocalDB` and `sqlcmd` do not share the
launcher's console, so a press cannot cut them off before the launcher can establish what they created.

If interrupted during the final verification, the launcher exits `130` without advertising endpoints.

`--verify` runs the identical launch, seed and live reads, then stops and cleans up. The live reads check Eli on
east and Gus on west, that west's `obs-dup-xref` resolves to east's `Patient/dup`, and that every seeded resource reads
back from its shard: each Patient with its names and each Observation with exactly the subject spelling it was given. It prints
`{"verified": true}` only after cleanup has finished without a problem; if any resource could not be removed
it prints nothing on stdout and exits `3`.

## If the launcher is killed

Cleanup cannot run if the process is ended forcibly (`taskkill /F`, closing the console window, a crash,
power loss). Then nothing is cleaned up: the two server processes may keep running, and these remain:

- a LocalDB instance `FedProto<12 hex>`: `SqlLocalDB stop <name> -k`, then `SqlLocalDB delete <name>`;
- a catalog `FedProtoWest_<guid>` on `lpc:localhost`: drop it once you know it is yours;
- a `%TEMP%\fed-shards-*` folder.

When a cleanup step fails or an interrupt lands while a resource is being created, the launcher names the
LocalDB instance or catalog it could not remove on stderr, and exits non-zero, so you can finish by hand. A
catalog whose creation was interrupted is named but never dropped, because its identity could not be proven.

## Direct reads

Use the printed bases. The servers present the local ASP.NET development certificate for `localhost`; keep
certificate verification on (`curl.exe` uses the system trust store once `dotnet dev-certs https --trust` has
been run for your user). In Windows PowerShell `curl` is an alias for `Invoke-WebRequest`; call `curl.exe`:

```powershell
curl.exe --noproxy "*" <east>/Patient/dup                 # east: Eli
curl.exe --noproxy "*" <west>/Patient/dup                 # west: Gus, same id, different resource
curl.exe --noproxy "*" <west>/Observation/obs-dup-xref    # subject -> <east>/Patient/dup
curl.exe --noproxy "*" <east>/Observation/ref-dup-west    # subject -> <west>/Patient/dup
curl.exe --noproxy "*" <east>/metadata                    # R4 CapabilityStatement
```

Before anything is rewritten or written, every reference in either corpus (any `reference` field, at any depth) must be exactly `Patient/<id>`, `https://fhir-east.example.org/Patient/<id>` or `https://fhir-west.example.org/Patient/<id>`, where `<id>` is a FHIR id other than `.` or `..`; any other reference (another host, a URN, another resource type, a version, a query) fails the launch before any resource is written. Only subject references under a reserved placeholder base are rewritten, in both corpora: `https://fhir-east.example.org/`
becomes the real east base and `https://fhir-west.example.org/` the real west base (for example west's `obs-dup-xref`
and east's `ref-dup-west`); only that exact spelling, at the start of a subject reference, is rewritten. Nothing else is
altered. Any other value that names a reserved host (`example.com`, `example.net`, `example.org` or a `.example`,
`.test` or `.invalid` name, in any case, with or without a scheme, port, user information, trailing dot, percent
encoding or a non-ASCII label separator such as `。`) fails the launch, as does any URL whose authority is not plain canonical ASCII (a percent escape, backslash,
non-ASCII character or `xn--` label); the one exception is the oracle code system `https://example.org/fhir/CodeSystem/oracle` as a
`code.coding[].system`. A resource that both corpora define for the same shard also fails the launch.

## Reference supplement

The supplement exists so that the stock prototype catalog (`Federation:Backend:Mode=PrototypeCatalog`) can certify the
`Observation.subject:Patient` reference paths it serves, `_revinclude=Observation:subject` and the distributed forward
chain (`Observation?subject:Patient.name=…`), against these two shards; its token witness rows are there for the later
token-arity stage (below). The collision corpus alone stores only a relative
reference to `Patient/dup` on each shard and west's absolute one to east's, so the catalog keeps the Patient view and logs
the witness set as missing `own-absolute`. The rule is described in [Status](../../../docs/site/status.md).

With two shards the rule needs, on each shard, three Patient ids that are each referenced under both bases, in every
spelling a lookup for that base must match: a relative `Patient/<id>` reference and the shard's own absolute URL for its
own base, and the other shard's exact unversioned absolute URL for the other. One of the ids is the shared Orchid
(`Patient/dup`), which is the witness the forward-chain probe searches for by name; each shard also needs a Patient whose
names are clearly unrelated to Orchid (ASCII, sharing no prefix with it either way). The supplement adds:

| Resource | Shard | Purpose |
|----------|-------|---------|
| `Patient/ref-a` (Birch; Ada on east, Cal on west) | both | second id; the same id on both shards, so each is the other's same-id control; a name control |
| `Patient/ref-b` (Maple; Bea on east, Dot on west) | both | third id, as `ref-a` |
| `Observation/ref-dup-own` | both | `Patient/dup` by the shard's own absolute URL (`obs-dup` is the relative one) |
| `Observation/ref-dup-west` | east | west's `Patient/dup` by west's absolute URL (west's `obs-dup-xref` is the east one) |
| `Observation/ref-a-rel`, `ref-a-own`, `ref-b-rel`, `ref-b-own` | both | `ref-a` and `ref-b` by relative and own absolute reference |
| `Observation/ref-a-west`, `ref-b-west` | east | `ref-a` and `ref-b` under west's base |
| `Observation/ref-a-east`, `ref-b-east` | west | `ref-a` and `ref-b` under east's base |
| `Patient/tok-pat-east` (Quince; Zane) | east | a fifth Patient on the shard: with it, each owner can pick four exclusive Patient `_id` positives and still keep a Patient that matches none of them as the excluded control; the subject of `tok-e-1` … `tok-e-4` |
| `Patient/tok-pat-west` (Quince; Yuri) | west | as `tok-pat-east`, on west; the subject of `tok-w-1` … `tok-w-4` |
| `Observation/tok-e-1` … `tok-e-4` | east | codes `tok-amber`, `tok-basalt`, `tok-coral`, `tok-dune` (one each, in the oracle code system), subject `Patient/tok-pat-east`: rows that can serve as exclusive positives for both Observation `_id` (by id) and Observation `code` (by code); the certification takes the first witness set it finds in inventory order, so it need not pick these rows |
| `Observation/tok-w-1` … `tok-w-4` | west | the same four codes on west, subject `Patient/tok-pat-west`; the same roles |

Every other Observation carries `oracle-code`, so it matches none of the `tok-*` codes or ids and can serve as the
excluded control for both the `_id` and the `code` list. The Python mirror of the token rule,
`test_the_committed_corpora_meet_the_token_witness_rule_for_each_owner` in `test_start.py` (it mirrors `TokenListRule`,
described in [Status](../../../docs/site/status.md)), finds a witness list for Patient `_id`, Observation `_id` and
Observation `code` on each shard over these files. Its search, run over the corpora as they stood before the token rows
were added (base `09b0dc3`), finds none for Patient `_id` (four Patients, so no control row) or for Observation
`code` (one code on every Observation), and finds one for Observation `_id`.

No Orchid is added: each shard's `Patient/dup` stays its only `name=Orchid` match, so the name walkthrough still has
exactly two matches. With the collision corpus, each shard holds 5 Patients and 13 Observations (east: 2 + 3 Patients,
1 + 12 Observations; west: 2 + 3 Patients, 2 + 11 Observations), far within the 64-row inventories the certification
reads. Every Observation has `status` and a code in the oracle code system: `oracle-code`, or one of the four `tok-*`
codes on the token rows.

The integration test `CommittedReferenceSeedTests` loads both committed corpora, rewritten the same way, into scripted
owners behind the stock catalog host and checks that admission certifies the reference paths and, since the token rows
were added, token arity as well (token OR lists, `_include` and `_has`), with the scripted owners advertising the typed
`Observation:subject:Patient` include; that proves the files meet the rules, not how a native engine answers them. The
opt-in `NativePrototypeReferencePathTests` runs the same requests against these shards (`FED_NATIVE_EAST_BASE` and
`FED_NATIVE_WEST_BASE` set to the printed bases); among them is the distributed `_has`, sent as
`Patient?_has:Observation:subject:_id=tok-e-1,obs-dup-xref`, the certification's own reverse-chain shape. East's
`tok-e-1` names east's `Patient/tok-pat-east` and west's `obs-dup-xref` names east's `Patient/dup`, so the gateway
resolves both subjects at east and answers with exactly those two Patients, none from west; passing `_has` through
to each shard cannot produce that owner-qualified result, and the test fails it.

With the product change that lets an untyped include declaration qualify, the stock host certifies token arity on the pinned natives. The change lets a
shard that declares the untyped `Observation:subject` include qualify for the typed `Observation:subject:Patient`
(wildcards never count) and publishes only the typed value in the gateway's `/metadata`. Both pinned natives declare the
untyped `Observation:subject`: east's CapabilityStatement lists `Observation:subject` and `Observation:*` as
`searchInclude`, west's lists `*` and `Observation:subject` (as read on 2026-12-15). Observed on 2026-12-16, with both
natives started by this launcher, in two separate runs, each with a synthetic identity provider and
synthetic shard credentials, so neither exercised stock Azure credential acquisition:

- `NativePrototypeReferencePathTests` passed (1 of 1). The test hosts the gateway in memory (it uses
  `NativePrototypeHost` and the in-memory `SearchHost`). Its admission log held only the two "lookup forms measured"
  lines, with no refusal or Patient-view line, and the gateway's `/metadata` in that run advertised `Observation`
  `searchInclude` `Observation:subject:Patient` and `Patient` `searchRevInclude` `Observation:subject`.
- The sample CLI ran against the stock API host in a separate scratch harness on loopback HTTPS, over the same natives.
  That run admitted the token OR lists, the typed `_include` and `_has`; it is a different run from the test's.

The
[client developer guide](../../../docs/guides/client-developer-guide.md#follow-included-and-chained-results) shows the
sample CLI's output for the same searches.

On 2026-12-15, against the product before that change (Ignixa `2f07ac88` east, Microsoft FHIR Server
`2a67597a` west, started by this launcher), that same test failed: the stock catalog admitted only the reference view,
with the message "not every shard advertises the `Observation:subject:Patient` include". Token lists, `_include` and `_has`
were therefore not admitted natively. That earlier product required the typed include in the shard's own
declaration, which neither native had. The failure was on that precondition, not on the seeds.

Both shards were also queried directly with curl in that earlier session, not through the gateway. Each returned its own
matching rows for these requests, each case tried as written:

- Observation `code=tok-amber,tok-basalt,tok-coral` with `,` and again with `%2C` between the values.
- Observation `code` with the four values `tok-amber,tok-basalt,tok-coral,tok-dune`, with `,` only.
- Patient `_id=dup,ref-a,ref-b` and Observation `_id=obs-dup,ref-a-rel,ref-b-rel`, three values each, with `,` only.
- Patient `_id` with five values, `dup,ref-a,ref-b,tok-pat-east,tok-pat-west`, with `,` only; each shard returned the
  four of them it stores.
- `Observation?_id=tok-e-1,tok-w-1,obs-dup-xref&_include=Observation:subject:Patient` (typed) and the same `_id` with
  `_include=Observation:subject` (untyped), two separate probes with identical results on each shard. East returned
  `Observation/tok-e-1` and `Patient/tok-pat-east`. West returned `Observation/obs-dup-xref`, `Observation/tok-w-1`,
  `Patient/dup` and `Patient/tok-pat-west`. West's `obs-dup-xref` is the cross-owner row: its committed seed
  (`collision/west.json`) names east's `Patient/dup`, yet the `Patient/dup` west returned is its own. A third typed probe,
  `_id=obs-dup-xref,ref-dup-west`, returned `Observation/obs-dup-xref` and west's `Patient/dup` from west, and only
  `Observation/ref-dup-west`, with no Patient include, from east.
- `Patient?_has:Observation:subject:code=` with `tok-amber`, and with `tok-amber,tok-basalt`.

These are shard-local results. They show that the engines answer those requests, not that the gateway resolves
owner-qualified references or certifies token arity; the earlier product had not reached that stage. The gateway's own
results are the 2026-12-16 ones above.

## Intentional constraints

- Loopback HTTPS only; every launcher request disables proxies, allows only `https`, is time-bounded, and
  **never disables TLS verification** (no `-k`, no `TrustServerCertificate`).
- SQL traffic stays on local named pipe / shared memory. Because those transports never leave the machine,
  the connection strings use `Encrypt=false` (LocalDB) and `Encrypt=Optional` (Developer instance). That is a
  transport statement, not a certificate-validation bypass.
- The Developer instance is written only through `lpc:localhost` and only for one new catalog named
  `FedProtoWest_<guid>`; it is read in `master` for the prerequisite probes and the catalog identity checks
  (`sys.databases`, `sys.database_recovery_status`). Cleanup checks the `database_guid` recorded at creation
  before attempting to drop the catalog. Only a catalog the server verifiably reports as absent is ignored (and
  reported). An empty listing counts as absent only when the probe proves the login can see every database, offline ones
  included (ALTER ANY DATABASE on the server, or CREATE DATABASE in `master`); otherwise `sys.databases` may be
  hiding it. A replaced catalog, one whose identity cannot be read, and one whose absence cannot be proven are
  refused and left in place; stderr names the catalog so you can remove it by hand once you know it is yours, and
  the launcher exits `3` if the run had otherwise succeeded (a run that already failed keeps its own exit code).
  No other database is written.
- **Exclusive fixture required.** The GUID is checked in the same SQL batch immediately before `ALTER DATABASE`
  and `DROP DATABASE`, not atomically with them. A concurrent drop and recreation of the run's catalog inside
  that batch is not detected. Nothing else may create, drop or recreate `FedProtoWest_*` catalogs on this
  instance while the launcher runs.
- The east database lives on a private `FedProto<hex>` LocalDB instance created and deleted by the launcher.
- Children receive an allow-listed environment (no inherited host overrides, credentials or proxies) and a
  fresh temporary working folder; their authority is an unroutable `.invalid` placeholder.
- Ignixa runs with Reindex disabled, as the stock build requires on this setup.
- No Docker, no network beyond loopback, nothing remote, no changes to any service configuration.

Exit codes: `0` normal stop or `--verify` success (after cleanup), `1` launch failure or a child dying after
ready, `2` prerequisite not met, `3` run completed but a cleanup step needs attention (`--verify` prints no
success line), `130` interrupted during startup.

## Tests

`test_start.py` has two tiers.

**Default run (no variables set): no SQL or data access.** Every test that runs is mocked or stubbed. It needs
only Python: it never starts `SqlLocalDB` or `sqlcmd`, never reads or changes SQL Server or LocalDB state, and
never starts a shard host. Each case that would is skipped, and the skip is shown in `-v` output with the reason.

**Opted-in run (all three variables set): touches real SQL.** The variables are the opt-in for every case that
uses real SQL Server or LocalDB: the prerequisite and catalog-guard classes, the one real LocalDB
partial-enter case, and the native acceptance class. These need Windows, a local SQL Server **Developer**
instance at `lpc:localhost` that your login may create and drop databases on, `SqlLocalDB` (it creates a
version 15.0 instance) and `sqlcmd` on `PATH`, and the built artifacts above. They create and remove real
`FedProto…` LocalDB instances and `FedProtoWest_…` catalogs and read the real inventory before and after, so run
them only on a machine where that is acceptable. The acceptance tests use an independent `curl` witness to read
the shards. On each pinned build they also check exact Patient matches for `_id`, `given` and `name` separately and
in combination: a matching pair returns the expected Patient, and a pair whose filters match different
Patients returns none. They read every supplement resource back with its exact subject spelling. This is a check on the
synthetic corpus, not a probe on tenant data.
The tests also check teardown against canary LocalDB instances and Developer catalogs. On timeout, the test
harness asks its launcher to stop and gives it up to 750 seconds
to finish in-flight work and clean up before force-stopping it. A forced stop fails the test and reports that
cleanup may be incomplete.

```powershell
# Default: no SQL or data access
python -B -m unittest discover -s deploy/prototype/shards -v

# Opted in: real SQL Server, LocalDB and hosts
$env:FED_PROTO_DOTNET = "<path-to-dotnet.exe>"
$env:FED_PROTO_IGNIXA_DLL = "<path-to-Ignixa.Web.dll>"
$env:FED_PROTO_MICROSOFT_DLL = "<path-to-Microsoft.Health.Fhir.R4.Web.dll>"
python -B -m unittest discover -s deploy/prototype/shards -v
```

The full opted-in suite takes about three minutes.
