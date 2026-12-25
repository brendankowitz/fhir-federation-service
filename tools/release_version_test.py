"""Tests for release_version.py. Run: python3 -B tools/release_version_test.py"""

import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import hashlib  # noqa: E402
import http.server  # noqa: E402
import json  # noqa: E402
import re  # noqa: E402
import subprocess  # noqa: E402
import threading  # noqa: E402
import urllib.parse  # noqa: E402
from unittest import mock  # noqa: E402

import release_version as release_module  # noqa: E402

from release_version import (  # noqa: E402
    REPOSITORY, VersionError, created_label, dry_run_reuse, exact_action, floating_decision, image_labels, image_version,
    fetch_blob, live_tag_commit, manifest, moves_floating_tags, release_labels, tag_refusal,
    publish_refusal, registry_version, release_request, release_version)


def props(prefix=None, suffix=None, version=None):
    fields = ''.join(
        f'<{name}>{value}</{name}>'
        for name, value in (('VersionPrefix', prefix), ('VersionSuffix', suffix), ('Version', version))
        if value is not None)
    return f'<Project><PropertyGroup>{fields}</PropertyGroup></Project>'


class ReleaseVersionTests(unittest.TestCase):
    def test_stable_versions(self):
        for prefix in ('1.0.0', '0.0.0', '10.20.30'):
            with self.subTest(prefix):
                self.assertEqual(release_version(props(prefix)), prefix)

    def test_the_committed_props_build_a_stable_version(self):
        root = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'Directory.Build.props')
        with open(root, encoding='utf-8') as committed:
            self.assertRegex(release_version(committed.read()), r'^[0-9]+\.[0-9]+\.[0-9]+$')

    def test_prereleases_are_not_published_by_this_workflow(self):
        for suffix in ('rc.1', 'alpha', '0.3.7', 'x-y-z.--'):
            with self.subTest(suffix):
                with self.assertRaisesRegex(VersionError, 'stable'):
                    release_version(props('1.1.0', suffix))

    def test_invalid_versions_are_refused(self):
        cases = {
            'leading zero in major': props('01.0.0'),
            'leading zero in minor': props('1.00.0'),
            'leading zero in patch': props('1.0.01'),
            'leading zero in a numeric prerelease identifier': props('1.0.0', '01'),
            'leading zero in a later numeric identifier': props('1.0.0', 'rc.01'),
            'empty prerelease identifier': props('1.0.0', 'rc..1'),
            'non-ASCII digit in the core': props('\u0661.0.0'),
            'non-ASCII digit in the prerelease': props('1.0.0', 'rc.\u0661'),
            'two-part core': props('1.0'),
            'four-part core': props('1.0.0.0'),
            'build metadata': props('1.0.0', 'rc.1+build'),
            'missing prefix': props(),
            'Version set directly': props(version='1.0.0'),
        }
        for name, text in cases.items():
            with self.subTest(name):
                with self.assertRaises(VersionError):
                    release_version(text)

    def test_an_empty_or_repeated_assignment_is_refused(self):
        cases = {
            'empty VersionPrefix': '<VersionPrefix></VersionPrefix>',
            'blank VersionPrefix': '<VersionPrefix>  </VersionPrefix>',
            'self-closing VersionPrefix': '<VersionPrefix />',
            'empty then real VersionPrefix': '<VersionPrefix /><VersionPrefix>1.0.0</VersionPrefix>',
            'real then empty VersionPrefix': '<VersionPrefix>1.0.0</VersionPrefix><VersionPrefix></VersionPrefix>',
            'empty Version': '<VersionPrefix>1.0.0</VersionPrefix><Version></Version>',
            'empty VersionSuffix': '<VersionPrefix>1.0.0</VersionPrefix><VersionSuffix />',
            'two empty VersionSuffix': '<VersionPrefix>1.0.0</VersionPrefix><VersionSuffix /><VersionSuffix />',
        }
        for name, fields in cases.items():
            with self.subTest(name):
                with self.assertRaises(VersionError):
                    release_version(f'<Project><PropertyGroup>{fields}</PropertyGroup></Project>')

    def test_property_names_match_case_insensitively_as_msbuild_does(self):
        cases = {
            'a later versionPrefix repeats VersionPrefix':
                '<VersionPrefix>1.0.0</VersionPrefix><versionPrefix>2.0.0</versionPrefix>',
            'a lone VERSION': '<VersionPrefix>1.0.0</VersionPrefix><VERSION>1.0.0</VERSION>',
            'a lone versionsuffix': '<VersionPrefix>1.0.0</VersionPrefix><versionsuffix>rc.1</versionsuffix>',
            'only a VERSIONPREFIX in another case, then an empty one':
                '<VERSIONPREFIX>1.0.0</VERSIONPREFIX><VersionPrefix />',
        }
        for name, fields in cases.items():
            with self.subTest(name):
                with self.assertRaises(VersionError):
                    release_version(f'<Project><PropertyGroup>{fields}</PropertyGroup></Project>')
        self.assertEqual(release_version('<Project><PropertyGroup><versionprefix>1.2.3</versionprefix></PropertyGroup></Project>'), '1.2.3')

    def test_a_repeated_property_is_refused(self):
        text = '<Project><PropertyGroup><VersionPrefix>1.0.0</VersionPrefix></PropertyGroup>' \
               '<PropertyGroup><VersionPrefix>1.1.0</VersionPrefix></PropertyGroup></Project>'
        with self.assertRaises(VersionError):
            release_version(text)


class FloatingTagTests(unittest.TestCase):
    """latest and X.Y move only to the highest stable v* release, so re-running an older tag never moves them back."""

    def test_the_first_release_moves_them(self):
        self.assertTrue(moves_floating_tags('1.0.0', []))
        self.assertTrue(moves_floating_tags('1.0.0', ['v1.0.0']))

    def test_the_highest_release_moves_them(self):
        self.assertTrue(moves_floating_tags('1.2.0', ['v1.0.0', 'v1.1.0', 'v1.2.0']))
        self.assertTrue(moves_floating_tags('2.0.0', ['v1.9.9']))

    def test_an_older_release_never_moves_them(self):
        self.assertFalse(moves_floating_tags('1.0.0', ['v1.0.0', 'v1.1.0']))
        self.assertFalse(moves_floating_tags('1.0.5', ['v1.1.0']))
        self.assertFalse(moves_floating_tags('1.9.0', ['v1.10.0']), 'numeric, not lexical')
        self.assertFalse(moves_floating_tags('9.0.0', ['v10.0.0']))

    def test_only_stable_v_tags_count(self):
        ignored = ['v2.0.0-rc.1', 'v02.0.0', 'v2.0', 'v2.0.0.0', 'release-3.0.0', '2.0.0', 'v\u0662.0.0', 'v2.0.0+build']
        self.assertTrue(moves_floating_tags('1.0.0', ['v1.0.0', *ignored]))


class PublishGateTests(unittest.TestCase):
    """The publish gate: the version job's publish_eligible output and the publish job's in-step check. GitHub's own
    expression comparisons ignore case, so this one, which does not, decides."""

    def refusal(self, ref='refs/tags/v1.0.0', event='push', requested='', repository=REPOSITORY):
        return publish_refusal('1.0.0', repository, ref, event, requested)

    def test_the_matching_tag_push_publishes(self):
        self.assertIsNone(self.refusal())

    def test_a_dispatch_of_the_matching_tag_with_the_same_version_publishes(self):
        self.assertIsNone(self.refusal(event='workflow_dispatch', requested='1.0.0'))

    def test_the_tag_and_repository_compare_case_sensitively(self):
        self.assertIsNotNone(self.refusal(ref='refs/tags/V1.0.0'))
        self.assertIsNotNone(self.refusal(ref='refs/tags/V1.0.0', event='workflow_dispatch', requested='1.0.0'))
        self.assertIsNotNone(self.refusal(ref='Refs/Tags/v1.0.0'))
        self.assertIsNotNone(self.refusal(repository='BrendanKowitz/fhir-federation-service'))

    def test_a_fork_never_publishes(self):
        for repository in ('someone/fhir-federation-service', 'brendankowitz/fhir-federation-service-fork', ''):
            with self.subTest(repository=repository):
                self.assertIsNotNone(self.refusal(repository=repository))

    def test_other_refs_and_events_are_refused(self):
        for ref, event in (
                ('refs/tags/v1.0.1', 'push'),
                ('refs/tags/1.0.0', 'push'),
                ('refs/heads/v1.0.0', 'push'),
                ('refs/heads/main', 'push'),
                ('refs/heads/main', 'workflow_dispatch'),
                ('refs/pull/1/merge', 'pull_request'),
                ('refs/tags/v1.0.0', 'pull_request'),
                ('refs/tags/v1.0.0', 'schedule')):
            with self.subTest(ref=ref, event=event):
                self.assertIsNotNone(self.refusal(ref=ref, event=event, requested='1.0.0'))

    def test_a_dispatch_requesting_another_version_is_refused_without_echoing_it(self):
        for requested in ('1.0.1', '', ' 1.0.0', '1.0.0\n::error::forged', 'v1.0.0', '1.0.0 '):
            with self.subTest(requested=requested):
                # The same fixed text whatever was requested, so nothing a dispatcher typed reaches the annotation.
                self.assertEqual(
                    self.refusal(event='workflow_dispatch', requested=requested),
                    'The dispatch requested a version other than the 1.0.0 that Directory.Build.props builds at v1.0.0.')


