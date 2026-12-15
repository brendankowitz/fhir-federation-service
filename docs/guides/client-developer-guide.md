---
title: Client developer guide
sidebar_position: 1
description: Build a read-only FHIR client that keeps shard identities, continuations, and credentials separate.
---

# Client developer guide

Suppose two shards each return `Patient/dup`. Which patient should appear in your results, and which server
should receive a follow-up read? **Keep both patients.** Use each entry's owning `fullUrl` as its identity.
The federation's [collision fixture](../../test/fixtures/federation-oracle/README.md)
makes the difference observable: east's patient is Eli Orchid; west's is Gus Orchid.

## Work through the collision

| Lesson | What you can do afterwards |
| --- | --- |
| 1. [Send a search](../site/client-http.md) | Choose GET or form POST, authenticate, and reproduce a first page with synthetic shards. |
| 2. [Interpret a searchset Bundle](../site/client-bundles.md) | Keep Eli and Gus distinct, avoid counting includes as hits, and preserve page warnings. |
| 3. [Follow pages](../site/client-paging.md) | Traverse opaque links, recognize an incomplete traversal, and restart after expiry. |
| 4. [Read a match](../site/client-reads.md) | Read from the owner or through the federation without sending a token to the wrong server. |
| 5. [Handle errors](../site/client-errors.md) | Tell a page warning from a failed request and decide what the caller can do next. |
| 6. [Run or adapt the .NET sample](../site/sample-client.md) | Exercise the CLI offline or copy the internal client pattern into your application. |

## What counts as success?

For the [oracle collision fixture](../site/client-bundles.md), run `Patient?name=Orchid&_count=1` and follow `next`
to exhaustion. Count raw `match` entries on **every page before aggregation**. Require exactly two matches in
total: `https://fhir-east.example.org/Patient/dup` once with given name `Eli`, and
`https://fhir-west.example.org/Patient/dup` once with given name `Gus`. Fail on any missing, duplicate or extra
match, even if deduplication would leave the expected two URLs. The CLI omits resource bodies; inspect the
entries in the page stream to check the names.

You can start with the [sample tests](../site/sample-client.md) without a service or credentials. They test how a client
reacts to canned responses. The [HTTP lesson](../site/client-http.md) instead exercises the merged API in memory with a
synthetic identity provider and scripted shard transport. Its four scripted patients exercise paging, **not**
the oracle's filtering expectation. Neither exercise certifies a deployment. A green health probe alone is not
evidence of a configured backend; see [Operate a gateway](../site/operator.md) and [Search support](../site/status.md).

## Walk the collision on the prototype catalog

