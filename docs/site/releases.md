---
title: Releases
description: Find each version's changes and known limitations, and how a release image is built and published.
sidebar_position: 20
---

# Releases

Ignixa Federation is one read-only FHIR R4 search endpoint in front of several FHIR servers, with each result keeping
its owning shard. Which versions are published, and when, is on the repository's [GitHub Releases][releases] page.

The [CHANGELOG][changelog] lists what each version adds, its security changes and its known limitations. For the
limits in detail, see [search support](status.md), [limits and budgets](limits.md) and [security](security.md).

## Version and image

The version is set once, in [Directory.Build.props][props], and every assembly reports it. Pushing the tag
`v<version>` runs the [release image workflow][workflow], which publishes
`ghcr.io/brendankowitz/fhir-federation-service` as `:<version>`, with build provenance and an SBOM. Releases publish
one at a time. A published `:<version>` is never rebuilt or overwritten: a rerun reuses it, but only if it is exactly
what a release publishes (an index of one linux/amd64 image with its SBOM and provenance attestation, labelled with that
version and the tag's commit, whose SBOM and provenance statements are about that image); otherwise the run fails
before writing any tag. Reuse does not verify who produced the image: it checks matching labels, platform and a
self-consistent attestation, not a trusted signer. The `v*` tag rulesets and the workflow's `packages: write` scope
limit who can push. After pushing (or reusing)
`:<version>`, a release re-reads the repository's `v*` tags and the registry's current
`:<major>.<minor>` and `:latest`, and moves those two only if its version is at least all of them; an unreadable
version label leaves them unchanged. A re-run or slow older release therefore does not move them backwards, though a
push to the registry from outside the workflow can still race it. Only stable versions are published; prereleases are
not. The
workflow refuses to publish from a fork, from any other ref, or a version that `Directory.Build.props` does not
build. Pull requests that change the image get a dry run. It builds the same image and pushes it only to a
registry that exists on the CI runner for that job, never to GHCR. There, the release's reuse check must accept the
real build and refuse altered copies of it. The reuse check reads the registry directly, by digest, within size
limits, and checks each manifest and blob against its digest.

The workflow also refuses to publish if the `v<version>` tag no longer points at the commit the run started from. It
checks right before each registry write, but a tag moved during the build itself is caught only afterwards. The
repository owner protects `v*` tags with tag rulesets: one restricts updates and deletions with no bypass, which makes
a published tag immutable, and one restricts creation to the Repository admin role; see [deploy/README][deploy].

Publishing is not atomic. Pushing `:<version>` and moving `:<major>.<minor>` and `:latest` are separate registry
writes, so a failure part-way can leave `:<version>` published with neither alias moved, or only one of them. Rerun
the release to reconcile them: it reuses `:<version>` and decides the aliases again.

To run a version that has no published image, build it yourself from the [Dockerfile][dockerfile]; see
[run a local gateway](quickstart.md).

## Platforms

The release workflow targets only linux/amd64; no 1.0.0 image has been published. A release would be an index of exactly one `linux/amd64` image and its attestation. The
Dockerfile's base images are multi-platform, so a local build on another architecture may succeed, but that image is
not tested.

[releases]: https://github.com/brendankowitz/fhir-federation-service/releases
[deploy]: ../../deploy/README.md
[changelog]: ../../CHANGELOG.md
[props]: ../../Directory.Build.props
[workflow]: ../../.github/workflows/release-image.yml
[dockerfile]: ../../deploy/Dockerfile