class FloatingDecisionTests(unittest.TestCase):
    """Inside the serialized publish job, after :X.Y.Z is pushed: the refreshed tags and the registry's current :X.Y and
    :latest (by their OCI version label) must all be at or below the version. Registry values are '' for an absent tag
    and None for one whose label could not be read."""

    def test_the_first_release_moves_them(self):
        self.assertTrue(floating_decision('1.0.0', ['refs/tags/v1.0.0'], {'latest': '', '1.0': ''})[0])

    def test_a_rerun_of_the_current_release_moves_them_again(self):
        self.assertTrue(floating_decision('1.0.0', ['refs/tags/v1.0.0'], {'latest': '1.0.0', '1.0': '1.0.0'})[0])

    def test_a_higher_tag_published_meanwhile_keeps_them(self):
        moves, reason = floating_decision('1.0.0', ['refs/tags/v1.0.0', 'refs/tags/v1.0.1'], {'latest': '1.0.0', '1.0': '1.0.0'})
        self.assertFalse(moves)
        self.assertIn('tag', reason)

    def test_a_registry_already_at_a_higher_version_keeps_them(self):
        for registry in ({'latest': '1.0.1', '1.0': '1.0.0'}, {'latest': '1.0.0', '1.0': '1.0.1'}, {'latest': '1.10.0', '1.0': ''}):
            with self.subTest(registry=registry):
                self.assertFalse(floating_decision('1.9.0' if registry['latest'] == '1.10.0' else '1.0.0', ['refs/tags/v1.0.0'], registry)[0])

    def test_an_unreadable_or_unrecognised_registry_label_keeps_them(self):
        for current in (None, 'main', '1.0.0-rc.1', '01.0.0'):
            with self.subTest(current=current):
                self.assertFalse(floating_decision('1.0.0', ['refs/tags/v1.0.0'], {'latest': current, '1.0': ''})[0])

    def test_tags_are_accepted_with_or_without_the_refs_prefix(self):
        self.assertFalse(floating_decision('1.0.0', ['v1.1.0'], {'latest': ''})[0])
        self.assertFalse(floating_decision('1.0.0', ['refs/tags/v1.1.0'], {'latest': ''})[0])


IMAGE = 'ghcr.io/brendankowitz/fhir-federation-service'
TOKEN_URL = 'https://ghcr.io/token?service=ghcr.io&scope=repository:brendankowitz/fhir-federation-service:pull'
MANIFEST_URL = 'https://ghcr.io/v2/brendankowitz/fhir-federation-service/manifests/latest'


class RegistryVersionTests(unittest.TestCase):
    """The inspection boundary: only a 404 for the named tag's own manifest proves it absent. Anything else, including a
    missing child manifest or config of an existing tag, is unreadable and keeps the tags."""

    VALID = object()

    def inspect(self, manifest_status, digest=VALID, token_status=200):
        """registry_version over the fake registry: the tag lookup answers `manifest_status` with `digest` (the
        published release's, unless given); every read by digest is served from STORE."""
        calls = []
        if digest is self.VALID:
            digest = publish(buildx_index(config_with({'org.opencontainers.image.version': '1.0.1'})))

        def http(method, url, headers, **_):
            calls.append((method, url))
            if url == TOKEN_URL:
                return token_status, json.dumps({'token': 'registry-token'}).encode(), {}
            self.assertEqual(headers['Authorization'], 'Bearer registry-token')
            if url == MANIFEST_URL:
                if isinstance(manifest_status, Exception):
                    raise manifest_status
                return manifest_status, b'', {} if digest is None else {'Docker-Content-Digest': digest}
            return registry_http(method, url, headers)

        return registry_version(IMAGE, 'latest', http=http, credentials=('actor', 'job-token')), calls

    @staticmethod
    def reads(calls):
        return [url for method, url in calls if method == 'GET' and '/token?' not in url]

    def test_a_404_for_the_tag_manifest_is_absent_and_reads_nothing_else(self):
        version, calls = self.inspect(404)
        self.assertEqual(version, '')
        self.assertEqual(self.reads(calls), [])

    def test_an_existing_tag_is_read_by_the_digest_its_manifest_lookup_returned(self):
        # The tag is mutable: reading it by name could read another index than the one the lookup saw.
        digest = publish(buildx_index(config_with({'org.opencontainers.image.version': '1.0.1'})))
        version, calls = self.inspect(200, digest)

        self.assertEqual(version, '1.0.1')
        self.assertEqual(self.reads(calls)[0], f'{REGISTRY_URL}/manifests/{digest}')
        self.assertNotIn(MANIFEST_URL, self.reads(calls))

    def test_an_existing_tag_without_a_valid_digest_is_unreadable_and_not_read(self):
        for digest in (None, '', 'sha256:' + 'A' * 64, 'sha256:' + 'a' * 63, 'sha512:' + 'a' * 128, 'sha256:' + 'g' * 64,
                       DIGEST + '\n', ' ' + DIGEST):
            with self.subTest(digest=digest):
                version, calls = self.inspect(200, digest)
                self.assertIsNone(version)
                self.assertEqual(self.reads(calls), [])

    def test_floating_label_reads_check_structure_but_not_attestations(self):
        # The aliases only ever move to a digest just pushed or validated for reuse; these reads only compare versions.
        standalone_image = publish(standalone(config_with({'org.opencontainers.image.version': '1.0.1'})))
        self.assertEqual(self.inspect(200, standalone_image)[0], '1.0.1')

    def test_an_existing_tag_whose_child_manifest_or_config_is_missing_is_unreadable(self):
        for missing in ('child', 'config'):
            with self.subTest(missing=missing):
                digest = publish(buildx_index(config_with({'org.opencontainers.image.version': '1.0.1'})))
                child = json.loads(STORE[digest])['manifests'][0]['digest']
                STORE.pop(child if missing == 'child' else json.loads(STORE[child])['config']['digest'])
                version, _ = self.inspect(200, digest)
                self.assertIsNone(version)
                self.assertFalse(floating_decision('1.0.0', ['v1.0.0'], {'latest': version, '1.0': ''})[0])

    def test_an_existing_tag_without_a_readable_label_is_unreadable(self):
        cases = {
            'no labels': publish(buildx_index(config_with({}))),
            'labels not an object': publish(buildx_index(config_with(None))),
            'config not JSON': publish(buildx_index(b'not json')),
            'index not an object': put(b'[]'),
        }
        for name, digest in cases.items():
            with self.subTest(name):
                self.assertIsNone(self.inspect(200, digest)[0])

    def test_any_other_manifest_answer_is_unreadable(self):
        for status in (401, 403, 500, 502, 301, 204):
            with self.subTest(status=status):
                version, calls = self.inspect(status)
                self.assertIsNone(version)
                self.assertEqual(self.reads(calls), [])

    def test_a_failed_token_or_lookup_is_unreadable(self):
        self.assertIsNone(self.inspect(404, token_status=401)[0])
        self.assertIsNone(self.inspect(404, token_status=500)[0])
        self.assertIsNone(self.inspect(OSError('connection reset'))[0])


class _Registry:
    """A local HTTP endpoint for registry_version's real HTTP layer. `answer(handler)` decides each response; every
    request is recorded with its method, path and Authorization header."""

    def __init__(self, answer):
        self.requests = []
        registry = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def handle_one(self):
                registry.requests.append((self.command, self.path, self.headers.get('Authorization')))
                answer(self)

            do_GET = do_HEAD = do_PUT = handle_one

            def log_message(self, *_):
                pass

        self.server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.url = f'http://127.0.0.1:{self.server.server_address[1]}'
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()


def _respond(handler, status, body=b'', location=None):
    handler.send_response(status)
    if location:
        handler.send_header('Location', location)
    handler.send_header('Content-Length', str(len(body)))
    handler.end_headers()
    if handler.command != 'HEAD':
        handler.wfile.write(body)


