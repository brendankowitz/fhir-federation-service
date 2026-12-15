"""Release version checks for the release image workflow.

  release_version.py read [Directory.Build.props]
      Prints the version Directory.Build.props builds and, under GitHub Actions, writes to $GITHUB_OUTPUT:
        version            the stable version (the props must set VersionPrefix exactly once to a SemVer 2.0.0
                           MAJOR.MINOR.PATCH, and set neither VersionSuffix nor Version);
        floating           whether it is at least every stable v* tag in this checkout (the dry run's preview only);
        publish_eligible   whether this run may publish it (see gate), compared case-sensitively, unlike GitHub's
                           expressions; the publish job's if: requires it;
        created, epoch     the checked-out commit's committer time, as the image's created label and SOURCE_DATE_EPOCH.
      Exits non-zero when the props build no publishable version, or when this repository's tag push or dispatch asks
      to publish but may not (a mistyped tag, a mismatched dispatch). A pull request or a fork is simply not a release.

  release_version.py gate
      The publish job's in-step check: refuses (exit 1) unless publish_eligible would be true.

  release_version.py verify-tag
      In the serialized publish job: resolves the repository's tag v<version> now (gh api, peeling annotated tags) and
      refuses unless it points at GITHUB_SHA. Run after the eligibility recheck, right before the build pushes, and
      right before the alias move, so a tag moved after the run started cannot publish the old commit.

  release_version.py exact
      In the serialized publish job, before building: looks up the exact :X.Y.Z. Absent (a 404 for its own manifest)
      writes exists=false, so it is built and pushed. Present, with the image at its digest labelled exactly X.Y.Z and
      exactly the tag's commit (GITHUB_SHA, checked against the checkout), writes exists=true and that digest, so a rerun
      reuses it and only re-evaluates promotion. Anything else (an unreadable lookup, a missing, unreadable or different
      label, or a moved tag) fails the job before any tag is written.

  release_version.py floating
      In the serialized publish job, after :X.Y.Z is pushed: re-reads the repository's v* tags (gh api) and the
      registry's current :latest and :X.Y version labels, and writes `floating` and `minor` to $GITHUB_OUTPUT. They move
      only if the version is at least all of them. A floating tag counts as absent only on a 404 for its own manifest;
      anything else that stops its label being read keeps both where they are.

The gate reads GITHUB_REPOSITORY, GITHUB_REF, GITHUB_EVENT_NAME and REQUESTED_VERSION (the dispatch input) from the
environment, and its refusal never repeats the requested value. RELEASE_VERSION and IMAGE name the version and image;
floating also reads GITHUB_ACTOR and GH_TOKEN (the job token) for the registry.
"""

import base64
import hashlib
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ElementTree

# The only repository that publishes; a fork's runs never do.
REPOSITORY = 'brendankowitz/fhir-federation-service'

# SemVer 2.0.0 MAJOR.MINOR.PATCH (https://semver.org), with ASCII [0-9] for \d: no leading zeros, no prerelease or build.
_NUMBER = r'(?:0|[1-9][0-9]*)'
STABLE = re.compile(rf'({_NUMBER})\.({_NUMBER})\.({_NUMBER})')


class VersionError(Exception):
    """The props do not build a publishable version."""


def release_version(props_xml):
    """Returns the stable version the given Directory.Build.props text builds, or raises VersionError."""
    root = ElementTree.fromstring(props_xml)

    def assigned(name):
        """Every assignment of `name`, empty ones included, matched as MSBuild matches property names: case-insensitively
        (and whatever XML namespace the element is in). MSBuild applies the last, so a second, an empty one (which clears
        the property) or one spelled in another case is never ignored here."""
        return [(element.text or '').strip() for element in root.iter()
                if isinstance(element.tag, str) and element.tag.rsplit('}', 1)[-1].lower() == name.lower()]

    if assigned('Version'):
        raise VersionError('Directory.Build.props sets Version; set VersionPrefix instead')
    if assigned('VersionSuffix'):
        raise VersionError('Directory.Build.props sets VersionSuffix (even empty); this workflow publishes stable versions '
                           'only, so leave it unset')
    prefixes = assigned('VersionPrefix')
    if len(prefixes) != 1 or not prefixes[0]:
        raise VersionError(f'Directory.Build.props must assign VersionPrefix exactly once, non-empty; it assigns it '
                           f'{len(prefixes)} time(s)' + (', empty' if prefixes and not all(prefixes) else ''))
    prefix = prefixes[0]
    if not STABLE.fullmatch(prefix):
        raise VersionError(f'Directory.Build.props builds no stable SemVer version (VersionPrefix {prefix!r})')
    return prefix


