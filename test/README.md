# Tests

Test projects use xunit.v3 on Microsoft.Testing.Platform, with Shouldly.

| Project | Covers |
|---|---|
| `Ignixa.Federation.Core.UnitTests` | The `Core` telemetry names (`FederationTelemetry`) and the absence of HTTP and hosting references. Identity types, the shard contract types, shard registry validation, the registry version hash against golden values, `FederationOptions` validation, binding the spec §4.2 example, and the absence of public setters on contract types. The unsorted page executor (`Execution/`) against scripted in-memory shard clients: the first live shard queried alone, then bounded speculative fanout that counts buffered pages; emission in registry ordinal then backend order, including short and empty pages, out-of-order completion, and entries that share a type and id on different shards; needed versus speculative failures and cancellation; the page-fetch budget; cursor cycles, including across continuations; and resuming from a continuation, including replay of a partially emitted page and a missing replay anchor. It does not use HTTP or a live backend. |
| `Ignixa.Federation.Shards.UnitTests` | `ShardActivity` spans for backend calls. |
| `Ignixa.Federation.Tests.Integration` | The hosted `Api`: `/health/live` and `/health/ready`, including which checks each endpoint runs; primary search, proxied reads and `/metadata` against test-owned loopback shards; and a configured host with no capabilities view, which stays up, reports `search-capabilities` not ready and refuses every capability route with a 503 before it touches a shard. The observed-page comparator for the differential oracle harness (`Oracle/`), which checks hand-authored searchset pages against the [federation-oracle fixtures](fixtures/federation-oracle/README.md). The high-availability drills (`Drills/`), which run alone in one collection and log timed detect, impact, recover and verify phases for the [recovery runbook](../docs/site/recovery.md). It does not run a live backend. |
| `Ignixa.Federation.SampleClient.UnitTests` | The [sample client](../samples/Ignixa.Federation.SampleClient/README.md) against scripted HTTPS responses from an in-memory `HttpMessageHandler`: opaque `next` paging, match, include and `OperationOutcome` entries, keeping entries that share a type and id apart by `fullUrl`, the source-shard alias, `410 Gone` surfaced as a restart, errors that hide bodies and tokens, credential confinement for `next`, alternate and direct-shard reads, transports that do not follow redirects, and the CLI. It does not run a federation, shards, or a live backend. |
| `Ignixa.Federation.Tests.Placement` | Fixture truth for which shard holds each authoritative copy of a resource, and the detector that judges observed searchset pages against it. Snapshots of published east and west shards and an unpublished stage that holds receipted copies; construction invariants on those snapshots; and detection of missing, duplicate and non-authoritative copies across search, chained, `_include`/`_revinclude` and `_summary=count` walks, a staged copy leaking through a host that registers the stage, and malformed pages, which are reported as invalid artifacts that hide every other finding. It has no `ProjectReference` and no product package, so it runs offline and no product type can reach its fixtures. |
| `Ignixa.Federation.Placement.Sql.UnitTests` | The [placement SQL schema](../docs/vnext/placement-sql.md) runner without a database: script names, checksums over LF-normalized text without a byte-order mark, the one-batch rule, loading the static set catalog from embedded fixtures, and the history checks for drift, a database ahead of the binary, gaps and out-of-order rows. |
| `Ignixa.Federation.Tests.PlacementSql` | The same runner against SQL Server in Docker through Testcontainers: fresh install and rerun, every fail-closed refusal leaving the database unchanged, a failed script leaving no partial DDL, the applock between concurrent migrators and its timeout, `_BIN2` and `varbinary` exact comparison in a case-insensitive database, and the migrator and runtime identities with their exact grants. It is not in the solution; it runs in `.github/workflows/placement-sql.yml`. |

`Ignixa.Federation.Tests.Compatibility` is deferred. The spec plans it for certified backend profile runs ([§12.1](../docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#121-projects), [§15](../docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#15-testing)), and it will arrive in a later PR.

## Commands

Run from the repository root with the SDK pinned by `global.json`.

```sh
dotnet test --solution Ignixa.Federation.slnx -c Release
dotnet test --project test/Ignixa.Federation.Core.UnitTests/Ignixa.Federation.Core.UnitTests.csproj -c Release
dotnet test --project test/Ignixa.Federation.Tests.Placement/Ignixa.Federation.Tests.Placement.csproj -c Release
dotnet test --project test/Ignixa.Federation.Shards.UnitTests/Ignixa.Federation.Shards.UnitTests.csproj -c Release --filter-class Ignixa.Federation.Shards.UnitTests.Diagnostics.ShardActivityTests
dotnet test --project <csproj> -c Release --filter-method "*TagNames_AreTheDocumentedValues"
```

Use `--filter-class` and `--filter-method` with `--project`, not with `--solution`. See [AGENTS.md](../AGENTS.md) for why, and for the rule that every test project needs at least one test.