class RegistryRedirectTests(unittest.TestCase):
    """Neither registry request follows a redirect: a 3xx is unreadable, so a 404 somewhere else can never pass for the
    tag's absence, and the credentials never leave the registry."""

    def setUp(self):
        # Where a followed redirect would land: it answers 404 to everything, which would read as "absent".
        self.elsewhere = _Registry(lambda handler: _respond(handler, 404))
        self.addCleanup(self.elsewhere.close)

    def registry(self, redirect_token):
        def answer(handler):
            if handler.path.startswith('/token') and not redirect_token:
                _respond(handler, 200, json.dumps({'token': 'registry-token'}).encode())
            else:
                _respond(handler, 302, location=self.elsewhere.url + handler.path)

        registry = _Registry(answer)
        self.addCleanup(registry.close)
        return registry

    def inspect(self, registry):
        return registry_version(IMAGE, 'latest', credentials=('actor', 'job-token'), registry=registry.url)

    def test_a_redirected_token_request_is_unreadable_and_not_followed(self):
        registry = self.registry(redirect_token=True)

        self.assertIsNone(self.inspect(registry))
        self.assertEqual([request[0] for request in registry.requests], ['GET'])
        self.assertEqual(self.elsewhere.requests, [], 'the redirect was followed, carrying the credentials')

    def test_a_redirected_manifest_request_is_unreadable_and_not_followed(self):
        registry = self.registry(redirect_token=False)

        self.assertIsNone(self.inspect(registry))
        self.assertEqual([request[0] for request in registry.requests], ['GET', 'HEAD'])
        self.assertEqual(registry.requests[1][2], 'Bearer registry-token')
        self.assertEqual(self.elsewhere.requests, [], 'the redirect was followed, carrying the registry token')


DIGEST = 'sha256:' + '0123456789abcdef' * 4


class ReleaseRequestTests(unittest.TestCase):
    """The version job's classification. In this repository, a tag push or a dispatch that may not publish fails the run
    with a fixed message; a pull request or a fork is simply not a release."""

    def request(self, ref='refs/tags/v1.0.0', event='push', requested='', repository=REPOSITORY):
        return release_request('1.0.0', repository, ref, event, requested)

    def test_an_eligible_release_publishes(self):
        self.assertEqual(self.request(), ('publish', None))
        self.assertEqual(self.request(event='workflow_dispatch', requested='1.0.0'), ('publish', None))

    def test_an_invalid_release_request_here_fails(self):
        for ref, event, requested in (
                ('refs/tags/V1.0.0', 'push', ''),
                ('refs/tags/v1.0.1', 'push', ''),
                ('refs/tags/v1.0', 'push', ''),
                ('refs/tags/v1.0.0', 'workflow_dispatch', '1.0.1'),
                ('refs/tags/v1.0.0', 'workflow_dispatch', '1.0.0\n::error::forged'),
                ('refs/heads/main', 'workflow_dispatch', '1.0.0')):
            with self.subTest(ref=ref, event=event, requested=requested):
                action, message = self.request(ref=ref, event=event, requested=requested)
                self.assertEqual(action, 'fail')
                self.assertTrue(message.startswith('This run asks to publish but may not: '))
                if requested.strip() and requested != '1.0.0':
                    self.assertNotIn(requested, message)

    def test_a_pull_request_or_a_fork_is_not_a_release(self):
        for case in (
                {'ref': 'refs/pull/7/merge', 'event': 'pull_request'},
                {'repository': 'someone/fhir-federation-service'},
                {'repository': 'someone/fhir-federation-service', 'event': 'workflow_dispatch', 'requested': '1.0.0'},
                {'repository': 'someone/fhir-federation-service', 'ref': 'refs/tags/V9.9.9'}):
            with self.subTest(**case):
                self.assertEqual(self.request(**case), ('skip', None))


COMMIT = '0123456789abcdef0123456789abcdef01234567'
OTHER_COMMIT = 'fedcba9876543210fedcba9876543210fedcba98'
EXPECTED = ('2.0.0', COMMIT)