def _key(version):
    return tuple(int(part) for part in STABLE.fullmatch(version).groups())


def moves_floating_tags(version, tags):
    """Whether publishing `version` may move :latest and :X.Y: it is at least every stable v<MAJOR.MINOR.PATCH> tag.

    Any other tag (a prerelease, build metadata, a leading zero, a missing v) is not a release and is ignored.
    """
    names = [tag.removeprefix('refs/tags/') for tag in tags]
    released = [name[1:] for name in names if name.startswith('v') and STABLE.fullmatch(name[1:])]
    return all(_key(version) >= _key(other) for other in released)


def floating_decision(version, tags, registry):
    """Whether :X.Y and :latest may move to `version`, and why.

    `tags` are the repository's tags (with or without refs/tags/). `registry` maps each floating tag to the version label
    of the image it points at now: '' when the tag does not exist, None when it exists but its label could not be read.
    They move only if the version is at least every stable v* tag and every current label; anything unreadable or
    unrecognised keeps them where they are.
    """
    if not moves_floating_tags(version, tags):
        return False, 'a higher stable v* tag exists'
    for tag, current in registry.items():
        if current is None:
            return False, f':{tag} exists, but its version label could not be read'
        if current and (not STABLE.fullmatch(current) or _key(current) > _key(version)):
            return False, f':{tag} already points at a higher or unrecognised version'
    return True, 'it is the highest release, in the repository and the registry'


def publish_refusal(version, repository, ref, event, requested):
    """Why the run may not publish `version`, or None. Case-sensitive; never includes `requested`, a dispatcher's input."""
    if repository != REPOSITORY:
        return f'Only {REPOSITORY} publishes; this run is in another repository.'
    if event not in ('push', 'workflow_dispatch'):
        return f'Only a tag push or a manual dispatch publishes; this run is a {event} event.'
    if ref != f'refs/tags/v{version}':
        return f'Directory.Build.props builds {version}, so only the tag v{version} may publish it; this run is on {ref}.'
    if event == 'workflow_dispatch' and requested != version:
        return f'The dispatch requested a version other than the {version} that Directory.Build.props builds at v{version}.'
    return None


def release_request(version, repository, ref, event, requested):
    """('publish', None), ('skip', None), or ('fail', message) for this run.

    'fail' is this repository's tag push or dispatch that may not publish, so a mistyped tag or a mismatched dispatch
    fails the run instead of going green with no image; the message never repeats the dispatch input. A pull request,
    or any run in another repository, is not a release request: 'skip'.
    """
    refusal = publish_refusal(version, repository, ref, event, requested)
    if refusal is None:
        return 'publish', None
    asks_to_publish = event == 'workflow_dispatch' or (event == 'push' and ref.startswith('refs/tags/'))
    if repository == REPOSITORY and asks_to_publish:
        return 'fail', f'This run asks to publish but may not: {refusal}'
    return 'skip', None


def created_label(epoch):
    """The image's org.opencontainers.image.created for a commit time in seconds since the epoch, in UTC."""
    return time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime(epoch))


_TAG_DEPTH = 4


