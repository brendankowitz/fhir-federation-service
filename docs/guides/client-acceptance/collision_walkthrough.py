"""Read-only acceptance check for the two-shard "collision" walkthrough.

Runs the real sample client (samples/Ignixa.Federation.SampleClient) against an operator's
disposable, seeded fixture federation and judges the sample's stdout. The driver makes no HTTP
calls itself and never touches credentials: the environment is passed through unchanged, so
FEDERATION_ACCESS_TOKEN / SHARD_ACCESS_TOKEN set in the operator's shell reach the sample, which
confines them. Nothing is written to the federation or the shards.

Scenario (oracle case collision.tagged-union): two owners each hold Patient/dup with family Orchid; the
first --shard-base owns the Orchid whose given name is Eli, the second owns the one given Gus. The sample
cannot print a given name, so the driver binds given to owner server-side with three runs of the sample:

  walk       Patient?name=Orchid&_count=1            two match entries, one per owner, with exact
                                                     unversioned printed fullUrls <base 1>Patient/dup and
                                                     <base 2>Patient/dup
  given=Eli  Patient?name=Orchid&given=Eli&_count=1  exactly one match: <base 1>Patient/dup, then its read
  given=Gus  Patient?name=Orchid&given=Gus&_count=1  exactly one match: <base 2>Patient/dup, then its read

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
from urllib.parse import urlsplit

SAMPLE_PROJECT = Path(__file__).resolve().parent.parents[2] / "samples" / "Ignixa.Federation.SampleClient"
BUILD_TIMEOUT_SECONDS = 600
RUN_TIMEOUT_SECONDS = 300
RESOURCE = "Patient/dup"
# Given name of the Orchid Patient/dup held by the owner of the first / second --shard-base.
OWNER_GIVEN = ("Eli", "Gus")
RUN_LABELS = ("walk", *(f"given={given}" for given in OWNER_GIVEN))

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

def search_params(expectation: Expectation, owner: int | None = None) -> list[str]:
    """Search parameters of the walk (owner None) or of the run filtered to OWNER_GIVEN[owner]."""
    given = [] if owner is None else [f"given={OWNER_GIVEN[owner]}"]
    return ["name=Orchid", *given, f"_count={expectation.count}"]


def sample_arguments(expectation: Expectation, owner: int | None = None) -> list[str]:
    """Arguments for the sample client (everything after `dotnet run ... --`).

    owner None is the walk; 0 or 1 is the run filtered to that --shard-base's given name. A direct read
    lists every shard base for the walk and only the owner's for an owner run.
    """
    args = ["--base", expectation.federation_base, "--type", "Patient"]
    for param in search_params(expectation, owner):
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
    includes: int = 0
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
            out.pages.append(_Page(n, (matches, includes, outcomes), []))
        elif m := _ENTRY.fullmatch(line):
            if after_summary or not out.pages:
                failures.append(f"line {number}: a {m.group(1)} line is outside any page")
            elif m.group(1) == "match":
                out.pages[-1].matches.append((m.group(2), m.group(3)))
            else:
                out.pages[-1].includes += 1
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


def _check_pages(out: _Output, exp: Expectation, failures: list[str]) -> None:
    if not out.pages:
        failures.append("the sample printed no page lines")
    if [p.number for p in out.pages] != list(range(1, len(out.pages) + 1)):
        failures.append("page numbers do not run 1..P in order")
    for page in out.pages:
        actual = (len(page.matches), page.includes, page.outcomes)
        if actual != page.declared:
            failures.append(
                f"page {page.number}: header declares matches/includes/outcomes={page.declared} "
                f"but the lines that follow number {actual}"
            )
        if len(page.matches) > exp.count:
            failures.append(f"page {page.number}: {len(page.matches)} matches, at most {exp.count} allowed (_count)")
        _, declared_includes, declared_outcomes = page.declared
        includes = max(declared_includes, page.includes)
        outcomes = max(declared_outcomes, page.outcomes)
        if includes > 0:
            failures.append(f"page {page.number}: includes={includes}, expected 0 (no _include was requested)")
        if outcomes > 0:
            failures.append(
                f"page {page.number}: outcomes={outcomes}, expected 0 (any outcome means the run is not clean)"
            )
    if out.stopped:
        failures.append(
            f"the sample stopped after --max-pages={exp.max_pages} with more pages available; "
            "the search must end by itself"
        )


def _check_summary(out: _Output, expected_matches: int, failures: list[str]) -> None:
    if len(out.summaries) != 1:
        failures.append(f"expected exactly one summary line, found {len(out.summaries)}")
        return
    pages, matches, includes, outcomes = out.summaries[0]
    if pages != len(out.pages):
        failures.append(f"summary pages={pages} but the sample printed {len(out.pages)} page lines")
    if matches != expected_matches:
        failures.append(f"summary matches={matches}, expected {expected_matches}")
    if includes != 0:
        failures.append(f"summary includes={includes}, expected 0 (no _include was requested)")
    if outcomes != 0:
        failures.append(f"summary outcomes={outcomes}, expected 0 (any outcome means the run is not clean)")


def _owner_url(base: str) -> str:
    """The Patient/dup URL the sample prints for a shard base (exactly as .NET prints it)."""
    return canonical(_with_slash(base) + RESOURCE)


def _check_matches(
    out: _Output, expected: Sequence[str], failures: list[str]
) -> list[tuple[str, str | None]]:
    """The printed match URLs must be exactly the expected ones: compared as strings, never folded."""
    matches = [match for page in out.pages for match in page.matches]
    urls = [url for url, _ in matches]

    if len(matches) != len(expected):
        failures.append(f"expected exactly {len(expected)} match lines, found {len(matches)}")
    for url in sorted({u for u in urls if urls.count(u) > 1}):
        failures.append(f"fullUrl repeated across match lines: {url}")
    for url in sorted(set(expected) - set(urls)):
        failures.append(f"missing match fullUrl: {url}")
    for url in sorted(set(urls) - set(expected)):
        failures.append(f"unexpected match fullUrl: {url}")

    aliases = [alias for _, alias in matches]
    if any(alias is None for alias in aliases):
        failures.append("a match line has no (shard=<alias>) source-shard extension")
    elif len(set(aliases)) != len(aliases):
        failures.append("match lines carry the same shard alias; they must come from different shards")
    return matches


def _check_read(
    out: _Output, exp: Expectation, direct_url: str | None, alias: str | None, failures: list[str]
) -> None:
    """The read must be for Patient/dup via exp.read from exactly direct_url, or via the federation's
    shards/<alias>/ route. A None expectation is skipped: its absence is reported by the match checks."""
    if out.no_read:
        failures.append("the sample reported there is no match to read")
    if len(out.reads) != 1:
        if not out.no_read:
            failures.append(f"expected exactly one read line, found {len(out.reads)}")
        return
    resource, mode, url = out.reads[0]
    if resource != RESOURCE:
        failures.append(f"read line is for {resource}, expected {RESOURCE}")
    if mode != exp.read:
        failures.append(f"read via {mode}, expected read via {exp.read}")
    if exp.read == "direct":
        expected = direct_url
    else:
        expected = None if alias is None else canonical(f"{_with_slash(exp.federation_base)}shards/{alias}/{RESOURCE}")
    if expected is not None and url != expected:
        failures.append(f"read from {url}, expected {expected}")


def _judge_run(
    stdout: str, exit_code: int, exp: Expectation, expected_urls: Sequence[str], owner_run: bool
) -> Verdict:
    """Shared judgment of one sample run: grammar, pages, summary, exact match URLs and the read.

    A walk reads its first match, wherever it came from; an owner run must read the owner's URL.
    """
    failures: list[str] = []
    if exit_code != 0:
        reason = SAMPLE_EXIT_CODES.get(exit_code, "unexpected exit code")
        failures.append(f"sample exited with exit code {exit_code}: {reason}")
        if not stdout.strip():
            return Verdict(tuple(failures))

    out = _parse(stdout, failures)
    _check_pages(out, exp, failures)
    _check_summary(out, len(expected_urls), failures)
    matches = _check_matches(out, expected_urls, failures)
    first_url, first_alias = matches[0] if matches else (None, None)
    _check_read(out, exp, expected_urls[0] if owner_run else first_url, first_alias, failures)
    return Verdict(tuple(failures))


def judge(stdout: str, exit_code: int, expectation: Expectation) -> Verdict:
    """Judge the walk run: both owners' Patient/dup, one per match, then a read of the first. Pure: no I/O."""
    expected = [_owner_url(base) for base in expectation.shard_bases]
    return _judge_run(stdout, exit_code, expectation, expected, owner_run=False)