class ExactTagTests(unittest.TestCase):
    """Whether the exact :X.Y.Z is built and pushed: only when the registry confirms it absent. An existing one is
    reused (a rerun only re-evaluates promotion), but only if the image at its digest is labelled exactly X.Y.Z and
    with exactly the tag's commit; any other, missing or unreadable label, or an unreadable lookup, fails the job before
    any tag is written."""

    UNREADABLE = object()

    @classmethod
    def labelled(cls, version, revision=COMMIT):
        """A release-labels reader backed by the real release_labels, over a release published to the fake registry."""
        if version is cls.UNREADABLE:
            return reads_published(None)
        labels = {}
        if version is not None:
            labels['org.opencontainers.image.version'] = version
        if revision is not None:
            labels['org.opencontainers.image.revision'] = revision
        return reads_published(buildx_index(config_with(labels)))

    def test_absent_is_pushed(self):
        self.assertEqual(exact_action(('absent', None), EXPECTED, self.labelled('2.0.0')), ('push', None))

    def test_present_with_the_version_and_commit_is_reused_by_its_digest(self):
        self.assertEqual(exact_action(('present', DIGEST), EXPECTED, self.labelled('2.0.0')), ('reuse', DIGEST))

    def test_an_existing_tag_labelled_with_another_version_fails_and_nothing_is_promoted(self):
        # :2.0.0 points at an image labelled 1.8.0, while :latest is labelled 1.9.0. Promotion would compare 2.0.0 with
        # 1.9.0 and move :latest to the 1.8.0 digest; the reuse check stops that before any tag write.
        self.assertTrue(floating_decision('2.0.0', ['v2.0.0'], {'latest': '1.9.0', '2.0': ''})[0])

        action, detail = exact_action(('present', DIGEST), EXPECTED, self.labelled('1.8.0'))

        self.assertEqual(action, 'fail')
        self.assertNotIn(DIGEST, detail, 'a failed reuse hands no digest on to promotion')

    def test_a_tag_moved_to_another_commit_fails_before_any_write(self):
        # v2.0.0 was moved: the image the :2.0.0 tag points at was built from the earlier commit, under the same version.
        action, detail = exact_action(('present', DIGEST), EXPECTED, self.labelled('2.0.0', OTHER_COMMIT))

        self.assertEqual(action, 'fail')
        self.assertNotIn(DIGEST, detail)

    def test_an_existing_tag_with_a_missing_or_unreadable_revision_fails(self):
        for revision in (None, '', COMMIT.upper(), COMMIT[:7], COMMIT + '\n', ' ' + COMMIT):
            with self.subTest(revision=revision):
                self.assertEqual(exact_action(('present', DIGEST), EXPECTED, self.labelled('2.0.0', revision))[0], 'fail')

    def test_an_existing_tag_with_a_missing_or_unreadable_version_fails(self):
        for label in (None, '', self.UNREADABLE, '2.0.0 ', 'v2.0.0'):
            with self.subTest(label=label):
                self.assertEqual(exact_action(('present', DIGEST), EXPECTED, self.labelled(label))[0], 'fail')

    def test_an_expected_commit_that_is_not_a_full_lowercase_sha_fails(self):
        for commit in ('', COMMIT[:7], COMMIT.upper(), 'not-a-sha'):
            with self.subTest(commit=commit):
                self.assertEqual(exact_action(('present', DIGEST), ('2.0.0', commit), self.labelled('2.0.0', commit))[0], 'fail')

    def test_unreadable_or_present_without_a_digest_fails(self):
        for state in (('unreadable', None), ('present', None), ('present', 'sha256:short'), ('present', 'md5:' + '0' * 64)):
            with self.subTest(state=state):
                self.assertEqual(exact_action(state, EXPECTED, self.labelled('2.0.0'))[0], 'fail')

    @staticmethod
    def inspected_as(document, attestation=None):
        """A release-labels reader backed by the real release_labels, over `document` and its raw attestation manifest
        (a complete SBOM and provenance attestation unless given) published to the fake registry."""
        return reads_published(document, attestation)

    def reuse(self, document, attestation=None):
        return exact_action(('present', DIGEST), EXPECTED, self.inspected_as(document, attestation))[0]

    def test_a_buildx_index_of_one_linux_amd64_image_and_its_attestation_is_reused(self):
        self.assertEqual(self.reuse(buildx_index(release_config())), 'reuse')
        self.assertEqual(self.reuse(buildx_index(release_config()), attestation_manifest(SBOM, PROVENANCE_V02)), 'reuse')

    def test_a_standalone_linux_amd64_manifest_is_refused(self):
        # The release index's runnable child: right labels and platform, but promoting it would drop the attestations.
        self.assertEqual(self.reuse(standalone(release_config())), 'fail')

    def test_an_index_of_only_the_runnable_image_is_refused(self):
        child_only = buildx_index(release_config())
        child_only['manifest']['manifests'] = child_only['manifest']['manifests'][:1]
        self.assertEqual(self.reuse(child_only), 'fail')

    def test_two_attestations_are_refused(self):
        twice = buildx_index(release_config(), extra=[attestation(AMD64_DIGEST)])
        self.assertEqual(self.reuse(twice), 'fail')

    def test_an_attestation_without_an_sbom_is_refused(self):
        # ignixa-fhir:main-2f07ac8's attestation is exactly this: SLSA provenance v1 and no SBOM.
        self.assertEqual(self.reuse(buildx_index(release_config()), attestation_manifest(PROVENANCE_V1)), 'fail')

    def test_an_attestation_without_provenance_is_refused(self):
        self.assertEqual(self.reuse(buildx_index(release_config()), attestation_manifest(SBOM)), 'fail')

    def payloads(self, sbom=None, provenance=None):
        """Reuse of a valid release index whose SBOM and provenance layers carry the given (or valid) payloads."""
        return self.reuse(buildx_index(release_config()), attestation_with(
            sbom or layer(SBOM, statement(SBOM)), provenance or layer(PROVENANCE_V1, statement(PROVENANCE_V1))))

    def test_valid_statements_for_the_runnable_image_are_reused(self):
        self.assertEqual(self.payloads(), 'reuse')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, statement(
            PROVENANCE_V1, kind='https://in-toto.io/Statement/v1'))), 'reuse')

    def test_a_statement_about_another_image_is_refused(self):
        # The attestation advertises both types, but its payloads describe a different image.
        self.assertEqual(self.payloads(sbom=layer(SBOM, statement(SBOM, subject=ARM64_DIGEST))), 'fail')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, statement(PROVENANCE_V1, subject=ARM64_DIGEST))), 'fail')

    def test_a_statement_whose_predicate_type_is_not_its_annotation_is_refused(self):
        self.assertEqual(self.payloads(sbom=layer(SBOM, statement(PROVENANCE_V1))), 'fail')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, statement(PROVENANCE_V02))), 'fail')

    def test_a_blob_whose_content_does_not_match_its_digest_is_refused(self):
        tampered = layer(SBOM, statement(SBOM), digest='sha256:' + 'f' * 64)
        self.assertEqual(self.payloads(sbom=tampered), 'fail')

    def test_a_missing_blob_is_refused(self):
        missing = layer(SBOM, statement(SBOM))
        BLOBS.pop(missing['digest'])
        self.assertEqual(self.payloads(sbom=missing), 'fail')

    def test_a_payload_that_is_not_an_in_toto_statement_is_refused(self):
        not_statements = {
            'not JSON': b'not json',
            'a list': b'[]',
            'no _type': {key: value for key, value in statement(SBOM).items() if key != '_type'},
            'another _type': statement(SBOM, kind='https://in-toto.io/Statement/v2'),
            'no subject': {key: value for key, value in statement(SBOM).items() if key != 'subject'},
            'subject not a list': {**statement(SBOM), 'subject': {'digest': {'sha256': 'a' * 64}}},
        }
        for name, payload in not_statements.items():
            with self.subTest(name):
                self.assertEqual(self.payloads(sbom=layer(SBOM, payload)), 'fail')

    def test_a_predicate_of_another_schema_is_refused(self):
        # An SPDX document labelled as provenance, and provenance labelled as SPDX: each is a non-empty object.
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, statement(PROVENANCE_V1, predicate=PREDICATES[SBOM]))), 'fail')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V02, statement(PROVENANCE_V02, predicate=PREDICATES[SBOM]))), 'fail')
        self.assertEqual(self.payloads(sbom=layer(SBOM, statement(SBOM, predicate=PREDICATES[PROVENANCE_V1]))), 'fail')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, statement(PROVENANCE_V1, predicate=PREDICATES[PROVENANCE_V02]))), 'fail')
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V02, statement(PROVENANCE_V02, predicate=PREDICATES[PROVENANCE_V1]))), 'fail')

    def test_each_required_predicate_field_is_required(self):
        def without(predicate_type, *path, value=None, drop=True):
            predicate = json.loads(json.dumps(PREDICATES[predicate_type]))
            holder = predicate
            for key in path[:-1]:
                holder = holder[key]
            if drop:
                del holder[path[-1]]
            else:
                holder[path[-1]] = value
            return predicate

        sbom_cases = {
            'no spdxVersion': without(SBOM, 'spdxVersion'),
            'spdxVersion not SPDX-': without(SBOM, 'spdxVersion', value='2.3', drop=False),
            'spdxVersion not a string': without(SBOM, 'spdxVersion', value=2.3, drop=False),
            'no SPDXID': without(SBOM, 'SPDXID'),
            'SPDXID empty': without(SBOM, 'SPDXID', value='', drop=False),
            'no name': without(SBOM, 'name'),
            'name not a string': without(SBOM, 'name', value=['sbom'], drop=False),
            'no dataLicense': without(SBOM, 'dataLicense'),
            'dataLicense empty': without(SBOM, 'dataLicense', value='', drop=False),
            'no documentNamespace': without(SBOM, 'documentNamespace'),
            'documentNamespace not a string': without(SBOM, 'documentNamespace', value={}, drop=False),
            'no creationInfo': without(SBOM, 'creationInfo'),
            'creationInfo not an object': without(SBOM, 'creationInfo', value='2026', drop=False),
            'no created': without(SBOM, 'creationInfo', 'created'),
            'created empty': without(SBOM, 'creationInfo', 'created', value='', drop=False),
            'no creators': without(SBOM, 'creationInfo', 'creators'),
            'creators empty': without(SBOM, 'creationInfo', 'creators', value=[], drop=False),
            'creators not a list': without(SBOM, 'creationInfo', 'creators', value='Tool: syft', drop=False),
            'a creator not a string': without(SBOM, 'creationInfo', 'creators', value=['Tool: syft', 7], drop=False),
            'a creator empty': without(SBOM, 'creationInfo', 'creators', value=[''], drop=False),
        }
        for name, predicate in sbom_cases.items():
            with self.subTest(name):
                self.assertEqual(self.payloads(sbom=layer(SBOM, statement(SBOM, predicate=predicate))), 'fail')
        provenance_cases = {
            'v0.2 no builder': (PROVENANCE_V02, without(PROVENANCE_V02, 'builder')),
            'v0.2 no builder.id': (PROVENANCE_V02, without(PROVENANCE_V02, 'builder', 'id')),
            'v0.2 empty builder.id': (PROVENANCE_V02, without(PROVENANCE_V02, 'builder', 'id', value='', drop=False)),
            'v0.2 builder not an object': (PROVENANCE_V02, without(PROVENANCE_V02, 'builder', value='x', drop=False)),
            'v0.2 no buildType': (PROVENANCE_V02, without(PROVENANCE_V02, 'buildType')),
            'v0.2 empty buildType': (PROVENANCE_V02, without(PROVENANCE_V02, 'buildType', value='', drop=False)),
            'v1 no buildDefinition': (PROVENANCE_V1, without(PROVENANCE_V1, 'buildDefinition')),
            'v1 no buildType': (PROVENANCE_V1, without(PROVENANCE_V1, 'buildDefinition', 'buildType')),
            'v1 empty buildType': (PROVENANCE_V1, without(PROVENANCE_V1, 'buildDefinition', 'buildType', value='', drop=False)),
            'v1 no runDetails': (PROVENANCE_V1, without(PROVENANCE_V1, 'runDetails')),
            'v1 no builder': (PROVENANCE_V1, without(PROVENANCE_V1, 'runDetails', 'builder')),
            'v1 no builder.id': (PROVENANCE_V1, without(PROVENANCE_V1, 'runDetails', 'builder', 'id')),
            'v1 builder.id not a string': (PROVENANCE_V1, without(PROVENANCE_V1, 'runDetails', 'builder', 'id', value=7, drop=False)),
        }
        for name, (predicate_type, predicate) in provenance_cases.items():
            with self.subTest(name):
                self.assertEqual(self.payloads(provenance=layer(predicate_type, statement(predicate_type, predicate=predicate))), 'fail')

    def test_v02_provenance_with_its_own_schema_is_reused(self):
        self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V02, statement(PROVENANCE_V02))), 'reuse')

    def test_an_empty_predicate_is_refused(self):
        for predicate in ({}, [], 'x', None):
            with self.subTest(predicate=predicate):
                empty = {**statement(PROVENANCE_V1), 'predicate': predicate}
                self.assertEqual(self.payloads(provenance=layer(PROVENANCE_V1, empty)), 'fail')

    def test_an_empty_or_unreadable_attestation_is_refused(self):
        not_in_toto = attestation_manifest(SBOM, PROVENANCE_V1)
        for layer in not_in_toto['layers']:
            layer['mediaType'] = 'application/octet-stream'
        cases = {
            'no layers': attestation_manifest(),
            'other predicates': attestation_manifest('https://example.org/predicate', 'https://slsa.dev/provenance/v9'),
            'not in-toto layers': not_in_toto,
            'an index': {**attestation_manifest(SBOM, PROVENANCE_V1), 'mediaType': INDEX_TYPE},
            'layers not a list': {**attestation_manifest(), 'layers': {}},
            'not JSON': 'not json',
            'missing': RAW_FAILS,
        }
        for name, attestation_answer in cases.items():
            with self.subTest(name):
                self.assertEqual(self.reuse(buildx_index(release_config()), attestation_answer), 'fail')

    def test_an_image_for_another_platform_is_refused_even_with_matching_labels(self):
        for os_name, architecture in (('linux', 'arm64'), ('linux', 'arm'), ('windows', 'amd64'), ('linux', 'AMD64')):
            with self.subTest(platform=f'{os_name}/{architecture}'):
                self.assertEqual(self.reuse(standalone(release_config(os_name, architecture))), 'fail')
                self.assertEqual(self.reuse(buildx_index(
                    release_config(os_name, architecture), platform={'os': os_name, 'architecture': architecture})), 'fail')

    def test_an_image_whose_platform_cannot_be_read_is_refused(self):
        for os_name, architecture in ((None, 'amd64'), ('linux', None), (None, None), ('linux', 7)):
            with self.subTest(platform=f'{os_name}/{architecture}'):
                self.assertEqual(self.reuse(standalone(release_config(os_name, architecture))), 'fail')
        self.assertEqual(self.reuse(buildx_index(release_config(), platform={'os': 'linux', 'architecture': 'amd64', 'variant': 'v3'})), 'fail')
        self.assertEqual(self.reuse({'name': IMAGE, 'manifest': {'mediaType': 'application/octet-stream'}, 'image': release_config()}), 'fail')

    def test_an_index_with_another_runnable_image_besides_linux_amd64_is_refused(self):
        # The amd64 image is the release, but the arm64 one is another version and commit. Promotion moves the whole
        # index, so an arm64 client would pull the wrong release through :latest or :X.Y.
        mixed = buildx_index(
            {'linux/amd64': release_config(), 'linux/arm64': release_config('linux', 'arm64', '1.8.0', OTHER_COMMIT)},
            extra=[image_descriptor('linux', 'arm64', ARM64_DIGEST)])
        self.assertEqual(self.reuse(mixed), 'fail')

        # Even an arm64 image with the same labels is a second runnable image, which no release of this workflow has.
        same = buildx_index(
            {'linux/amd64': release_config(), 'linux/arm64': release_config('linux', 'arm64')},
            extra=[image_descriptor('linux', 'arm64', ARM64_DIGEST)])
        self.assertEqual(self.reuse(same), 'fail')

    def test_an_index_without_linux_amd64_is_refused(self):
        arm_only = {'name': IMAGE, 'manifest': {'mediaType': INDEX_TYPE, 'manifests': [
            image_descriptor('linux', 'arm64', ARM64_DIGEST), attestation(ARM64_DIGEST)]},
            'image': release_config('linux', 'arm64')}
        self.assertEqual(self.reuse(arm_only), 'fail')

    def test_only_the_exact_attestation_shape_is_ignored(self):
        not_attestations = {
            'another annotation type': attestation(AMD64_DIGEST, kind='something-else'),
            'no annotations': {**attestation(AMD64_DIGEST), 'annotations': {}},
            'a real platform': {**attestation(AMD64_DIGEST), 'platform': {'os': 'linux', 'architecture': 'arm64'}},
            'a platform variant': {**attestation(AMD64_DIGEST), 'platform': {'os': 'unknown', 'architecture': 'unknown', 'variant': 'v1'}},
            'attesting another image': attestation(ARM64_DIGEST),
            'not a manifest': {**attestation(AMD64_DIGEST), 'mediaType': INDEX_TYPE},
        }
        for name, entry in not_attestations.items():
            with self.subTest(name):
                document = buildx_index(release_config())
                document['manifest']['manifests'][1] = entry
                self.assertEqual(self.reuse(document), 'fail')


