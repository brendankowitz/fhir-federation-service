---
title: Releases
description: Find each version's changes and known limitations, and how a release image is built and published.
sidebar_position: 20
---

# Releases

**1.0.0** is the first release: one read-only FHIR R4 search endpoint in front of several FHIR servers, with each
result keeping its owning shard. It is not tagged yet; the owner dates and publishes it.

The [CHANGELOG][changelog] lists what each version adds, its security changes and its known limitations. For the
limits in detail, see [search support](status.md), [limits and budgets](limits.md) and [security](security.md).

## Version and image

The version is set once, in [Directory.Build.props][props], and every assembly reports it. Pushing the tag
`v<version>` runs the [release image workflow][workflow], which publishes
`ghcr.io/brendankowitz/fhir-federation-service` as `:<version>`, with build provenance and an SBOM. It also moves
`:<major>.<minor>` and `:latest`, but only when the version is the highest stable `v*` tag in the repository, so
re-running an older tag never moves them backwards. Only stable versions are published; prereleases are not. The
workflow refuses to publish from a fork, from any other ref, or a version that `Directory.Build.props` does not
build. Pull requests that change the image get a dry run, which builds the same image without pushing it.

Until a version is tagged, build the image yourself from the [Dockerfile][dockerfile]; see [run a local gateway](quickstart.md).

[changelog]: ../../CHANGELOG.md
[props]: ../../Directory.Build.props
[workflow]: ../../.github/workflows/release-image.yml
[dockerfile]: ../../deploy/Dockerfile
