"""Read-only acceptance check for the two-shard "collision" walkthrough.

Runs the real sample client (samples/Ignixa.Federation.SampleClient) against an operator's
disposable, seeded fixture federation and judges the sample's stdout. The driver makes no HTTP
calls itself and never touches credentials: the environment is passed through unchanged, so
FEDERATION_ACCESS_TOKEN / SHARD_ACCESS_TOKEN set in the operator's shell reach the sample, which
confines them. Nothing is written to the federation or the shards.

Scenario (oracle case collision.tagged-union): two owners each hold Patient/dup with family Orchid; the
first --shard-base owns the Orchid whose given name is Eli, the second owns the one given Gus. The sample
cannot print a given name, so the driver binds given to owner server-side with three runs of the sample,
then checks the reference supplement with two more:

  walk       Patient?name=Orchid&_count=1            two match entries, one per owner, with exact
                                                     unversioned printed fullUrls <base 1>Patient/dup and
                                                     <base 2>Patient/dup
  given=Eli  Patient?name=Orchid&given=Eli&_count=1  exactly one match: <base 1>Patient/dup, then its read
  given=Gus  Patient?name=Orchid&given=Gus&_count=1  exactly one match: <base 2>Patient/dup, then its read
  revinclude Patient?name=Orchid&_revinclude=Observation:subject&_count=3
                                                     the two Patient/dup matches plus exactly six include
                                                     entries (three Observations per owner), then a read
                                                     of the first match
  chain      Observation?subject:Patient.name=Orchid the same six Observations as matches, no includes,
                                                     then a read of the first match

The revinclude and chain runs need the reference supplement
(test/fixtures/federation-oracle/seeds/reference/{east,west}.json) loaded on top of the collision corpus.
Their entries must carry the (shard=<alias>) the walk printed for that owner's Patient/dup, which proves the
alternate routes are the two owners' routes. The driver still judges transcripts only.

Every printed URL is compared as an exact string (no case folding, port, version or slash tolerance). The
result depends on the configured federation (an unconfigured host answers search with 503).

Run: python -B docs/guides/client-acceptance/collision_walkthrough.py --help
Exit codes: 0 PASS, 1 FAIL, 2 usage error.
"""

import argparse
import ipaddress
import re
import subprocess
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import NamedTuple
from urllib.parse import urlsplit

SAMPLE_PROJECT = Path(__file__).resolve().parent.parents[2] / "samples" / "Ignixa.Federation.SampleClient"
BUILD_TIMEOUT_SECONDS = 600
RUN_TIMEOUT_SECONDS = 300
RESOURCE = "Patient/dup"
# Given name of the Orchid Patient/dup held by the owner of the first / second --shard-base.
OWNER_GIVEN = ("Eli", "Gus")
# The reference supplement's Observations referencing Patient/dup, as (owner index, resource): three per owner.
REFERENCING = (
    (0, "Observation/obs-dup"), (0, "Observation/ref-dup-own"), (0, "Observation/ref-dup-west"),
    (1, "Observation/obs-dup"), (1, "Observation/obs-dup-xref"), (1, "Observation/ref-dup-own"),
)
# The owner index of the Patient/dup each REFERENCING Observation references (its subject), per the fixed fixture
# seeds. An include is printed on the page of the match it references, whichever owner hosts it (spec 7.6).
REFERENCING_TARGET_OWNER = {
    (0, "Observation/obs-dup"): 0, (0, "Observation/ref-dup-own"): 0, (0, "Observation/ref-dup-west"): 1,
    (1, "Observation/obs-dup"): 1, (1, "Observation/obs-dup-xref"): 0, (1, "Observation/ref-dup-own"): 1,
}
REVINCLUDE_COUNT = 3


class Run(NamedTuple):
    """One sample invocation: kind is walk (owner None: both shards; 0 or 1: filtered to that owner's given),
    revinclude or chain."""

    label: str
    kind: str
    owner: int | None = None


RUNS = (
    Run("walk", "walk"),
    *(Run(f"given={given}", "walk", owner) for owner, given in enumerate(OWNER_GIVEN)),
    Run("revinclude", "revinclude"),
    Run("chain", "chain"),
)
RUN_LABELS = tuple(run.label for run in RUNS)