INDEX_TYPE = 'application/vnd.oci.image.index.v1+json'
MANIFEST_TYPE = 'application/vnd.oci.image.manifest.v1+json'
AMD64_DIGEST = 'sha256:' + 'a' * 64
ARM64_DIGEST = 'sha256:' + 'b' * 64
ATTESTATION_DIGEST = 'sha256:' + 'c' * 64


def config_with(labels, os_name='linux', architecture='amd64'):
    config = {'config': {'Labels': labels}}
    if os_name is not None:
        config['os'] = os_name
    if architecture is not None:
        config['architecture'] = architecture
    return config


def release_config(os_name='linux', architecture='amd64', version='2.0.0', revision=COMMIT):
    return config_with({'org.opencontainers.image.version': version, 'org.opencontainers.image.revision': revision},
                       os_name, architecture)


def image_descriptor(os_name, architecture, digest):
    return {'mediaType': MANIFEST_TYPE, 'digest': digest, 'platform': {'architecture': architecture, 'os': os_name}}


def attestation(for_digest, kind='attestation-manifest'):
    """An attestation manifest exactly as buildx writes it into an index."""
    return {'mediaType': MANIFEST_TYPE, 'digest': ATTESTATION_DIGEST,
            'platform': {'architecture': 'unknown', 'os': 'unknown'},
            'annotations': {'vnd.docker.reference.digest': for_digest, 'vnd.docker.reference.type': kind}}


def buildx_index(image, platform=None, extra=()):
    """buildx's `{{json .}}` for an index of one image (amd64 unless `platform`), its attestation, and `extra`."""
    first = {'mediaType': MANIFEST_TYPE, 'digest': AMD64_DIGEST,
             'platform': platform or {'architecture': 'amd64', 'os': 'linux'}}
    return {'name': IMAGE, 'manifest': {'mediaType': INDEX_TYPE, 'manifests': [first, attestation(AMD64_DIGEST), *extra]},
            'image': image}


SBOM = 'https://spdx.dev/Document'
PROVENANCE_V1 = 'https://slsa.dev/provenance/v1'
PROVENANCE_V02 = 'https://slsa.dev/provenance/v0.2'
RAW_FAILS = object()


BLOBS = {}


def fetch_stored(image, digest):
    """The blob store behind release_labels in these tests: what layer() stored under `digest`, or None."""
    assert image == IMAGE, image
    return BLOBS.get(digest)


# A realistic minimal predicate for each accepted type, as buildx writes them.
PREDICATES = {
    'https://spdx.dev/Document': {
        'spdxVersion': 'SPDX-2.3', 'dataLicense': 'CC0-1.0', 'SPDXID': 'SPDXRef-DOCUMENT', 'name': 'sbom',
        'documentNamespace': 'https://mobyproject.org/sbom-0b5e2c4b',
        'creationInfo': {'created': '2026-12-16T00:00:00Z', 'creators': ['Organization: Anchore, Inc', 'Tool: syft-v1.0.0']},
        'packages': []},
    'https://slsa.dev/provenance/v0.2': {
        'builder': {'id': 'https://github.com/actions/runner'}, 'buildType': 'https://mobyproject.org/buildkit@v1',
        'invocation': {}},
    'https://slsa.dev/provenance/v1': {
        'buildDefinition': {'buildType': 'https://mobyproject.org/buildkit@v1', 'externalParameters': {}},
        'runDetails': {'builder': {'id': 'https://github.com/actions/runner'}, 'metadata': {}}},
}


def statement(predicate_type, subject=AMD64_DIGEST, predicate=None, kind='https://in-toto.io/Statement/v0.1'):
    """An in-toto Statement as buildx writes it: about the runnable image `subject`, with a realistic predicate for its
    own type unless given."""
    return {'_type': kind, 'predicateType': predicate_type,
            'subject': [{'name': 'pkg:docker/ghcr.io/brendankowitz/fhir-federation-service@2.0.0',
                         'digest': {'sha256': subject.removeprefix('sha256:')}}],
            'predicate': PREDICATES.get(predicate_type, {'unknown': 'schema'}) if predicate is None else predicate}


def layer(annotation, payload, digest=None):
    """An in-toto layer annotated `annotation` whose blob is `payload` (a statement, or raw bytes), stored under
    `digest` (its sha256 unless given, to simulate a blob that does not match)."""
    blob = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
    digest = digest or 'sha256:' + hashlib.sha256(blob).hexdigest()
    BLOBS[digest] = blob
    return {'mediaType': 'application/vnd.in-toto+json', 'digest': digest, 'size': len(blob),
            'annotations': {'in-toto.io/predicate-type': annotation}}


def attestation_with(*layers):
    """The raw attestation manifest buildx pushes, with the given layers."""
    return {'schemaVersion': 2, 'mediaType': MANIFEST_TYPE,
            'artifactType': 'application/vnd.docker.attestation.manifest.v1+json',
            'config': {'mediaType': 'application/vnd.oci.empty.v1+json', 'digest': 'sha256:' + 'e' * 64, 'size': 2},
            'layers': list(layers)}


def attestation_manifest(*predicates):
    """The raw attestation manifest buildx pushes, with one valid in-toto layer per predicate type."""
    return attestation_with(*(layer(predicate, statement(predicate)) for predicate in predicates))


STORE = {}
REGISTRY_URL = 'https://ghcr.io/v2/brendankowitz/fhir-federation-service'
_PATH = re.compile(r'/v2/brendankowitz/fhir-federation-service/(manifests|blobs)/(.+)')


def put(content):
    """Stores `content` (an object, as JSON, or raw bytes) in the fake registry under its sha256 digest; the digest."""
    body = content if isinstance(content, bytes) else json.dumps(content).encode()
    digest = 'sha256:' + hashlib.sha256(body).hexdigest()
    STORE[digest] = body
    return digest


def registry_http(method, url, headers, **_):
    """The fake registry's HTTP API: a token, and every manifest or blob in STORE by digest (404 otherwise)."""
    if '/token?' in url:
        return 200, json.dumps({'token': 'registry-token'}).encode(), {}
    found = _PATH.fullmatch(urllib.parse.urlsplit(url).path)
    assert found and method in ('GET', 'HEAD'), (method, url)
    body = STORE.get(found.group(2))
    if body is None:
        return 404, b'', {}
    return 200, b'' if method == 'HEAD' else body, {'Docker-Content-Digest': found.group(2)}