def live_tag_commit(repository, version, run=subprocess.run):
    """The commit the repository's tag v<version> points at now, or None if that cannot be established.

    Reads the exact ref with `gh api` (repos/<repository>/git/ref/tags/v<version>). A lightweight tag points at its
    commit; an annotated tag points at a tag object, followed (git/tags/<sha>) to its commit through at most
    _TAG_DEPTH tag objects.
    A missing ref, a gh or API failure, an unexpected answer or object type, or a deeper chain is None.
    """
    def get(path):
        answered = run(['gh', 'api', path], capture_output=True, text=True)
        if answered.returncode != 0:
            return None
        try:
            document = json.loads(answered.stdout)
        except ValueError:
            return None
        target = document.get('object') if isinstance(document, dict) else None
        if not isinstance(target, dict) or not _COMMIT.fullmatch(str(target.get('sha', ''))):
            return None
        return target.get('type'), target['sha']

    # The ref, then up to _TAG_DEPTH tag objects; the last one's target is checked, but never looked up further.
    found = get(f'repos/{repository}/git/ref/tags/v{version}')
    for followed in range(_TAG_DEPTH + 1):
        if found is None:
            return None
        kind, sha = found
        if kind == 'commit':
            return sha
        if kind != 'tag' or followed == _TAG_DEPTH:
            return None
        found = get(f'repos/{repository}/git/tags/{sha}')
    return None


def tag_refusal(repository, version, commit, run=subprocess.run):
    """Why the tag v<version> does not, right now, point at the run's `commit`, or None if it does."""
    if not _COMMIT.fullmatch(commit or ''):
        return 'The run\'s commit is not a full lowercase SHA, so the tag cannot be checked against it.'
    live = live_tag_commit(repository, version, run=run)
    if live is None:
        return f'The tag v{version} could not be resolved to a commit in {repository} (missing, or unreadable).'
    if live != commit:
        return (f'The tag v{version} now points at {live}, not at this run\'s commit {commit}; it was moved after the run '
                'started, so this run does not publish.')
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
    epoch = int(subprocess.run(['git', 'log', '-1', '--format=%ct'], check=True, capture_output=True, text=True).stdout)
    action, message = release_request(version, *_run_context())
    _output(version=version, floating=str(floating).lower(), publish_eligible=str(action == 'publish').lower(),
            created=created_label(epoch), epoch=epoch)
    print(f'Directory.Build.props builds {version}; '
          + ('it would move :latest and :X.Y.' if floating else 'a higher release exists, so it moves only its own tag.'))
    if action == 'fail':
        return _refuse(message)
    print('This run may publish it.' if action == 'publish' else 'This run is not a release.')
    return 0


def _run_context():
    return (os.environ.get('GITHUB_REPOSITORY', ''), os.environ.get('GITHUB_REF', ''),
            os.environ.get('GITHUB_EVENT_NAME', ''), os.environ.get('REQUESTED_VERSION', ''))


def _run_refusal(version):
    return publish_refusal(version, *_run_context())


def _gate():
    refusal = _run_refusal(os.environ['RELEASE_VERSION'])
    return _refuse(refusal) if refusal else 0


_MANIFEST_TYPES = ', '.join((
    'application/vnd.oci.image.index.v1+json',
    'application/vnd.oci.image.manifest.v1+json',
    'application/vnd.docker.distribution.manifest.list.v2+json',
    'application/vnd.docker.distribution.manifest.v2+json'))


