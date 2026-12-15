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
and publishes `ghcr.io/brendankowitz/fhir-federation-service` only from a `v<version>` tag.

A release tag fixes the image's build inputs. Both .NET base images are pinned by digest, and the shipped projects
restore in locked mode from their committed `packages.lock.json`, so the build fails (NU1004, NU1403) if a package or
its content changes without the lock files. Byte-for-byte identical image digests across rebuilds are not verified; the
release also attaches provenance and an SBOM. After changing a package version, run `dotnet restore` and commit the updated lock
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