def _image_manifest(config):
    """Stores `config` and a raw image manifest for it; the manifest's digest."""
    return put({'schemaVersion': 2, 'mediaType': MANIFEST_TYPE,
                'config': {'mediaType': 'application/vnd.oci.image.config.v1+json', 'digest': put(config), 'size': 0},
                'layers': []})


def _substitute(value, mapping):
    """`value` with every placeholder digest (or its bare hex) replaced by the real digest it stands for."""
    if isinstance(value, dict):
        return {key: _substitute(item, mapping) for key, item in value.items()}
    if isinstance(value, list):
        return [_substitute(item, mapping) for item in value]
    if isinstance(value, str):
        bare = {key.removeprefix('sha256:'): real.removeprefix('sha256:') for key, real in mapping.items()}
        return mapping.get(value, bare.get(value, value))
    return value


def publish(document, attestation=None):
    """Publishes to the fake registry the raw content a buildx-shaped `document` describes; its top manifest's digest.

    `document` is {'manifest': ..., 'image': config} with the fixture's placeholder digests: AMD64_DIGEST and
    ARM64_DIGEST become real image manifests for their configs ('image' is one config, or a map of 'os/architecture' to
    config), ATTESTATION_DIGEST the stored `attestation` (complete unless given; RAW_FAILS stores none, a str is raw
    bytes), and the statements its layers name are re-stored about the real image digests. A layer whose digest did not
    match its blob still does not; a missing one stays missing. None publishes nothing (an unreadable digest).
    """
    if document is None:
        return 'sha256:' + '9' * 64
    top, configs = document['manifest'], document.get('image')
    per_platform = configs if isinstance(configs, dict) and 'config' not in configs and configs else None
    mapping = {}
    if top.get('mediaType') == INDEX_TYPE:
        named = {entry.get('digest') for entry in top.get('manifests', [])}
        for placeholder, platform in ((AMD64_DIGEST, 'linux/amd64'), (ARM64_DIGEST, 'linux/arm64')):
            if placeholder in named:
                mapping[placeholder] = _image_manifest(per_platform[platform] if per_platform else configs)
        attestation = attestation_manifest(SBOM, PROVENANCE_V1) if attestation is None else attestation
        if isinstance(attestation, dict):
            restored = []
            for entry in attestation.get('layers', []) if isinstance(attestation.get('layers'), list) else []:
                blob = BLOBS.get(entry.get('digest')) if isinstance(entry, dict) else None
                if blob is None:
                    restored.append(entry)
                    continue
                honest = 'sha256:' + hashlib.sha256(blob).hexdigest() == entry['digest']
                try:
                    blob = json.dumps(_substitute(json.loads(blob), mapping)).encode()
                except ValueError:
                    pass
                if honest:
                    restored.append({**entry, 'digest': put(blob)})
                else:
                    STORE[entry['digest']] = blob
                    restored.append(entry)
            attestation = {**attestation, 'layers': restored} if isinstance(attestation.get('layers'), list) else attestation
        if attestation is not RAW_FAILS:
            mapping[ATTESTATION_DIGEST] = put(attestation.encode() if isinstance(attestation, str) else attestation)
        return put(_substitute(top, mapping))
    if top.get('mediaType') == MANIFEST_TYPE:
        return put({**top, 'config': {**top.get('config', {}), 'digest': put(configs)}})
    return put(top)


def reads_published(document, attestation=None):
    """A labels_of for exact_action: the real release_labels over `document` published to the fake registry, read for
    the lookup's DIGEST (the published top manifest stands in for it)."""
    published = publish(document, attestation)

    def labels_of(digest):
        assert digest == DIGEST, digest
        return release_labels(IMAGE, published, http=registry_http)

    return labels_of


def standalone(image):
    """A single image manifest that is not in an index, with config `image`."""
    return {'name': IMAGE, 'manifest': {'mediaType': MANIFEST_TYPE, 'config': {'digest': 'sha256:' + 'd' * 64}},
            'image': image}


class RawReadTests(unittest.TestCase):
    """Every registry read behind reuse and promotion is raw: a manifest or blob by digest over the registry HTTP API,
    bounded, and checked against the digest it was asked for. No process (buildx or any other) renders anything."""

    def test_with_the_default_transports_a_config_over_the_manifest_cap_but_within_the_blob_cap_is_read(self):
        # Manifests are capped at _MAX_RESPONSE (1 MiB), blobs at _MAX_BLOB (16 MiB). A config is a blob, so a valid
        # config just over 1 MiB must still be read by the floating label reads, which use the default transports.
        config = config_with({'org.opencontainers.image.version': '1.0.1', 'padding': 'x' * (1024 * 1024)})
        index = publish(buildx_index(config))
        child = json.loads(STORE[index])['manifests'][0]['digest']
        self.assertGreater(len(STORE[json.loads(STORE[child])['config']['digest']]), release_module._MAX_RESPONSE)

        def answer(handler):
            if handler.path.startswith('/token'):
                _respond(handler, 200, json.dumps({'token': 'registry-token'}).encode())
                return
            reference = handler.path.rsplit('/', 1)[-1]
            if handler.path.endswith('/manifests/latest'):
                handler.send_response(200)
                handler.send_header('Docker-Content-Digest', index)
                handler.send_header('Content-Length', '0')
                handler.end_headers()
                return
            body = STORE.get(reference)
            _respond(handler, 200 if body is not None else 404, body or b'')

        registry = _Registry(answer)
        self.addCleanup(registry.close)
        self.assertEqual(registry_version(IMAGE, 'latest', credentials=('actor', 'job-token'), registry=registry.url), '1.0.1')

    def test_no_process_is_started_for_any_registry_read(self):
        digest = publish(buildx_index(release_config()))
        with mock.patch.object(release_module.subprocess, 'run', side_effect=AssertionError('a process was started')):
            self.assertEqual(release_labels(IMAGE, digest, http=registry_http)['org.opencontainers.image.version'], '2.0.0')
            self.assertEqual(image_version(IMAGE, digest, release_module._Reader(IMAGE, registry_http)), '2.0.0')

    def test_every_body_must_hash_to_the_digest_it_was_asked_for(self):
        for target in ('index', 'child', 'config', 'attestation'):
            with self.subTest(target=target):
                index = publish(buildx_index(release_config()))
                entries = json.loads(STORE[index])['manifests']
                child, attested = entries[0]['digest'], entries[1]['digest']
                digest = {'index': index, 'child': child, 'attestation': attested,
                          'config': json.loads(STORE[child])['config']['digest']}[target]
                original = STORE[digest]
                STORE[digest] = original + b' '
                self.assertIsNone(release_labels(IMAGE, index, http=registry_http))
                STORE[digest] = original
                self.assertIsNotNone(release_labels(IMAGE, index, http=registry_http))

    def test_an_anonymous_session_asks_for_no_token_and_sends_no_authorization(self):
        digest = publish(buildx_index(release_config()))
        seen = []

        def http(method, url, headers, **_):
            seen.append((url, headers.get('Authorization')))
            return registry_http(method, url, headers)

        self.assertIsNotNone(release_labels(IMAGE, digest, http=http, anonymous=True))
        self.assertFalse([url for url, _ in seen if '/token?' in url])
        self.assertEqual({authorization for _, authorization in seen}, {None})

    def test_a_manifest_over_the_response_cap_is_refused_without_reading_it_all(self):
        large, chunk, sent, done = 32 * 1024 * 1024, 64 * 1024, {'bytes': 0}, threading.Event()

        def answer(handler):
            if handler.path.startswith('/token'):
                _respond(handler, 200, json.dumps({'token': 'registry-token'}).encode())
                return
            try:
                handler.send_response(200)
                handler.end_headers()
                while sent['bytes'] < large:
                    handler.wfile.write(b' ' * chunk)
                    sent['bytes'] += chunk
            except OSError:
                pass  # the client stopped reading
            finally:
                done.set()

        registry = _Registry(answer)
        self.addCleanup(registry.close)
        with mock.patch.object(release_module, '_MAX_RESPONSE', 64):
            self.assertIsNone(release_labels(IMAGE, DIGEST, credentials=('actor', 'job-token'), registry=registry.url))
        self.assertTrue(done.wait(30), 'the server never finished sending')
        self.assertLess(sent['bytes'], large, 'the whole manifest was read')