class _RefuseRedirects(urllib.request.HTTPRedirectHandler):
    """Never follows a redirect: urllib would carry the Authorization header to the new location, and a 404 there could
    pass for the tag's absence. The 3xx itself is returned instead, and reads as unreadable."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


_OPENER = urllib.request.build_opener(_RefuseRedirects)


# Byte bounds on what one registry answer may hold: token and manifest answers, and blobs (the SBOM and provenance).
_MAX_RESPONSE = 1024 * 1024
_MAX_BLOB = 16 * 1024 * 1024


def _http(method, url, headers, limit=None):
    """(status, body, headers) of one registry request, never following a redirect; an HTTP error or redirect status
    is returned, and a transport failure raises OSError.

    The read itself is bounded by `limit` bytes (_MAX_RESPONSE by default): a declared Content-Length over it is refused
    before anything is read, and otherwise at most limit + 1 bytes are read; either way a body over the limit raises
    ValueError, without buffering it.
    """
    limit = _MAX_RESPONSE if limit is None else limit
    try:
        with _OPENER.open(urllib.request.Request(url, method=method, headers=headers), timeout=30) as response:
            declared = response.headers.get('Content-Length')
            if method != 'HEAD' and declared is not None and int(declared) > limit:
                raise ValueError(f'The registry declared a {declared}-byte answer, over the {limit}-byte limit.')
            body = response.read(limit + 1)
            if len(body) > limit:
                raise ValueError(f'The registry answer is over the {limit}-byte limit.')
            return response.status, body, dict(response.headers)
    except urllib.error.HTTPError as error:
        return error.code, b'', dict(error.headers or {})


def _blob_http(method, url, headers):
    """_http for a blob fetch, bounded by _MAX_BLOB."""
    return _http(method, url, headers, limit=_MAX_BLOB)


_DIGEST = re.compile(r'sha256:[0-9a-f]{64}')
_COMMIT = re.compile(r'[0-9a-f]{40}')
_VERSION_LABEL = 'org.opencontainers.image.version'
_REVISION_LABEL = 'org.opencontainers.image.revision'


def manifest(image, tag, http=_http, credentials=None, registry=None, scope='pull'):
    """('absent', None), ('present', digest or None) or ('unreadable', None) for image:tag.

    Absent only on a 404 for the named tag's own manifest (the registry HTTP API, with a token for `credentials`, a
    (user, token) pair, and `scope`). Any other answer, or a failed token request or lookup, is unreadable. The digest
    is the manifest's Docker-Content-Digest, when the registry sends a well-formed one.
    """
    session = _registry_session(image, http, credentials, registry, scope)
    if session is None:
        return 'unreadable', None
    registry, repository, token = session
    try:
        status, _, answer = http('HEAD', f'{registry}/v2/{repository}/manifests/{tag}',
                                 {'Authorization': f'Bearer {token}', 'Accept': _MANIFEST_TYPES})
    except (OSError, ValueError, KeyError, TypeError):
        return 'unreadable', None
    if status == 404:
        return 'absent', None
    if status != 200:
        return 'unreadable', None
    digest = next((value for name, value in answer.items() if name.lower() == 'docker-content-digest'), None)
    return 'present', digest if isinstance(digest, str) and _DIGEST.fullmatch(digest) else None


def _registry_session(image, http, credentials, registry, scope):
    """(registry base URL, repository, bearer token) for image's registry, or None if no token was issued."""
    host, _, repository = image.partition('/')
    registry = registry or f'https://{host}'
    try:
        headers = {}
        if credentials:
            headers['Authorization'] = 'Basic ' + base64.b64encode(':'.join(credentials).encode()).decode()
        status, body, _ = http('GET', f'{registry}/token?service={host}&scope=repository:{repository}:{scope}', headers)
        if status != 200:
            return None
        return registry, repository, json.loads(body)['token']
    except (OSError, ValueError, KeyError, TypeError):
        return None


# Where a registry may send a blob GET: GHCR answers with a 307 to its blob storage.
_BLOB_HOSTS = ('pkg-containers.githubusercontent.com',)


def fetch_blob(image, digest, http=_blob_http, credentials=None, registry=None):
    """The bytes of blob `digest` in image's repository, or None. The caller must check them against `digest`.

    A GET with the registry token, never following redirects itself. A registry that redirects to blob storage (GHCR
    does, with a 307) is followed exactly one hop, only to https on the registry's own host or a known blob host, and
    without the token. Integrity does not rest on that host: the caller compares the content with the digest the
    authenticated manifest named. Any other answer, a second redirect, or a blob over _MAX_BLOB (16 MiB, bounded in
    the read itself) is None.
    """
    session = _registry_session(image, http, credentials, registry, 'pull')
    if session is None:
        return None
    registry, repository, token = session
    try:
        status, body, headers = http('GET', f'{registry}/v2/{repository}/blobs/{digest}', {'Authorization': f'Bearer {token}'})
        if status in (301, 302, 303, 307, 308):
            location = next((value for name, value in headers.items() if name.lower() == 'location'), None)
            target = urllib.parse.urlsplit(location) if isinstance(location, str) else None
            if (target is None or target.scheme != 'https'
                    or target.hostname not in (urllib.parse.urlsplit(registry).hostname, *_BLOB_HOSTS)):
                return None
            status, body, _ = http('GET', location, {})
    except (OSError, ValueError):
        return None
    return body if status == 200 and isinstance(body, bytes) else None


