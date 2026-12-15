"""Tests for release_version.py. Run: python3 -B tools/release_version_test.py"""

import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from release_version import VersionError, moves_floating_tags, publish_refusal, release_version  # noqa: E402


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
    """The publish job's in-step check, behind the job's own if: condition."""

    def test_the_matching_tag_push_publishes(self):
        self.assertIsNone(publish_refusal('1.0.0', 'refs/tags/v1.0.0', 'push', ''))

    def test_a_dispatch_of_the_matching_tag_with_the_same_version_publishes(self):
        self.assertIsNone(publish_refusal('1.0.0', 'refs/tags/v1.0.0', 'workflow_dispatch', '1.0.0'))

    def test_other_refs_and_events_are_refused(self):
        for ref, event in (
                ('refs/tags/v1.0.1', 'push'),
                ('refs/tags/1.0.0', 'push'),
                ('refs/heads/main', 'push'),
                ('refs/heads/main', 'workflow_dispatch'),
                ('refs/pull/1/merge', 'pull_request'),
                ('refs/tags/v1.0.0', 'pull_request'),
                ('refs/tags/v1.0.0', 'schedule')):
            with self.subTest(ref=ref, event=event):
                self.assertIsNotNone(publish_refusal('1.0.0', ref, event, '1.0.0'))

    def test_a_dispatch_requesting_another_version_is_refused_without_echoing_it(self):
        for requested in ('1.0.1', '', ' 1.0.0', '1.0.0\n::error::forged', 'v1.0.0'):
            with self.subTest(requested=requested):
                # The same fixed text whatever was requested, so nothing a dispatcher typed reaches the annotation.
                self.assertEqual(
                    publish_refusal('1.0.0', 'refs/tags/v1.0.0', 'workflow_dispatch', requested),
                    'The dispatch requested a version other than the 1.0.0 that Directory.Build.props builds at v1.0.0.')


if __name__ == '__main__':
    unittest.main()