class _LocalRegistry:
    """A runner-local registry like the dry run's registry:2: no token service, manifests and blobs by digest, tags,
    and manifest PUTs. `writes` records each PUT's path."""

    def __init__(self, content, tags):
        self.content, self.tags, self.writes = dict(content), dict(tags), []

        def answer(handler):
            found = re.fullmatch(r'/v2/fhir-federation-service/(manifests|blobs)/(.+)', handler.path)
            if found is None:
                _respond(handler, 404)
                return
            kind, reference = found.groups()
            if handler.command == 'PUT':
                body = handler.rfile.read(int(handler.headers['Content-Length']))
                digest = 'sha256:' + hashlib.sha256(body).hexdigest()
                self.content[digest] = body
                self.writes.append(handler.path)
                if not reference.startswith('sha256:'):
                    self.tags[reference] = digest
                handler.send_response(201)
                handler.send_header('Docker-Content-Digest', digest)
                handler.send_header('Content-Length', '0')
                handler.end_headers()
                return
            digest = self.tags.get(reference, reference) if kind == 'manifests' else reference
            body = self.content.get(digest)
            if body is None:
                _respond(handler, 404)
                return
            handler.send_response(200)
            handler.send_header('Docker-Content-Digest', digest)
            handler.send_header('Content-Length', str(len(body)))
            handler.end_headers()
            if handler.command != 'HEAD':
                handler.wfile.write(body)

        self.server = _Registry(answer)
        self.url = self.server.url
        self.image = self.url.removeprefix('http://') + '/fhir-federation-service'

    def close(self):
        self.server.close()


class DryRunReuseTests(unittest.TestCase):
    """The dry run's check of the reuse validator against a real build in a runner-local registry: the real :X.Y.Z
    must be accepted, and mutated copies of it, written beside it, must be refused. Both sides are required."""

    def local(self, document=None, attestation=None):
        index = publish(document or buildx_index(release_config()), attestation)
        registry = _LocalRegistry(STORE, {'2.0.0': index})
        self.addCleanup(registry.close)
        return registry

    def test_the_real_build_is_accepted_and_every_mutated_copy_refused(self):
        registry = self.local()

        self.assertEqual(dry_run_reuse(registry.image, '2.0.0', COMMIT, registry.url), [])
        self.assertEqual(len(registry.writes), 3, 'two mutated indexes and one mutated attestation')
        self.assertTrue(all('/manifests/sha256:' in path for path in registry.writes), 'no tag was written')

    def test_a_build_the_reuse_check_refuses_fails_the_dry_run(self):
        cases = {
            'no SBOM': self.local(attestation=attestation_manifest(PROVENANCE_V1)),
            'another commit': self.local(buildx_index(release_config(revision=OTHER_COMMIT))),
            'another version': self.local(buildx_index(release_config(version='1.9.0'))),
        }
        for name, registry in cases.items():
            with self.subTest(name):
                problems = dry_run_reuse(registry.image, '2.0.0', COMMIT, registry.url)
                self.assertEqual(len(problems), 1)
                self.assertIn('not accepted for reuse', problems[0])

    def test_a_check_that_accepted_the_mutated_copies_fails_the_dry_run(self):
        registry = self.local()
        accepting = {'org.opencontainers.image.version': '2.0.0', 'org.opencontainers.image.revision': COMMIT}
        with mock.patch.object(release_module, 'release_labels', lambda *_, **__: dict(accepting)):
            problems = dry_run_reuse(registry.image, '2.0.0', COMMIT, registry.url)
        self.assertEqual(len(problems), 2, problems)
        self.assertTrue(all('is accepted for reuse' in problem for problem in problems), problems)

    def test_only_a_runner_local_registry_is_read_or_written(self):
        with self.assertRaises(ValueError):
            dry_run_reuse(IMAGE, '2.0.0', COMMIT, 'https://ghcr.io')
        with self.assertRaises(ValueError):
            release_module._put_manifest(release_module._Reader(IMAGE, registry_http, registry='https://ghcr.io'), {})


class ManifestTests(unittest.TestCase):
    """The manifest lookup behind both registry decisions."""

    def lookup(self, status, headers=None, scope='pull'):
        seen = {}

        def http(method, url, request_headers):
            if '/token?' in url:
                seen['scope'] = url.rsplit(':', 1)[1]
                return 200, json.dumps({'token': 'registry-token'}).encode(), {}
            return status, b'', headers or {}

        return manifest(IMAGE, '1.0.0', http=http, credentials=('actor', 'job-token'), scope=scope), seen

    def test_states_and_digest(self):
        self.assertEqual(self.lookup(404)[0], ('absent', None))
        self.assertEqual(self.lookup(200, {'Docker-Content-Digest': DIGEST})[0], ('present', DIGEST))
        self.assertEqual(self.lookup(200, {'docker-content-digest': DIGEST})[0], ('present', DIGEST))
        self.assertEqual(self.lookup(200)[0], ('present', None))
        for status in (401, 403, 500, 302):
            with self.subTest(status=status):
                self.assertEqual(self.lookup(status)[0], ('unreadable', None))

    def test_the_scope_is_requested_as_given(self):
        self.assertEqual(self.lookup(404, scope='pull,push')[1]['scope'], 'pull,push')


class CreatedLabelTests(unittest.TestCase):
    def test_the_created_label_is_the_commit_time_in_utc(self):
        self.assertEqual(created_label(0), '1970-01-01T00:00:00Z')
        self.assertEqual(created_label(1765843200), '2025-12-16T00:00:00Z')


TAG_OBJECT = '1111111111111111111111111111111111111111'
TAG_OBJECT_2 = '2222222222222222222222222222222222222222'


class LiveTagTests(unittest.TestCase):
    """The canonical tag as the repository has it now, peeled to its commit, against the run's commit. Checked in the
    serialized publish job before the build and again before the alias move, so a tag moved after the run started
    cannot publish the old commit."""

    @staticmethod
    def api(answers):
        """A gh runner answering each path from `answers`: a dict for JSON, an int for a gh failure exit."""
        calls = []

        def run(arguments, **_):
            assert arguments[:2] == ['gh', 'api'], arguments
            path = arguments[2]
            calls.append(path)
            answer = answers.get(path, 404)
            if isinstance(answer, int):
                return subprocess.CompletedProcess(arguments, 1, '', f'gh: Not Found (HTTP {answer})')
            return subprocess.CompletedProcess(arguments, 0, json.dumps(answer), '')

        return run, calls

    REF = f'repos/{REPOSITORY}/git/ref/tags/v1.0.0'

    def test_a_lightweight_tag_is_its_commit(self):
        run, _ = self.api({self.REF: {'object': {'type': 'commit', 'sha': COMMIT}}})
        self.assertEqual(live_tag_commit(REPOSITORY, '1.0.0', run=run), COMMIT)

    def test_an_annotated_tag_chain_is_followed_to_its_commit(self):
        run, calls = self.api({
            self.REF: {'object': {'type': 'tag', 'sha': TAG_OBJECT}},
            f'repos/{REPOSITORY}/git/tags/{TAG_OBJECT}': {'object': {'type': 'tag', 'sha': TAG_OBJECT_2}},
            f'repos/{REPOSITORY}/git/tags/{TAG_OBJECT_2}': {'object': {'type': 'commit', 'sha': COMMIT}},
        })
        self.assertEqual(live_tag_commit(REPOSITORY, '1.0.0', run=run), COMMIT)
        self.assertIsNone(tag_refusal(REPOSITORY, '1.0.0', COMMIT, run=run))
        self.assertEqual(len(calls), 6)

    def chain(self, objects):
        """A ref whose annotated tag object leads, through `objects` tag objects in all, to COMMIT."""
        shas = [f'{index + 1:040x}' for index in range(objects)]
        answers = {self.REF: {'object': {'type': 'tag', 'sha': shas[0]}}}
        for index, sha in enumerate(shas):
            target = {'type': 'tag', 'sha': shas[index + 1]} if index + 1 < objects else {'type': 'commit', 'sha': COMMIT}
            answers[f'repos/{REPOSITORY}/git/tags/{sha}'] = {'object': target}
        return self.api(answers)

    def test_four_annotated_tag_objects_resolve_to_their_commit(self):
        run, calls = self.chain(4)

        self.assertEqual(live_tag_commit(REPOSITORY, '1.0.0', run=run), COMMIT)
        self.assertEqual(len(calls), 5, 'the ref and four tag objects')

    def test_five_annotated_tag_objects_are_refused_without_a_fifth_tag_lookup(self):
        run, calls = self.chain(5)

        self.assertIsNone(live_tag_commit(REPOSITORY, '1.0.0', run=run))
        self.assertEqual(len(calls), 5, 'the ref and four tag objects; never the fifth')

    def test_a_missing_ref_an_api_error_or_a_bad_answer_is_no_commit(self):
        cases = {
            'missing ref': {},
            'API error': {self.REF: 500},
            'not JSON': None,
            'tree': {self.REF: {'object': {'type': 'tree', 'sha': COMMIT}}},
            'blob': {self.REF: {'object': {'type': 'blob', 'sha': COMMIT}}},
            'no object': {self.REF: {'ref': 'refs/tags/v1.0.0'}},
            'short sha': {self.REF: {'object': {'type': 'commit', 'sha': COMMIT[:7]}}},
            'a list (prefix match)': {self.REF: [{'object': {'type': 'commit', 'sha': COMMIT}}]},
            'annotated tag to a tree': {
                self.REF: {'object': {'type': 'tag', 'sha': TAG_OBJECT}},
                f'repos/{REPOSITORY}/git/tags/{TAG_OBJECT}': {'object': {'type': 'tree', 'sha': COMMIT}}},
            'annotated tag missing': {self.REF: {'object': {'type': 'tag', 'sha': TAG_OBJECT}}},
            'annotated tag cycle': {
                self.REF: {'object': {'type': 'tag', 'sha': TAG_OBJECT}},
                f'repos/{REPOSITORY}/git/tags/{TAG_OBJECT}': {'object': {'type': 'tag', 'sha': TAG_OBJECT}}},
        }
        for name, answers in cases.items():
            with self.subTest(name):
                if answers is None:
                    def run(arguments, **_):
                        return subprocess.CompletedProcess(arguments, 0, 'not json', '')
                else:
                    run, _ = self.api(answers)
                self.assertIsNone(live_tag_commit(REPOSITORY, '1.0.0', run=run))
                self.assertIsNotNone(tag_refusal(REPOSITORY, '1.0.0', COMMIT, run=run))

    def test_a_tag_moved_after_the_run_started_fails_before_any_write(self):
        # The run started at A (GITHUB_SHA = HEAD = A), then v1.0.0 moved to B while the publish was queued, and
        # :1.0.0 does not exist yet: without the live check, A would be built and pushed as 1.0.0.
        run, _ = self.api({self.REF: {'object': {'type': 'commit', 'sha': OTHER_COMMIT}}})
        self.assertEqual(exact_action(('absent', None), ('1.0.0', COMMIT), lambda digest: None), ('push', None))

        refusal = tag_refusal(REPOSITORY, '1.0.0', COMMIT, run=run)

        self.assertIsNotNone(refusal)
        self.assertIn('v1.0.0', refusal)

    def test_an_expected_commit_that_is_not_a_full_lowercase_sha_is_refused(self):
        run, _ = self.api({self.REF: {'object': {'type': 'commit', 'sha': COMMIT}}})
        for commit in ('', COMMIT[:7], COMMIT.upper()):
            with self.subTest(commit=commit):
                self.assertIsNotNone(tag_refusal(REPOSITORY, '1.0.0', commit, run=run))