SAMPLE_EXIT_CODES = {
    2: "usage error",
    3: "continuation expired (410): restart the search",
    4: "federation or HTTP error (for example 503: search is not configured on the host)",
    5: "link outside the allowed scope, or the first match has no alternate link",
}


@dataclass(frozen=True)
class Expectation:
    federation_base: str
    shard_bases: tuple[str, str]
    read: str
    max_pages: int
    count: int = 1


@dataclass(frozen=True)
class Verdict:
    failures: tuple[str, ...]

    @property
    def passed(self) -> bool:
        return not self.failures


@dataclass(frozen=True)
class Arguments:
    expectation: Expectation
    dotnet: str


# URLs

def _with_slash(base: str) -> str:
    return base if base.endswith("/") else base + "/"


def canonical(url: str) -> str:
    """Lowercase scheme and host, drop port 443, keep the path exactly. For comparison only."""
    parts = urlsplit(url)
    try:
        port = parts.port
    except ValueError:
        return url
    host = parts.hostname or ""
    if ":" in host:
        host = f"[{host}]"
    netloc = host if port in (None, 443) else f"{host}:{port}"
    return f"{parts.scheme.lower()}://{netloc}{parts.path}"


# Command line

def search_type(kind: str = "walk") -> str:
    return "Observation" if kind == "chain" else "Patient"


def search_params(expectation: Expectation, owner: int | None = None, kind: str = "walk") -> list[str]:
    """Search parameters of a run: the walk (owner None) or the walk filtered to OWNER_GIVEN[owner], the
    _revinclude run (always _count=3) or the forward-chain run."""
    if kind == "revinclude":
        return ["name=Orchid", "_revinclude=Observation:subject", f"_count={REVINCLUDE_COUNT}"]
    if kind == "chain":
        return ["subject:Patient.name=Orchid"]
    given = [] if owner is None else [f"given={OWNER_GIVEN[owner]}"]
    return ["name=Orchid", *given, f"_count={expectation.count}"]


def sample_arguments(expectation: Expectation, owner: int | None = None, kind: str = "walk") -> list[str]:
    """Arguments for the sample client (everything after `dotnet run ... --`).

    owner None with kind walk is the walk; 0 or 1 is the run filtered to that --shard-base's given name. A
    direct read lists every shard base, except for an owner run, which lists only the owner's.
    """
    args = ["--base", expectation.federation_base, "--type", search_type(kind)]
    for param in search_params(expectation, owner, kind):
        args += ["--param", param]
    args += ["--max-pages", str(expectation.max_pages), "--read", expectation.read]
    if expectation.read == "direct":
        shards = expectation.shard_bases if owner is None else (expectation.shard_bases[owner],)
        for shard in shards:
            args += ["--direct-shard", shard]
    return args


_USAGE_PATH_CHARS = r"A-Za-z0-9\-._~!$&'()*+,;=:@/"
# The sample prints URLs through .NET Uri.GetComponents, which rewrites percent-encoding, backslashes,
# spaces, non-ASCII, dot segments and unusual host spellings. A base is accepted only in a form that
# is printed unchanged. IGNORECASE covers scheme and host case; canonical() folds those for comparison.
_PLAIN_BASE = re.compile(rf"https://[A-Za-z0-9.:\[\]\-]+(/[{_USAGE_PATH_CHARS}]*)?", re.IGNORECASE)
_NUMERIC_LABEL = re.compile(r"\d+|0x[0-9a-f]+")
_DNS_LABEL = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", re.ASCII)


def _host_is_canonical(parts) -> bool:
    """True if .NET prints the host as written (case aside).

    The host must be a DNS name of ASCII letter/digit/internal-hyphen labels or a canonical IP literal.
    """
    host = parts.hostname  # lowercased, brackets removed
    if parts.netloc.startswith("["):
        try:
            address = ipaddress.IPv6Address(host)
            # .NET prints IPv4-compatible, IPv4-mapped and SIIT IPv6 addresses with a dotted IPv4 tail.
            if int(address) >> 32 in (0, 0xFFFF, 0xFFFF_0000) and int(address) > 1:
                return False
            return address.compressed == host
        except ValueError:
            return False
    labels = host.removesuffix(".").split(".")  # a single trailing dot is kept by .NET
    if not all(labels):
        return False
    if all(_NUMERIC_LABEL.fullmatch(label) for label in labels):
        try:
            return str(ipaddress.IPv4Address(host)) == host
        except ValueError:
            return False
    return all(_DNS_LABEL.fullmatch(label) for label in labels)