_STATEMENT_TYPES = ('https://in-toto.io/Statement/v0.1', 'https://in-toto.io/Statement/v1')


def _statement_valid(blob, digest, predicate_type, subject):
    """Whether `blob` is the layer `digest` names and an in-toto Statement of `predicate_type` about image `subject`."""
    if not isinstance(blob, bytes) or 'sha256:' + hashlib.sha256(blob).hexdigest() != digest:
        return False
    try:
        document = json.loads(blob)
    except ValueError:
        return False
    if not isinstance(document, dict) or document.get('_type') not in _STATEMENT_TYPES:
        return False
    if document.get('predicateType') != predicate_type:
        return False
    predicate, subjects = document.get('predicate'), document.get('subject')
    if not isinstance(predicate, dict) or not _predicate_valid(predicate_type, predicate) or not isinstance(subjects, list):
        return False
    return any(isinstance(entry, dict) and isinstance(entry.get('digest'), dict)
               and entry['digest'].get('sha256') == subject.removeprefix('sha256:') for entry in subjects)


def _predicate_valid(predicate_type, predicate):
    """Whether `predicate` has the minimal required fields of its type's schema: an SPDX document (spdxVersion
    SPDX-..., SPDXID, name), SLSA provenance v0.2 (builder.id, buildType) or v1 (buildDefinition.buildType,
    runDetails.builder.id), each a non-empty string. Any other type is not valid."""
    def text(*path):
        value = predicate
        for key in path:
            value = value.get(key) if isinstance(value, dict) else None
        return value if isinstance(value, str) and value else None

    if predicate_type == _SBOM:
        return bool((text('spdxVersion') or '').startswith('SPDX-') and text('SPDXID') and text('name'))
    if predicate_type == 'https://slsa.dev/provenance/v0.2':
        return bool(text('builder', 'id') and text('buildType'))
    if predicate_type == 'https://slsa.dev/provenance/v1':
        return bool(text('buildDefinition', 'buildType') and text('runDetails', 'builder', 'id'))
    return False


def exact_action(state, expected, labels_of):
    """('push', None), ('reuse', digest) or ('fail', message) for the exact tag's manifest state.

    `expected` is (version, commit): the release version and the full 40-character lowercase SHA of the tag's commit.
    An existing tag is reused only if the image at its digest, read by `labels_of(digest)`, is labelled with exactly
    that version (org.opencontainers.image.version) and that commit (org.opencontainers.image.revision): the digest
    checked is the one promotion then moves :X.Y and :latest to. A missing, unreadable or different label, or a moved
    tag, fails before any tag is written.
    """
    version, commit = expected
    found, digest = state
    if found == 'absent':
        return 'push', None
    if found != 'present' or not digest or not _DIGEST.fullmatch(digest):
        return 'fail', 'The registry did not confirm whether this exact version exists, so it is not pushed over.'
    if not _COMMIT.fullmatch(commit or ''):
        return 'fail', 'The tag\'s commit is not a full lowercase SHA, so an existing image cannot be checked against it.'
    labels = labels_of(digest)
    if labels is None or labels.get(_VERSION_LABEL) != version:
        return 'fail', (f'The image the :{version} tag points at is not labelled {version} (or its labels could not be '
                        'read), so it is neither reused nor overwritten; nothing was promoted.')
    if labels.get(_REVISION_LABEL) != commit:
        return 'fail', (f'The image the :{version} tag points at was built from another commit than this tag (the tag was '
                        'moved, or its revision label is missing), so it is neither reused nor overwritten; nothing was '
                        'promoted.')
    return 'reuse', digest


