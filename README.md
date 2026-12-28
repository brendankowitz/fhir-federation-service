<div align="center">
  <img src="assets/ignixa-federation-logo.svg" alt="Ignixa Federation logo" width="120"/>
  <h1>Ignixa Federation</h1>
  <p>
    <b>One read-only FHIR R4 search endpoint in front of many FHIR servers</b>
  </p>

[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![CI](https://github.com/brendankowitz/fhir-federation-service/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/brendankowitz/fhir-federation-service/actions/workflows/ci.yml)
[![FHIR R4](https://img.shields.io/badge/FHIR-R4-orange)](https://hl7.org/fhir/R4/)
[![Status: early implementation](https://img.shields.io/badge/status-early%20implementation-orange)](#project-status-by-capability)

</div>

---

> **Project status.** Core search planning and execution components are implemented and covered by scripted unit tests. The authenticated search API ([#17](https://github.com/brendankowitz/fhir-federation-service/pull/17)) and the verified HTTPS shard backend ([#19](https://github.com/brendankowitz/fhir-federation-service/pull/19)) have merged. The earlier scaffold served health checks only. The merged API needs host configuration, a capability view, and a request-metered shard client to serve searches. The stock host composes the shard backend and its admission source only when `Federation:Backend:Mode=PrototypeCatalog` is set, and admits only owners that match one of its pinned prototype profiles. Offline integration tests with synthetic loopback owners cover that path, and a CI differential oracle runs it against the pinned Microsoft FHIR Server and Ignixa containers ([#65](https://github.com/brendankowitz/fhir-federation-service/pull/65)), with synthetic shard credentials and shard authorization disabled, so stock Azure credential acquisition (managed identity or client credentials) is not exercised. **This is not a production-ready release.** Version 1.0.0 is prepared in source ([CHANGELOG](CHANGELOG.md), marked Unreleased) but has not been released: there is no `v1.0.0` tag and no published image, and it awaits the owner's sign-off. The stock backend is an opt-in prototype admitted only against its pinned profiles, not a certified production backend. The 16- and 50-shard load figures come from synthetic loopback owners only. The [v1 security audit](docs/security/v1-audit.md) found no Critical or High issues and records one Medium risk (M-1, a shared per-shard circuit breaker), mitigated by the gateway's default caller admission limits but not eliminated; see the CHANGELOG's Known limitations. The [design spec](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md) defines intended behavior; the [status table](#project-status-by-capability) distinguishes implemented and planned work.

---

## Overview

Ignixa Federation is being built to present N FHIR R4 servers, called shards, as one read-only search endpoint. A configured host can fan out supported searches, merge the answers, and return a `searchset` Bundle with paging links. The merged API uses the Core planner and the unsorted and sorted executors; not every Core execution stage is wired into HTTP.

Large datasets outgrow a single FHIR server and its single write primary. Splitting the data across servers fixes the storage limit but leaves every client to query each server and combine the results. The federation does that work once, in one place, with defined behaviour for paging, ordering, and failure.

The v1 service is designed to be read-only: it will never write to a shard, and a request it cannot answer completely will fail rather than return a partial Bundle. End-to-end behavior is verified in CI against the pinned Microsoft FHIR Server and Ignixa containers only, with synthetic shard credentials and shard authorization disabled, so stock Azure credential acquisition (managed identity or client credentials) is not exercised; other backends are not verified.

![Conceptual federated search: a client queries a gateway that fans out to independent FHIR servers and merges their results](assets/architecture/fhir-federated-querying-at-scale.svg)

This diagram illustrates the target search design. An entry's `fullUrl` identifies its owning shard; a direct read requires authorization at that shard. `Bundle.link[relation=next]` points to the gateway. The capacity arithmetic is illustrative, not a measured storage, latency, or throughput claim.

## ✨ Key Features

The components below describe what is implemented in Core and the API. Core tests use scripted shard clients; they do not prove that the current API runs these behaviors end to end. See the [status table](#project-status-by-capability).

### Implemented in Core

* Search planning, parameter rewriting, and reference classification.
* Unsorted and `_lastUpdated` sorted page executors, exact federated count execution, and page-scoped include / reverse-include execution.
* Distributed forward-chain and depth-one reverse-chain (`_has`) resolution.

### Implemented in the API

* Authenticated read-only FHIR R4 search routes, `/metadata`, and inline HTTP continuations ([#17](https://github.com/brendankowitz/fhir-federation-service/pull/17)). Stock paging needs no store by default. For replay state larger than the inline budget, [configure stock Redis paging](docs/site/server-paging.md#configure-stock-redis-paging) and verify replay across replicas.
* Verified HTTPS shard access and shard configuration ([#19](https://github.com/brendankowitz/fhir-federation-service/pull/19)). The stock host composes it only when `Federation:Backend:Mode=PrototypeCatalog` is set, for owners that pass admission against its pinned prototype profiles.
* Configured hosts install a default strategy for one distributed forward hop. It uses `ForwardChainResolver` to find target witnesses on the first page and reuses saved owner-specific requests on continuation without rediscovering witnesses. The binding does not certify reference paths or query shapes: the stock prototype catalog admits the `Observation.subject:Patient` forward chain only when live witnesses certify that path on every owner, and admits `_include=Observation:subject:Patient`, the distributed `_has` and token OR lists of up to three values only when a second stage certifies token-list arity on every owner as well; otherwise those get 400 before shard search calls. Without a complete witness set the host is ready with the Patient view and answers reference chains with 400 before shard search calls, unless discovery itself hits a contract or credential failure or replaced capability evidence, which leaves the host cold (not ready); when a complete witness set fails a probe the host likewise stays cold and serves no search. Configured hosts likewise bind `RevIncludePageResolver` as the default `IRevIncludePageResolver`, and a host's own registration replaces it. It searches every registered shard for sources that reference exactly the page's emitted matches, by owning shard and ID, so each include keeps its own shard identity. The binding does not certify reverse-include paths either: the prototype catalog admits and advertises `_revinclude=Observation:subject` only when live witnesses certify `Observation.subject:Patient` on every owner. A ready Patient-view host, without a complete witness set, refuses `_revinclude` by GET and form POST with 400 before owner search and does not advertise it; a host left cold by a failed probe or a discovery failure serves nothing. A host that removes the binding answers an admitted `_revinclude` search with 501, on the first page and on replay.

FHIR R4 is the only certified release today. `Federation:Version` selects the release through a version-neutral search specification ([#22](https://github.com/brendankowitz/fhir-federation-service/pull/22)); it defaults to `R4`, and an uncertified value fails startup.

## Project status by capability

| Capability | Status | Spec |
|---|---|---|
| 🏗️ .NET solution, shard registry contract, identity types, and options validation | Done ([#4](https://github.com/brendankowitz/fhir-federation-service/pull/4)) | [§4.2](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#42-shard-registry), [§12.1](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#121-projects) |
| 📊 CI, health endpoints, and telemetry foundations | Done ([#4](https://github.com/brendankowitz/fhir-federation-service/pull/4)) | [§14](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#14-observability), [§16](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#16-phases) |
| 🔎 Query planner, classifier, rewriter, and reference classifier | Done ([#10](https://github.com/brendankowitz/fhir-federation-service/pull/10), [#12](https://github.com/brendankowitz/fhir-federation-service/pull/12)) | [§6](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#6-search-planning), [§7.7](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#77-reference-classifier-shared) |
| 🔎 Unsorted primary page executor | Done ([#9](https://github.com/brendankowitz/fhir-federation-service/pull/9)) | [§7.1](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#71-primary-search-and-emission-order) |
| 🔎 Forward include, reverse include, distributed forward chains, and `_has` | Done ([#13](https://github.com/brendankowitz/fhir-federation-service/pull/13), [#15](https://github.com/brendankowitz/fhir-federation-service/pull/15), [#18](https://github.com/brendankowitz/fhir-federation-service/pull/18)) | [§7.5](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#75-chains-and-_has-depth-1), [§7.6](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#76-includes-and-revincludes-targeted-per-page) |
| 🧭 Sorted `_lastUpdated` page executor | Done ([#16](https://github.com/brendankowitz/fhir-federation-service/pull/16)) | [§7.3](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#73-merge-sorted) |
| 🧭 Exact federated count execution | Done ([#14](https://github.com/brendankowitz/fhir-federation-service/pull/14)) | [§7.1](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#71-primary-search-and-emission-order), [§7.2](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#72-count-only) |
| 🛡️ Authenticated FHIR R4 search API, `/metadata`, and HTTP continuations | Done ([#17](https://github.com/brendankowitz/fhir-federation-service/pull/17)); inline by default, Redis-backed references opt-in | [§5](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#5-request-surface), [§7.4](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#74-continuation-tokens), [§9](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#9-capabilities), [§10](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#10-security) |
| 🛡️ Verified HTTPS shard backend and configuration | Done ([#19](https://github.com/brendankowitz/fhir-federation-service/pull/19)); the stock host composes it only in opt-in `PrototypeCatalog` mode; tested offline with synthetic owners and in CI against the pinned real containers ([#65](https://github.com/brendankowitz/fhir-federation-service/pull/65)), with synthetic shard credentials and shard authorization disabled, so stock Azure credential acquisition (managed identity or client credentials) is not exercised | [§6.2](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#62-backend-strictness-fail-closed-on-dropped-filters), [§9.2](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#92-backend-profiles), [§10.2](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#102-backend-credentials) |
| 💻 Sample client | Done ([#8](https://github.com/brendankowitz/fhir-federation-service/pull/8)); scripted tests only | [samples/README.md](samples/README.md) |
| 🧪 Live backend compatibility and differential federation tests | Done for the pinned images ([#65](https://github.com/brendankowitz/fhir-federation-service/pull/65)): a CI differential oracle runs the stock host over real Microsoft FHIR Server and Ignixa containers; see [real-container evidence](docs/site/status.md#real-container-evidence) | [§15](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#15-testing) |
| 🧪 Load tests at 16 and 50 shards | Measured with synthetic loopback owners only ([#43](https://github.com/brendankowitz/fhir-federation-service/pull/43)); not capacity targets, and no native-backend runs; see [limits](docs/site/limits.md#measured-all-shard-searches) | [§3](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#3-constraints), [§15](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#15-testing) |
| 🔎 Search version-provider selection via `Federation:Version` (VP1) | Done ([#22](https://github.com/brendankowitz/fhir-federation-service/pull/22)); R4 is the only certified release | [§17](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#17-left-to-the-builder) |
| 🚧 Write placement, import/export, and shard rebalancing | Proposed for vNext; not implemented | [Write placement](docs/vnext/write-placement.md), [Import and export](docs/vnext/import-export.md), [vNext overview](docs/vnext/README.md) |

## Architecture

`Core` contains the domain contracts, planner, and execution components, with no HTTP code. The merged `Api` maps search and metadata routes, but needs a capability view and shard client factory. `Shards` contains the verified HTTPS shard backend; the stock host composes it to supply both only when `Federation:Backend:Mode=PrototypeCatalog` is set. Otherwise a custom host must supply them.

```mermaid
flowchart LR
  Client[Client] --> Api[Api host: search, metadata, health]
  Core[Core planner and execution components]
  Api --> Core
  Core --> Contract[IShardClient contract]
  Contract -. PrototypeCatalog mode only .-> Shards[Verified HTTPS shard backend]
  Shards -.-> ShardA[(Shard A FHIR server)]
  Shards -.-> ShardB[(Shard B FHIR server)]
  Client -. follows fullUrl .-> ShardA
```

The `Core` components are exercised with scripted clients, not live shard servers. See [docs/architecture](docs/architecture/README.md) for the design diagram and the spec for the complete target architecture.

## How a search runs

This is the flow for a sorted search across two shards. The API runs it through `SortedPageExecutor` only when every shard profile certifies stable `_lastUpdated` order and the search has no total, count, include or chain; the stock host's pinned prototype profiles do not certify that order. The sorted flow has been verified with synthetic in-process shards, not live servers. See [§7.1](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#71-primary-search-and-emission-order), [§7.3](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#73-merge-sorted), and [§7.4](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md#74-continuation-tokens) for intended behavior.

```mermaid
sequenceDiagram
  participant C as Client
  participant F as Federation
  participant A as Shard A
  participant B as Shard B
  C->>F: GET /Observation?code=X&_sort=_lastUpdated
  par fan-out
    F->>A: search with strict handling
    A-->>F: page of matches
  and
    F->>B: search with strict handling
    B-->>F: page of matches
  end
  F->>F: merge the per-shard pages in sort order
  F-->>C: searchset Bundle with a next link carrying an opaque cursor
  C->>F: GET /Observation?ct=cursor
```

## Proposed vNext

![Proposed data coordination: a query broker and bulk workers share a placement catalog and coordinate independent FHIR servers and object storage](assets/architecture/fhir-federation-coordination.svg)

This is a proposed architecture, not current write, import, or export support. The [vNext roadmap](docs/vnext/README.md) describes the placement, bulk-job, and rebalancing proposals. The capacity arithmetic is illustrative; it does not establish usable capacity or performance.

## Quickstart

Prerequisite: the .NET SDK version in [global.json](global.json), currently 11.0.100. If the `dotnet` on your PATH resolves a different SDK, run the `dotnet` that has 11.0.100 installed.

```sh
git clone https://github.com/brendankowitz/fhir-federation-service.git
cd fhir-federation-service
dotnet restore Ignixa.Federation.slnx
dotnet build Ignixa.Federation.slnx -c Release
dotnet test --solution Ignixa.Federation.slnx -c Release
```

Run the host and check the health endpoints. Both return 200. The host runs in the foreground, so use two terminals.

Terminal 1, run the host:

```sh
dotnet run --project src/Ignixa.Federation.Api --urls http://localhost:5201
```

Terminal 2, check health:

```sh
curl http://localhost:5201/health/live
curl http://localhost:5201/health/ready
```

The sample client builds with the solution. Print its usage with `dotnet run --project samples/Ignixa.Federation.SampleClient -c Release -- --help`; its tests run with `dotnet test --project test/Ignixa.Federation.SampleClient.UnitTests/Ignixa.Federation.SampleClient.UnitTests.csproj -c Release`. A live federation requires the host bindings and a shard transport; the stock host provides them only in opt-in `Federation:Backend:Mode=PrototypeCatalog` mode, against pinned prototype profiles. See [samples/README.md](samples/README.md).

Docker instructions are in [deploy/README.md](deploy/README.md).

## Releases

Each version's changes and known limitations are in [CHANGELOG.md](CHANGELOG.md). The version is set once, in
[Directory.Build.props](Directory.Build.props). Pushing the tag `v<version>` runs the
[release image workflow](.github/workflows/release-image.yml), which publishes
`ghcr.io/brendankowitz/fhir-federation-service` with provenance and an SBOM. It publishes stable versions only;
prereleases are not published by this workflow. Releases publish one at a time, in a single queue. Each pushes
`:X.Y.Z` unless it already exists (a rerun never rebuilds or overwrites it; if the registry can't confirm either way,
the run fails), then re-reads the repository's `v*` tags and the registry's current `:X.Y` and `:latest`, and moves those two
only if `X.Y.Z` is at least all of them (if a current version label can't be read, they stay where they are). So a
re-run or slow older release does not move them backwards; only a push to the registry from outside this workflow can
still race it. Only the tag `v<version>` in this repository can publish, and a manual dispatch must name the same
version. The release workflow targets only linux/amd64; no 1.0.0 image has been published. Until a
version is tagged, build the image locally as described in [deploy/README.md](deploy/README.md).

## Configuration

The `Federation` section describes the shard registry and query policy through `FederationOptions` in Core. The merged search API uses these options when preparing a search service; the earlier health-only scaffold did not bind them. The following keys are represented by the Core options types:

```text
Federation:
  Version
  Shards[]: Id, Alias, BaseUrl, Profile, Auth, LinkBaseAliases[]
    Auth: Type, Resource, ClientId, TenantId, SecretName
  ProxyReads
  ChainResolution: Default, Passthrough[]
  Limits: DefaultPageSize, MaxPageSize, MaxChainKeys, MaxChainSourceRows,
          MaxIncludesPerPage, BackendCallsPerShard, MaxResponseBytes,
          MaxParallelBackendCalls, ShardCountWarningThreshold
  Timeouts: Request, BackendCall, ChainSubquery
  Tokens: MaxInlineTokenBytes, SlidingLifetime, AbsoluteLifetime
```

`Auth.Type` supports `ManagedIdentity` and `ClientCredentials`; `SecretName` points to an externally held secret, never a secret value. Defaults and validation are defined in the Core options types. `Federation:Version` selects the FHIR release; it defaults to `R4`, the only certified value, and any other value fails startup.

For example, the following two-owner registry and policy section is accepted by the Core options validator when the `MicrosoftFhirServer` profile is supplied:

```json
{
  "Federation": {
    "ProxyReads": true,
    "ChainResolution": {
      "Default": "Distributed",
      "Passthrough": [ "Observation.subject:Patient", "Encounter.subject:Patient", "Condition.subject:Patient" ]
    },
    "Shards": [
      { "Id": "east", "Alias": "k7q2", "BaseUrl": "https://fhir-east.internal/", "Profile": "MicrosoftFhirServer",
        "Auth": { "Type": "ManagedIdentity", "Resource": "https://fhir-east.internal" },
        "LinkBaseAliases": [] },
      { "Id": "west", "Alias": "p9xm", "BaseUrl": "https://fhir-west.internal/", "Profile": "MicrosoftFhirServer",
        "Auth": { "Type": "ManagedIdentity", "Resource": "https://fhir-west.internal" } }
    ]
  }
}
```

The hostnames and token audiences are placeholders, not runnable endpoints. The passthrough paths are illustrative operator assertions that those references are shard-local; use them only when that is true. This section alone is not enough to serve searches: the merged API also needs `Federation:Host` settings, a capability view, and a request-metered shard client factory. A custom host can supply the last two, or `Federation:Backend:Mode=PrototypeCatalog` composes them from this section; that mode also needs per-shard `WireLimits`, mounted secret files for client credentials, and a pinned prototype `Profile` (`MicrosoftFhirServer` above is not one). See [binding](docs/site/binding.md). The earlier health-only scaffold does not expose a search endpoint.

## Repository layout

```text
.github/       CI workflow, issue templates, pull request template
assets/        Logo
deploy/        Dockerfile and compose.yaml
docs/          Documentation, including the design spec
samples/
  Ignixa.Federation.SampleClient/   Standalone wire-contract client
src/
  Ignixa.Federation.Core/     Domain logic, no HTTP or hosting
  Ignixa.Federation.Shards/   Backend transport (verified HTTPS shard backend)
  Ignixa.Federation.Api/      ASP.NET Core host (search and health endpoints)
  Ignixa.Federation.Placement.Sql/   vNext: placement store SQL schema (migrations and verification)
  Ignixa.Federation.Evidence.Blob/   vNext: internal Azure Blob evidence writer; no host references it
test/
  Ignixa.Federation.Core.UnitTests/
  Ignixa.Federation.Shards.UnitTests/
  Ignixa.Federation.Tests.Integration/
  Ignixa.Federation.SampleClient.UnitTests/
  Ignixa.Federation.Placement.Sql.UnitTests/   vNext
  Ignixa.Federation.Tests.PlacementSql/        vNext; needs Docker, not in the solution
  Ignixa.Federation.Tests.EvidenceBlob/        vNext; needs Docker (Azurite), not in the solution
tools/         Developer scripts
```

## Documentation

* [Documentation index](docs/README.md)
* [Architecture](docs/architecture/README.md)
* [Guides](docs/guides/README.md)
* [vNext](docs/vnext/README.md)
* [Design spec](docs/superpowers/specs/2026-11-19-fhir-federation-service-design.md)

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) for the branch and pull request flow. [AGENTS.md](AGENTS.md) holds the conventions, boundaries, and commands for humans and coding agents.

## Security

Report vulnerabilities privately. See [SECURITY.md](SECURITY.md).

## License

Ignixa Federation is released under the [MIT License](LICENSE).
