"""Tests for collision_walkthrough.py.

Run from the repository root:

    python -B docs/guides/client-acceptance/test_collision_walkthrough.py

All sample output below is synthetic. Nothing here touches the network or starts a process.
"""

import contextlib
import io
import os
import subprocess
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import collision_walkthrough as cw  # noqa: E402

FED = "https://fed.example/fhir/"
EAST = "https://shard-east.example/fhir/"
WEST = "https://shard-west.example/fhir/"

ALTERNATE_READ = "Patient/dup read via alternate from https://fed.example/fhir/shards/east1/Patient/dup"
DIRECT_READ = "Patient/dup read via direct from https://shard-east.example/fhir/Patient/dup"

GOOD = "\n".join([
    "page 1: matches=1 includes=0 outcomes=0",
    "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)",
    "page 2: matches=1 includes=0 outcomes=0",
    "match  https://shard-west.example/fhir/Patient/dup  (shard=west1)",
    "summary: pages=2 matches=2 includes=0 outcomes=0",
    ALTERNATE_READ,
]) + "\n"


def expectation(read="alternate", east=EAST, west=WEST, max_pages=10):
    return cw.Expectation(federation_base=FED, shard_bases=(east, west), read=read, max_pages=max_pages)


def judge(stdout, exit_code=0, **kwargs):
    return cw.judge(stdout, exit_code, expectation(**kwargs))


# One owner-filtered run (given=Eli -> east, given=Gus -> west): a single page with a single match.
EAST_RUN = "\n".join([
    "page 1: matches=1 includes=0 outcomes=0",
    "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)",
    "summary: pages=1 matches=1 includes=0 outcomes=0",
    ALTERNATE_READ,
]) + "\n"
WEST_RUN = EAST_RUN.replace("shard-east", "shard-west").replace("east1", "west1")
WEST_DIRECT_READ = DIRECT_READ.replace("shard-east", "shard-west")


def judge_owner(stdout, owner, exit_code=0, **kwargs):
    return cw.judge_owner(stdout, exit_code, expectation(**kwargs), owner)


def walkthrough(runs, **kwargs):
    return cw.judge_walkthrough(runs, expectation(**kwargs))


# The revinclude and chain runs print the same six Observations (three per owner); revinclude prints them
# as includes behind the two Patient/dup matches, chain prints them as matches.
REFERENCING = {
    "east": ["Observation/obs-dup", "Observation/ref-dup-own", "Observation/ref-dup-west"],
    "west": ["Observation/obs-dup", "Observation/obs-dup-xref", "Observation/ref-dup-own"],
}
ALIASES = {"east": "east1", "west": "west1"}


def entry_line(word, owner, resource, alias=None):
    alias = ALIASES[owner] if alias is None else alias
    return f"{word}  https://shard-{owner}.example/fhir/{resource}  (shard={alias})"


REVINCLUDE_RUN = "\n".join([
    "page 1: matches=2 includes=6 outcomes=0",
    entry_line("match", "east", "Patient/dup"),
    entry_line("match", "west", "Patient/dup"),
    *(entry_line("include", owner, resource) for owner, resources in REFERENCING.items() for resource in resources),
    "summary: pages=1 matches=2 includes=6 outcomes=0",
    ALTERNATE_READ,
]) + "\n"

CHAIN_READ = "Observation/obs-dup read via alternate from https://fed.example/fhir/shards/east1/Observation/obs-dup"
CHAIN_DIRECT_READ = "Observation/obs-dup read via direct from https://shard-east.example/fhir/Observation/obs-dup"
CHAIN_RUN = "\n".join([
    "page 1: matches=6 includes=0 outcomes=0",
    *(entry_line("match", owner, resource) for owner, resources in REFERENCING.items() for resource in resources),
    "summary: pages=1 matches=6 includes=0 outcomes=0",
    CHAIN_READ,
]) + "\n"

FIVE_RUNS = [(GOOD, 0), (EAST_RUN, 0), (WEST_RUN, 0), (REVINCLUDE_RUN, 0), (CHAIN_RUN, 0)]


def judge_revinclude(stdout, exit_code=0, **kwargs):
    return cw.judge_revinclude(stdout, exit_code, expectation(**kwargs))


def judge_chain(stdout, exit_code=0, **kwargs):
    return cw.judge_chain(stdout, exit_code, expectation(**kwargs))


class VerdictAsserts:
    def assertFailsWith(self, verdict, *fragments):
        self.assertFalse(verdict.passed, "expected FAIL, got PASS")
        for fragment in fragments:
            self.assertTrue(
                any(fragment in failure for failure in verdict.failures),
                f"no failure mentions {fragment!r}: {verdict.failures}",
            )

    def assertPasses(self, verdict):
        self.assertTrue(verdict.passed, verdict.failures)
        self.assertEqual(verdict.failures, ())