def registry_version(image, tag, http=_http, run=subprocess.run, credentials=None, registry=None):
    """The OCI version label of image:tag in its registry: '' if the tag is absent, None if that cannot be established.

    Absence is proved only by a 404 for the named tag's own manifest (the registry HTTP API, with a pull token for
    `credentials`, a (user, token) pair). Any other answer, or a failed token or lookup, is unreadable. When the tag
    exists, its label is read with buildx by the digest that lookup returned (Docker-Content-Digest, sha256 and 64
    lowercase hex), never by the mutable tag, so the labels compared are those of the manifest found; a missing or
    invalid digest is unreadable. Any failure reading the labels, including a "not found" for a child manifest or
    config blob, is unreadable too. `http` and `run` are the injectable network and process boundaries, and `registry`
    the registry's base URL (https://<the image's host> by default).
    """
    found, digest = manifest(image, tag, http=http, credentials=credentials, registry=registry)
    if found == 'absent':
        return ''
    if found != 'present' or not digest or not _DIGEST.fullmatch(digest):
        return None
    return image_version(f'{image}@{digest}', run=run)


def image_version(reference, run=subprocess.run):
    """The OCI version label of the image `reference` names (a tag or a digest), or None if it cannot be read: buildx
    failing for any reason, including a "not found" for a child manifest or config blob, or a missing label."""
    labels = image_labels(reference, run=run)
    label = labels.get(_VERSION_LABEL) if labels else None
    return label if isinstance(label, str) and label else None


_INDEX_TYPES = ('application/vnd.oci.image.index.v1+json', 'application/vnd.docker.distribution.manifest.list.v2+json')
_IMAGE_TYPES = ('application/vnd.oci.image.manifest.v1+json', 'application/vnd.docker.distribution.manifest.v2+json')
_LINUX_AMD64 = {'architecture': 'amd64', 'os': 'linux'}


def _is_attestation_of(entry, image_digest):
    """Whether an index entry is exactly buildx's attestation manifest for the image `image_digest`."""
    annotations = entry.get('annotations')
    return (entry.get('mediaType') in _IMAGE_TYPES
            and entry.get('platform') == {'architecture': 'unknown', 'os': 'unknown'}
            and isinstance(annotations, dict)
            and annotations.get('vnd.docker.reference.type') == 'attestation-manifest'
            and annotations.get('vnd.docker.reference.digest') == image_digest)


def _single_linux_amd64(whole):
    """The config of the one runnable linux/amd64 image in buildx's `{{json .}}` document, or None (see image_labels)."""
    if not isinstance(whole, dict) or not isinstance(whole.get('manifest'), dict):
        return None
    manifest, config = whole['manifest'], whole.get('image')
    kind = manifest.get('mediaType')
    if kind in _INDEX_TYPES:
        entries = manifest.get('manifests')
        if not isinstance(entries, list) or not all(isinstance(entry, dict) for entry in entries):
            return None
        images = [entry for entry in entries if entry.get('platform') != {'architecture': 'unknown', 'os': 'unknown'}]
        if len(images) != 1 or images[0].get('platform') != _LINUX_AMD64 or images[0].get('mediaType') not in _IMAGE_TYPES:
            return None
        if not all(_is_attestation_of(entry, images[0].get('digest')) for entry in entries if entry is not images[0]):
            return None
    elif kind not in _IMAGE_TYPES:
        return None
    if not isinstance(config, dict) or config.get('os') != 'linux' or config.get('architecture') != 'amd64' or config.get('variant'):
        return None
    return config


