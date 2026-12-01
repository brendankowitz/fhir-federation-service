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

The shipped `PrototypeCatalog` profile admits only Patient `_id` and `given` search, plus the owner-qualified Patient
read. It does not admit `name`, includes or chaining. So the shipped client can search by id, which returns both
patients, or by given name, which selects one — not by the oracle's `name=Orchid` query.
For the mode and its registration, see [Bind a backend](../site/binding.md) and [Search support](../site/status.md).

You need:

- A ready gateway in `Federation:Backend:Mode=PrototypeCatalog` whose two owners both passed admission, with proxy
  reads enabled for `--read alternate`. The [prototype shards README](../../deploy/prototype/shards/README.md) is one
  way to start two seeded stock shards: east serves `Patient/dup` as Eli, and west serves `Patient/dup` as Gus. The
  observed runs below used synthetic HTTPS owners instead.
- A federation base reached over trusted HTTPS. The sample rejects other bases.
- `FEDERATION_ACCESS_TOKEN` is required here because the gateway authenticates callers; an anonymous search gets 401.
  Set tokens without echo, as in "Prepare the fixture and credentials" below, and clear them when you finish.
  `FEDERATION_ACCESS_TOKEN` is the caller's federation bearer token: its audience is the federation application, and an
  app role grants `Patient`. A SMART scope in `scp` or `scope` is refused with 403, even alongside a granted role.

### Search by id

Run the sample against your federation. Replace the example base with yours:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _id=dup --param _count=1 --max-pages 10 --read alternate
```

This is an observed run, not a copy of your output. The owner bases were replaced with placeholders, and the shard
aliases are specific to that fixture; yours will differ:

```text
page 1: matches=1 includes=0 outcomes=0
match  <east owner base>Patient/dup  (shard=k7q2)
page 2: matches=1 includes=0 outcomes=0
match  <west owner base>Patient/dup  (shard=p9xm)
summary: pages=2 matches=2 includes=0 outcomes=0
Patient/dup read via alternate from <federation base>shards/k7q2/Patient/dup
```

The sample exited 0. What this output shows:

- Two raw matches, one per page, with distinct owner URLs and distinct shard aliases.
- Paging ended: no `stopped after` line.
- The first match was read through its owner-qualified alternate, `<federation base>shards/<alias>/Patient/dup`.

What it does not show:

- Resource bodies. The CLI prints none, so Eli and Gus were not confirmed by this output. In the observed run, separate
  wire checks compared the exact resource bytes, the owner URLs and `Content-Location` on the reads.
- The `name=Orchid` oracle case. A passing `_id` search is not a pass of the
  [acceptance driver](#check-the-collision-with-the-acceptance-driver).
- Behaviour against native FHIR servers. The observed owners were synthetic HTTPS simulators.

If you collapsed the two matches by `Patient/dup`, you would lose one patient.

### Select the other patient

The CLI reads only the first match. To read the other physical `Patient/dup`, narrow the query so that it is the only
match. In the observed run, `given=Gus` selected west alone, and the alternate read through west's alias succeeded:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param given=Gus --max-pages 10 --read alternate
```

The run had one page and one match, and exited 0. In code, iterate the matches and read each one with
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