class JudgeTests(VerdictAsserts, unittest.TestCase):
    # PASS cases

    def test_alternate_read_passes(self):
        self.assertPasses(judge(GOOD))

    def test_direct_read_passes(self):
        self.assertPasses(judge(GOOD.replace(ALTERNATE_READ, DIRECT_READ), read="direct"))

    def test_trailing_empty_page_passes(self):
        text = GOOD.replace(
            "summary: pages=2",
            "page 3: matches=0 includes=0 outcomes=0\nsummary: pages=3",
        )
        self.assertPasses(judge(text))

    def test_expected_bases_are_canonicalised(self):
        self.assertPasses(judge(GOOD, east="HTTPS://Shard-East.example:443/fhir", west="https://shard-west.example/fhir"))

    # FAIL cases

    def test_exit_4_with_empty_stdout_explains_the_http_error(self):
            self.assertFailsWith(judge("", exit_code=4), "exit code 4: federation or HTTP error", "503: search is not configured on the host")

    def test_other_documented_exit_codes_are_explained(self):
        self.assertFailsWith(judge("", exit_code=3), "exit code 3: continuation expired", "410")
        self.assertFailsWith(judge("", exit_code=5), "exit code 5: link outside the allowed scope", "no alternate link")

    def test_missing_shard_is_named(self):
        text = GOOD.replace(
            "match  https://shard-west.example/fhir/Patient/dup  (shard=west1)\n", ""
        ).replace("page 2: matches=1", "page 2: matches=0").replace("matches=2 includes", "matches=1 includes")
        self.assertFailsWith(judge(text), "https://shard-west.example/fhir/Patient/dup")

    def test_same_full_url_on_both_pages_fails(self):
        text = GOOD.replace("shard-west.example", "shard-east.example")
        self.assertFailsWith(judge(text), "repeated", "https://shard-west.example/fhir/Patient/dup")

    def test_unexpected_url_is_named(self):
        text = GOOD.replace("shard-west.example/fhir/Patient/dup", "shard-other.example/fhir/Patient/dup")
        self.assertFailsWith(judge(text), "https://shard-other.example/fhir/Patient/dup")

    def test_two_matches_on_one_page_break_the_count_bound(self):
        text = "\n".join([
            "page 1: matches=2 includes=0 outcomes=0",
            "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)",
            "match  https://shard-west.example/fhir/Patient/dup  (shard=west1)",
            "summary: pages=1 matches=2 includes=0 outcomes=0",
            ALTERNATE_READ,
        ]) + "\n"
        self.assertFailsWith(judge(text), "page 1: 2 matches, at most 1 allowed")

    def test_stopped_line_fails(self):
        text = GOOD.replace(
            "summary:", "stopped after 2 page(s): more pages are available (not fetched).\nsummary:"
        )
        self.assertFailsWith(judge(text), "the sample stopped after --max-pages=10")

    def test_more_pages_than_max_pages_fail_even_without_a_stopped_line(self):
        self.assertFailsWith(judge(GOOD, max_pages=1), "the sample printed 2 pages, more than --max-pages=1")

    def test_pages_up_to_max_pages_pass(self):
        self.assertPasses(judge(GOOD, max_pages=2))

    def test_page_header_count_must_match_its_lines(self):
        self.assertFailsWith(judge(GOOD.replace("page 1: matches=1", "page 1: matches=0")), "page 1: header declares")

    def test_page_numbers_must_run_in_order(self):
        self.assertFailsWith(judge(GOOD.replace("page 2:", "page 3:")), "page numbers do not run 1..P in order")

    def test_summary_includes_must_be_zero(self):
        self.assertFailsWith(judge(GOOD.replace("includes=0 outcomes=0\nPatient", "includes=1 outcomes=0\nPatient")), "summary includes=1, expected 0")

    def test_summary_outcomes_must_be_zero(self):
        self.assertFailsWith(judge(GOOD.replace("outcomes=0\nPatient", "outcomes=1\nPatient")), "summary outcomes=1, expected 0")

    def test_summary_pages_must_equal_page_lines(self):
        self.assertFailsWith(judge(GOOD.replace("summary: pages=2", "summary: pages=3")), "summary pages=3 but the sample printed 2 page lines")

    def test_unrecognised_line_fails(self):
        self.assertFailsWith(judge(GOOD + "debug: hello\n"), "line 7: not in the sample's output grammar")

    def test_identical_aliases_fail(self):
        self.assertFailsWith(judge(GOOD.replace("west1", "east1")), "carry the same shard alias")

    def test_missing_alias_fails(self):
        self.assertFailsWith(judge(GOOD.replace("  (shard=west1)", "")), "no (shard=<alias>) source-shard extension")

    def test_read_mode_must_be_the_requested_one(self):
        self.assertFailsWith(
            judge(GOOD.replace("via alternate", "via direct")), "read via direct, expected read via alternate"
        )

    def test_alternate_read_must_use_the_first_matchs_alias(self):
        text = GOOD.replace("shards/east1/", "shards/west1/")
        self.assertFailsWith(judge(text), "https://fed.example/fhir/shards/east1/Patient/dup")

    def test_direct_read_must_use_the_first_matchs_url(self):
        text = GOOD.replace(ALTERNATE_READ, DIRECT_READ.replace("shard-east", "shard-west"))
        self.assertFailsWith(judge(text, read="direct"), "https://shard-east.example/fhir/Patient/dup")

    def test_the_read_follows_a_first_match_that_is_not_the_east_one(self):
        lines = GOOD.splitlines()
        west_first = "\n".join([lines[0], lines[3], lines[2], lines[1], lines[4]])
        direct = west_first + "\n" + WEST_DIRECT_READ + "\n"
        alternate = west_first + "\n" + ALTERNATE_READ.replace("east1", "west1") + "\n"
        self.assertPasses(judge(direct, read="direct"))
        self.assertPasses(judge(alternate))
        self.assertFailsWith(
            judge(west_first + "\n" + DIRECT_READ + "\n", read="direct"),
            "expected https://shard-west.example/fhir/Patient/dup",
        )

    def test_missing_read_line_fails(self):
        self.assertFailsWith(judge(GOOD.replace(ALTERNATE_READ + "\n", "")), "expected exactly one read line, found 0")

    def test_no_match_to_read_fails(self):
        text = GOOD.replace(ALTERNATE_READ, "read: there is no match to read.")
        self.assertFailsWith(judge(text), "no match to read")

    def test_missing_summary_fails(self):
        text = GOOD.replace("summary: pages=2 matches=2 includes=0 outcomes=0\n", "")
        self.assertFailsWith(judge(text), "expected exactly one summary line, found 0")

    def test_page_includes_and_outcomes_fail_even_when_the_summary_says_zero(self):
        text = GOOD.replace(
            "page 1: matches=1 includes=0 outcomes=0\n"
            "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)\n",
            "page 1: matches=1 includes=1 outcomes=1\n"
            "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)\n"
            "include  https://shard-east.example/fhir/Organization/o1  (shard=east1)\n"
            "outcome something went wrong\n",
        )
        self.assertFailsWith(
            judge(text),
            "page 1: includes=1, expected 0",
            "page 1: outcomes=1, expected 0",
        )

    def test_page_line_after_the_summary_fails(self):
        text = GOOD.replace(ALTERNATE_READ, "page 3: matches=0 includes=0 outcomes=0\n" + ALTERNATE_READ)
        self.assertFailsWith(judge(text), "line 6: a page line appears after the summary")

    def test_read_line_before_the_summary_fails(self):
        text = GOOD.replace(ALTERNATE_READ + "\n", "").replace("summary:", ALTERNATE_READ + "\nsummary:")
        self.assertFailsWith(judge(text), "line 5: the read line appears before the summary")

    def test_entry_line_before_any_page_fails(self):
        text = "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)\n" + GOOD
        self.assertFailsWith(judge(text), "line 1: a match line is outside any page")

    def test_search_ok_but_read_failed_reports_both_reasons(self):
        text = GOOD.replace(ALTERNATE_READ + "\n", "")
        self.assertFailsWith(
            judge(text, exit_code=4),
            "exit code 4: federation or HTTP error",
            "expected exactly one read line, found 0",
        )

    def test_all_failures_are_collected(self):
        text = GOOD.replace("west1", "east1").replace("via alternate", "via direct")
        verdict = judge(text)
        self.assertFailsWith(verdict, "carry the same shard alias", "read via direct, expected read via alternate")
        self.assertGreaterEqual(len(verdict.failures), 2)


class WalkExactnessTests(VerdictAsserts, unittest.TestCase):
    """The walk run must show exactly two match entries whose URLs are printed exactly as .NET prints them."""

    WEST_LINE = "match  https://shard-west.example/fhir/Patient/dup  (shard=west1)"

    def test_include_mode_word_instead_of_match_fails(self):
        text = GOOD.replace(self.WEST_LINE, self.WEST_LINE.replace("match  ", "include  "))
        self.assertFailsWith(judge(text), "page 2: includes=1, expected 0")
        for name, line in {
            "shard suffix only": "  https://shard-west.example/fhir/Patient/dup  (shard=west1)",
            "bare url": "https://shard-west.example/fhir/Patient/dup",
        }.items():
            with self.subTest(name):
                self.assertFailsWith(judge(GOOD.replace(self.WEST_LINE, line)), "not in the sample's output grammar")

    def test_noncanonical_match_urls_fail(self):
        west = "https://shard-west.example/fhir/Patient/dup"
        spellings = {
            "versioned": west + "/_history/1",
            "trailing slash": west + "/",
            "uppercase host": "https://Shard-West.example/fhir/Patient/dup",
            "explicit 443": "https://shard-west.example:443/fhir/Patient/dup",
            "uppercase scheme": "HTTPS://shard-west.example/fhir/Patient/dup",
        }
        for name, url in spellings.items():
            with self.subTest(name):
                self.assertFailsWith(judge(GOOD.replace(west, url)), "missing match fullUrl: " + west)

    def test_noncanonical_read_url_fails(self):
        self.assertFailsWith(
            judge(GOOD.replace("https://fed.example/", "https://FED.example:443/")),
            "read from https://FED.example:443/fhir/shards/east1/Patient/dup",
        )
        direct = GOOD.replace(ALTERNATE_READ, DIRECT_READ.replace("shard-east.example", "shard-east.example:443"))
        self.assertFailsWith(judge(direct, read="direct"), "read from https://shard-east.example:443/")


