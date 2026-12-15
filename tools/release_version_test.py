"""Tests for release_version.py. Run: python3 -B tools/release_version_test.py"""

import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from release_version import VersionError, release_version  # noqa: E402


def props(prefix=None, suffix=None, version=None):
    fields = ''.join(
        f'<{name}>{value}</{name}>'
        for name, value in (('VersionPrefix', prefix), ('VersionSuffix', suffix), ('Version', version))
        if value is not None)
    return f'<Project><PropertyGroup>{fields}</PropertyGroup></Project>'


class ReleaseVersionTests(unittest.TestCase):
    def test_stable_and_prerelease_versions(self):
        cases = [
            (props('1.0.0'), ('1.0.0', False)),
            (props('0.0.0'), ('0.0.0', False)),
            (props('10.20.30'), ('10.20.30', False)),
            (props('1.1.0', 'rc.1'), ('1.1.0-rc.1', True)),
            (props('1.0.0', 'alpha'), ('1.0.0-alpha', True)),
            (props('1.0.0', '0.3.7'), ('1.0.0-0.3.7', True)),
            (props('1.0.0', 'x-y-z.--'), ('1.0.0-x-y-z.--', True)),
            (props('1.0.0', '0a.01a'), ('1.0.0-0a.01a', True)),
        ]
        for text, expected in cases:
            with self.subTest(text=text):
                self.assertEqual(release_version(text), expected)

    def test_the_committed_props_build_a_stable_version(self):
        root = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'Directory.Build.props')
        with open(root, encoding='utf-8') as committed:
            version, prerelease = release_version(committed.read())
        self.assertRegex(version, r'^[0-9]+\.[0-9]+\.[0-9]+$')
        self.assertFalse(prerelease)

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


if __name__ == '__main__':
    unittest.main()