In the observed runs, the first read east's `Patient/dup` and the second read west's, and both exited 0. When
`given=Gus` was run with `--read direct` and only east was listed, the search returned the west match and the summary
as usual, then the sample refused the direct read with exit code 5 and sent no read request to west. The same query with
`--read alternate` still succeeded through the authorized gateway. Exit code 5 means a link was refused before it was
requested: a `next` link or the match's read link was outside the allowed scope, or, for `--read alternate`, the match
had no alternate link (for example, proxy reads are off). Exit code 4 is a federation or HTTP error. See the sample's
[exit codes](../../samples/Ignixa.Federation.SampleClient/README.md#exit-codes).

### Status

This was observed against the stock authenticated gateway in `PrototypeCatalog` mode, with the unmodified sample and
two synthetic HTTPS owners. The observed runs also saw an anonymous search get 401, a caller without a granted role get
403, and the Patient-only profile refuse forward include, reverse include and chaining with 400. Positive acceptance
against native FHIR servers, and the stronger `name=Orchid` driver acceptance, remain open.

## Check the collision with the acceptance driver

[collision_walkthrough.py](client-acceptance/collision_walkthrough.py) is a small read-only driver. It builds the
[.NET sample](../site/sample-client.md), runs it once with the broader oracle case from "What counts as success?"
(`Patient?name=Orchid&_count=1`, with the alternate read by default), and judges the sample's printed output.
It does not load fixtures, provision services, or read, set or print credentials.

### What happens today

Against a host with no search configured, the sample gets HTTP 503 with the message "Search is not configured on
this host." and exits 4. The driver then prints `verdict: FAIL` and exits 1. A configured host also needs caller
authentication and a backend; see [Operate a gateway](../site/operator.md) and [Search support](../site/status.md).
The shipped `PrototypeCatalog` profile does not admit `name`. Against a ready `PrototypeCatalog` gateway (the same one
used for the `_id` walkthrough above), the `name=Orchid` search was refused with HTTP 400 `not-supported` before any
owner was searched or read. The sample printed no matches and no summary and exited 4, and the driver printed
`verdict: FAIL` and exited 1. A PASS needs a federation whose owners are admitted for `name`.
The `_id` walkthrough above was observed, but it does not exercise `name` and is not a driver pass. No passing driver
run (`name=Orchid`) has been captured, so do not treat the driver walkthrough as green.

### Prepare the fixture and credentials

Use only synthetic data in disposable shards you own. Never point the driver at real patient data or at a shared
environment.

- Load the two collision seeds, `test/fixtures/federation-oracle/seeds/collision/east.json` and `west.json`, into two
  fresh shards as the oracle's
  [harness contract](../../test/fixtures/federation-oracle/README.md#harness-contract) describes: ids preserved, and
  the reserved `https://fhir-{east,west}.example.org/` bases replaced with the real shard bases. This guide does not
  script the writes.
- Register both shards in the federation with distinct aliases, and turn proxy reads on for the alternate read.
- Reach the federation over trusted HTTPS. The sample accepts only absolute `https` bases.

Search needs `FEDERATION_ACCESS_TOKEN`; an anonymous search gets 401. `SHARD_ACCESS_TOKEN` is needed only for
`--read direct`. Tokens are never passed as arguments. The sample reads them from the environment, entered without
echo:

```powershell
$env:FEDERATION_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Federation token')).Password
$env:SHARD_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Shard token')).Password   # only for --read direct
```

The driver's `--read direct` lists both shards, so the single `SHARD_ACCESS_TOKEN` goes to whichever owner holds the
first match. Use `direct` only when one credential is safe and intended for either owner, or when neither owner
requires one. When the owners need separate credentials, run the driver with `--read alternate` (the gateway reads with
its own identity) and use the per-owner direct commands in "Choose a read route and its credential" above. A
well-scoped `FEDERATION_ACCESS_TOKEN` remains separate either way and is never sent to an owner.

The driver inherits that environment. Clear the tokens when you finish:

```powershell
Remove-Item Env:FEDERATION_ACCESS_TOKEN, Env:SHARD_ACCESS_TOKEN -ErrorAction SilentlyContinue
```

### Run the driver

Replace the example bases with yours:

```powershell
python -B docs/guides/client-acceptance/collision_walkthrough.py `
    --base 'https://fed.example/fhir/' `
    --shard-base 'https://fhir-east.example.org/' --shard-base 'https://fhir-west.example.org/' `
    --read alternate
```

| Option | Meaning |
|---|---|
| `--base <url>` | The federation base URL, in the plain form described below the table. |
| `--shard-base <url>` | A shard base URL, in the same plain form; give it twice, once per shard. |
| `--read alternate\|direct` | Default `alternate`. `direct` passes both shard bases to the sample as `--direct-shard` and sends the one `SHARD_ACCESS_TOKEN` to whichever owner holds the first match, so use it only with a credential intended for both owners (see "Prepare the fixture and credentials" above). |
| `--max-pages N` | Page limit passed to the sample. Default 10, minimum 3. |
| `--dotnet PATH` | The `dotnet` to use. Default `dotnet`. |

A base must be an absolute `https` URL with no userinfo, query or fragment. The host and path must already be in the
form .NET prints, because the sample prints URLs through .NET's `Uri`, which rewrites some spellings. The driver adds a
missing trailing `/` but otherwise passes a base to the sample as given; scheme and host case and port 443 are
normalised only when it compares URLs. A host name is dot-separated labels of ASCII letters, digits and internal
hyphens (no underscores, no leading or trailing hyphen, at most 63 characters each), with a single trailing dot
allowed; or an IP literal in its canonical form (dotted-decimal IPv4, or compressed IPv6 in brackets without an
embedded IPv4 part); a name made only of decimal or `0x` hex labels is read as IPv4. The path may use only
`A-Z a-z 0-9 - . _ ~ ! $ & ' ( ) * + , ; = : @ /`, with no `.` or `..` segment: no percent-encoding, backslashes,
spaces or non-ASCII characters. Any other spelling, such as `https://fed.example/gateway/../fhir/`, is a usage error
(exit 2) before anything is built.

The driver builds the sample in Release, then runs the equivalent of the sample command in
[Run and adapt the .NET sample](../site/sample-client.md) and prints the sample's own stdout and stderr. It then
prints `verdict: PASS` or `verdict: FAIL`, with one `- <reason>` line per failed check. Exit code: 0 for PASS, 1 for
FAIL, 2 for a usage error.

The sample omits the access tokens it is given and resource bodies, but anything the server supplied can appear in its
output: OperationOutcome issue text, and the URLs, shard aliases and resource ids on match, include and read lines.
The sample strips control characters but does not otherwise vet server text, so the output can contain sensitive data.
Review it before sharing.

### What the driver checks

- The sample exits 0, and every output line matches the sample's line grammar.
- Each page header agrees with the lines under it, and no page has more than one match (an empty trailing page is
  allowed).
- The run terminates: no `stopped after` line within `--max-pages`.
- No page carries an include or outcome line, and the summary agrees with the pages: matches=2, includes=0 and
  outcomes=0.
- The matches are exactly the two expected URLs, each shard base plus `Patient/dup`, with no repeat across pages.
  These are the URLs as the sample prints them: reduced to scheme, authority and path, and normalised by .NET's
  `Uri`. They are not the raw Bundle `fullUrl` or the request sent on the wire.
- Every match has a shard alias, and the two aliases differ.
- Exactly one read line, in the requested mode. For `alternate`, the printed URL is the federation base plus
  `shards/<first match's alias>/Patient/dup`. For `direct`, it is the first match's printed URL.

### What it does not check

- Resource bodies. "What counts as success?" requires the east `Patient/dup` to carry the given name `Eli` and the
  west one `Gus`. The sample prints no bodies on purpose, so the driver cannot see them.
- Includes, chains and the other oracle cases.
- HTTP details beyond what the sample reports.

### Test the driver

The driver has unit tests that use synthetic sample output only and need no network:

```powershell
python -B docs/guides/client-acceptance/test_collision_walkthrough.py
```

CI does not run them.