def _https_base(value: str) -> str:
    problem = argparse.ArgumentTypeError(
        "must be an absolute https URL with a DNS name (ASCII letters, digits and internal hyphens in each "
        "dot-separated label) or a canonical IP literal, and a plain path (no '.' or '..' segments, "
        "percent-encoding, backslashes, spaces or other characters .NET rewrites), "
        "and no userinfo, query or fragment"
    )
    try:
        parts = urlsplit(value)
        parts.port  # noqa: B018 - raises ValueError on a malformed port
    except ValueError:
        raise problem from None
    if parts.scheme.lower() != "https" or not parts.hostname:
        raise problem
    if "@" in parts.netloc or "?" in value or "#" in value:
        raise problem
    if not value.isascii() or not _PLAIN_BASE.fullmatch(value) or {".", ".."} & set(parts.path.split("/")):
        raise problem
    if not _host_is_canonical(parts):
        raise problem
    return _with_slash(value)


def _max_pages(value: str) -> int:
    if not (value.isascii() and value.isdigit()) or int(value) < 3:
        raise argparse.ArgumentTypeError("must be a whole number of at least 3")
    return int(value)


def parse_arguments(argv: list[str] | None = None) -> Arguments:
    parser = argparse.ArgumentParser(
        prog="collision_walkthrough.py",
        description="Read-only acceptance check for the two-shard collision walkthrough. "
        "It runs the sample client five times (walk, given=Eli, given=Gus, revinclude, chain); the last two "
        "need the reference supplement loaded on both native servers. "
        "Tokens are never read by this script; set FEDERATION_ACCESS_TOKEN / SHARD_ACCESS_TOKEN "
        "in your shell if the sample needs them.",
    )
    parser.add_argument("--base", required=True, type=_https_base, help="federation base URL (https)")
    parser.add_argument(
        "--shard-base", action="append", default=[], type=_https_base,
        help="shard base URL (https); give exactly two, in order: the owner of Orchid "
        f"{OWNER_GIVEN[0]} first, the owner of Orchid {OWNER_GIVEN[1]} second",
    )
    parser.add_argument("--read", choices=("alternate", "direct"), default="alternate")
    parser.add_argument("--max-pages", type=_max_pages, default=10, help="default 10, at least 3")
    parser.add_argument("--dotnet", default="dotnet", help="dotnet executable (default: dotnet)")
    parsed, extras = parser.parse_known_args(argv)
    if extras:
        parser.error("unrecognised argument(s); see --help")

    if len(parsed.shard_base) != 2:
        parser.error("--shard-base must be given exactly twice")
    if len({canonical(base) for base in parsed.shard_base}) != 2:
        parser.error("the two --shard-base values must be different")

    expectation = Expectation(parsed.base, tuple(parsed.shard_base), parsed.read, parsed.max_pages)
    return Arguments(expectation, parsed.dotnet)


# The verdict

_PAGE = re.compile(r"page (\d+): matches=(\d+) includes=(\d+) outcomes=(\d+)")
_ENTRY = re.compile(r"(match|include)  (\S+?)(?:  \(shard=([^)\s]+)\))?")
_OUTCOME = re.compile(r"outcome .*")
_STOPPED = re.compile(r"stopped after (\d+) page\(s\): more pages are available \(not fetched\)\.")
_SUMMARY = re.compile(r"summary: pages=(\d+) matches=(\d+) includes=(\d+) outcomes=(\d+)")
_READ = re.compile(r"(\w+/\S+) read via (alternate|direct) from (\S+)")
_NO_READ = "read: there is no match to read."


@dataclass
class _Page:
    number: int
    declared: tuple[int, int, int]
    matches: list[tuple[str, str | None]]
    includes: list[tuple[str, str | None]]
    outcomes: int = 0


@dataclass
class _Output:
    pages: list[_Page]
    summaries: list[tuple[int, int, int, int]]
    reads: list[tuple[str, str, str]]
    stopped: bool = False
    no_read: bool = False