def judge_owner(stdout: str, exit_code: int, expectation: Expectation, owner: int) -> Verdict:
    """Judge the run filtered to OWNER_GIVEN[owner]: exactly that owner's Patient/dup, then its read."""
    expected = [_owner_url(expectation.shard_bases[owner])]
    return _judge_run(stdout, exit_code, expectation, expected, owner_run=True)


def _printed_aliases(stdout: str) -> dict[str, str]:
    """The alias each match line printed for its fullUrl; grammar failures are reported by the run's own judgment."""
    out = _parse(stdout, [])
    return {url: alias for page in out.pages for url, alias in page.matches if alias is not None}


def judge_walkthrough(runs: Sequence[tuple[str, int] | None], expectation: Expectation) -> Verdict:
    """Judge (stdout, exit_code) transcripts in RUN_LABELS order; None is a run that never produced one.

    PASS needs all three runs to pass: the walk, then the two owner-bound reads. Each owner run's match
    must carry the alias the walk printed for that owner's URL, so the two alternate reads use the two
    owners' routes rather than one route twice.
    """
    if len(runs) != len(RUN_LABELS):
        return Verdict((
            f"expected {len(RUN_LABELS)} sample transcripts ({', '.join(RUN_LABELS)}), got {len(runs)}; "
            "the walkthrough is not fully verified",
        ))
    failures: list[str] = []
    walk_aliases: dict[str, str] = {}
    for label, run, owner in zip(RUN_LABELS, runs, (None, 0, 1)):
        if run is None:
            failures.append(f"{label}: the run produced no transcript")
            continue
        stdout, exit_code = run
        verdict = judge(stdout, exit_code, expectation) if owner is None else judge_owner(
            stdout, exit_code, expectation, owner
        )
        failures += [f"{label}: {failure}" for failure in verdict.failures]
        if owner is None:
            walk_aliases = _printed_aliases(stdout)
            continue
        for url, alias in _printed_aliases(stdout).items():
            walk_alias = walk_aliases.get(url)
            if walk_alias is not None and alias != walk_alias:
                failures.append(
                    f"{label}: match {url} carries shard={alias}, but the walk printed shard={walk_alias} for it"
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


def run_command(dotnet: str, assembly: str, expectation: Expectation, owner: int | None = None) -> list[str]:
    return [dotnet, assembly, *sample_arguments(expectation, owner)]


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


def _run_sample(args: Arguments, assembly: str, label: str, owner: int | None) -> tuple[str, int] | None:
    """Run one sample invocation, echo its output, and return (stdout, exit code); None if it cannot run."""
    expectation = args.expectation
    print(f"== {label}: Patient?{'&'.join(search_params(expectation, owner))} ==")
    try:
        result = _run(run_command(args.dotnet, assembly, expectation, owner), RUN_TIMEOUT_SECONDS)
    except (OSError, subprocess.TimeoutExpired) as error:
        print(f"could not run {label}: {type(error).__name__}")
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
    runs = [
        _run_sample(args, assembly, label, owner)
        for label, owner in zip(RUN_LABELS, (None, 0, 1))
    ]
    return judge_walkthrough(runs, args.expectation)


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