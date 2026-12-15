# deploy

- `Dockerfile` builds the `Ignixa.Federation.Api` host into a non-root ASP.NET image listening on port 8080.
  The build context is the repository root.
- `compose.yaml` runs the federation on `localhost:5201` with two configured shards, `shard-a` and `shard-b`.
  The port is published on the loopback interface only (`127.0.0.1:5201`), so the stack is not reachable from other hosts.

Build the image:

```sh
docker build -f deploy/Dockerfile -t ignixa-federation .
```

A release build passes its version (here 1.0.0), and the build fails unless the published host is that version (the one
[Directory.Build.props](../Directory.Build.props) sets):

```sh
docker build -f deploy/Dockerfile --build-arg RELEASE_VERSION=1.0.0 -t ignixa-federation:1.0.0 .
```

The [release image workflow](../.github/workflows/release-image.yml) builds this way on pull requests (without pushing)
and publishes `ghcr.io/brendankowitz/fhir-federation-service` only from a `v<version>` tag. A rerun never overwrites a
published `:X.Y.Z`: if it already exists, the workflow reuses its digest and only re-evaluates `:X.Y` and `:latest`.
It reuses it only if it is exactly what a release publishes: an OCI index of one `linux/amd64` image and that image's
one buildx attestation, which must carry an SPDX SBOM and SLSA provenance, each an in-toto Statement (fetched by digest
and checked against it) about that image, with the image labelled `X.Y.Z` and the tag's commit. It does not verify
who produced the image (no trusted-signer check); the tag rulesets below and the `packages: write` scope limit who can
push. A standalone image (such as the index's own child), a missing or incomplete attestation, or any other
label fails the run before it writes any tag. These are separate
registry writes, not one atomic update: a failure part-way can leave `:X.Y.Z` published with neither alias moved, or
only one of them. Rerunning the release reconciles them.

Before the first release, the owner protects release tags with two tag rulesets, once. Each is created in the
repository's **Settings**, **Rules**, **Rulesets**, **New ruleset**, **New tag ruleset**, with enforcement **Active** and
target tags matching `v*`. A bypass list belongs to a whole ruleset, so the two rules need separate rulesets:

- **Immutable release tags:** enable **Restrict updates** and **Restrict deletions**, with an empty bypass list, so
  nobody can move or delete a `v*` tag once it exists.
- **Only administrators create release tags:** enable **Restrict creations**, and add only the **Repository admin**
  role to the bypass list. The bypass picker accepts roles, teams and apps, not individual collaborators; on this
  personal repository the owner holds the admin role, so only the owner can create a `v*` tag, and so trigger a
  publish. Without an eligible bypass entry, the active rule would block the first release tag too.

The workflow checks, right before each registry write, that the tag still points at the run's commit, and refuses if
it moved. A check can't run during the build-and-push itself, so only the immutable-tag ruleset makes a published
`v<version>` immutable and closes that window.

GHCR creates the package as **private** on its first publish. After the first release, the owner makes it public once:
on GitHub, open the package (the repository's **Packages** list, or your profile's **Packages** tab), then
**Package settings**, **Danger Zone**, **Change visibility**, **Public**. Until then, anonymous `docker pull` fails
with an authorization error. Later releases keep the package's visibility.

A release tag fixes the image's build inputs. Both .NET base images are pinned by digest, the workflow pins Buildx and
the BuildKit image, and the shipped projects restore in locked mode from their committed `packages.lock.json`, so the
build fails (NU1004, NU1403) if a package or its content changes without the lock files. The image's created label and
timestamps come from the tagged commit (`SOURCE_DATE_EPOCH`), not the build time. Byte-for-byte identical image digests
across rebuilds are still not verified (the provenance attestation records the build itself), which is why a published
`:X.Y.Z` is reused rather than rebuilt. After changing a package version, run `dotnet restore` and commit the updated lock
files. To move to a newer base image, resolve its tag's current digest with `docker buildx imagetools inspect` and
update the `FROM` lines.

Run the compose stack:

```sh
docker compose -f deploy/compose.yaml up --build
```

The two shards in `compose.yaml` are placeholders: busybox containers, not FHIR servers. They exist so the shard
registry settings have something to point at. `compose.yaml` sets neither `Federation:Host` nor
`Federation:Backend:Mode`, so the federation starts but answers searches with 503.

The stock host builds its shard backend only under `Federation:Backend:Mode=PrototypeCatalog`, which also needs
`Federation:Host` and, per shard, an HTTPS base URL, a pinned prototype `Profile`, `WireLimits` and an `Auth` block
(`ManagedIdentity` or `ClientCredentials`; there is no anonymous option); see [binding](../docs/site/binding.md).
`compose.yaml` meets none of these: it uses `http://` base URLs, `Profile: MicrosoftFhirServer`, and no `WireLimits`
or `Auth`. Even with all of them in place, the host stays cold, answering searches with 503, until every owner
advertises its pinned profile's software and passes the admission probes.

A `ClientCredentials` secret is read only from a file mounted under `Federation:Backend:SecretMountRoot` and mapped by
`Federation:Backend:SecretFiles`; see [security](../docs/site/security.md).