def _parse(stdout: str, failures: list[str]) -> _Output:
    out = _Output(pages=[], summaries=[], reads=[])
    for number, line in enumerate(stdout.splitlines(), start=1):
        after_summary = bool(out.summaries)
        if m := _PAGE.fullmatch(line):
            if after_summary:
                failures.append(f"line {number}: a page line appears after the summary")
            n, matches, includes, outcomes = map(int, m.groups())
            out.pages.append(_Page(n, (matches, includes, outcomes), [], []))
        elif m := _ENTRY.fullmatch(line):
            if after_summary or not out.pages:
                failures.append(f"line {number}: a {m.group(1)} line is outside any page")
            else:
                page = out.pages[-1]
                (page.matches if m.group(1) == "match" else page.includes).append((m.group(2), m.group(3)))
        elif _OUTCOME.fullmatch(line):
            if after_summary or not out.pages:
                failures.append(f"line {number}: an outcome line is outside any page")
            else:
                out.pages[-1].outcomes += 1
        elif _STOPPED.fullmatch(line):
            out.stopped = True
        elif m := _SUMMARY.fullmatch(line):
            out.summaries.append(tuple(map(int, m.groups())))
        elif m := _READ.fullmatch(line):
            if not after_summary:
                failures.append(f"line {number}: the read line appears before the summary")
            out.reads.append(m.groups())
        elif line == _NO_READ:
            out.no_read = True
        else:
            failures.append(f"line {number}: not in the sample's output grammar")
    return out


@dataclass(frozen=True)
class _Expected:
    """What one run must print: its matches and includes as (owner index, resource), in any order."""

    matches: tuple[tuple[int, str], ...]
    includes: tuple[tuple[int, str], ...] = ()
    per_page: int | None = None  # bound on matches per page (_count); None: unbounded
    owner_run: bool = False  # the read must be of the owner's URL, not just the first printed match


def _expected(exp: Expectation, kind: str, owner: int | None) -> _Expected:
    if kind == "revinclude":
        return _Expected(((0, RESOURCE), (1, RESOURCE)), REFERENCING, REVINCLUDE_COUNT)
    if kind == "chain":
        return _Expected(REFERENCING)
    if owner is None:
        return _Expected(((0, RESOURCE), (1, RESOURCE)), per_page=exp.count)
    return _Expected(((owner, RESOURCE),), per_page=exp.count, owner_run=True)


def _url(exp: Expectation, owner: int, resource: str) -> str:
    """The URL the sample prints for a resource of a shard base (exactly as .NET prints it)."""
    return canonical(_with_slash(exp.shard_bases[owner]) + resource)


def _owner_of(exp: Expectation, expected: _Expected) -> dict[str, int]:
    """The shard base index each expected match or include URL lives under."""
    return {_url(exp, owner, resource): owner for owner, resource in (*expected.matches, *expected.includes)}


def _check_pages(out: _Output, exp: Expectation, expected: _Expected, failures: list[str]) -> None:
    if not out.pages:
        failures.append("the sample printed no page lines")
    if [p.number for p in out.pages] != list(range(1, len(out.pages) + 1)):
        failures.append("page numbers do not run 1..P in order")
    for page in out.pages:
        actual = (len(page.matches), len(page.includes), page.outcomes)
        if actual != page.declared:
            failures.append(
                f"page {page.number}: header declares matches/includes/outcomes={page.declared} "
                f"but the lines that follow number {actual}"
            )
        if expected.per_page is not None and len(page.matches) > expected.per_page:
            failures.append(
                f"page {page.number}: {len(page.matches)} matches, at most {expected.per_page} allowed (_count)"
            )
        _, declared_includes, declared_outcomes = page.declared
        includes = max(declared_includes, len(page.includes))
        outcomes = max(declared_outcomes, page.outcomes)
        if includes > 0 and not expected.includes:
            failures.append(f"page {page.number}: includes={includes}, expected 0 (no _include was requested)")
        if outcomes > 0:
            failures.append(
                f"page {page.number}: outcomes={outcomes}, expected 0 (any outcome means the run is not clean)"
            )
    if len(out.pages) > exp.max_pages:
        failures.append(f"the sample printed {len(out.pages)} pages, more than --max-pages={exp.max_pages}")
    if out.stopped:
        failures.append(
            f"the sample stopped after --max-pages={exp.max_pages} with more pages available; "
            "the search must end by itself"
        )