class OwnerJudgeTests(VerdictAsserts, unittest.TestCase):
    """A given=<name> run must return exactly the owner's Patient/dup and read exactly that."""

    def test_eli_run_returns_the_east_owner(self):
        self.assertPasses(judge_owner(EAST_RUN, 0))

    def test_gus_run_returns_the_west_owner(self):
        self.assertPasses(judge_owner(WEST_RUN, 1))

    def test_empty_trailing_page_is_accepted(self):
        # Natively observed for given=Eli: page 1 holds the match, page 2 is empty, the summary counts both pages.
        text = "\n".join([
            "page 1: matches=1 includes=0 outcomes=0",
            "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)",
            "page 2: matches=0 includes=0 outcomes=0",
            "summary: pages=2 matches=1 includes=0 outcomes=0",
            ALTERNATE_READ,
        ]) + "\n"
        self.assertPasses(judge_owner(text, 0))
        self.assertPasses(judge_owner(text.replace(ALTERNATE_READ, DIRECT_READ), 0, read="direct"))
        self.assertPasses(walkthrough([(GOOD, 0), (text, 0), *FIVE_RUNS[2:]]))

    def test_empty_trailing_page_still_needs_a_consistent_summary_and_one_match(self):
        text = EAST_RUN.replace(
            "summary: pages=1", "page 2: matches=0 includes=0 outcomes=0\nsummary: pages=1"
        )
        self.assertFailsWith(judge_owner(text, 0), "summary pages=1 but the sample printed 2 page lines")
        second_match = text.replace(
            "page 2: matches=0", "page 2: matches=1"
        ).replace(
            "summary: pages=1 matches=1", "match  https://shard-east.example/fhir/Patient/dup  (shard=east1)\nsummary: pages=2 matches=2"
        )
        self.assertFailsWith(judge_owner(second_match, 0), "expected exactly 1 match lines, found 2")

    def test_direct_read_from_the_owner_passes(self):
        self.assertPasses(judge_owner(EAST_RUN.replace(ALTERNATE_READ, DIRECT_READ), 0, read="direct"))
        self.assertPasses(
            judge_owner(WEST_RUN.replace(WEST_RUN.splitlines()[-1], WEST_DIRECT_READ), 1, read="direct")
        )

    def test_west_url_for_the_eli_run_fails(self):
        self.assertFailsWith(
            judge_owner(WEST_RUN, 0),
            "missing match fullUrl: https://shard-east.example/fhir/Patient/dup",
            "unexpected match fullUrl: https://shard-west.example/fhir/Patient/dup",
        )

    def test_both_urls_for_an_owner_run_fail(self):
        self.assertFailsWith(judge_owner(GOOD, 0), "expected exactly 1 match lines, found 2", "summary matches=2, expected 1")

    def test_noncanonical_owner_url_fails(self):
        text = EAST_RUN.replace("/Patient/dup  (", "/Patient/dup/_history/1  (")
        self.assertFailsWith(judge_owner(text, 0), "missing match fullUrl: https://shard-east.example/fhir/Patient/dup")

    def test_owner_run_without_an_alias_fails(self):
        self.assertFailsWith(judge_owner(EAST_RUN.replace("  (shard=east1)", ""), 0), "no (shard=<alias>)")

    def test_owner_run_with_include_or_outcome_fails(self):
        text = EAST_RUN.replace("matches=1 includes=0 outcomes=0\nmatch", "matches=1 includes=1 outcomes=1\nmatch")
        self.assertFailsWith(judge_owner(text, 0), "page 1: includes=1, expected 0", "page 1: outcomes=1, expected 0")

    def test_owner_run_that_was_stopped_fails(self):
        text = EAST_RUN.replace(
            "summary:", "stopped after 1 page(s): more pages are available (not fetched).\nsummary:"
        )
        self.assertFailsWith(judge_owner(text, 0), "the sample stopped")

    def test_owner_run_nonzero_exit_fails(self):
        self.assertFailsWith(judge_owner(EAST_RUN, 0, exit_code=4), "exit code 4: federation or HTTP error")

    def test_owner_run_with_no_output_and_a_bad_exit_fails(self):
        self.assertFailsWith(judge_owner("", 0, exit_code=5), "exit code 5")

    def test_owner_run_summary_must_say_one_match(self):
        self.assertFailsWith(
            judge_owner(EAST_RUN.replace("pages=1 matches=1", "pages=1 matches=2"), 0), "summary matches=2, expected 1"
        )

    def test_no_read_line_fails(self):
        self.assertFailsWith(
            judge_owner(EAST_RUN.replace(ALTERNATE_READ + "\n", ""), 0), "expected exactly one read line, found 0"
        )

    def test_no_match_to_read_fails(self):
        self.assertFailsWith(
            judge_owner(EAST_RUN.replace(ALTERNATE_READ, "read: there is no match to read."), 0), "no match to read"
        )

    def test_read_from_the_wrong_url_fails(self):
        alternate = EAST_RUN.replace("shards/east1/", "shards/west1/")
        self.assertFailsWith(judge_owner(alternate, 0), "https://fed.example/fhir/shards/east1/Patient/dup")
        direct = EAST_RUN.replace(ALTERNATE_READ, WEST_DIRECT_READ)
        self.assertFailsWith(judge_owner(direct, 0, read="direct"), "https://shard-east.example/fhir/Patient/dup")

    def test_direct_read_must_come_from_the_owner_even_if_the_printed_match_is_wrong(self):
        west_direct = WEST_RUN.replace(WEST_RUN.splitlines()[-1], WEST_DIRECT_READ)
        self.assertFailsWith(
            judge_owner(west_direct, 0, read="direct"),
            "read from https://shard-west.example/fhir/Patient/dup, expected https://shard-east.example/fhir/Patient/dup",
        )

    def test_read_mode_and_resource_must_match(self):
        self.assertFailsWith(
            judge_owner(EAST_RUN.replace("via alternate", "via direct"), 0), "read via direct, expected read via alternate"
        )
        self.assertFailsWith(judge_owner(EAST_RUN.replace("Patient/dup read", "Patient/other read"), 0), "read line is for")

    def test_owner_read_url_is_compared_exactly(self):
        text = EAST_RUN.replace("https://fed.example/", "https://fed.example:443/")
        self.assertFailsWith(judge_owner(text, 0), "read from https://fed.example:443/")


def without_line(text, fragment):
    """text minus the single line containing fragment."""
    lines = text.splitlines(keepends=True)
    kept = [line for line in lines if fragment not in line]
    assert len(kept) == len(lines) - 1, f"{fragment!r} must match exactly one line"
    return "".join(kept)


