# Container differential oracle

`Ignixa.Federation.Tests.ContainerOracle` runs the federation differential oracle against real shard containers. It
uses no Azure. Like the backend contracts, it is not in `Ignixa.Federation.slnx`: it needs Docker.
[`container-oracle.yml`](../../.github/workflows/container-oracle.yml) runs it on every pull request to `main`, with
one job per scenario, `--fail-skips on` and each scenario's test count as `--minimum-expected-tests`.

```
dotnet run --project test/Ignixa.Federation.Tests.ContainerOracle -c Release -- --fail-skips on --filter-class '*ReferenceOracleTests' --minimum-expected-tests 16
```

## What one scenario does

1. **Derives** the admission the stock catalog must reach, from the scenario's seeds and the
   [pinned-image snapshot](../Ignixa.Federation.Tests.Integration/Oracle/pinned-image-capabilities.json) alone
   (`ExpectedAdmission`, `PinnedImageCapabilities`). It never reads the gateway or calls product code.
2. **Starts the containers.** They run on one private SQL Server: Microsoft FHIR Server R4 (`west`), Ignixa tenant 1
   (`east`) and, for the unique-id corpus, a second Ignixa as the oracle server. All are pinned by digest and serve
   HTTPS with a certificate generated for the run. The job log shows each container's `/metadata` software block.
3. **Seeds** under the start.py grammar (`OracleSeedSet`), Patients first, rewriting placeholder subjects. It then reads
   every resource back and waits until the seeds are searchable.
4. **Starts two gateway hosts**, the real `Program` in `PrototypeCatalog` mode under the image pins: a plain one, and one
   that lists `Observation.subject:Patient` as Passthrough. Both must admit the derived view (`/metadata`), or stay cold
   when nothing is admissible.
5. **Runs the planned cases** (`OracleCasePlan`):
   - *Compared*: every gateway page must meet the expectation (`OraclePageComparator`), and the request must have caused
     at least one shard send. The plan refuses a compared case whose expectation is empty, so an always-empty gateway
     can't pass one.
   - *Absent value*: compared the same way, but it searches a value no seed holds and expects nothing. It is labelled
     and counted separately, never as positive coverage.
   - *Refused*: the exact status and issue code, with no shard send caused by the request. `CaseSends` counts sends
     through .NET's HTTP tracing, under a key unique to each case execution, so background admission traffic and
     other runs of the same case id (another scenario, or a rerun) are excluded.
   - *Passthrough equivalence*: the shards run the chain natively and the merged result must meet the manifest's
     Passthrough answer.
   - *Negative control*: the merged cross-shard result must fail the distributed expectation with exactly
     `missing match Observation/obs-orchid-2`.

Native and oracle pages from Ignixa sometimes carry relative `fullUrl`s. These are resolved against the base the page was
fetched from, and the job log records it.

## Scenarios and test counts

| Class | Scenario | Minimum tests | Today |
|---|---|---|---|
| `UniqueIdColocatedOracleTests` | `unique-id-colocated` | 10 | Patient view; 3 compared with the oracle server, 5 × `400 not-supported`; Passthrough equivalence |
| `UniqueIdCrossShardOracleTests` | `unique-id-cross-shard` | 11 | Patient view; 3 compared, 5 × `400 not-supported`; Passthrough equivalence; negative control |
| `CollisionOracleTests` | `collision` | 7 | Patient view; 1 compared, 5 × `400 not-supported` |
| `ReferenceOracleTests` | `reference` (start.py's corpora) | 16 | full view (observed in a local Docker run on 16 December 2026; a local observation, not a CI result); 12 compared, 1 absent value, 2 refused: `ref.token.4` as `400 too-costly` and the Passthrough chain as `400 not-supported` |

Each minimum (`--minimum-expected-tests`) is one admission check plus the scenario's planned cases; the run has exactly
that many. Case ids never depend on the derived admission, so the counts stay fixed when the expectations change.

## Token arity

Arity 1 (`ref.token.1`) searches the present code `oracle-code`; it is a plain token search, compared in every view.
The absent code (`ref.token.absent`) is its own labelled absent-value case.

The token-OR cases (arities 2 and 3), `_include` and `_has` are positive comparisons, and arity 4 is the exact over-cap
refusal (`400 too-costly`), because both of the following hold. Had either failed, all of them would be exact
`not-supported` refusals.

- **Seeds.** The seeds witness token arity (`ExpectedAdmission`): the v1-B supplement to `seeds/reference` (#66) adds a
  Patient and four `tok-` Observations per owner.
- **Include declaration.** Every owner's include declaration qualifies (`PinnedImageCapabilities`). Both images declare
  only the untyped `Observation:subject`, and the gateway accepts it. The switch `ProductAcceptsUntypedIncludeDeclaration`
  encodes the gateway product's declaration rule and nothing else. It is `true`.

Of the reference scenario's 15 planned cases, 12 are compared (`ref.patient.name`, `ref.chain.given`, `ref.chain.name`,
`ref.chain.name.paged`, `ref.revinclude`, `ref.revinclude.paged`, `ref.include`, `ref.token.1`, `ref.token.2`,
`ref.token.3`, `ref.patient.ids.3`, `ref.has`), one is the absent value (`ref.token.absent`) and two are refused:
`ref.token.4` with `400 too-costly`, and `ref.chain.passthrough` with `400 not-supported`, because the host that lists
`Observation.subject:Patient` as Passthrough refuses chains. The breakdown is derived from `OracleCasePlan` and
`ExpectedAdmission`, and `OracleCasePlanTests` pins it offline. A local Docker run on 16 December 2026 observed it: 16
tests, 16 succeeded, 0 failed, 0 skipped, with the full view admitted. That run is a local observation, not a CI
result; the container-oracle workflow runs every scenario, including `reference`, on each pull request to main.

Two guards catch a stale switch:

- **Offline:** a switch that is on while no pinned image qualifies fails.
- **On containers:** a gateway that stays on the reference view while the switch is on fails the admission check, because
  the expectation is the full view. A gateway that certifies while the switch is off would fail it the other way.