def _check_page_includes(out: _Output, exp: Expectation, expected: _Expected, failures: list[str]) -> None:
    """Spec 7.6: a page's includes are computed from that page's matches only. On each page the expected
    includes must be exactly those referencing a Patient/dup that is a match on that page. Includes outside
    the expected set are reported by _check_entries, not here. An include printed on no page is a whole-run
    "missing include" failure; per page it is reported only when it is printed on another page, i.e. misplaced."""
    printed_anywhere = {url for page in out.pages for url, _ in page.includes}
    for page in out.pages:
        match_urls = {url for url, _ in page.matches}
        printed = {url for url, _ in page.includes}
        for owner, resource in expected.includes:
            url = _url(exp, owner, resource)
            target = _url(exp, REFERENCING_TARGET_OWNER[(owner, resource)], RESOURCE)
            if url in printed and target not in match_urls:
                failures.append(
                    f"page {page.number}: include {url} references {target}, which is not a match on this page"
                )
            elif url in printed_anywhere and url not in printed and target in match_urls:
                failures.append(f"page {page.number}: missing include {url} for match {target}")


def _check_summary(out: _Output, expected: _Expected, failures: list[str]) -> None:
    if len(out.summaries) != 1:
        failures.append(f"expected exactly one summary line, found {len(out.summaries)}")
        return
    pages, matches, includes, outcomes = out.summaries[0]
    if pages != len(out.pages):
        failures.append(f"summary pages={pages} but the sample printed {len(out.pages)} page lines")
    if matches != len(expected.matches):
        failures.append(f"summary matches={matches}, expected {len(expected.matches)}")
    if includes != len(expected.includes):
        note = "" if expected.includes else " (no _include was requested)"
        failures.append(f"summary includes={includes}, expected {len(expected.includes)}{note}")
    if outcomes != 0:
        failures.append(f"summary outcomes={outcomes}, expected 0 (any outcome means the run is not clean)")


def _check_entries(
    word: str, entries: Sequence[tuple[str, str | None]], expected: Sequence[str], failures: list[str]
) -> None:
    """The printed match or include URLs must be exactly the expected ones: compared as strings, never folded."""
    urls = [url for url, _ in entries]
    if len(entries) != len(expected):
        failures.append(f"expected exactly {len(expected)} {word} lines, found {len(entries)}")
    for url in sorted({u for u in urls if urls.count(u) > 1}):
        failures.append(f"fullUrl repeated across {word} lines: {url}")
    for url in sorted(set(expected) - set(urls)):
        failures.append(f"missing {word} fullUrl: {url}")
    for url in sorted(set(urls) - set(expected)):
        failures.append(f"unexpected {word} fullUrl: {url}")
    if any(alias is None for _, alias in entries):
        failures.append(f"{'an' if word == 'include' else 'a'} {word} line has no (shard=<alias>) source-shard extension")


def _check_aliases(
    entries: Sequence[tuple[str, str | None]], owner_of: dict[str, int], bases: Sequence[str], failures: list[str]
) -> None:
    """Every expected entry of one owner carries that owner's single alias, and the owners' aliases differ."""
    aliases: dict[int, set[str]] = {}
    for url, alias in entries:
        if alias is not None and url in owner_of:
            aliases.setdefault(owner_of[url], set()).add(alias)
    for owner, owner_aliases in sorted(aliases.items()):
        if len(owner_aliases) > 1:
            failures.append(
                f"entries under {bases[owner]} carry different shard aliases: {', '.join(sorted(owner_aliases))}"
            )
    if len(aliases) == 2 and aliases[0] & aliases[1]:
        failures.append("entries of the two owners carry the same shard alias; they must come from different shards")


def _check_read(
    out: _Output, exp: Expectation, resource: str | None, direct_url: str | None, alias: str | None,
    failures: list[str],
) -> None:
    """The read must be for resource via exp.read from exactly direct_url, or via the federation's
    shards/<alias>/ route. A None expectation is skipped: its absence is reported by the entry checks."""
    if out.no_read:
        failures.append("the sample reported there is no match to read")
    if len(out.reads) != 1:
        if not out.no_read:
            failures.append(f"expected exactly one read line, found {len(out.reads)}")
        return
    read_resource, mode, url = out.reads[0]
    if resource is not None and read_resource != resource:
        failures.append(f"read line is for {read_resource}, expected {resource}")
    if mode != exp.read:
        failures.append(f"read via {mode}, expected read via {exp.read}")
    if exp.read == "direct":
        expected_url = direct_url
    elif alias is None or resource is None:
        expected_url = None
    else:
        expected_url = canonical(f"{_with_slash(exp.federation_base)}shards/{alias}/{resource}")
    if expected_url is not None and url != expected_url:
        failures.append(f"read from {url}, expected {expected_url}")