class RevincludeJudgeTests(VerdictAsserts, unittest.TestCase):
    """Patient?name=Orchid&_revinclude=Observation:subject&_count=3: two Patient/dup matches, six includes."""

    EAST_OBS = "https://shard-east.example/fhir/Observation/obs-dup"
    WEST_XREF = "https://shard-west.example/fhir/Observation/obs-dup-xref"
    EAST_INCLUDE = entry_line("include", "east", "Observation/obs-dup")

    def test_alternate_read_passes(self):
        self.assertPasses(judge_revinclude(REVINCLUDE_RUN))

    def test_direct_read_passes(self):
        self.assertPasses(judge_revinclude(REVINCLUDE_RUN.replace(ALTERNATE_READ, DIRECT_READ), read="direct"))

    # Spec 7.6: includes are computed from the page's own matches, so an include sits on the page of the
    # Patient/dup it references, whichever owner hosts it.
    EAST_MATCH = entry_line("match", "east", "Patient/dup")
    WEST_MATCH = entry_line("match", "west", "Patient/dup")
    REFERENCES_EAST = [("east", "Observation/obs-dup"), ("east", "Observation/ref-dup-own"), ("west", "Observation/obs-dup-xref")]
    REFERENCES_WEST = [("west", "Observation/obs-dup"), ("west", "Observation/ref-dup-own"), ("east", "Observation/ref-dup-west")]

    def two_page_run(self, first, second):
        """Page 1: the east match and the includes in first; page 2: the west match and the includes in second."""
        return "\n".join([
            f"page 1: matches=1 includes={len(first)} outcomes=0",
            self.EAST_MATCH,
            *(entry_line("include", owner, resource) for owner, resource in first),
            f"page 2: matches=1 includes={len(second)} outcomes=0",
            self.WEST_MATCH,
            *(entry_line("include", owner, resource) for owner, resource in second),
            "summary: pages=2 matches=2 includes=6 outcomes=0",
            ALTERNATE_READ,
        ]) + "\n"

    def test_matches_and_includes_may_span_pages(self):
        self.assertPasses(judge_revinclude(self.two_page_run(self.REFERENCES_EAST, self.REFERENCES_WEST)))

    def test_includes_split_by_hosting_owner_instead_of_by_referenced_match_fail(self):
        hosted_by_east = [("east", resource) for resource in REFERENCING["east"]]
        hosted_by_west = [("west", resource) for resource in REFERENCING["west"]]
        verdict = judge_revinclude(self.two_page_run(hosted_by_east, hosted_by_west))
        self.assertFailsWith(
            verdict,
            "page 1: include https://shard-east.example/fhir/Observation/ref-dup-west references "
            "https://shard-west.example/fhir/Patient/dup, which is not a match on this page",
            "page 2: include https://shard-west.example/fhir/Observation/obs-dup-xref references "
            "https://shard-east.example/fhir/Patient/dup, which is not a match on this page",
            "page 1: missing include https://shard-west.example/fhir/Observation/obs-dup-xref "
            "for match https://shard-east.example/fhir/Patient/dup",
            "page 2: missing include https://shard-east.example/fhir/Observation/ref-dup-west "
            "for match https://shard-west.example/fhir/Patient/dup",
        )

    def test_includes_on_a_page_without_matches_fail(self):
        text = "\n".join([
            "page 1: matches=2 includes=0 outcomes=0",
            self.EAST_MATCH,
            self.WEST_MATCH,
            "page 2: matches=0 includes=6 outcomes=0",
            *(entry_line("include", owner, resource) for owner, resources in REFERENCING.items() for resource in resources),
            "summary: pages=2 matches=2 includes=6 outcomes=0",
            ALTERNATE_READ,
        ]) + "\n"
        self.assertFailsWith(
            judge_revinclude(text),
            "page 2: include https://shard-east.example/fhir/Observation/obs-dup references "
            "https://shard-east.example/fhir/Patient/dup, which is not a match on this page",
            "page 1: missing include https://shard-east.example/fhir/Observation/obs-dup "
            "for match https://shard-east.example/fhir/Patient/dup",
        )

    def test_a_page_over_the_count_bound_fails(self):
        text = REVINCLUDE_RUN.replace(
            "page 1: matches=2", "page 1: matches=4"
        ).replace(
            entry_line("match", "west", "Patient/dup"),
            "\n".join([entry_line("match", "west", "Patient/dup")] * 3),
        )
        self.assertFailsWith(judge_revinclude(text), "page 1: 4 matches, at most 3 allowed")

    def test_a_missing_include_fails(self):
        text = without_line(REVINCLUDE_RUN, "obs-dup-xref").replace(" includes=6", " includes=5")
        self.assertFailsWith(
            judge_revinclude(text),
            "missing include fullUrl: " + self.WEST_XREF,
            "expected exactly 6 include lines, found 5",
            "summary includes=5, expected 6",
        )

    def test_a_wholly_missing_include_is_reported_once_not_per_page(self):
        text = without_line(REVINCLUDE_RUN, "obs-dup-xref").replace(" includes=6", " includes=5")
        verdict = judge_revinclude(text)
        self.assertFailsWith(verdict, "missing include fullUrl: " + self.WEST_XREF)
        self.assertEqual([f for f in verdict.failures if "page 1: missing include" in f], [])

    def test_an_unrelated_include_fails_and_is_named(self):
        for control in ("Patient/east-only", "Observation/ref-a-1", "Observation/ref-b-1"):
            with self.subTest(control):
                text = REVINCLUDE_RUN.replace(
                    "summary:", entry_line("include", "east", control) + "\nsummary:"
                ).replace(" includes=6", " includes=7")
                self.assertFailsWith(
                    judge_revinclude(text),
                    f"unexpected include fullUrl: https://shard-east.example/fhir/{control}",
                    "expected exactly 6 include lines, found 7",
                )

    def test_an_unrelated_control_match_fails_and_is_named(self):
        text = REVINCLUDE_RUN.replace(
            entry_line("match", "west", "Patient/dup"), entry_line("match", "west", "Patient/west-only")
        )
        self.assertFailsWith(
            judge_revinclude(text),
            "unexpected match fullUrl: https://shard-west.example/fhir/Patient/west-only",
            "missing match fullUrl: https://shard-west.example/fhir/Patient/dup",
        )

    def test_an_include_printed_as_a_match_fails(self):
        text = REVINCLUDE_RUN.replace(
            self.EAST_INCLUDE, self.EAST_INCLUDE.replace("include  ", "match  ")
        ).replace("matches=2 includes=6", "matches=3 includes=5")
        self.assertFailsWith(
            judge_revinclude(text),
            "unexpected match fullUrl: " + self.EAST_OBS,
            "missing include fullUrl: " + self.EAST_OBS,
            "expected exactly 2 match lines, found 3",
            "summary matches=3, expected 2",
        )

    def test_a_match_printed_as_an_include_fails(self):
        match = entry_line("match", "east", "Patient/dup")
        text = REVINCLUDE_RUN.replace(match, match.replace("match  ", "include  ")).replace(
            "matches=2 includes=6", "matches=1 includes=7"
        )
        self.assertFailsWith(
            judge_revinclude(text),
            "missing match fullUrl: https://shard-east.example/fhir/Patient/dup",
            "unexpected include fullUrl: https://shard-east.example/fhir/Patient/dup",
        )

    def test_noncanonical_include_urls_fail(self):
        spellings = {
            "versioned": self.EAST_OBS + "/_history/1",
            "trailing slash": self.EAST_OBS + "/",
            "uppercase host": "https://Shard-East.example/fhir/Observation/obs-dup",
            "explicit 443": "https://shard-east.example:443/fhir/Observation/obs-dup",
        }
        for name, url in spellings.items():
            with self.subTest(name):
                verdict = judge_revinclude(REVINCLUDE_RUN.replace(self.EAST_OBS, url))
                self.assertFailsWith(verdict, "missing include fullUrl: " + self.EAST_OBS, "unexpected include fullUrl: " + url)

    def test_a_repeated_match_or_include_fails(self):
        repeated_include = REVINCLUDE_RUN.replace(
            entry_line("include", "west", "Observation/ref-dup-own"), self.EAST_INCLUDE
        )
        self.assertFailsWith(
            judge_revinclude(repeated_include),
            "fullUrl repeated across include lines: " + self.EAST_OBS,
            "missing include fullUrl: https://shard-west.example/fhir/Observation/ref-dup-own",
        )
        repeated_match = REVINCLUDE_RUN.replace("shard-west.example/fhir/Patient/dup", "shard-east.example/fhir/Patient/dup")
        self.assertFailsWith(judge_revinclude(repeated_match), "fullUrl repeated across match lines")

    def test_an_include_without_an_alias_fails(self):
        text = REVINCLUDE_RUN.replace(self.EAST_INCLUDE, self.EAST_INCLUDE.replace("  (shard=east1)", ""))
        self.assertFailsWith(judge_revinclude(text), "an include line has no (shard=<alias>) source-shard extension")

    def test_a_match_without_an_alias_fails(self):
        match = entry_line("match", "west", "Patient/dup")
        text = REVINCLUDE_RUN.replace(match, match.replace("  (shard=west1)", ""))
        self.assertFailsWith(judge_revinclude(text), "a match line has no (shard=<alias>) source-shard extension")

    def test_an_include_with_the_other_owners_alias_fails(self):
        text = REVINCLUDE_RUN.replace(self.EAST_INCLUDE, self.EAST_INCLUDE.replace("east1", "west1"))
        self.assertFailsWith(
            judge_revinclude(text),
            "carry different shard aliases",
            "https://shard-east.example/fhir/",
            "carry the same shard alias",
        )

    def test_aliases_mixed_within_one_owner_fail(self):
        text = REVINCLUDE_RUN.replace(self.EAST_INCLUDE, self.EAST_INCLUDE.replace("east1", "east9"))
        self.assertFailsWith(judge_revinclude(text), "carry different shard aliases: east1, east9")
        # Also when the match and the includes disagree outright.
        text = REVINCLUDE_RUN.replace("(shard=east1)", "(shard=east9)", 1)
        self.assertFailsWith(judge_revinclude(text), "carry different shard aliases: east1, east9")

    def test_both_owners_sharing_one_alias_fail(self):
        self.assertFailsWith(judge_revinclude(REVINCLUDE_RUN.replace("west1", "east1")), "carry the same shard alias")

    def test_summary_must_count_six_includes(self):
        text = REVINCLUDE_RUN.replace("matches=2 includes=6 outcomes=0\n" + ALTERNATE_READ, "matches=2 includes=5 outcomes=0\n" + ALTERNATE_READ)
        self.assertFailsWith(judge_revinclude(text), "summary includes=5, expected 6")

    def test_summary_must_count_two_matches_and_the_printed_pages(self):
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace("summary: pages=1 matches=2", "summary: pages=1 matches=3")),
            "summary matches=3, expected 2",
        )
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace("summary: pages=1", "summary: pages=2")),
            "summary pages=2 but the sample printed 1 page lines",
        )

    def test_header_counts_must_equal_the_printed_lines(self):
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace("includes=6 outcomes=0\nmatch", "includes=5 outcomes=0\nmatch")),
            "page 1: header declares matches/includes/outcomes=(2, 5, 0) but the lines that follow number (2, 6, 0)",
        )

    def test_a_stopped_line_fails(self):
        text = REVINCLUDE_RUN.replace(
            "summary:", "stopped after 10 page(s): more pages are available (not fetched).\nsummary:"
        )
        self.assertFailsWith(judge_revinclude(text), "the sample stopped after --max-pages=10")

    def test_an_outcome_fails(self):
        text = REVINCLUDE_RUN.replace(
            "outcomes=0\nmatch", "outcomes=1\nmatch", 1
        ).replace("summary: pages=1 matches=2 includes=6 outcomes=0", "outcome something went wrong\nsummary: pages=1 matches=2 includes=6 outcomes=1")
        self.assertFailsWith(judge_revinclude(text), "page 1: outcomes=1, expected 0", "summary outcomes=1, expected 0")

    def test_a_nonzero_exit_fails_and_explains_the_http_error(self):
        # The sample prints "error: The request failed with HTTP 400 (BadRequest)." and its issues to stderr and
        # nothing to stdout, so the judge sees only the exit code.
        self.assertFailsWith(judge_revinclude("", exit_code=4), "exit code 4: federation or HTTP error")
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN, exit_code=4), "exit code 4: federation or HTTP error"
        )

    def test_a_missing_read_fails(self):
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace(ALTERNATE_READ + "\n", "")), "expected exactly one read line, found 0"
        )

    def test_a_read_before_the_summary_fails(self):
        text = REVINCLUDE_RUN.replace(ALTERNATE_READ + "\n", "").replace("summary:", ALTERNATE_READ + "\nsummary:")
        self.assertFailsWith(judge_revinclude(text), "the read line appears before the summary")

    def test_the_read_must_be_for_the_patient_not_an_include(self):
        text = REVINCLUDE_RUN.replace(
            ALTERNATE_READ,
            "Observation/obs-dup read via alternate from https://fed.example/fhir/shards/east1/Observation/obs-dup",
        )
        self.assertFailsWith(
            judge_revinclude(text),
            "read line is for Observation/obs-dup, expected Patient/dup",
            "expected https://fed.example/fhir/shards/east1/Patient/dup",
        )

    def test_the_read_mode_must_be_the_requested_one(self):
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace("via alternate", "via direct")),
            "read via direct, expected read via alternate",
        )

    def test_an_alternate_read_must_use_the_first_matchs_route(self):
        self.assertFailsWith(
            judge_revinclude(REVINCLUDE_RUN.replace("shards/east1/", "shards/west1/")),
            "read from https://fed.example/fhir/shards/west1/Patient/dup, "
            "expected https://fed.example/fhir/shards/east1/Patient/dup",
        )

    def test_a_direct_read_must_come_from_the_first_matchs_shard(self):
        text = REVINCLUDE_RUN.replace(ALTERNATE_READ, DIRECT_READ.replace("shard-east", "shard-west"))
        self.assertFailsWith(
            judge_revinclude(text, read="direct"),
            "expected https://shard-east.example/fhir/Patient/dup",
        )