class PublishStepOrderTests(unittest.TestCase):
    """The live tag is checked after the eligibility recheck, again in the step right before the build pushes, again
    after :X.Y.Z is pushed or reused (whether or not promotion follows, so a tag moved during the build fails the run),
    and in the same step as the alias move, right before it writes. Every registry read runs after Buildx is set up and
    GHCR is logged in, and every tag write after the exact-version lookup. Keyed on each step's id
    and what it runs, not its display name, so swapping two steps' commands fails it."""

    def test_the_publish_job_checks_the_tag_and_logs_in_before_any_read_and_looks_up_before_any_write(self):
        path = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '.github', 'workflows', 'release-image.yml')
        with open(path, encoding='utf-8') as workflow:
            text = workflow.read().replace('\r\n', '\n')
        publish = text[text.index('\n  publish:\n'):]
        steps = []
        for block in publish.split('\n      - name: ')[1:]:
            fields = dict(re.findall(r'^        (id|uses): (.+)$', block, re.MULTILINE))
            run = re.search(r'^        run: (.*)$((?:\n          .*)*)', block, re.MULTILINE)
            command = None
            if run:
                lines = [run.group(1)] if run.group(1) != '|' else []
                lines += [line.strip() for line in run.group(2).split('\n') if line.strip()]
                command = tuple(lines)
            steps.append((fields.get('id'), fields.get('uses', '').split('@')[0] or command))
        self.assertEqual(steps[:-1], [
            ('checkout', 'actions/checkout'),
            ('gate', ('python3 -B tools/release_version.py gate',)),
            ('tag', ('python3 -B tools/release_version.py verify-tag',)),
            ('buildx', 'docker/setup-buildx-action'),
            ('login', 'docker/login-action'),
            ('exact', ('python3 -B tools/release_version.py exact',)),
            ('meta', 'docker/metadata-action'),
            ('tag-before-push', ('python3 -B tools/release_version.py verify-tag',)),
            ('build', 'docker/build-push-action'),
            ('tag-after-push', ('python3 -B tools/release_version.py verify-tag',)),
            ('floating', ('python3 -B tools/release_version.py floating',)),
            ('move', ('python3 -B tools/release_version.py verify-tag',
                      'docker buildx imagetools create --tag "$IMAGE:$MINOR" --tag "$IMAGE:latest" "$IMAGE@$DIGEST"')),
        ])
        self.assertEqual(steps[-1][0], 'summary')


class FetchBlobTests(unittest.TestCase):
    """Blobs come over the registry HTTP API. GHCR answers a blob GET with a 307 to its blob host, so exactly one
    redirect is followed, to https on the registry or GHCR's blob host only, without the registry token; the caller
    then checks the content against the layer digest, so the storage host cannot substitute it."""

    BLOB = 'sha256:' + 'd' * 64
    BLOB_URL = f'https://ghcr.io/v2/brendankowitz/fhir-federation-service/blobs/{BLOB}'

    def fetch(self, *answers):
        calls = []
        queue = list(answers)

        def http(method, url, headers):
            calls.append((method, url, headers.get('Authorization')))
            if '/token?' in url:
                return 200, json.dumps({'token': 'registry-token'}).encode(), {}
            return queue.pop(0)

        return fetch_blob(IMAGE, self.BLOB, http=http, credentials=('actor', 'job-token')), calls

    def test_a_direct_answer_is_returned(self):
        blob, calls = self.fetch((200, b'payload', {}))
        self.assertEqual(blob, b'payload')
        self.assertEqual(calls[-1], ('GET', self.BLOB_URL, 'Bearer registry-token'))

    def test_one_redirect_to_the_blob_host_is_followed_without_the_token(self):
        location = 'https://pkg-containers.githubusercontent.com/ghcr1/blobs/sha256:dd?sig=x'
        blob, calls = self.fetch((307, b'', {'Location': location}), (200, b'payload', {}))
        self.assertEqual(blob, b'payload')
        self.assertEqual(calls[-1], ('GET', location, None))

    def test_other_redirects_and_answers_are_refused(self):
        cases = {
            'another host': ((307, b'', {'Location': 'https://example.org/blob'}),),
            'plain http': ((307, b'', {'Location': 'http://pkg-containers.githubusercontent.com/blob'}),),
            'no location': ((307, b'', {}),),
            'a second redirect': ((307, b'', {'Location': 'https://pkg-containers.githubusercontent.com/a'}),
                                  (307, b'', {'Location': 'https://pkg-containers.githubusercontent.com/b'})),
            'unauthorized': ((401, b'', {}),),
            'not found': ((404, b'', {}),),
            'redirect target fails': ((307, b'', {'Location': 'https://pkg-containers.githubusercontent.com/a'}), (403, b'', {})),
        }
        for name, answers in cases.items():
            with self.subTest(name):
                self.assertIsNone(self.fetch(*answers)[0])


class BlobSizeTests(unittest.TestCase):
    """The blob read itself is bounded: a declared Content-Length over the cap is refused before reading, and a body
    without one is read to at most the cap plus one byte and refused if it is longer. The server streams in chunks and
    records how much it could send before the client hung up; an unbounded read would take all of it."""

    CAP = 64
    BLOB = 'sha256:' + 'd' * 64
    LARGE = 32 * 1024 * 1024
    CHUNK = 64 * 1024

    def serve(self, size, declare_length):
        sent = {'bytes': 0}
        done = threading.Event()

        def answer(handler):
            if handler.path.startswith('/token'):
                _respond(handler, 200, json.dumps({'token': 'registry-token'}).encode())
                return
            try:
                handler.send_response(200)
                if declare_length:
                    handler.send_header('Content-Length', str(size))
                handler.end_headers()
                while sent['bytes'] < size:
                    chunk = b'x' * min(self.CHUNK, size - sent['bytes'])
                    handler.wfile.write(chunk)
                    sent['bytes'] += len(chunk)
            except OSError:
                pass  # the client stopped reading
            finally:
                done.set()

        registry = _Registry(answer)
        self.addCleanup(registry.close)
        with mock.patch.object(release_module, '_MAX_BLOB', self.CAP):
            blob = fetch_blob(IMAGE, self.BLOB, credentials=('actor', 'job-token'), registry=registry.url)
        self.assertTrue(done.wait(30), 'the server never finished sending')
        return blob, sent['bytes']

    def test_a_blob_at_the_cap_is_returned(self):
        self.assertEqual(self.serve(self.CAP, declare_length=True)[0], b'x' * self.CAP)
        self.assertEqual(self.serve(self.CAP, declare_length=False)[0], b'x' * self.CAP)

    def test_a_declared_length_over_the_cap_is_refused_without_reading_the_body(self):
        blob, sent = self.serve(self.LARGE, declare_length=True)
        self.assertIsNone(blob)
        self.assertLess(sent, self.LARGE, 'the whole declared body was read')

    def test_an_undeclared_body_over_the_cap_is_refused_after_at_most_the_cap(self):
        blob, sent = self.serve(self.LARGE, declare_length=False)
        self.assertIsNone(blob)
        self.assertLess(sent, self.LARGE, 'the whole body was read')


if __name__ == '__main__':
    unittest.main()
