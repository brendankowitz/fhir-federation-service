"""Release version checks for the release image workflow.

  release_version.py read [Directory.Build.props]
      Prints the version Directory.Build.props builds and, under GitHub Actions, writes `version` and `floating` to
      $GITHUB_OUTPUT. `floating` is true when the version is at least every stable v* tag in the repository (read with
      `git tag`), so only the highest release moves :latest and :X.Y. Only stable versions are published: the props must
      set VersionPrefix exactly once to a SemVer 2.0.0 MAJOR.MINOR.PATCH, and set neither VersionSuffix nor Version.

  release_version.py gate
      The publish job's in-step check, behind the job's own if: condition. Reads RELEASE_VERSION, GITHUB_REF,
      GITHUB_EVENT_NAME and REQUESTED_VERSION (the dispatch input) from the environment, and refuses unless the run is a
      tag push or a dispatch on refs/tags/v<version>, and a dispatch requested exactly that version. The refusal never
      repeats the requested value.

Both exit non-zero with a workflow error annotation when they refuse.
"""

import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ElementTree

# SemVer 2.0.0 MAJOR.MINOR.PATCH (https://semver.org), with ASCII [0-9] for \d: no leading zeros, no prerelease or build.
_NUMBER = r'(?:0|[1-9][0-9]*)'
STABLE = re.compile(rf'({_NUMBER})\.({_NUMBER})\.({_NUMBER})')


class VersionError(Exception):
    """The props do not build a publishable version."""


def release_version(props_xml):
    """Returns the stable version the given Directory.Build.props text builds, or raises VersionError."""
    root = ElementTree.fromstring(props_xml)

    def single(name):
        values = [element.text.strip() for element in root.iter(name) if element.text and element.text.strip()]
        if len(values) > 1:
            raise VersionError(f'{name} is set {len(values)} times in Directory.Build.props')
        return values[0] if values else ''

    if single('Version'):
        raise VersionError('Directory.Build.props sets Version; set VersionPrefix instead')
    if single('VersionSuffix'):
        raise VersionError('Directory.Build.props sets VersionSuffix; this workflow publishes stable versions only')
    prefix = single('VersionPrefix')
    if not STABLE.fullmatch(prefix):
        raise VersionError(f'Directory.Build.props builds no stable SemVer version (VersionPrefix {prefix!r})')
    return prefix


def _key(version):
    return tuple(int(part) for part in STABLE.fullmatch(version).groups())


def moves_floating_tags(version, tags):
    """Whether publishing `version` may move :latest and :X.Y: it is at least every stable v<MAJOR.MINOR.PATCH> tag.

    Any other tag (a prerelease, build metadata, a leading zero, a missing v) is not a release and is ignored.
    """
    released = [tag[1:] for tag in tags if tag.startswith('v') and STABLE.fullmatch(tag[1:])]
    return all(_key(version) >= _key(other) for other in released)


def publish_refusal(version, ref, event, requested):
    """Why the run may not publish `version`, or None. Never includes `requested`, which a dispatcher chose."""
    if event not in ('push', 'workflow_dispatch'):
        return f'Only a tag push or a manual dispatch publishes; this run is a {event} event.'
    if ref != f'refs/tags/v{version}':
        return f'Directory.Build.props builds {version}, so only the tag v{version} may publish it; this run is on {ref}.'
    if event == 'workflow_dispatch' and requested != version:
        return f'The dispatch requested a version other than the {version} that Directory.Build.props builds at v{version}.'
    return None


def _refuse(message):
    # The message is one line, and never carries dispatcher input, so it cannot forge another workflow command.
    print('::error::' + message.replace('\r', ' ').replace('\n', ' '), file=sys.stderr)
    return 1


def _read(path):
    with open(path, encoding='utf-8') as props:
        text = props.read()
    try:
        version = release_version(text)
    except VersionError as error:
        return _refuse(str(error))
    tags = subprocess.run(['git', 'tag', '--list', 'v*'], check=True, capture_output=True, text=True).stdout.split()
    floating = moves_floating_tags(version, tags)
    if 'GITHUB_OUTPUT' in os.environ:
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
            output.write(f'version={version}\nfloating={str(floating).lower()}\n')
    print(f'Directory.Build.props builds {version}; '
          + ('it moves :latest and :X.Y.' if floating else 'a higher release exists, so it moves only its own tag.'))
    return 0


def _gate():
    refusal = publish_refusal(
        os.environ['RELEASE_VERSION'], os.environ['GITHUB_REF'], os.environ['GITHUB_EVENT_NAME'],
        os.environ.get('REQUESTED_VERSION', ''))
    return _refuse(refusal) if refusal else 0


def main(argv):
    if len(argv) >= 2 and argv[1] == 'read':
        return _read(argv[2] if len(argv) > 2 else 'Directory.Build.props')
    if len(argv) == 2 and argv[1] == 'gate':
        return _gate()
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