class ChainJudgeTests(VerdictAsserts, unittest.TestCase):
    """Observation?subject:Patient.name=Orchid: the same six Observations as matches, no includes."""

    EAST_OBS = "https://shard-east.example/fhir/Observation/obs-dup"
    WEST_OBS = "https://shard-west.example/fhir/Observation/obs-dup"
    EAST_LINE = entry_line("match", "east", "Observation/obs-dup")

    def test_alternate_read_passes(self):
        self.assertPasses(judge_chain(CHAIN_RUN))

    def test_direct_read_passes(self):
        self.assertPasses(judge_chain(CHAIN_RUN.replace(CHAIN_READ, CHAIN_DIRECT_READ), read="direct"))

    def test_there_is_no_count_bound_per_page(self):
        # Six matches on one page is fine here; the revinclude run is bound by _count=3.
        self.assertEqual(CHAIN_RUN.count("match  "), 6)
        self.assertPasses(judge_chain(CHAIN_RUN))

    def test_matches_may_span_pages(self):
        lines = CHAIN_RUN.splitlines()
        text = "\n".join([
            "page 1: matches=2 includes=0 outcomes=0", *lines[1:3],
            "page 2: matches=2 includes=0 outcomes=0", *lines[3:5],
            "page 3: matches=2 includes=0 outcomes=0", *lines[5:7],
            "summary: pages=3 matches=6 includes=0 outcomes=0", CHAIN_READ,
        ]) + "\n"
        self.assertPasses(judge_chain(text))

    def test_the_read_follows_the_first_printed_match(self):
        lines = CHAIN_RUN.splitlines()
        west_first = "\n".join([lines[0], *lines[4:7], *lines[1:4], *lines[7:]]).replace(
            CHAIN_READ, CHAIN_READ.replace("east1", "west1")
        ) + "\n"
        self.assertPasses(judge_chain(west_first))
        self.assertFailsWith(
            judge_chain(west_first.replace("shards/west1/", "shards/east1/")),
            "expected https://fed.example/fhir/shards/west1/Observation/obs-dup",
        )

    @staticmethod
    def first_printed(owner, resource, mode="alternate"):
        """CHAIN_RUN with owner's resource printed first and the read line for that resource."""
        alias = ALIASES[owner]
        moved = entry_line("match", owner, resource)
        lines = CHAIN_RUN.splitlines()
        rest = [line for line in lines[1:7] if line != moved]
        read = (
            f"{resource} read via alternate from https://fed.example/fhir/shards/{alias}/{resource}"
            if mode == "alternate"
            else f"{resource} read via direct from https://shard-{owner}.example/fhir/{resource}"
        )
        return "\n".join([lines[0], moved, *rest, *lines[7:-1], read]) + "\n"

    def test_the_read_resource_is_the_first_printed_matchs_not_a_fixed_one(self):
        # Every other fixture prints Observation/obs-dup first; these pin the resource to whatever prints first.
        for owner, resource in (
            ("east", "Observation/ref-dup-own"), ("east", "Observation/ref-dup-west"),
            ("west", "Observation/obs-dup-xref"), ("west", "Observation/ref-dup-own"),
        ):
            for mode in ("alternate", "direct"):
                with self.subTest(owner=owner, resource=resource, mode=mode):
                    self.assertPasses(judge_chain(self.first_printed(owner, resource, mode), read=mode))

    def test_a_read_of_obs_dup_fails_when_another_observation_prints_first(self):
        text = self.first_printed("east", "Observation/ref-dup-own").replace(
            "Observation/ref-dup-own read via alternate from https://fed.example/fhir/shards/east1/Observation/ref-dup-own",
            CHAIN_READ,
        )
        self.assertFailsWith(judge_chain(text), "read line is for Observation/obs-dup, expected Observation/ref-dup-own")

    def test_a_direct_read_must_come_from_the_url_of_a_west_first_match(self):
        text = self.first_printed("west", "Observation/obs-dup-xref", "direct")
        self.assertPasses(judge_chain(text, read="direct"))
        wrong = text.replace(
            "from https://shard-west.example/fhir/Observation/obs-dup-xref",
            "from https://shard-east.example/fhir/Observation/obs-dup-xref",
        )
        self.assertNotEqual(wrong, text)
        self.assertFailsWith(
            judge_chain(wrong, read="direct"),
            "expected https://shard-west.example/fhir/Observation/obs-dup-xref",
        )

    def test_an_include_line_fails(self):
        text = CHAIN_RUN.replace(
            "summary:", entry_line("include", "east", "Patient/dup") + "\nsummary:"
        ).replace("matches=6 includes=0", "matches=6 includes=1")
        self.assertFailsWith(
            judge_chain(text),
            "page 1: includes=1, expected 0",
            "summary includes=1, expected 0",
            "unexpected include fullUrl: https://shard-east.example/fhir/Patient/dup",
        )

    def test_a_summary_with_includes_fails(self):
        text = CHAIN_RUN.replace("summary: pages=1 matches=6 includes=0", "summary: pages=1 matches=6 includes=2")
        self.assertFailsWith(judge_chain(text), "summary includes=2, expected 0")

    def test_a_missing_match_fails(self):
        text = without_line(CHAIN_RUN, "ref-dup-west").replace("matches=6", "matches=5")
        self.assertFailsWith(
            judge_chain(text),
            "missing match fullUrl: https://shard-east.example/fhir/Observation/ref-dup-west",
            "summary matches=5, expected 6",
        )

    def test_an_unrelated_match_fails_and_is_named(self):
        for control in ("Observation/ref-a-1", "Observation/ref-b-1", "Patient/dup"):
            with self.subTest(control):
                text = CHAIN_RUN.replace("summary:", entry_line("match", "west", control) + "\nsummary:").replace(
                    "matches=6", "matches=7"
                )
                self.assertFailsWith(
                    judge_chain(text),
                    f"unexpected match fullUrl: https://shard-west.example/fhir/{control}",
                    "summary matches=7, expected 6",
                )

    def test_noncanonical_match_urls_fail(self):
        for name, url in {
            "versioned": self.EAST_OBS + "/_history/1",
            "trailing slash": self.EAST_OBS + "/",
            "uppercase host": "https://Shard-East.example/fhir/Observation/obs-dup",
        }.items():
            with self.subTest(name):
                self.assertFailsWith(
                    judge_chain(CHAIN_RUN.replace(self.EAST_OBS, url)),
                    "missing match fullUrl: " + self.EAST_OBS,
                    "unexpected match fullUrl: " + url,
                )

    def test_a_match_without_an_alias_fails(self):
        text = CHAIN_RUN.replace(self.EAST_LINE, self.EAST_LINE.replace("  (shard=east1)", ""))
        self.assertFailsWith(judge_chain(text), "a match line has no (shard=<alias>) source-shard extension")

    def test_aliases_mixed_within_one_owner_fail(self):
        text = CHAIN_RUN.replace(
            entry_line("match", "west", "Observation/obs-dup-xref"),
            entry_line("match", "west", "Observation/obs-dup-xref", alias="west9"),
        )
        self.assertFailsWith(judge_chain(text), "carry different shard aliases: west1, west9")

    def test_both_owners_sharing_one_alias_fail(self):
        self.assertFailsWith(judge_chain(CHAIN_RUN.replace("west1", "east1")), "carry the same shard alias")

    def test_a_stopped_line_or_an_outcome_fails(self):
        stopped = CHAIN_RUN.replace(
            "summary:", "stopped after 10 page(s): more pages are available (not fetched).\nsummary:"
        )
        self.assertFailsWith(judge_chain(stopped), "the sample stopped after --max-pages=10")
        outcome = CHAIN_RUN.replace("outcomes=0\nmatch", "outcomes=1\nmatch", 1).replace(
            "summary: pages=1 matches=6 includes=0 outcomes=0",
            "outcome something went wrong\nsummary: pages=1 matches=6 includes=0 outcomes=1",
        )
        self.assertFailsWith(judge_chain(outcome), "page 1: outcomes=1, expected 0", "summary outcomes=1, expected 0")

    def test_a_nonzero_exit_fails(self):
        self.assertFailsWith(judge_chain("", exit_code=4), "exit code 4: federation or HTTP error")
        self.assertFailsWith(judge_chain(CHAIN_RUN, exit_code=4), "exit code 4: federation or HTTP error")

    def test_a_missing_read_fails(self):
        self.assertFailsWith(
            judge_chain(CHAIN_RUN.replace(CHAIN_READ + "\n", "")), "expected exactly one read line, found 0"
        )

    def test_the_read_must_be_for_the_first_printed_match(self):
        for resource in ("Patient/dup", "Observation/ref-dup-own"):
            with self.subTest(resource):
                text = CHAIN_RUN.replace(
                    CHAIN_READ,
                    f"{resource} read via alternate from https://fed.example/fhir/shards/east1/{resource}",
                )
                self.assertFailsWith(
                    judge_chain(text), f"read line is for {resource}, expected Observation/obs-dup"
                )

    def test_the_read_mode_must_be_the_requested_one(self):
        self.assertFailsWith(
            judge_chain(CHAIN_RUN.replace("via alternate", "via direct")), "read via direct, expected read via alternate"
        )

    def test_an_alternate_read_through_the_wrong_route_fails(self):
        self.assertFailsWith(
            judge_chain(CHAIN_RUN.replace("shards/east1/", "shards/west1/")),
            "read from https://fed.example/fhir/shards/west1/Observation/obs-dup, "
            "expected https://fed.example/fhir/shards/east1/Observation/obs-dup",
        )

    def test_a_direct_read_must_come_from_the_first_matchs_shard(self):
        text = CHAIN_RUN.replace(CHAIN_READ, CHAIN_DIRECT_READ.replace("shard-east", "shard-west"))
        self.assertFailsWith(judge_chain(text, read="direct"), "expected " + self.EAST_OBS)


