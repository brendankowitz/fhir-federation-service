# Samples

## Ignixa.Federation.SampleClient

A standalone .NET console client for the federation's public wire contract: it searches, follows `next` links, treats
`fullUrl` as identity, and reads a match through the federation or directly from its shard. It depends only on the
wire contract in the design spec and references no server assembly.

Its tests run against scripted HTTP responses only (synthetic hosts, fake tokens, no network). A manual run against an
authenticated stock gateway in `Federation:Backend:Mode=PrototypeCatalog` with two synthetic HTTPS owners returned the
two `_id=dup` matches from different owners and a west-only `given=Gus` match. The site guide's `name=Orchid`
walkthrough still returns HTTP 400 from that gateway. Neither result is a current run against two real FHIR servers.

See [Ignixa.Federation.SampleClient/README.md](Ignixa.Federation.SampleClient/README.md).