def _entries(out: _Output) -> list[tuple[str, str, str | None]]:
    """Every printed (word, url, alias), matches first then includes."""
    return [
        (word, url, alias)
        for word, field in (("match", "matches"), ("include", "includes"))
        for page in out.pages
        for url, alias in getattr(page, field)
    ]


def _judge_run(stdout: str, exit_code: int, exp: Expectation, kind: str, owner: int | None = None) -> Verdict:
    """Shared judgment of one sample run: grammar, pages, summary, exact match and include URLs, aliases
    and the read.

    The read is of the first printed match, wherever it came from; an owner run must read the owner's URL.
    """
    failures: list[str] = []
    if exit_code != 0:
        reason = SAMPLE_EXIT_CODES.get(exit_code, "unexpected exit code")
        failures.append(f"sample exited with exit code {exit_code}: {reason}")
        if not stdout.strip():
            return Verdict(tuple(failures))

    expected = _expected(exp, kind, owner)
    expected_matches = [_url(exp, o, resource) for o, resource in expected.matches]
    expected_includes = [_url(exp, o, resource) for o, resource in expected.includes]
    out = _parse(stdout, failures)
    _check_pages(out, exp, expected, failures)
    _check_page_includes(out, exp, expected, failures)
    _check_summary(out, expected, failures)
    matches = [match for page in out.pages for match in page.matches]
    includes = [include for page in out.pages for include in page.includes]
    _check_entries("match", matches, expected_matches, failures)
    _check_entries("include", includes, expected_includes, failures)
    _check_aliases(matches + includes, _owner_of(exp, expected), exp.shard_bases, failures)

    first_url, first_alias = matches[0] if matches else (None, None)
    resource_of = dict(zip(expected_matches, (resource for _, resource in expected.matches)))
    resource = resource_of.get(first_url)
    direct_url = expected_matches[0] if expected.owner_run else first_url
    _check_read(out, exp, resource, direct_url, first_alias, failures)
    return Verdict(tuple(failures))


def judge(stdout: str, exit_code: int, expectation: Expectation) -> Verdict:
    """Judge the walk run: both owners' Patient/dup, one per match, then a read of the first. Pure: no I/O."""
    return _judge_run(stdout, exit_code, expectation, "walk")


def judge_owner(stdout: str, exit_code: int, expectation: Expectation, owner: int) -> Verdict:
    """Judge the run filtered to OWNER_GIVEN[owner]: exactly that owner's Patient/dup, then its read."""
    return _judge_run(stdout, exit_code, expectation, "walk", owner)


def judge_revinclude(stdout: str, exit_code: int, expectation: Expectation) -> Verdict:
    """Judge the _revinclude run: both owners' Patient/dup as matches and the six referencing Observations
    as includes (never matches), then a read of the first match. Pure: no I/O."""
    return _judge_run(stdout, exit_code, expectation, "revinclude")


def judge_chain(stdout: str, exit_code: int, expectation: Expectation) -> Verdict:
    """Judge the forward-chain run: the six referencing Observations as matches and no includes, then a read
    of the first match. Pure: no I/O."""
    return _judge_run(stdout, exit_code, expectation, "chain")


def _judge(run: Run, stdout: str, exit_code: int, expectation: Expectation) -> Verdict:
    return _judge_run(stdout, exit_code, expectation, run.kind, run.owner)


def judge_walkthrough(runs: Sequence[tuple[str, int] | None], expectation: Expectation) -> Verdict:
    """Judge (stdout, exit_code) transcripts in RUN_LABELS order; None is a run that never produced one.

    PASS needs all five runs to pass. Every entry of every later run must carry the alias the walk printed
    for its owner's Patient/dup, so the alternate reads use the two owners' routes rather than one route
    twice.
    """
    if len(runs) != len(RUN_LABELS):
        return Verdict((
            f"expected {len(RUN_LABELS)} sample transcripts ({', '.join(RUN_LABELS)}), got {len(runs)}; "
            "the walkthrough is not fully verified",
        ))
    failures: list[str] = []
    walk_aliases: dict[str, str] = {}
    for run, transcript in zip(RUNS, runs):
        if transcript is None:
            failures.append(f"{run.label}: the run produced no transcript")
            continue
        stdout, exit_code = transcript
        failures += [f"{run.label}: {failure}" for failure in _judge(run, stdout, exit_code, expectation).failures]
        entries = _entries(_parse(stdout, []))
        if run == RUNS[0]:
            walk_aliases = {url: alias for _, url, alias in entries if alias is not None}
            continue
        owner_of = _owner_of(expectation, _expected(expectation, run.kind, run.owner))
        for word, url, alias in entries:
            # The alias the walk printed for the Patient/dup of the owner this entry lives under.
            walk_alias = walk_aliases.get(_url(expectation, owner_of[url], RESOURCE)) if url in owner_of else None
            if alias is not None and walk_alias is not None and alias != walk_alias:
                failures.append(
                    f"{run.label}: {word} {url} carries shard={alias}, but the walk printed shard={walk_alias} for it"
                )
    return Verdict(tuple(failures))