class WalkthroughTests(VerdictAsserts, unittest.TestCase):
    ALTERNATE = FIVE_RUNS

    @classmethod
    def with_run(cls, index, run):
        return [run if i == index else existing for i, existing in enumerate(cls.ALTERNATE)]

    def test_five_valid_runs_pass(self):
        self.assertPasses(walkthrough(self.ALTERNATE))

    def test_five_valid_direct_runs_pass(self):
        runs = [
            (GOOD.replace(ALTERNATE_READ, DIRECT_READ), 0),
            (EAST_RUN.replace(ALTERNATE_READ, DIRECT_READ), 0),
            (WEST_RUN.replace(WEST_RUN.splitlines()[-1], WEST_DIRECT_READ), 0),
            (REVINCLUDE_RUN.replace(ALTERNATE_READ, DIRECT_READ), 0),
            (CHAIN_RUN.replace(CHAIN_READ, CHAIN_DIRECT_READ), 0),
        ]
        self.assertPasses(walkthrough(runs, read="direct"))

    def test_run_labels_are_the_five_runs_in_order(self):
        self.assertEqual(cw.RUN_LABELS, ("walk", "given=Eli", "given=Gus", "revinclude", "chain"))

    def test_fewer_than_five_transcripts_fail(self):
        self.assertFailsWith(walkthrough(self.ALTERNATE[:2]), "expected 5 sample transcripts", "got 2")
        self.assertFailsWith(walkthrough(self.ALTERNATE[:4]), "expected 5 sample transcripts", "got 4")

    def test_extra_or_missing_transcripts_fail(self):
        self.assertFailsWith(walkthrough([]), "expected 5 sample transcripts")
        self.assertFailsWith(walkthrough(self.ALTERNATE + [(GOOD, 0)]), "expected 5 sample transcripts", "got 6")

    def test_gus_run_without_a_read_line_fails(self):
        run = (WEST_RUN.replace(WEST_RUN.splitlines()[-1] + "\n", ""), 0)
        self.assertFailsWith(walkthrough(self.with_run(2, run)), "given=Gus: expected exactly one read line, found 0")

    def test_gus_run_with_a_nonzero_exit_fails(self):
        self.assertFailsWith(walkthrough(self.with_run(2, (WEST_RUN, 4))), "given=Gus: sample exited with exit code 4")

    def test_failures_carry_their_run_label(self):
        # Swapped owners: the walk is fine, each owner run returns the other owner.
        verdict = walkthrough([(GOOD, 0), (WEST_RUN, 0), (EAST_RUN, 0), *self.ALTERNATE[3:]])
        self.assertFalse(verdict.passed)
        self.assertEqual(
            sorted({failure.split(": ", 1)[0] for failure in verdict.failures}), ["given=Eli", "given=Gus"]
        )

    def test_a_walk_failure_is_labelled_walk(self):
        verdict = walkthrough(self.with_run(0, (GOOD.replace("  (shard=west1)", ""), 0)))
        self.assertFailsWith(verdict, "walk: a match line has no (shard=<alias>)")
        self.assertTrue(all(failure.startswith("walk: ") for failure in verdict.failures))

    def test_revinclude_and_chain_failures_carry_their_labels(self):
        verdict = walkthrough([
            *self.ALTERNATE[:3],
            (REVINCLUDE_RUN.replace(" includes=6", " includes=5", 1), 0),
            (CHAIN_RUN.replace("summary: pages=1 matches=6", "summary: pages=1 matches=5"), 0),
        ])
        self.assertFailsWith(verdict, "revinclude: page 1: header declares", "chain: summary matches=5, expected 6")
        self.assertEqual(sorted({failure.split(": ", 1)[0] for failure in verdict.failures}), ["chain", "revinclude"])

    def test_owner_run_alias_must_match_the_walks_alias_for_that_owner(self):
        # West's URL labelled and read via east's alias: both "reads" would go through east1.
        verdict = walkthrough(self.with_run(2, (WEST_RUN.replace("west1", "east1"), 0)))
        self.assertFailsWith(
            verdict,
            "given=Gus: match https://shard-west.example/fhir/Patient/dup carries shard=east1, "
            "but the walk printed shard=west1 for it",
        )

    def test_a_run_that_could_not_start_fails_with_its_label(self):
        self.assertFailsWith(walkthrough(self.with_run(1, None)), "given=Eli: the run produced no transcript")

    def test_a_revinclude_or_chain_run_that_could_not_start_fails_with_its_label(self):
        self.assertFailsWith(walkthrough(self.with_run(3, None)), "revinclude: the run produced no transcript")
        self.assertFailsWith(walkthrough(self.with_run(4, None)), "chain: the run produced no transcript")
        self.assertEqual(len(walkthrough(self.with_run(3, None)).failures), 1)

    def test_revinclude_aliases_must_match_the_walks_aliases(self):
        # Self-consistent within the run (one alias per owner, the two differ) but not the walk's aliases.
        verdict = walkthrough(self.with_run(3, (REVINCLUDE_RUN.replace("west1", "west2"), 0)))
        self.assertFailsWith(
            verdict,
            "revinclude: match https://shard-west.example/fhir/Patient/dup carries shard=west2, "
            "but the walk printed shard=west1 for it",
            "revinclude: include https://shard-west.example/fhir/Observation/obs-dup carries shard=west2, "
            "but the walk printed shard=west1 for it",
        )

    def test_chain_aliases_must_match_the_walks_aliases(self):
        verdict = walkthrough(self.with_run(4, (CHAIN_RUN.replace("east1", "east2"), 0)))
        self.assertFailsWith(
            verdict,
            "chain: match https://shard-east.example/fhir/Observation/ref-dup-west carries shard=east2, "
            "but the walk printed shard=east1 for it",
        )

    def test_swapped_but_self_consistent_aliases_are_caught_only_by_the_walk_binding(self):
        swapped = REVINCLUDE_RUN.replace("east1", "tmp").replace("west1", "east1").replace("tmp", "west1")
        self.assertPasses(cw.judge_revinclude(swapped, 0, expectation()))
        self.assertFailsWith(
            walkthrough(self.with_run(3, (swapped, 0))), "revinclude: match https://shard-east.example/fhir/Patient/dup "
            "carries shard=west1, but the walk printed shard=east1 for it"
        )


