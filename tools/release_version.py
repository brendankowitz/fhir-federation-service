"""Reads the release version Directory.Build.props builds, for the release image workflow.

Usage: release_version.py [Directory.Build.props]. Prints the version and, under GitHub Actions, writes `version` and
`prerelease` to $GITHUB_OUTPUT. Exits non-zero, with a workflow error annotation, unless the props set VersionPrefix (and
optionally VersionSuffix) exactly once, do not set Version, and build a SemVer 2.0.0 version without build metadata.
"""

import os
import re
import sys
import xml.etree.ElementTree as ElementTree

# SemVer 2.0.0 (https://semver.org/#is-there-a-suggested-regular-expression-regex-to-check-a-semver-string), with ASCII
# [0-9] for \d and without build metadata, which neither MSBuild's Version nor an image tag carries.
_NUMBER = r'(?:0|[1-9][0-9]*)'
_IDENTIFIER = r'(?:0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)'
CORE = re.compile(rf'{_NUMBER}\.{_NUMBER}\.{_NUMBER}')
SUFFIX = re.compile(rf'(?:{_IDENTIFIER}(?:\.{_IDENTIFIER})*)?')


class VersionError(Exception):
    """The props do not build a publishable version."""


def release_version(props_xml):
    """Returns (version, prerelease) for the given Directory.Build.props text, or raises VersionError."""
    root = ElementTree.fromstring(props_xml)

    def single(name):
        values = [element.text.strip() for element in root.iter(name) if element.text and element.text.strip()]
        if len(values) > 1:
            raise VersionError(f'{name} is set {len(values)} times in Directory.Build.props')
        return values[0] if values else ''

    if single('Version'):
        raise VersionError('Directory.Build.props sets Version; set VersionPrefix (and VersionSuffix) instead')
    prefix, suffix = single('VersionPrefix'), single('VersionSuffix')
    if not CORE.fullmatch(prefix) or not SUFFIX.fullmatch(suffix):
        raise VersionError(f'Directory.Build.props builds no semantic version (VersionPrefix {prefix!r}, VersionSuffix {suffix!r})')
    return (f'{prefix}-{suffix}' if suffix else prefix), bool(suffix)


def main(argv):
    path = argv[1] if len(argv) > 1 else 'Directory.Build.props'
    with open(path, encoding='utf-8') as props:
        text = props.read()
    try:
        version, prerelease = release_version(text)
    except VersionError as error:
        print(f'::error::{error}', file=sys.stderr)
        return 1
    if 'GITHUB_OUTPUT' in os.environ:
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
            output.write(f'version={version}\nprerelease={str(prerelease).lower()}\n')
    print(f'Directory.Build.props builds {version}')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