def image_labels(reference, run=subprocess.run):
    """The OCI labels of the one linux/amd64 image `reference` names (a tag or a digest), or None if they cannot be read.
    The floating tags' label reads use this structure check alone; reuse uses release_labels, which adds the release
    shape and its attestations.

    Read from one `buildx imagetools inspect --format '{{json .}}'`, so the structure and the labels are the same
    snapshot. Promotion moves the whole manifest, so it must hold exactly one runnable image, linux/amd64 (no variant):
    a standalone image manifest, or an index of that one image plus only attestation manifests exactly as buildx writes
    them (platform unknown/unknown, annotated as the attestation-manifest of that image). Any other entry, a second
    image of any platform or version, an unknown manifest type, a config that is not linux/amd64, or buildx failing
    (including a "not found" for a child manifest or config blob) is None.
    """
    return _labels(_single_linux_amd64(_inspect(reference, run)))


def _inspect(reference, run):
    """buildx's `{{json .}}` for `reference`, or None if buildx fails or answers something other than JSON."""
    inspected = run(['docker', 'buildx', 'imagetools', 'inspect', reference, '--format', '{{json .}}'],
                    capture_output=True, text=True)
    if inspected.returncode != 0:
        return None
    try:
        return json.loads(inspected.stdout)
    except ValueError:
        return None


def _labels(config):
    """The string labels of an image config, or None."""
    inner = config.get('config') if isinstance(config, dict) else None
    labels = inner.get('Labels') if isinstance(inner, dict) else None
    return {name: value for name, value in labels.items() if isinstance(value, str)} if isinstance(labels, dict) else None


_SBOM = 'https://spdx.dev/Document'
_PROVENANCE = ('https://slsa.dev/provenance/v0.2', 'https://slsa.dev/provenance/v1')


def release_labels(image, digest, run=subprocess.run, fetch=None):
    """The OCI labels of the release image@digest, or None unless it is a release exactly as this workflow publishes it.

    image_labels' checks, and more, because reuse promotes this digest: it must be an OCI index (never a standalone
    image manifest, such as the index's runnable child) of exactly one runnable linux/amd64 image and exactly one buildx
    attestation manifest for that image, and that attestation (read raw, by its digest) must carry an in-toto layer with
    an SPDX SBOM and one with SLSA provenance (v0.2 or v1). Each of those layers' blobs is fetched by its digest
    (`fetch(image, digest)`, fetch_blob by default) and must be exactly that blob and an in-toto Statement (v0.1 or v1)
    whose predicateType is the layer's annotation, whose predicate has its schema's required fields (_predicate_valid),
    and whose subject names the runnable image's digest. The `{{json .}}` inspection fetches the attestation manifest
    but never these payloads; they come only through `fetch`, which bounds the read. Anything missing or unreadable is None.

    This establishes matching labels, platform and a self-consistent attestation, not who produced them: the provenance
    is not verified against a trusted signer.
    """
    fetch = fetch or fetch_blob
    whole = _inspect(f'{image}@{digest}', run)
    if not isinstance(whole, dict) or not isinstance(whole.get('manifest'), dict):
        return None
    if whole['manifest'].get('mediaType') not in _INDEX_TYPES or _single_linux_amd64(whole) is None:
        return None
    entries = whole['manifest']['manifests']
    attestations = [entry for entry in entries if entry.get('platform') == {'architecture': 'unknown', 'os': 'unknown'}]
    if len(entries) != 2 or len(attestations) != 1 or not _DIGEST.fullmatch(str(attestations[0].get('digest', ''))):
        return None
    raw = run(['docker', 'buildx', 'imagetools', 'inspect', f"{image}@{attestations[0]['digest']}", '--raw'],
              capture_output=True, text=True)
    if raw.returncode != 0:
        return None
    try:
        attestation = json.loads(raw.stdout)
    except ValueError:
        return None
    if not isinstance(attestation, dict) or attestation.get('mediaType') not in _IMAGE_TYPES:
        return None
    layers = attestation.get('layers')
    if not isinstance(layers, list):
        return None
    statements = [
        (layer.get('digest'), layer['annotations'].get('in-toto.io/predicate-type'))
        for layer in layers
        if isinstance(layer, dict) and layer.get('mediaType') == 'application/vnd.in-toto+json'
        and isinstance(layer.get('annotations'), dict)
        and layer['annotations'].get('in-toto.io/predicate-type') in (_SBOM, *_PROVENANCE)]
    predicates = {predicate for _, predicate in statements}
    if _SBOM not in predicates or not predicates.intersection(_PROVENANCE):
        return None
    child = next(entry['digest'] for entry in entries if entry is not attestations[0])
    for layer_digest, predicate in statements:
        if not isinstance(layer_digest, str) or not _DIGEST.fullmatch(layer_digest):
            return None
        if not _statement_valid(fetch(image, layer_digest), layer_digest, predicate, child):
            return None
    return _labels(_single_linux_amd64(whole))