class OwnerArgumentsTests(VerdictAsserts, unittest.TestCase):
    @staticmethod
    def values(args, option):
        return [args[i + 1] for i, a in enumerate(args) if a == option]

    def test_shard_base_order_binds_the_first_base_to_eli_and_the_second_to_gus(self):
        argv = ["--base", FED, "--shard-base", WEST, "--shard-base", EAST]
        direct = cw.parse_arguments([*argv, "--read", "direct"]).expectation
        self.assertEqual(direct.shard_bases, (WEST, EAST))
        self.assertEqual(self.values(cw.sample_arguments(direct, owner=0), "--direct-shard"), [WEST])
        self.assertEqual(self.values(cw.sample_arguments(direct, owner=1), "--direct-shard"), [EAST])
        # With the bases given west-first, the given=Eli run must return the WEST Patient/dup.
        alternate = cw.parse_arguments(argv).expectation
        self.assertPasses(cw.judge_owner(WEST_RUN, 0, alternate, 0))
        self.assertFailsWith(cw.judge_owner(EAST_RUN, 0, alternate, 0), "missing match fullUrl")

    def test_owner_names_are_ordered_east_then_west(self):
        self.assertEqual(cw.OWNER_GIVEN, ("Eli", "Gus"))

    def test_owner_runs_filter_by_given_and_keep_the_rest(self):
        for owner, given in enumerate(("Eli", "Gus")):
            for mode in ("alternate", "direct"):
                with self.subTest(owner=owner, mode=mode):
                    args = cw.sample_arguments(expectation(mode), owner=owner)
                    self.assertEqual(self.values(args, "--param"), ["name=Orchid", f"given={given}", "_count=1"])
                    self.assertEqual(self.values(args, "--type"), ["Patient"])
                    self.assertEqual(self.values(args, "--base"), [FED])
                    self.assertEqual(self.values(args, "--max-pages"), ["10"])
                    self.assertEqual(self.values(args, "--read"), [mode])

    def test_direct_owner_runs_list_only_their_own_shard_base(self):
        self.assertEqual(self.values(cw.sample_arguments(expectation("direct"), owner=0), "--direct-shard"), [EAST])
        self.assertEqual(self.values(cw.sample_arguments(expectation("direct"), owner=1), "--direct-shard"), [WEST])

    def test_alternate_owner_runs_have_no_direct_shard(self):
        self.assertNotIn("--direct-shard", cw.sample_arguments(expectation("alternate"), owner=0))

    def test_walk_arguments_are_the_unfiltered_run(self):
        args = cw.sample_arguments(expectation("direct"))
        self.assertEqual(self.values(args, "--param"), ["name=Orchid", "_count=1"])
        self.assertEqual(self.values(args, "--direct-shard"), [EAST, WEST])
        self.assertEqual(args, cw.sample_arguments(expectation("direct"), owner=None))

    def test_run_command_passes_the_owner_through(self):
        command = cw.run_command("dotnet", "C:/out/Sample.dll", expectation("direct"), owner=1)
        self.assertEqual(command[:2], ["dotnet", "C:/out/Sample.dll"])
        self.assertEqual(command[2:], cw.sample_arguments(expectation("direct"), owner=1))


class ExecuteTests(VerdictAsserts, unittest.TestCase):
    """_execute builds once, runs the sample five times and judges the five transcripts (no subprocess)."""

    def execute(self, run):
        built = mock.patch.object(cw, "_build", return_value=("C:/out/Sample.dll", None))
        with built as build, mock.patch.object(cw, "_run", side_effect=run) as runner:
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                verdict = cw._execute(cw.Arguments(expectation(), "dotnet"))
        return verdict, build, runner, output.getvalue()

    @staticmethod
    def transcripts(command, timeout):
        stdout = (
            EAST_RUN if "given=Eli" in command
            else WEST_RUN if "given=Gus" in command
            else REVINCLUDE_RUN if "_revinclude=Observation:subject" in command
            else CHAIN_RUN if "subject:Patient.name=Orchid" in command
            else GOOD
        )
        return subprocess.CompletedProcess(command, 0, stdout, "")

    def test_builds_once_and_runs_walk_eli_gus_revinclude_then_chain(self):
        verdict, build, runner, output = self.execute(self.transcripts)
        self.assertPasses(verdict)
        build.assert_called_once()
        commands = [call.args[0] for call in runner.call_args_list]
        self.assertEqual(
            commands,
            [
                cw.run_command("dotnet", "C:/out/Sample.dll", expectation(), owner, kind)
                for owner, kind in ((None, "walk"), (0, "walk"), (1, "walk"), (None, "revinclude"), (None, "chain"))
            ],
        )
        self.assertEqual(
            [line for line in output.splitlines() if line.startswith("== ")],
            [
                "== walk: Patient?name=Orchid&_count=1 ==",
                "== given=Eli: Patient?name=Orchid&given=Eli&_count=1 ==",
                "== given=Gus: Patient?name=Orchid&given=Gus&_count=1 ==",
                "== revinclude: Patient?name=Orchid&_revinclude=Observation:subject&_count=3 ==",
                "== chain: Observation?subject:Patient.name=Orchid ==",
            ],
        )

    def test_the_new_runs_issue_the_documented_sample_arguments(self):
        _, _, runner, _ = self.execute(self.transcripts)
        revinclude, chain = (call.args[0][2:] for call in runner.call_args_list[3:])
        self.assertEqual(revinclude, [
            "--base", FED, "--type", "Patient", "--param", "name=Orchid", "--param", "_revinclude=Observation:subject",
            "--param", "_count=3", "--max-pages", "10", "--read", "alternate",
        ])
        self.assertEqual(chain, [
            "--base", FED, "--type", "Observation", "--param", "subject:Patient.name=Orchid",
            "--max-pages", "10", "--read", "alternate",
        ])

    def test_a_run_that_cannot_start_fails_and_the_rest_are_still_judged(self):
        def run(command, timeout):
            if "given=Eli" in command:
                raise OSError("boom")
            return self.transcripts(command, timeout)

        verdict, _, runner, output = self.execute(run)
        self.assertEqual(runner.call_count, 5)
        self.assertFailsWith(verdict, "given=Eli: the run produced no transcript")
        self.assertEqual(len(verdict.failures), 1)
        self.assertIn("could not run given=Eli: OSError", output)

    def test_a_timeout_in_the_walk_fails_without_misaligning_the_other_runs(self):
        def run(command, timeout):
            if not any(marker in command for marker in ("given=Eli", "given=Gus", "_revinclude=Observation:subject", "subject:Patient.name=Orchid")):
                raise subprocess.TimeoutExpired(command, timeout)
            return self.transcripts(command, timeout)

        verdict, *_ = self.execute(run)
        self.assertFailsWith(verdict, "walk: the run produced no transcript")
        self.assertEqual(len(verdict.failures), 1)

    def test_a_revinclude_http_400_fails_that_run_and_echoes_the_sample_stderr(self):
        stderr = (
            "error: The request failed with HTTP 400 (BadRequest).\n"
            "  issue error/not-supported: _revinclude is not supported for this search\n"
        )

        def run(command, timeout):
            if "_revinclude=Observation:subject" in command:
                return subprocess.CompletedProcess(command, 4, "", stderr)
            return self.transcripts(command, timeout)

        verdict, _, runner, output = self.execute(run)
        self.assertEqual(runner.call_count, 5)
        self.assertFailsWith(verdict, "revinclude: sample exited with exit code 4: federation or HTTP error")
        self.assertEqual(len(verdict.failures), 1)
        self.assertIn("sample stderr: error: The request failed with HTTP 400 (BadRequest).", output)
        self.assertIn("sample stderr:   issue error/not-supported: _revinclude is not supported", output)

    def test_sample_stderr_is_echoed(self):
        verdict, _, _, output = self.execute(
            lambda command, timeout: subprocess.CompletedProcess(command, 0, GOOD, "warn\n")
        )
        self.assertIn("sample stderr: warn", output)
        self.assertFalse(verdict.passed)


class SampleArgumentsTests(unittest.TestCase):
    @staticmethod
    def values(args, option):
        return [args[i + 1] for i, a in enumerate(args) if a == option]

    def test_revinclude_arguments_in_both_read_modes(self):
        for mode in ("alternate", "direct"):
            with self.subTest(mode):
                args = cw.sample_arguments(expectation(mode), kind="revinclude")
                self.assertEqual(self.values(args, "--type"), ["Patient"])
                self.assertEqual(
                    self.values(args, "--param"), ["name=Orchid", "_revinclude=Observation:subject", "_count=3"]
                )
                self.assertEqual(self.values(args, "--base"), [FED])
                self.assertEqual(self.values(args, "--max-pages"), ["10"])
                self.assertEqual(self.values(args, "--read"), [mode])
                self.assertEqual(self.values(args, "--direct-shard"), [EAST, WEST] if mode == "direct" else [])

    def test_chain_arguments_in_both_read_modes(self):
        for mode in ("alternate", "direct"):
            with self.subTest(mode):
                args = cw.sample_arguments(expectation(mode), kind="chain")
                self.assertEqual(self.values(args, "--type"), ["Observation"])
                self.assertEqual(self.values(args, "--param"), ["subject:Patient.name=Orchid"])
                self.assertEqual(self.values(args, "--base"), [FED])
                self.assertEqual(self.values(args, "--max-pages"), ["10"])
                self.assertEqual(self.values(args, "--read"), [mode])
                self.assertEqual(self.values(args, "--direct-shard"), [EAST, WEST] if mode == "direct" else [])

    def test_run_command_passes_the_kind_through(self):
        command = cw.run_command("dotnet", "C:/out/Sample.dll", expectation("direct"), kind="chain")
        self.assertEqual(command[2:], cw.sample_arguments(expectation("direct"), kind="chain"))

    def test_alternate_has_no_direct_shard(self):
        args = cw.sample_arguments(expectation("alternate"))
        self.assertNotIn("--direct-shard", args)
        self.assertEqual(args[args.index("--read") + 1], "alternate")

    def test_direct_passes_both_shard_bases(self):
        args = cw.sample_arguments(expectation("direct"))
        values = [args[i + 1] for i, a in enumerate(args) if a == "--direct-shard"]
        self.assertEqual(values, [EAST, WEST])

    def test_always_searches_patient_by_name_with_count_one(self):
        for mode in ("alternate", "direct"):
            args = cw.sample_arguments(expectation(mode))
            self.assertEqual(args[args.index("--type") + 1], "Patient")
            params = [args[i + 1] for i, a in enumerate(args) if a == "--param"]
            self.assertEqual(params, ["name=Orchid", "_count=1"])
            self.assertEqual(args[args.index("--base") + 1], FED)
            self.assertEqual(args[args.index("--max-pages") + 1], "10")