# Running the sample
#
# The sample is run as `dotnet <built assembly> <args>`: one process, no `dotnet run` parent. A
# parent that spawns the sample would keep the capture pipes open after a timeout kills it, and on
# Windows subprocess.run would then wait forever.

def build_command(dotnet: str, project: str) -> list[str]:
    """Build the sample and print only the path of its assembly.

    -getProperty alone only evaluates the project and compiles nothing, so the Build target is
    requested explicitly.
    """
    return [dotnet, "build", project, "-c", "Release", "--nologo", "-t:Build", "-getProperty:TargetPath"]


def target_path(build_stdout: str) -> str | None:
    lines = [line.strip() for line in build_stdout.splitlines() if line.strip()]
    return lines[-1] if lines else None


def run_command(
    dotnet: str, assembly: str, expectation: Expectation, owner: int | None = None, kind: str = "walk"
) -> list[str]:
    return [dotnet, assembly, *sample_arguments(expectation, owner, kind)]


def _run(command: list[str], timeout: int) -> subprocess.CompletedProcess:
    return subprocess.run(
        command, capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=timeout, check=False,
    )


def _build(dotnet: str) -> tuple[str | None, Verdict | None]:
    """Return (assembly path, None) on success, or (None, FAIL verdict)."""
    try:
        build = _run(build_command(dotnet, str(SAMPLE_PROJECT)), BUILD_TIMEOUT_SECONDS)
    except (OSError, subprocess.TimeoutExpired) as error:
        return None, Verdict((f"could not build the sample: {type(error).__name__}",))
    if build.returncode != 0:
        print("\n".join((build.stdout + build.stderr).splitlines()[-20:]))
        return None, Verdict((f"sample build failed (exit {build.returncode})",))
    assembly = target_path(build.stdout)
    if assembly is None or not Path(assembly).is_file():
        return None, Verdict(("sample build did not produce an assembly at the reported TargetPath",))
    return assembly, None


def _run_sample(args: Arguments, assembly: str, run: Run) -> tuple[str, int] | None:
    """Run one sample invocation, echo its output, and return (stdout, exit code); None if it cannot run."""
    expectation = args.expectation
    params = "&".join(search_params(expectation, run.owner, run.kind))
    print(f"== {run.label}: {search_type(run.kind)}?{params} ==")
    try:
        result = _run(run_command(args.dotnet, assembly, expectation, run.owner, run.kind), RUN_TIMEOUT_SECONDS)
    except (OSError, subprocess.TimeoutExpired) as error:
        print(f"could not run {run.label}: {type(error).__name__}")
        return None
    for line in result.stdout.splitlines():
        print(line)
    for line in result.stderr.splitlines():
        print(f"sample stderr: {line}")
    return result.stdout, result.returncode


def _execute(args: Arguments) -> Verdict:
    assembly, failed = _build(args.dotnet)
    if failed:
        return failed
    return judge_walkthrough([_run_sample(args, assembly, run) for run in RUNS], args.expectation)


def main(argv: list[str] | None = None) -> int:
    # Redirected output must not crash on a character the console encoding lacks.
    sys.stdout.reconfigure(errors="replace")
    sys.stderr.reconfigure(errors="replace")
    verdict = _execute(parse_arguments(argv))
    print("verdict: PASS" if verdict.passed else "verdict: FAIL")
    for failure in verdict.failures:
        print(f"- {failure}")
    return 0 if verdict.passed else 1


if __name__ == "__main__":
    sys.exit(main())