The shipped `PrototypeCatalog` profile admits Patient `_id`, `given` and `name` search, plus the owner-qualified Patient
read. When the reference witness rows are loaded, it also admits two Observation-to-Patient reference paths:
`_revinclude=Observation:subject` and the distributed forward chain `Observation?subject:Patient.name=…`. See
[Follow included and chained results](#follow-included-and-chained-results). The same witness-row supplement also holds
the token rows. With those loaded, and with every owner declaring `Observation:subject` (typed or untyped; wildcards do
not count), the stock host also certifies token-list arity and admits `_include`, `_has` and token OR lists of up to
three values such as `_id=a,b,c`. The two pinned native owners both declare the untyped `Observation:subject`, and the
host certified token arity on them in the run recorded in this guide; see [Limits](#limits) for what stays refused.

So the shipped client can run the oracle's `name=Orchid` query, which returns both patients; search by id, which also
returns both; or add `given`, which selects one. For the mode and its registration, see
[Bind a backend](../site/binding.md) and [Search support](../site/status.md).

You need:

- A ready gateway in `Federation:Backend:Mode=PrototypeCatalog` whose two owners both passed admission, with proxy
  reads enabled for `--read alternate`. The [prototype shards README](../../deploy/prototype/shards/README.md) is one
  way to start two seeded stock shards: east (stock Ignixa) serves `Patient/dup` as Eli, and west (stock Microsoft
  FHIR Server) serves `Patient/dup` as Gus. The observed runs below used that script; see
  [How the observed runs were set up](#how-the-observed-runs-were-set-up).
- A federation base reached over trusted HTTPS. The sample rejects other bases.
- `FEDERATION_ACCESS_TOKEN` is required here because the gateway authenticates callers; an anonymous search gets 401.
  Set tokens without echo, as in "Prepare the fixture and credentials" below, and clear them when you finish.
  `FEDERATION_ACCESS_TOKEN` is the caller's federation bearer token: its audience is the federation application, and an
  app role grants `Patient`; the reference paths in [Follow included and chained results](#follow-included-and-chained-results)
  also need `Observation`. A SMART scope in `scp` or `scope` is refused with 403, even alongside a granted role.

### Search by name

Run the sample against your federation. Replace the example base with yours:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param name=Orchid --param _count=1 --max-pages 10 --read alternate
```

This is an observed run, not a copy of your output. The bases were replaced with placeholders, and the shard aliases
are specific to that run; yours will differ:

```text
page 1: matches=1 includes=0 outcomes=0
match  <east owner base>Patient/dup  (shard=k7q2)
page 2: matches=1 includes=0 outcomes=0
match  <west owner base>Patient/dup  (shard=p5w8)
summary: pages=2 matches=2 includes=0 outcomes=0
Patient/dup read via alternate from <federation base>shards/k7q2/Patient/dup
```

The sample exited 0. Here the east owner base was `https://localhost:<east-port>/tenant/1/` and the west one
`https://localhost:<west-port>/`. The same command with `--param _id=dup` in place of `--param name=Orchid` printed
the same two pages. What this output shows:

- Two raw matches, one per page, with distinct owner URLs and distinct shard aliases.
- Paging followed the public `next` link from page 1 to page 2 and then ended: no `stopped after` line.
- The first match was read through its owner-qualified alternate, `<federation base>shards/<alias>/Patient/dup`.

What it does not show:

- Resource bodies. The CLI prints none, so it does not confirm Eli and Gus. In the observed run, a separate wire
  check, outside the CLI, fetched both pages and every read:
  - page 1 returned 200 with one entry, `search.mode` `match`, `fullUrl` `<east owner base>Patient/dup` with given
    name Eli, and a `next` link on the gateway;
  - page 2 returned 200 with one entry, `match`, `<west owner base>Patient/dup` with given name Gus, and no `next` link;
  - a direct read of each `fullUrl` returned 200 from its owner, Eli from east and Gus from west;
  - each alternate read returned the same patient, with `Content-Location` naming its owner URL;
  - the corpus's per-owner Cedar controls (`Patient/east-only` and `Patient/west-only`) never appeared.
- `search.mode`. The sample treats an entry with no `search.mode` as a match, so its output cannot tell a missing
  mode from `match`.

If you collapsed the two matches by `Patient/dup`, you would lose one patient.

### Select the other patient

The CLI reads only the first match. To read the other physical `Patient/dup`, narrow the query so that it is the only
match. In the observed run, `given=Gus` selected west alone, and the alternate read through west's alias succeeded:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param given=Gus --max-pages 10 --read alternate
```

The run had one page and one match, and exited 0. Combining the filters narrows the same way:
`--param name=Orchid --param given=Gus` selected west alone, and `given=Eli` selected east alone (with an empty
trailing page). The acceptance driver uses those two queries. In code, iterate the matches and read each one with
`ReadViaFederationAsync` (when its `Alternate` is set) or with `ReadDirectAsync`. See
[Read a match](../site/client-reads.md).

### Choose a read route and its credential

| Route | Request target | Token variable | Who authenticates to the owner |
| --- | --- | --- | --- |
| `--read alternate` | `<federation base>shards/{alias}/{type}/{id}` on the gateway | `FEDERATION_ACCESS_TOKEN` | The gateway, with its own read-only identity for that shard. Your token is never passed through. See the backend contract in [Security](../site/security.md). |
| `--read direct` | The match's `fullUrl` on the owner | `SHARD_ACCESS_TOKEN` | You, with your own credential for that owner. The federation token is never sent. |

See [Send a search](../site/client-http.md) and [Security](../site/security.md) for the alternate route.

`--read direct` is limited to owners you list with `--direct-shard <base>`. One `SHARD_ACCESS_TOKEN` applies to every
listed owner in a run. When the owners need different credentials, run once per owner, or use a per-shard supplier in
the library; [Read a match](../site/client-reads.md) has the code. Each run below uses that owner's own credential.
For the first run, set `SHARD_ACCESS_TOKEN` to the credential of the owner on the first `match` line (east in the
observed run) and use that owner's base as `--direct-shard`:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _id=dup --param _count=1 --max-pages 10 --read direct --direct-shard 'https://fhir-east.example.org/'
```

For the second run, set `SHARD_ACCESS_TOKEN` to west's credential and use the west owner base printed on its `match`
line as `--direct-shard`:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param given=Gus --max-pages 10 --read direct --direct-shard 'https://fhir-west.example.org/'
```

In the observed runs, the first read east's `Patient/dup` and the second read west's, and both exited 0. The native
owners required no token, so `SHARD_ACCESS_TOKEN` held a placeholder and these runs did not test per-owner
credentials; earlier runs against synthetic HTTPS owners that do check credentials read each owner with its own. When
`given=Gus` was run with `--read direct` and only east was listed, the search returned the west match and the summary
as usual, then the sample refused the direct read with exit code 5 and sent no read request to west. The same query with
`--read alternate` still succeeded through the authorized gateway. Exit code 5 means a link was refused before it was
requested: a `next` link or the match's read link was outside the allowed scope, or, for `--read alternate`, the match
had no alternate link (for example, proxy reads are off). Exit code 4 is a federation or HTTP error. See the sample's
[exit codes](../../samples/Ignixa.Federation.SampleClient/README.md#exit-codes).

### How the observed runs were set up

The runs above used the unmodified sample against two native FHIR servers that the
[prototype shards script](../../deploy/prototype/shards/README.md) started on loopback, seeded from the collision
corpus: stock Ignixa R4 as east (base `https://localhost:<east-port>/tenant/1/`) and stock Microsoft FHIR Server R4
as west (`https://localhost:<west-port>/`). The gateway was the stock API host, started in-process by a local test
harness in `PrototypeCatalog` mode and listening on loopback HTTPS with the trusted local development certificate,
with both owners registered and proxy reads on. Every hop used real TLS. The sample outputs in
[Follow included and chained results](#follow-included-and-chained-results) were recorded at head `3534884` on
2026-12-16 with the unmodified sample CLI. Only the two acceptance-driver PASS runs (`--read alternate` and
`--read direct`) share that head and day. The one earlier observed driver FAIL is the swapped-base run (exit 1,
`agent-working/issue-2-linden-task-p11c/native/runs/final-driver-7923ae1-swapped.txt` lines 41–54); the
other driver results are source-backed expectations that the supplied runs did not observe. See
[Check the collision with the acceptance driver](#check-the-collision-with-the-acceptance-driver). The
name-search and direct-read outputs above,
and the wire checks that this guide describes, were recorded in earlier runs of the same setup. Two parts were
synthetic:

- The caller's `FEDERATION_ACCESS_TOKEN` came from a synthetic identity provider, with the `Federation.Reader` role.
  The role granted `Patient` and `Observation`.
- The gateway's shard credentials came from a synthetic credential source in place of the stock Azure provider. The
  native servers require no token, so **stock Azure credential acquisition was not exercised**.

The launcher, `deploy/prototype/shards/start.py`, also loads the reference supplement,
`test/fixtures/federation-oracle/seeds/reference/east.json` and `west.json`, next to the collision corpus. The runs in
[Follow included and chained results](#follow-included-and-chained-results) need it.

The opt-in integration test
[NativePrototypeNameWalkthroughTests](../../test/Ignixa.Federation.Tests.Integration/Search/NativePrototypeNameWalkthroughTests.cs)
uses the same native owners, the gateway's real TLS route to them and synthetic shard credentials, but it hosts the
gateway in memory, with no TLS between caller and gateway, and does not run the sample. Earlier runs of the same
gateway against synthetic HTTPS owners also saw an anonymous search get 401, a caller without a granted role get 403,
and the Patient-only profile refuse forward include, reverse include and chaining with 400. That was before the
reference paths were certified: with the reference supplement loaded, the stock profile now admits them, and with the
token rows and owners that declare `Observation:subject` it also admits the token-certified searches (see
[Follow included and chained results](#follow-included-and-chained-results)). None of this is a
production deployment: a real one needs real caller authentication and working shard credentials; see
[Operate a gateway](../site/operator.md).

## Follow included and chained results

Searching by name needs no reference between resources. Two searches do: asking for the Observations that point at the
matching patients, and asking for Observations whose subject is a matching patient. The reference-only view admits
these two reference paths, and only for `Observation.subject` pointing at a `Patient`. The stock host serves it only
after reference certification succeeds; without reference candidates and witnesses it keeps the Patient-only view. When
token-list arity is also certified, the host admits token OR lists, the typed `_include=Observation:subject:Patient` and
the distributed `_has` as well; the sections below show each on the pinned natives, where it was certified.
(The
[sample README](../../samples/Ignixa.Federation.SampleClient/README.md) also lists single-value Observation `_id` and
`code` search under the same witness condition; this guide does not cover it.) This section shows each path, then
what it cannot do. For the support rules, see [Search support](../site/status.md).

### What you need

- Everything in "Walk the collision on the prototype catalog".
- The reference supplement loaded into both owners, in addition to the collision corpus:
  `test/fixtures/federation-oracle/seeds/reference/east.json` and `west.json`. The
  [prototype shards script](../../deploy/prototype/shards/README.md) loads it for you.
- On every owner: complete inventories of Patients and of Observations, and the supplement's witness rows in them. The
  host reads each owner's Patients and Observations with one search each, up to 64 rows per search. Once it has found a
  witness set, it refuses to certify unless both inventories on every owner were read to their end
  (`ReferenceWitnessDiscovery.RefuseUnusable`,
  [ReferenceWitnessDiscovery.cs](../../src/Ignixa.Federation.Shards/Capabilities/Refresh/ReferenceWitnessDiscovery.cs)
  lines 298–314; the design spec's prototype full view, §9.2, says the same), so in
  practice an owner holds at most 64 Patients and at most 64 Observations. Witness rows within the first 64 of a longer
  inventory do not meet the prerequisite: a truncated inventory in which a witness set is found leaves the host cold,
  and one in which none is found keeps the narrower view. The reference paths need the reference witnesses, which prove
  the owner's own-base absolute lookup form; the token-certified searches, meaning token OR lists, `_include` and
  `_has`, also need the token witness rows. For the
  token-certified searches, a CapabilityStatement `searchInclude` that declares `Observation:subject`, typed
  (`Observation:subject:Patient`) or untyped, where a wildcard does not count; and every probe the host runs at
  admission must succeed. Both pinned natives declare the untyped `Observation:subject`. The gateway's `/metadata`
  publishes only the typed value.
- If that is not met, the documented rule (the sample README and design spec §9.2, not an observation in this guide
  unless a later section says so) is that the host keeps the narrower view: the Patient-only view without the reference
  witnesses, or the reference view without the token witnesses or declarations, and refuses the affected searches with
  400 `not-supported`. A failed proof after complete discovery, such as a failed probe, an unplannable view, a truncated
  inventory or a budget overrun, instead leaves the host cold (not ready).
- A caller whose app role grants `Observation` as well as `Patient`. The observed caller had both.

The sample outputs below were recorded at head `3534884` on 2026-12-16 with the setup in
[How the observed runs were set up](#how-the-observed-runs-were-set-up); the two driver PASS runs were made at the
same head and day, and the wire checks come from earlier runs of the same setup. That means
the stock gateway in `PrototypeCatalog` mode, the unmodified sample, a synthetic identity provider and synthetic
shard credentials. **Stock Azure credential acquisition was not exercised.** As before, the bases are placeholders:
the east owner base was `https://localhost:<east-port>/tenant/1/`, the west one `https://localhost:<west-port>/`,
and the shard aliases are specific to that run.

### Search with reverse includes

Ask for the patients named Orchid and every Observation that points at them. The searched type, `Patient`, gives the
matches. The Observations that `_revinclude` pulls in are the includes. Use `_count` of 3 or less; see
[Limits](#limits):

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param name=Orchid --param _revinclude=Observation:subject --param _count=3 --max-pages 10 --read alternate
```

This is an observed run, not a copy of your output. It exited 0:

```text
page 1: matches=2 includes=6 outcomes=0
match  <east owner base>Patient/dup  (shard=k7q2)
match  <west owner base>Patient/dup  (shard=p5w8)
include  <east owner base>Observation/obs-dup  (shard=k7q2)
include  <east owner base>Observation/ref-dup-own  (shard=k7q2)
include  <east owner base>Observation/ref-dup-west  (shard=k7q2)
include  <west owner base>Observation/obs-dup  (shard=p5w8)
include  <west owner base>Observation/obs-dup-xref  (shard=p5w8)
include  <west owner base>Observation/ref-dup-own  (shard=p5w8)
summary: pages=1 matches=2 includes=6 outcomes=0
Patient/dup read via alternate from <federation base>shards/k7q2/Patient/dup
```

What this output shows:

- One page with the two `Patient/dup` matches, one per owner, and six includes. Each include has its own owner URL
  and shard alias. The sample prints `include` only for an entry whose `search.mode` is `include`.
- Two includes share the id `Observation/obs-dup`, one per owner. Only the owner URL tells them apart.
- The read line is for the first match. The CLI never reads an include.

What it does not show. A separate wire check, outside the CLI, fetched the page and every entry in an earlier observed run:

- The page returned 200 with no `next` link and 8 entries: 2 with `search.mode` `match` (east's `Patient/dup` with
  given name Eli, west's with Gus) and 6 with `include`. Each carried the `source-shard` extension alias that the
  sample printed, and an `alternate` link, `<federation base>shards/<alias>/<Type>/<id>`. The sample can't tell a
  `match` entry from one with no mode, because it prints an absent mode as `match`.
- The two `Observation/obs-dup` entries are different resources. The sample prints neither their bodies nor
  `Observation.subject`. The `subject.reference` values were:

  | Include | Its `subject.reference` |
  | --- | --- |
  | east `obs-dup` | relative `Patient/dup`: east's patient, Eli |
  | east `ref-dup-own` | east's absolute `Patient/dup` |
  | east `ref-dup-west` | west's absolute `Patient/dup`: Gus |
  | west `obs-dup` | relative `Patient/dup`: west's patient, Gus |
  | west `obs-dup-xref` | east's absolute `Patient/dup`: Eli |
  | west `ref-dup-own` | west's absolute `Patient/dup` |

- Every one of the 8 entries was read twice: directly at its `fullUrl`, and through its `alternate` link. All 16
  reads returned 200. Each alternate read returned the same bytes as the direct read, with `Content-Location`
  naming the owner `fullUrl`.
- None of the corpus's per-owner Cedar controls (`Patient/east-only`, `Patient/west-only`), and no other supplement
  Patient or its Observations, appeared.

What that means for your client:

- An include can live on a different owner from the patient it references. Here, east's `ref-dup-west` points at
  west's patient, and west's `obs-dup-xref` points at east's.
- A searchset Bundle does not nest includes under a match. Key each entry by its `fullUrl`, and resolve each include's
  `subject` to a match yourself. A relative reference is relative to the include's own owner, so east's `obs-dup`
  and west's `obs-dup` both say `Patient/dup` and mean different patients.
- Do not count includes as hits.

### Follow one link

The CLI reads only the first match, never an include. In code, `SearchResultSet.Includes` and `SearchPage.Includes`
hold the include entries. `ReadViaFederationAsync(entry)` reads a match or an include through its `Alternate` link with
the federation credential. `ReadDirectAsync(entry)` reads it from its `fullUrl` on an allowed owner, with that owner's
credential; see
[FederationClient.cs](../../samples/Ignixa.Federation.SampleClient/FederationClient.cs). An include may live on a
different owner than its match. If that owner's base is not in `--direct-shard`, `ReadDirectAsync` rejects the entry
with `LinkRejectedException` before it sends anything. Without that owner's credential, the request goes out
unauthenticated. If the owner requires a credential, it can refuse, and the refusal surfaces as an HTTP error. Treat
the alternate link as opaque: don't build `shards/<alias>/...` yourself, follow the link the entry carries. See
[Read a match](../site/client-reads.md) for both routes and their credentials.

### Search through a forward chain

Ask for the Observations whose subject is a patient named Orchid:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Observation --param subject:Patient.name=Orchid --max-pages 10 --read alternate
```

Observed output, exit 0:

```text
page 1: matches=6 includes=0 outcomes=0
match  <east owner base>Observation/obs-dup  (shard=k7q2)
match  <east owner base>Observation/ref-dup-own  (shard=k7q2)
match  <east owner base>Observation/ref-dup-west  (shard=k7q2)
match  <west owner base>Observation/obs-dup  (shard=p5w8)
match  <west owner base>Observation/obs-dup-xref  (shard=p5w8)
match  <west owner base>Observation/ref-dup-own  (shard=p5w8)
summary: pages=1 matches=6 includes=0 outcomes=0
Observation/obs-dup read via alternate from <federation base>shards/k7q2/Observation/obs-dup
```

These are the same six Observations as the reverse include, now as matches. The gateway first finds the witnesses, the
Patients named Orchid on every owner (two here). It then asks each owner for Observations whose subject is any witness
by its absolute URL. That is why east's `ref-dup-west` and west's `obs-dup-xref`, which point across owners, are found.
It is one distributed hop and no more.

The wire check in an earlier observed run found one page, 200, no `next` link, and the same six Observations as matches. All
12 reads, direct and alternate, returned 200 with identical bytes and `Content-Location` equal to the `fullUrl`.

To see the owning server answer directly, read the first match from east. Set `SHARD_ACCESS_TOKEN` to east's
credential, as in "Choose a read route and its credential":

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Observation --param subject:Patient.name=Orchid --max-pages 10 --read direct --direct-shard 'https://fhir-east.example.org/'
```

The earlier `--read direct` run printed the same six matches and summary, exited 0, and ended with
`Observation/obs-dup read via direct from <east owner base>Observation/obs-dup`. The same caveat applies: the native
owners needed no token, so that run used a placeholder `SHARD_ACCESS_TOKEN` and did not test per-owner credentials.

### Search with token lists

With token arity certified, a token parameter takes an OR list of up to three values. Ask for the Observations coded
with any of three codes, then for three Patients by id:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Observation --param code=tok-amber,tok-basalt,tok-coral --max-pages 10 --read none
```

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _id=dup,ref-a,ref-b --max-pages 10 --read none
```

Observed, each exit 0, each one page with six owner-qualified matches, three per owner:

```text
page 1: matches=6 includes=0 outcomes=0
match  <east owner base>Observation/tok-e-1  (shard=k7q2)
match  <east owner base>Observation/tok-e-2  (shard=k7q2)
match  <east owner base>Observation/tok-e-3  (shard=k7q2)
match  <west owner base>Observation/tok-w-1  (shard=p5w8)
match  <west owner base>Observation/tok-w-2  (shard=p5w8)
match  <west owner base>Observation/tok-w-3  (shard=p5w8)
summary: pages=1 matches=6 includes=0 outcomes=0
```

The `_id` list matched `Patient/dup`, `Patient/ref-a` and `Patient/ref-b` on east and on west, six matches in all; `dup`,
`ref-a` and `ref-b` each appear once per owner, so the owner URL is again what tells them apart. A list of four or more
values is refused; see [Limits](#limits).

### Include the subject patients

Ask for Observations and the Patients their `subject` names. The include must be typed:
`Observation:subject:Patient`. The three ids below are east's `tok-e-1`, west's `tok-w-1` and west's `obs-dup-xref`,
whose subject is **east's** `Patient/dup`. With `_count=1`, the sample follows three pages:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Observation --param _id=tok-e-1,tok-w-1,obs-dup-xref --param _include=Observation:subject:Patient --param _count=1 --max-pages 10 --read alternate
```

Observed, exit 0:

```text
page 1: matches=1 includes=1 outcomes=0
match  <east owner base>Observation/tok-e-1  (shard=k7q2)
include  <east owner base>Patient/tok-pat-east  (shard=k7q2)
page 2: matches=1 includes=1 outcomes=0
match  <west owner base>Observation/obs-dup-xref  (shard=p5w8)
include  <east owner base>Patient/dup  (shard=k7q2)
page 3: matches=1 includes=1 outcomes=0
match  <west owner base>Observation/tok-w-1  (shard=p5w8)
include  <west owner base>Patient/tok-pat-west  (shard=p5w8)
summary: pages=3 matches=3 includes=3 outcomes=0
Observation/tok-e-1 read via alternate from <federation base>shards/k7q2/Observation/tok-e-1
```

Page 2 shows the cross-owner include: the match is on west, and its include is east's `Patient/dup`, qualified by
east's owner URL and alias. Resolve an include by its `fullUrl`, not by the match's owner. With `--param _count=3` in
place of `_count=1`, the same search returned one page of 3 matches and 3 includes. The unfiltered
`Observation?_include=Observation:subject:Patient` was admitted as well, with `--read none`: two pages, printed as
`page 1: matches=20 includes=7 outcomes=0` and `page 2: matches=6 includes=3 outcomes=0`, then
`summary: pages=2 matches=26 includes=8 outcomes=0`. The page headers count each page's own entries, 7 + 3 = 10
includes. The sample's summary counts distinct `fullUrl` values across the pages: its result set drops an entry whose
`fullUrl` it has already collected, because an include can repeat on a later page. Here east's and west's
`Patient/ref-b` appear on page 1 and again on page 2, so the 10 include lines are 8 distinct includes. The same rule
applies to matches, but no match repeated, so 20 + 6 = 26.

### Search with `_has`

Ask for the Patients that some Observation points at. The `_has` is resolved by the federation: it finds the matching
Observations on every owner, then asks for the Patients those Observations name, from the owners of the resolved subjects.
Observations on one owner can
name a Patient on another, so a Patient's own owner is not necessarily where its Observation is. Pass
`_has:Observation:subject:_id=tok-e-1,obs-dup-xref`: east's `tok-e-1` names east's `Patient/tok-pat-east`, and west's
`obs-dup-xref` names east's `Patient/dup`:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _has:Observation:subject:_id=tok-e-1,obs-dup-xref --max-pages 10 --read alternate
```

Observed, exit 0:

```text
page 1: matches=2 includes=0 outcomes=0
match  <east owner base>Patient/dup  (shard=k7q2)
match  <east owner base>Patient/tok-pat-east  (shard=k7q2)
summary: pages=1 matches=2 includes=0 outcomes=0
Patient/dup read via alternate from <federation base>shards/k7q2/Patient/dup
```

Both matches are on east; this run returned no west Patient. The Observation query goes to every owner, but the Patient
query goes only to the owners of the Patients the matching Observations name, here east. Passing `_has` through to each
shard could not give that owner-qualified answer. The same kind of search with a code terminal,
`--param _has:Observation:subject:code=oracle-code --read none`, was admitted and returned six matches, three per owner.
In the 2026-12-15 capture of the pinned shards, the west native advertised no `_has` while east advertised
`_has:special`; the new metadata receipt is the gateway's, not a shard's. The federation admitted the distributed `_has`
anyway, because the spec needs no native `_has` advertisement.

### Limits

Observed limits: the `_revinclude` cap at `_count=4`, the token list of four values, and the untyped client `_include`.
The Orchid-filtered `_count=3` request in "Search with reverse includes" is the other side of that cap: its sample
transcript shows it succeeding (the sample prints no HTTP status), while the explicit 200 is recorded separately, in the
in-memory test receipt of the same request (`GET /Patient?name=Orchid&_revinclude=Observation:subject&_count=3`), not in
the `_count=4` refusal's run. The rest
come from [Search support](../site/status.md) and the
[sample README](../../samples/Ignixa.Federation.SampleClient/README.md), and were not observed here: the chain cap of
3 witnesses, the consecutive lists for an include fetch that targets more than 3 ids on one owner, the `_has` whose
generated id list would exceed 3, and the combination limits.

- **At most 3 matches or witnesses.** Each owner is sent one list that holds the page's matches (for `_revinclude`) or
  the witnesses (for the chain) from all owners, at most 3. A `_revinclude` page with more than 3 matches in total, or
  a chain with more than 3 witnesses, gets 400 `too-costly`. Use `_count` of 3 or less with `_revinclude`. This probe
  has no name filter, and the corpus holds more than 3 Patients:

  ```powershell
  dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _revinclude=Observation:subject --param _count=4 --read none
  ```

  Observed, exit 4:

  ```text
  error: The request failed with HTTP 400 (BadRequest).
    issue error/too-costly: The search needs more backend work than one request may use.
  ```

  The same unfiltered command with `--param _count=3 --max-pages 1` exited 0 in an earlier run, recorded only in an
  archived transcript; it is not the Orchid-filtered `_count=3` request above. It printed `page 1: matches=3
  includes=6 outcomes=0`, a `stopped after 1 page(s): more pages are available (not fetched).` line, and
  `summary: pages=1 matches=3 includes=6 outcomes=0`. That unfiltered page includes control Patients, which is fine
  here because it is not the Orchid walkthrough.
- **Token lists hold at most 3 values.** A list of four or more values gets 400 `too-costly`:

  ```powershell
  dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _id=dup,ref-a,ref-b,east-only --read none
  ```

  Observed, exit 4:

  ```text
  error: The request failed with HTTP 400 (BadRequest).
    issue error/too-costly: The search needs more backend work than one request may use.
  ```

  The host sends generated `_id` lists for includes and `_has`, so the same bound applies to them. By the documented
  rules, an include fetch for more than 3 targets on one owner is sent as consecutive lists of at most 3, and a `_has`
  whose generated id list for some owner would hold more than 3 ids gets 400 `too-costly` after its source-side
  sub-queries have run (they are charged to the request's existing call, byte and time budget) and before any primary
  request. Neither was observed.
- **The client's `_include` must be typed.** The typed `Observation:subject:Patient` is the include the gateway's
  `/metadata` advertises. The untyped `Observation:subject` gets 400 `not-supported`:

  ```powershell
  dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Observation --param _id=tok-e-1 --param _include=Observation:subject --read none
  ```

  Observed, exit 4:

  ```text
  error: The request failed with HTTP 400 (BadRequest).
    issue error/not-supported: Search parameter 1 is not supported: the include is not supported on every shard.
  ```
- **Certification depends on the data and the declarations.** The prerequisites are the ones under
  [What you need](#what-you-need); they are not repeated here. When they are not met, the documented fallback is the
  narrower view with 400 `not-supported`. Two earlier observations of that fallback exist, each from its own local
  receipt (kept under `agent-working/`, git-ignored, not published):
  - Client searches: an archived CLI probe, `agent-working/issue-2-linden-task-p11c/native/runs/explore-limits.txt`
    lines 19–26, got 400 `not-supported` for the typed `_include=Observation:subject:Patient` ("the include is not
    supported on every shard") and for a `_has` with a code terminal ("the chain is not supported; one certified
    reference hop is the limit"). That file records no token OR list refused for a client.
  - Admission: a later native test, `agent-working/issue-2-linden-task-v1-b/native/runs/native-reference-path-run1.txt`
    lines 2–5, ran at `751f597`, which already contains the token seed rows (commit `62ce561`), on the product that
    required the typed include in each shard's own declaration. It recorded admission
    narrowing to the reference view, not a client request: "not every shard advertises the Observation:subject:Patient
    include". That file records no client token-OR refusal either.

  The
  [shards README](../../deploy/prototype/shards/README.md#reference-supplement) holds the seed rows, engine pins, the
  declarations and direct probes.
- **No combinations.** Neither path combines with a count-only search (`_summary=count` or `_count=0`), a paged total
  (`_total`) or a `_sort`. `_revinclude` does not combine with any chain; the forward chain does not combine with
  another chain or with an include.
- **Grants for both types.** Per [Search support](../site/status.md), a denied include type is omitted with a generic
  outcome, and the chain needs read grants for both types. This was not observed with a missing grant; the
  documentation states it.

The opt-in integration test
[NativePrototypeReferencePathTests](../../test/Ignixa.Federation.Tests.Integration/Search/NativePrototypeReferencePathTests.cs)
runs these paths through the stock catalog host against two native owners loaded with the collision corpus and the
reference supplement. It is skipped unless `FED_NATIVE_EAST_BASE` and `FED_NATIVE_WEST_BASE` are set. It passed against
the pinned natives at head `3534884` on 2026-12-16. This guide's outputs came from the sample CLI instead. Neither is
a certification of a deployment. For the sample's own options and exit codes, see its
[README](../../samples/Ignixa.Federation.SampleClient/README.md).

## Check the collision with the acceptance driver

[collision_walkthrough.py](client-acceptance/collision_walkthrough.py) is a small read-only driver. It builds the
[.NET sample](../site/sample-client.md), runs it five times for the oracle case from "What counts as success?" and the
two reference paths from "Follow included and chained results", and judges the sample's printed output:

| Run | Query | Required result |
| --- | --- | --- |
| `walk` | `Patient?name=Orchid&_count=1` | Exactly two matches, the first shard base plus `Patient/dup` and the second shard base plus `Patient/dup`, then a read of the first match |
| `given=Eli` | `Patient?name=Orchid&given=Eli&_count=1` | Exactly one match, the first shard base plus `Patient/dup`, then a read of that URL |
| `given=Gus` | `Patient?name=Orchid&given=Gus&_count=1` | Exactly one match, the second shard base plus `Patient/dup`, then a read of that URL |
| `revinclude` | `Patient?name=Orchid&_revinclude=Observation:subject&_count=3` | Exactly two matches (each shard base plus `Patient/dup`) and exactly six includes (first base plus `Observation/obs-dup`, `Observation/ref-dup-own`, `Observation/ref-dup-west`; second base plus `Observation/obs-dup`, `Observation/obs-dup-xref`, `Observation/ref-dup-own`), then a read of the first match |
| `chain` | `Observation?subject:Patient.name=Orchid` | Exactly those six Observation URLs as matches and no includes, then a read of the first match |

The sample cannot print a given name, so the two filtered runs bind each given name to its owner through the server's
filter, and each owner's match is read. The alternate read is the default. The two reference runs need the reference
supplement loaded in both owners. The driver does not load fixtures, provision services, or read, set or print
credentials.

### Observed results

- Against the native setup in [How the observed runs were set up](#how-the-observed-runs-were-set-up), at head
  `3534884` on 2026-12-16, the five-run driver printed `verdict: PASS` and exited 0 with `--read alternate`, and again
  with `--read direct`. The direct run
  used a placeholder `SHARD_ACCESS_TOKEN`: the native owners need no token, so per-owner credentials were not tested.
  In both modes the `revinclude` run printed `summary: pages=1 matches=2 includes=6 outcomes=0` and read the first
  `Patient/dup`. The `chain` run printed `summary: pages=1 matches=6 includes=0 outcomes=0` and read
  `Observation/obs-dup` from the first owner, through the federation's alternate route or directly from its `fullUrl`.
  These two PASS runs are the only driver results dated to that head and day.
- With the two `--shard-base` values swapped, it printed `verdict: FAIL` and exited 1, listing the missing and
  unexpected match URLs of the `given=Eli` and `given=Gus` runs. For `revinclude` and `chain`, it also listed the
  owner-specific Observations `ref-dup-west` and `obs-dup-xref` under the wrong owner. This was observed in an earlier
  run of the same setup (receipt `agent-working/issue-2-linden-task-p11c/native/runs/final-driver-7923ae1-swapped.txt`
  lines 41–54, git-ignored and not published), not on 2026-12-16. It is the one earlier observed driver FAIL.

### Expected (not observed in the supplied runs)

These two outcomes come from the source and the driver's behaviour. None of the supplied runs observed either.

- Against a host with no search configured, the host returns HTTP 503 with the message "Search is not configured on
  this host." (from the host's source), so the sample exits 4, and the driver prints `verdict: FAIL` and exits 1.
- Against a **ready** gateway whose capability view lacks `name`, the search is refused with HTTP 400 `not-supported`
  before any owner is searched or read. This applies only to such a ready gateway: the stock catalog requires `name`
  for admission (`RequiredCodes` and the capability projection in
  `src/Ignixa.Federation.Shards/Capabilities/Refresh/PrototypeBackendCatalog.cs`, lines 96 and 160–164), so a stock
  gateway over owners that lack `name` is not admitted at all. For the ready gateway, the sample then prints no
  matches and no summary and exits 4, and the driver prints `verdict: FAIL` and exits 1.

A PASS is evidence about the federation you ran it against, not a certification of a deployment.

### Prepare the fixture and credentials

Use only synthetic data in disposable shards you own. Never point the driver at real patient data or at a shared
environment.

- Load the two collision seeds, `test/fixtures/federation-oracle/seeds/collision/east.json` and `west.json`, into two
  fresh shards as the oracle's
  [harness contract](../../test/fixtures/federation-oracle/README.md#harness-contract) describes: ids preserved, and
  the reserved `https://fhir-{east,west}.example.org/` bases replaced with the real shard bases. This guide does not
  script the writes.
- For the `revinclude` and `chain` runs, also load the reference supplement,
  `test/fixtures/federation-oracle/seeds/reference/east.json` and `west.json`, the same way. The
  [prototype shards script](../../deploy/prototype/shards/README.md) loads both sets. The caller's role must grant
  `Observation` as well as `Patient`.
- Register both shards in the federation with distinct aliases, and turn proxy reads on for the alternate read.
- Reach the federation over trusted HTTPS. The sample accepts only absolute `https` bases.

Search needs `FEDERATION_ACCESS_TOKEN`; an anonymous search gets 401. `SHARD_ACCESS_TOKEN` is needed only for
`--read direct`. Tokens are never passed as arguments. The sample reads them from the environment, entered without
echo:

```powershell
$env:FEDERATION_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Federation token')).Password
$env:SHARD_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Shard token')).Password   # only for --read direct
```

The driver's `--read direct` sends the one `SHARD_ACCESS_TOKEN` to both owners: the `walk` run lists both shards and
reads whichever holds the first match, each `given=` run lists and reads only its own owner, and the `revinclude`
and `chain` runs list both shards, like `walk`, and read whichever holds the first match. Use `direct` only
when one credential is safe and intended for either owner, or when neither owner requires one. When the owners need
separate credentials, run the driver with `--read alternate` (the gateway reads with its own identity) and use the
per-owner direct commands in "Choose a read route and its credential" above. A well-scoped `FEDERATION_ACCESS_TOKEN`
remains separate either way and is never sent to an owner.

The driver inherits that environment. Clear the tokens when you finish:

```powershell
Remove-Item Env:FEDERATION_ACCESS_TOKEN, Env:SHARD_ACCESS_TOKEN -ErrorAction SilentlyContinue
```

### Run the driver

Replace the example bases with yours. Give the owner of Orchid Eli first and the owner of Orchid Gus second:

```powershell
python -B docs/guides/client-acceptance/collision_walkthrough.py `
    --base 'https://fed.example/fhir/' `
    --shard-base 'https://fhir-east.example.org/' --shard-base 'https://fhir-west.example.org/' `
    --read alternate
```

| Option | Meaning |
|---|---|
| `--base <url>` | The federation base URL, in the plain form described below the table. |
| `--shard-base <url>` | A shard base URL, in the same plain form; give it twice: first the owner of Orchid Eli, then the owner of Orchid Gus. |
| `--read alternate\|direct` | Default `alternate`. `direct` passes the shard bases to the sample as `--direct-shard` (both for `walk`, `revinclude` and `chain`, the run's own owner for each `given=` run) and sends the one `SHARD_ACCESS_TOKEN` to both owners, so use it only with a credential intended for both (see "Prepare the fixture and credentials" above). |
| `--max-pages N` | Page limit passed to the sample. Default 10, minimum 3. |
| `--dotnet PATH` | The `dotnet` to use. Default `dotnet`. |

A base must be an absolute `https` URL with no userinfo, query or fragment. The host and path must already be in the
form .NET prints, because the sample prints URLs through .NET's `Uri`, which rewrites some spellings. The driver adds a
missing trailing `/` but otherwise passes a base to the sample as given. It builds each expected URL from a base with
the scheme and host lowercased and port 443 dropped, as .NET prints them, and compares each printed URL to it exactly:
no case folding, port, version or trailing-slash tolerance. A host name is dot-separated labels of ASCII letters,
digits and internal hyphens (no underscores, no leading or trailing hyphen, at most 63 characters each), with a single
trailing dot allowed; or an IP literal in its canonical form (dotted-decimal IPv4, or compressed IPv6 in brackets
without an embedded IPv4 part); a name made only of decimal or `0x` hex labels is read as IPv4. The path may use only
`A-Z a-z 0-9 - . _ ~ ! $ & ' ( ) * + , ; = : @ /`, with no `.` or `..` segment: no percent-encoding, backslashes,
spaces or non-ASCII characters. Any other spelling, such as `https://fed.example/gateway/../fhir/`, is a usage error
(exit 2) before anything is built.

The driver builds the sample in Release, then runs the five sample commands from the table above, the equivalent of
the commands in [Run and adapt the .NET sample](../site/sample-client.md). Before each run it prints a header such as
`== walk: Patient?name=Orchid&_count=1 ==`, followed by the sample's own stdout and stderr. It then prints
`verdict: PASS` or `verdict: FAIL`, with one `- <reason>` line per failed check; a reason from one of the runs starts
with that run's label, such as `- given=Gus: …`, and a build failure has none. PASS needs all five runs to
pass. Exit code: 0 for PASS, 1 for FAIL, 2 for a usage error.

The sample omits the access tokens it is given and resource bodies, but anything the server supplied can appear in its
output: OperationOutcome issue text, and the URLs, shard aliases and resource ids on match, include and read lines.
The sample strips control characters but does not otherwise vet server text, so the output can contain sensitive data.
Review it before sharing.

### What the driver checks

For each of the five runs:

- The sample exits 0, and every output line matches the sample's line grammar.
- Each page header agrees with the lines under it, and no page has more than one match (an empty trailing page is
  allowed). The `revinclude` run is the exception: a page may have up to 3 matches. The `chain` run's six matches
  are checked as an exact set instead.
- The run terminates: no `stopped after` line, and no more pages than `--max-pages`.
- Include lines appear only in the `revinclude` run, and no run has an outcome line. The summary agrees with the
  pages: matches=2 for `walk`, 1 for each `given=` run, 2 for `revinclude` and 6 for `chain`; includes=6 for
  `revinclude` and 0 for every other run; outcomes=0.
- The matches are exactly the expected owner URLs from the run table, with no repeat across pages. In `revinclude`,
  the includes are exactly the six expected include URLs, also with no repeat, and each page's includes are exactly
  those that reference that page's matches (a page's includes are computed from its own matches only). These are the
  URLs as the sample prints them: reduced to scheme, authority and path, and normalised by .NET's `Uri`. They are not the
  raw Bundle `fullUrl` or the request sent on the wire.
- Every match and include has a shard alias, and in `walk` the two aliases differ. Each `given=` run's match, and each
  `revinclude` and `chain` entry, carries the alias `walk` printed for its owner's `Patient/dup`.
- Exactly one read line, in the requested mode. For `alternate`, the printed URL is the federation base plus
  `shards/<alias>/<Type>/<id>` for the read match's alias, with `Patient/dup` in the Patient runs and the first
  match's `Observation/<id>` in `chain`. For `direct`, it is that match's printed URL. In `walk`, `revinclude` and
  `chain` the read match is the first one; in each `given=` run it is the run's own owner URL. With `direct`, the two
  filtered runs read both owners' `Patient/dup` from the owners themselves. With `alternate`, they read through the two
  distinct aliases the gateway attached to the owners' matches; the sample's output cannot show which server served
  each body.

### What it does not check

- Resource bodies. "What counts as success?" requires the east `Patient/dup` to carry the given name `Eli` and the
  west one `Gus`. The sample prints no bodies on purpose, so the driver relies on the server's `given` filter to tie
  each name to its owner. Check the bodies on the wire, as the observed run did.
- The `search.mode` of a match. The sample prints an absent mode as `match`, so a missing mode passes. An `include`
  line does mean `search.mode` `include`.
- The `Observation.subject` references of the includes and matches. The sample prints none.
- Reads of includes. The CLI never reads one.
- The `_include`, `_has` and token-list searches and the refusals around them, beyond the single runs shown in
  "Follow included and chained results". The driver runs only the five searches above.
- The other oracle cases.
- HTTP details beyond what the sample reports.

### Test the driver

The driver has unit tests that use synthetic sample output only and need no network:

```powershell
python -B docs/guides/client-acceptance/test_collision_walkthrough.py
```

CI does not run them.