class CommandTests(unittest.TestCase):
    def test_build_command_builds_and_asks_msbuild_for_the_assembly_path(self):
        command = cw.build_command("dotnet", "C:/proj")
        self.assertEqual(
            command,
            ["dotnet", "build", "C:/proj", "-c", "Release", "--nologo", "-t:Build", "-getProperty:TargetPath"],
        )
        # -getProperty alone only evaluates the project; the explicit target makes it compile.
        self.assertIn("-t:Build", command)

    def test_run_command_runs_the_assembly_directly_in_one_process(self):
        command = cw.run_command("dotnet", "C:/out/Sample.dll", expectation())
        self.assertEqual(command[:2], ["dotnet", "C:/out/Sample.dll"])
        self.assertEqual(command[2:], cw.sample_arguments(expectation()))
        self.assertNotIn("run", command)

    def test_target_path_is_the_last_non_empty_line(self):
        self.assertEqual(cw.target_path("\nC:\\out\\Sample.dll\r\n\r\n"), "C:\\out\\Sample.dll")

    def test_target_path_is_none_for_empty_output(self):
        self.assertIsNone(cw.target_path(" \n"))


class ParseArgumentsTests(unittest.TestCase):
    def parse(self, *argv):
        return cw.parse_arguments(list(argv))

    def usage_error(self, *argv):
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr), self.assertRaises(SystemExit) as raised:
            self.parse(*argv)
        self.assertEqual(raised.exception.code, 2)
        return stderr.getvalue()

    def valid(self, base=FED, east=EAST, west=WEST, *extra):
        return ["--base", base, "--shard-base", east, "--shard-base", west, *extra]

    def test_valid_arguments_add_trailing_slashes(self):
        parsed = self.parse(*self.valid("https://fed.example/fhir", "https://a.example/x", "https://b.example/y"))
        self.assertEqual(parsed.expectation.federation_base, "https://fed.example/fhir/")
        self.assertEqual(parsed.expectation.shard_bases, ("https://a.example/x/", "https://b.example/y/"))
        self.assertEqual(parsed.expectation.read, "alternate")
        self.assertEqual(parsed.expectation.max_pages, 10)
        self.assertEqual(parsed.dotnet, "dotnet")

    def test_http_base_is_rejected(self):
        self.usage_error(*self.valid(base="http://fed.example/fhir/"))

    def test_base_with_query_is_rejected_without_echoing_it(self):
        message = self.usage_error(*self.valid(base="https://fed.example/fhir/?secret=abc"))
        self.assertIn("argument --base:", message)
        self.assertNotIn("secret", message)

    def test_base_with_userinfo_or_fragment_is_rejected(self):
        self.usage_error(*self.valid(base="https://user:pw@fed.example/fhir/"))
        self.usage_error(*self.valid(base="https://fed.example/fhir/#frag"))

    def test_base_with_dot_segments_is_a_usage_error_not_a_false_fail(self):
        # The sample prints /gateway/../fhir/ as /fhir/, so a verbatim comparison could never match.
        message = self.usage_error(*self.valid(base="https://fed.example/gateway/../fhir/"))
        self.assertIn("argument --base:", message)

    def test_shard_base_with_dot_segments_is_a_usage_error(self):
        message = self.usage_error(*self.valid(east="https://fhir-east.example.org/x/../"))
        self.assertIn("argument --shard-base:", message)

    def test_bases_the_sample_would_print_differently_are_rejected(self):
        spellings = {
            "dot segment": "https://fed.example/./fhir/",
            "trailing dot-dot": "https://fed.example/fhir/..",
            "percent-encoded unreserved": "https://fed.example/%7Efhir/",
            "percent-encoded dot": "https://fed.example/fhir/%2e/",
            "backslash": "https://fed.example/f\\hir/",
            "space": "https://fed.example/f hir/",
            "non-ASCII path": "https://fed.example/f\u00edhir/",
            "non-ASCII host": "https://f\u00e9d.example/fhir/",
            "pipe": "https://fed.example/f|hir/",
            "case-folding non-ASCII path": "https://fed.example/\u017f/",
            "case-folding non-ASCII host": "https://fe\u212a.example/",
            "short IPv4": "https://127.1/fhir/",
            "hex IPv4": "https://0x7f.0.0.1/fhir/",
            "integer IPv4": "https://2130706433/fhir/",
            "octal IPv4": "https://017.0.0.1/fhir/",
            "non-canonical IPv6": "https://[0:0::1]/fhir/",
            "IPv4-mapped IPv6": "https://[::ffff:102:304]/",
            "IPv4-compatible IPv6": "https://[::102:304]/",
            "SIIT IPv6": "https://[::ffff:0:102:304]/",
            "dotted IPv4-mapped IPv6": "https://[::ffff:1.2.3.4]/",
            "empty host label": "https://a..b/fhir/",
            "dot host": "https://./fhir/",
            "future IP literal": "https://[v1.x]/fhir/",
            "later label starts with hyphen": "https://fed.-x.example/",
            "later label starts with underscore": "https://fed._x.example/",
            "label ends with hyphen": "https://fed.x-.example/",
            "first label starts with hyphen": "https://-fed.example/",
            "underscore in label": "https://fed_x.example/",
            "label over 63 characters": "https://" + "a" * 64 + ".example/",
        }
        for name, base in spellings.items():
            with self.subTest(name):
                self.usage_error(*self.valid(base=base))

    def test_canonical_bases_are_accepted(self):
        spellings = [
            "HTTPS://FED.EXAMPLE/fhir/",
            "https://fed.example./fhir/",
            "https://[::1]:8443/fhir/",
            "https://127.0.0.1:8443/fhir/",
            "https://fed.example:8443/~fhir/a;x=1/",
            "https://localhost:5001/fhir/",
            "https://a.b-c.example:8443/fhir/",
            "https://xn--fd-bja.example/",
            "https://1a.example/",
        ]
        for base in spellings:
            with self.subTest(base):
                parsed = self.parse(*self.valid(base=base))
                self.assertEqual(parsed.expectation.federation_base, base)

    def test_bad_host_is_rejected_for_each_base_option(self):
        bad = "https://fed.-x.example/"
        cases = [
            ("--base", self.valid(base=bad)),
            ("--shard-base", self.valid(east=bad)),
            ("--shard-base", self.valid(west=bad)),
        ]
        for option, argv in cases:
            with self.subTest(option=option, argv=argv):
                self.assertIn(f"argument {option}:", self.usage_error(*argv))

    def test_main_rejects_bad_base_before_building(self):
        stdout = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
        stderr = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
        with (
            mock.patch.object(cw.sys, "stdout", stdout),
            mock.patch.object(cw.sys, "stderr", stderr),
            mock.patch.object(cw, "_build", side_effect=AssertionError("build should not run")) as build,
        ):
            with self.assertRaises(SystemExit) as raised:
                cw.main(["--base", "https://fed.-x.example/", "--shard-base", EAST, "--shard-base", WEST])
        self.assertEqual(raised.exception.code, 2)
        stderr.flush()
        self.assertIn("argument --base:", stderr.buffer.getvalue().decode("utf-8"))
        build.assert_not_called()

    def test_shard_bases_without_a_trailing_slash_get_one(self):
        parsed = self.parse(*self.valid(east="https://a.example", west="https://b.example"))
        self.assertEqual(parsed.expectation.shard_bases, ("https://a.example/", "https://b.example/"))

    def test_unknown_arguments_are_rejected_without_echoing_them(self):
        message = self.usage_error(*self.valid(FED, EAST, WEST, "--token", "s3cr3t-value"))
        self.assertIn("unrecognised argument(s)", message)
        self.assertNotIn("s3cr3t-value", message)
        self.assertNotIn("--token", message)

    def test_one_shard_base_is_rejected(self):
        self.usage_error("--base", FED, "--shard-base", EAST)

    def test_identical_shard_bases_after_canonicalisation_are_rejected(self):
        self.usage_error(*self.valid(east="https://Shard-East.example:443/fhir", west=EAST))

    def test_max_pages_below_three_is_rejected(self):
        self.usage_error(*self.valid(FED, EAST, WEST, "--max-pages", "2"))

    def test_read_mode_is_validated(self):
        self.usage_error(*self.valid(FED, EAST, WEST, "--read", "none"))
        self.assertEqual(self.parse(*self.valid(FED, EAST, WEST, "--read", "direct")).expectation.read, "direct")


if __name__ == "__main__":
    unittest.main()