def _floating():
    version, image = os.environ['RELEASE_VERSION'], os.environ['IMAGE']
    tags = subprocess.run(
        ['gh', 'api', '--paginate', f"repos/{os.environ['GITHUB_REPOSITORY']}/git/matching-refs/tags/v", '--jq', '.[].ref'],
        check=True, capture_output=True, text=True).stdout.split()
    minor = '.'.join(version.split('.')[:2])
    credentials = (os.environ['GITHUB_ACTOR'], os.environ['GH_TOKEN'])
    registry = {tag: registry_version(image, tag, credentials=credentials) for tag in ('latest', minor)}
    moves, reason = floating_decision(version, tags, registry)
    _output(floating=str(moves).lower(), minor=minor)
    message = f':{minor} and :latest ' + ('move' if moves else 'stay where they are') + f' because {reason}.'
    print(message if moves else '::warning::' + message.replace('\r', ' ').replace('\n', ' '))
    return 0


def _exact():
    version, image = os.environ['RELEASE_VERSION'], os.environ['IMAGE']
    # pull,push, as docker push asks: the package may not exist yet, and the job may create it.
    state = manifest(image, version, credentials=(os.environ['GITHUB_ACTOR'], os.environ['GH_TOKEN']), scope='pull,push')
    # By digest, so the image checked is exactly the one promotion would move the aliases to; against the tag's commit,
    # which metadata-action writes as the revision label on the build path (GITHUB_SHA).
    commit = os.environ['GITHUB_SHA']
    checked_out = subprocess.run(['git', 'rev-parse', 'HEAD'], check=True, capture_output=True, text=True).stdout.strip()
    if checked_out != commit:
        return _refuse('The checked-out commit is not the run\'s commit, so an existing image cannot be checked against it.')
    credentials = (os.environ['GITHUB_ACTOR'], os.environ['GH_TOKEN'])
    action, detail = exact_action(state, (version, commit), lambda digest: release_labels(
        image, digest, fetch=lambda repository, blob: fetch_blob(repository, blob, credentials=credentials)))
    if action == 'fail':
        return _refuse(detail)
    _output(exists=str(action == 'reuse').lower(), digest=detail or '')
    print(f':{version} exists as {detail}; it is not rebuilt, and only promotion is re-evaluated.' if action == 'reuse'
          else f':{version} does not exist yet; it is built and pushed.')
    return 0


def _verify_tag():
    refusal = tag_refusal(os.environ['GITHUB_REPOSITORY'], os.environ['RELEASE_VERSION'], os.environ['GITHUB_SHA'])
    if refusal:
        return _refuse(refusal)
    print(f"The tag v{os.environ['RELEASE_VERSION']} still points at this run's commit.")
    return 0


def _output(**values):
    if 'GITHUB_OUTPUT' in os.environ:
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
            output.writelines(f'{name}={value}\n' for name, value in values.items())


def main(argv):
    if len(argv) >= 2 and argv[1] == 'read':
        return _read(argv[2] if len(argv) > 2 else 'Directory.Build.props')
    if len(argv) == 2 and argv[1] == 'gate':
        return _gate()
    if len(argv) == 2 and argv[1] == 'verify-tag':
        return _verify_tag()
    if len(argv) == 2 and argv[1] == 'exact':
        return _exact()
    if len(argv) == 2 and argv[1] == 'floating':
        return _floating()
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
