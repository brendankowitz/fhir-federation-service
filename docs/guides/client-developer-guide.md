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

The shipped `PrototypeCatalog` profile proves only Patient `_id` and `given` search, plus the owner-qualified Patient
read. It does not admit `name`. So this walkthrough searches by id, not by name. The
[prototype shards README](../../deploy/prototype/shards/README.md) starts two stock shards seeded with the collision
corpus: east serves `Patient/dup` as Eli, and west serves `Patient/dup` as Gus. For the mode and its registration, see
[Bind a backend](../site/binding.md).

Run the sample against your federation. Replace the example base with yours. Set the token as in
"Prepare the fixture and credentials" below, and clear it when you finish:

```powershell
dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --base 'https://fed.example/fhir/' --type Patient --param _id=dup --param _count=1 --max-pages 10 --read alternate
```

This is what to expect, not captured output. You should see two matches, one per page. Each is a `Patient/dup` with a
different owner and a different shard alias: east's is Eli, and west's is Gus. Each match carries an owner-qualified
alternate link, `<federation base>shards/<alias>/Patient/dup`. The two alternates differ only by alias.

The CLI reads only the first match, through its alternate. To read the other owner's alternate, use library code
(`FederatedEntry.Alternate`; see [Read a match](../site/client-reads.md)). The CLI omits resource bodies, so confirm
Eli and Gus in the page stream or in the read result. If you collapsed the two matches by `Patient/dup`, you would
lose one patient.

This guide has not yet run this walkthrough against a configured prototype federation. No output is shown.

## Check the collision with the acceptance driver

[collision_walkthrough.py](client-acceptance/collision_walkthrough.py) is a small read-only driver. It builds the
[.NET sample](../site/sample-client.md), runs it once with the broader oracle case from "What counts as success?"
(`Patient?name=Orchid&_count=1`, with the alternate read by default), and judges the sample's printed output.
It does not load fixtures, provision services, or read, set or print credentials.

### What happens today

Against a host with no search configured, the sample gets HTTP 503 with the message "Search is not configured on
this host." and exits 4. The driver then prints `verdict: FAIL` and exits 1. A configured host also needs caller
authentication and a backend; see [Operate a gateway](../site/operator.md) and [Search support](../site/status.md).
The shipped `PrototypeCatalog` profile does not admit `name`. Against a prototype-catalog federation, the driver's
search is refused and it reports FAIL. A PASS needs a federation whose shards are admitted for `name`.
No passing run against a configured, seeded federation has been captured yet, so do not treat the walkthrough as
green.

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

Tokens are optional: leave them unset for an anonymous fixture. They are never passed as arguments. The sample reads
them from the environment, entered without echo:

```powershell
$env:FEDERATION_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Federation token')).Password
$env:SHARD_ACCESS_TOKEN = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Shard token')).Password   # only for --read direct
```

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
| `--base <url>` | The federation base URL. |
| `--shard-base <url>` | A shard base URL; give it twice, once per shard. |
| `--read alternate\|direct` | Default `alternate`. `direct` passes both shard bases to the sample as `--direct-shard` and uses `SHARD_ACCESS_TOKEN`. |
| `--max-pages N` | Page limit passed to the sample. Default 10, minimum 3. |
| `--dotnet PATH` | The `dotnet` to use. Default `dotnet`. |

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
