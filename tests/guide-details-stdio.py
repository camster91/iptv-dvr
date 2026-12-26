"""Private packaged-host guide detail coverage through the official MCP SDK.

Run with the pinned private Python and one private scratch CANDIDATE argument.
New coverage: runtime results are unknown until the parent executes this file.
No provider media, full-control grant, deployment, or automatic POST retries.
"""
from __future__ import annotations

import asyncio
from datetime import timedelta
import importlib.metadata
import importlib.util
import json
import logging
import os
from pathlib import Path
import re
import sys
import tempfile
import time
import urllib.parse
from xml.sax.saxutils import escape

SPEC = importlib.util.spec_from_file_location(
    'guide_details_stdio_support', Path(__file__).with_name('local-mcp-stdio.py'))
assert SPEC is not None and SPEC.loader is not None
stdio = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(stdio)
metadata, core, auth, need = stdio.metadata, stdio.core, stdio.auth, stdio.need
DETAILS = {'subtitle', 'description', 'seasonNumber', 'episodeNumber',
           'originalAirDate', 'isNew', 'isRepeat'}
LEGACY = {'id', 'title', 'startUtcMs', 'endUtcMs',
          'episodeIdentityVerified', 'feedCount', 'sourceName'}
BUDGET = 262144


def units(value):
    # Strict encoding rejects malformed surrogates; never repair fixture data.
    return len(value.encode('utf-16-le', errors='strict')) // 2


def scalar_prefix(value, maximum, encoding):
    output, used = [], 0
    for scalar in value:
        need(not 0xD800 <= ord(scalar) <= 0xDFFF, 'fixture-invalid-scalar')
        width = (len(scalar.encode('utf-8', errors='strict'))
                 if encoding == 'utf8' else units(scalar))
        if used + width > maximum:
            break
        output.append(scalar)
        used += width
    return ''.join(output)


def fill(pattern, maximum):
    value = scalar_prefix(pattern * (maximum + 1), maximum, 'utf16')
    return value + '界' * (maximum - units(value))


# GuideCatalog.Stage accepts 4096 UTF-16 units. MCP group and airing
# display titles independently retain a scalar-safe prefix of 200 UTF-16 units.
# Provider/source names retain the existing 4096-byte clipping contract.
TITLE = fill('界"\\\t\n案', 4095) + '界'
SOURCE = fill('源"\\界😀', 100)
EXPECTED_TITLE = scalar_prefix(TITLE, 200, 'utf16')
EXPECTED_SOURCE = scalar_prefix(SOURCE, 4096, 'utf8')
MAX_SUBTITLE = fill('界"\\\t案', 200)
MAX_DESCRIPTION = fill('界"\\\n案', 2000)


def detail_text(value, maximum):
    """Independent scalar implementation of importer whitespace/unit bounds."""
    if value is None:
        return None
    output, used, pending = [], 0, False
    for scalar in value:
        need(not 0xD800 <= ord(scalar) <= 0xDFFF, 'fixture-invalid-scalar')
        if used >= maximum:
            break
        if scalar.isspace():
            pending = bool(output)
            continue
        if ord(scalar) < 32 or 127 <= ord(scalar) <= 159:
            continue
        width = units(scalar)
        if used + int(pending) + width > maximum:
            break
        if pending:
            output.append(' ')
            used += 1
        pending = False
        output.append(scalar)
        used += width
    return ''.join(output) or None


def expected_details(index):
    subtitle, description, extra, numbers, date, new, repeat = cases()[index]
    imported_subtitle = detail_text(subtitle, 200)
    imported_description = detail_text(description, 2000)
    return {
        'subtitle': (None if imported_subtitle is None else
                     scalar_prefix(imported_subtitle, 200, 'utf16')),
        'description': (None if imported_description is None else
                        scalar_prefix(imported_description, 500, 'utf16')),
        'seasonNumber': numbers[0], 'episodeNumber': numbers[1],
        'originalAirDate': date, 'isNew': new, 'isRepeat': repeat,
    }


def cases():
    # The boundary cases deliberately supply one scalar spanning the importer
    # subtitle cap or MCP description cap, without malformed UTF-16 input.
    values = [
        (MAX_SUBTITLE, MAX_DESCRIPTION,
         '<episode-num system="xmltv_ns">0.0.</episode-num>'
         '<date>20201005</date><new/>', (1, 1), '2020-10-05', True, None),
        ('Second Chances', 'A case with history.',
         '<episode-num system="onscreen">S01E02</episode-num>'
         '<previously-shown start="20201012000000 +0000"/>',
         (1, 2), None, None, True),
        (None, None, '', (None, None), None, None, None),
        ('界' * 199 + '😀', '界' * 499 + '😀' + '尾' * 1499,
         '', (None, None), None, None, None),
        ('界' * 198 + '😀', '界' * 498 + '😀' + '尾' * 1500,
         '', (None, None), None, None, None),
        ('Line\tone.\nLine two.', 'Line one.\nLine two.',
         '', (None, None), None, None, None),
    ]
    values.extend((MAX_SUBTITLE, MAX_DESCRIPTION, '', (None, None),
                   None, None, None) for _ in range(26 - len(values)))
    return values


class DetailsMetadata(metadata.Metadata):
    def __init__(self):
        super().__init__()
        self.starts = [self.start + timedelta(minutes=30 * i) for i in range(26)]
        self.end = self.starts[-1] + timedelta(minutes=30)
        programmes = []
        for when, case in zip(self.starts, cases()):
            subtitle, description, extra, *_ = case
            detail = ('' if subtitle is None else
                      '<sub-title>' + escape(subtitle) + '</sub-title>')
            detail += ('' if description is None else
                       '<desc>' + escape(description) + '</desc>')
            programmes.append(
                f'<programme channel="shared" start="{when:%Y%m%d%H%M%S} +0000" '
                f'stop="{when + timedelta(minutes=30):%Y%m%d%H%M%S} +0000">'
                '<title>' + escape(TITLE) + '</title><category>Series</category>'
                + detail + extra + '</programme>')
        self.guide = ('<tv>' + ''.join(programmes) + '</tv>').encode('utf-8')


def sanitized_env(original):
    env = {k: v for k, v in original.items()
           if not k.lower().startswith(('dvr', 'python', 'mcp', 'http_proxy',
                                        'https_proxy', 'all_proxy', 'no_proxy'))}
    return env


async def protocol(host, provider, source, machine, key, sentinels, log, result):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client

    checks = result['checks']

    def checked(condition, label):
        need(condition, label)
        checks.append(label)

    def sentinel_bytes(raw):
        need(not any(s.encode('utf-8') in raw for s in sentinels)
             and key not in raw and key.hex().encode('ascii') not in raw,
             'guide-details-private-value-disclosed')

    def wire(value):
        return json.dumps(value, ensure_ascii=False, allow_nan=False).encode('utf-8')

    def private(value):
        # Complete tool envelopes receive the existing field-name walk, plus
        # decoded text inspection below. Protocol/schema objects only receive
        # sentinel checks: their legitimate URL-ish field names are permitted.
        sentinel_bytes(wire(value))
        stdio.private(value, sentinels, key)
        def strings(item):
            if isinstance(item, dict):
                for child in item.values():
                    strings(child)
            elif isinstance(item, list):
                for child in item:
                    strings(child)
            elif isinstance(item, str):
                need(not re.search(r'(?i)(https?://|file://|db:)', item),
                     'guide-details-private-reference-disclosed')
        strings(value)

    def http(suffix, query=None):
        target = metadata.PREFIX + suffix
        if query is not None:
            target += '?' + urllib.parse.urlencode(query)
        response = machine.signedrequest('GET', target, key)
        # Exact signed received bytes, bounded before any JSON interpretation.
        need(type(response[2]) is bytes and len(response[2]) <= BUDGET,
             'guide-details-http-byte-budget')
        sentinel_bytes(response[2])
        need(response[0] == 200, 'guide-details-http-not-200')
        value = auth.object_body(response)
        private(value)
        need(not any(c.name == 'dvr_session' for c in machine.jar),
             'guide-details-machine-session-created')
        return value

    checked(units(TITLE) == 4096 and units(SOURCE) == 100
            and units(MAX_SUBTITLE) == 200 and units(MAX_DESCRIPTION) == 2000,
            'guide-details-legal-input-maxima')
    checked(provider.start.timestamp() * 1000 > time.time() * 1000 + 18000000,
            'guide-details-future-fixture')
    initial = metadata.snapshot(host.db)
    zero = {'playlist': 0, 'guide': 0, 'stream': 0, 'other': 0}
    checked(provider.counts() == zero, 'guide-details-save-no-network')
    env = sanitized_env(core.child_env())
    env.update(TEMP=str(host.root), TMP=str(host.root), TMPDIR=str(host.root),
               PYTHONNOUSERSITE='1', PYTHONUNBUFFERED='1')
    params = StdioServerParameters(command=str(stdio.PYTHON), args=[
        str(stdio.SERVER), '--base-url', host.origin,
        '--state-root', str(host.state), '--scope', 'metadata'], env=env)
    diagnostics = stdio.TransportDiagnostics()
    logger = logging.getLogger('mcp.client.stdio')
    logger.addHandler(diagnostics)
    try:
        async with stdio_client(params, errlog=log) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=135.0) as session:
                initialized = await asyncio.wait_for(session.initialize(), timeout=15)
                sentinel_bytes(wire(initialized.model_dump(by_alias=True, mode='json')))
                listed = await asyncio.wait_for(session.list_tools(), timeout=15)
                sentinel_bytes(wire(listed.model_dump(by_alias=True, mode='json')))
                checked(len(listed.tools) == 6
                        and {t.name for t in listed.tools} == set(stdio.TOOLS),
                        'guide-details-metadata-six-tools')
                for tool in listed.tools:
                    properties, required = stdio.TOOLS[tool.name]
                    schema = tool.input_schema
                    need(schema.get('type') == 'object'
                         and set(schema.get('properties', {})) == properties
                         and set(schema.get('required', [])) == required
                         and schema.get('additionalProperties') is False,
                         'guide-details-tool-schema-invalid')
                    a = tool.annotations
                    need(a is not None
                         and a.read_only_hint is (tool.name != 'refresh_guide')
                         and a.destructive_hint is (tool.name == 'refresh_guide')
                         and a.open_world_hint is (tool.name == 'refresh_guide'),
                         'guide-details-tool-annotations-invalid')
                checks.append('guide-details-schemas-and-annotations')

                async def call(name, arguments):
                    answer = await asyncio.wait_for(session.call_tool(
                        name, arguments, read_timeout_seconds=135.0), timeout=140)
                    envelope = answer.model_dump(by_alias=True, mode='json')
                    raw = wire(envelope)
                    sentinel_bytes(raw)
                    # Measure the ENTIRE SDK answer, including JSON-escaped text.
                    # All later assertions remain present even if this fails.
                    need(answer.is_error is not True, 'guide-details-sdk-tool-error')
                    need(len(raw) <= BUDGET, 'guide-details-sdk-envelope-budget')
                    private(envelope)
                    need(type(answer.structured_content) is dict
                         and len(answer.content) == 1
                         and answer.content[0].type == 'text',
                         'guide-details-sdk-content-invalid')
                    text = answer.content[0].text
                    dto = answer.structured_content
                    need(text == json.dumps(dto, ensure_ascii=False,
                                             separators=(',', ':'), allow_nan=False)
                         and json.loads(text) == dto,
                         'guide-details-sdk-text-structured-mismatch')
                    private(dto)
                    need(not diagnostics.failed, 'guide-details-sdk-diagnostics')
                    result['successfulSdkCalls'] += 1
                    result['largestSdkEnvelopeBytes'] = max(
                        result['largestSdkEnvelopeBytes'], len(raw))
                    return dto

                checked(await call('status', {}) == http('/status')
                        == {'enabled': True, 'metadataOnly': True},
                        'guide-details-status-parity')
                providers = await call('providers', {})
                checked(providers == http('/providers')
                        and providers.get('nextCursor') is None
                        and len(providers.get('items', [])) == 1,
                        'guide-details-provider-parity')
                saved = providers['items'][0]
                checked(saved.get('id') == source and saved.get('name') == EXPECTED_SOURCE
                        and saved.get('enabled') is True
                        and type(saved.get('version')) is int and saved['version'] > 0,
                        'guide-details-provider-max-name')
                common = {'search': '',
                          'from_utc_ms': int((provider.start - timedelta(hours=1)).timestamp() * 1000),
                          'to_utc_ms': int((provider.end + timedelta(hours=1)).timestamp() * 1000)}

                def query(limit=None, cursor=None):
                    q = {'search': common['search'],
                         'fromUtcMs': common['from_utc_ms'],
                         'toUtcMs': common['to_utc_ms']}
                    if limit is not None:
                        q['limit'] = limit
                    if cursor is not None:
                        q['cursor'] = cursor
                    return q

                before = await call('find_shows', {**common, 'limit': 10})
                checked(before == http('/find', query(10))
                        and before.get('items') == []
                        and metadata.snapshot(host.db) == initial
                        and provider.counts() == zero,
                        'guide-details-discovery-readonly')
                receipt = await call('refresh_guide', {
                    'source_id': source, 'expected_version': saved['version']})
                checked(set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
                        and receipt['sourceId'] == source and receipt['metadataOnly'] is True
                        and type(receipt['version']) is int
                        and receipt['version'] == saved['version'] + 1
                        and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0,
                        'guide-details-refresh-receipt')
                checked(host.rows('SELECT version,last_import_ms,last_import_error '
                                  'FROM sources WHERE id=?', (source,)) == [{
                    'version': receipt['version'], 'last_import_ms': receipt['lastImportMs'],
                    'last_import_error': None}], 'guide-details-receipt-sqlite')
                stable = metadata.snapshot(host.db)
                hits = {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0}
                checked(provider.counts() == hits, 'guide-details-exact-metadata-network')
                groups = await call('find_shows', {**common, 'limit': 10})
                checked(groups == http('/find', query(10))
                        and groups.get('nextCursor') is None
                        and len(groups.get('items', [])) == 1,
                        'guide-details-one-group-parity')
                group = groups['items'][0]
                checked(group.get('title') == EXPECTED_TITLE and group.get('category') == 'tv'
                        and type(group.get('airingCount')) is int
                        and group['airingCount'] == 26,
                        'guide-details-group-title-and-count')
                identifier = group.get('id')
                need(type(identifier) is str and re.fullmatch('[A-Za-z0-9_-]{1,128}', identifier),
                     'guide-details-group-id-invalid')
                path = '/find/groups/' + urllib.parse.quote(identifier, safe='') + '/airings'

                async def sdk_page(limit=None, cursor=None):
                    args = {**common, 'group_id': identifier}
                    if limit is not None:
                        args['limit'] = limit
                    if cursor is not None:
                        args['cursor'] = cursor
                    return await call('list_airings', args)

                def first_equal(a, b, count):
                    need(type(a.get('items')) is list and len(a['items']) == count
                         and a['items'] == b.get('items'),
                         'guide-details-first-page-items-mismatch')
                    for page in (a, b):
                        need(type(page.get('nextCursor')) is str and page['nextCursor']
                             and len(page['nextCursor']) <= 4096,
                             'guide-details-first-page-cursor-invalid')
                    # Fresh first pages freeze independent ReadUtcMs values.
                    # Compare all other DTO fields, and cursor shape separately.
                    need({k: v for k, v in a.items() if k != 'nextCursor'}
                         == {k: v for k, v in b.items() if k != 'nextCursor'},
                         'guide-details-first-page-dto-mismatch')

                sdk_default = await sdk_page()
                first_equal(sdk_default, http(path, query(20)), 20)
                checks.append('guide-details-sdk-default-twenty-parity')
                http_default = http(path, query())
                first_equal(await sdk_page(10), http_default, 10)
                checks.append('guide-details-http-default-ten-parity')
                first = await sdk_page(25)
                first_equal(first, http(path, query(25)), 25)
                checks.append('guide-details-twenty-five-parity')
                cursor = first['nextCursor']
                last = await sdk_page(25, cursor)
                checked(last == http(path, query(25, cursor))
                        and last.get('nextCursor') is None
                        and len(last.get('items', [])) == 1,
                        'guide-details-shared-cursor-terminal-full-parity')
                airings = first['items'] + last['items']
                expected_starts = [int(s.timestamp() * 1000) for s in provider.starts]
                checked(len(airings) == 26
                        and [a.get('startUtcMs') for a in airings] == expected_starts
                        and len({a.get('id') for a in airings}) == 26,
                        'guide-details-pagination-complete-unique')
                rows = host.rows('SELECT id,title,start_ms,end_ms,identity FROM '
                                 'guide_airings WHERE current=1 ORDER BY start_ms,id')
                checked(len(rows) == 26, 'guide-details-native-airing-count')
                for index, (item, row) in enumerate(zip(airings, rows)):
                    need(set(item) == LEGACY | DETAILS, 'guide-details-fields-invalid')
                    need(type(item['id']) is str
                         and re.fullmatch('[A-Za-z0-9_-]{1,128}', item['id'])
                         and item['id'] == row['id']
                         and row['title'] == TITLE and item['title'] == EXPECTED_TITLE
                         and type(item['startUtcMs']) is int
                         and item['startUtcMs'] == row['start_ms'] == expected_starts[index]
                         and type(item['endUtcMs']) is int
                         and item['endUtcMs'] == row['end_ms'] == expected_starts[index] + 1800000
                         and type(item['episodeIdentityVerified']) is bool
                         and item['episodeIdentityVerified'] is False
                         and row['identity'] == 'titleOnly'
                         and type(item['feedCount']) is int and item['feedCount'] == 2
                         and item['sourceName'] == EXPECTED_SOURCE,
                         'guide-details-legacy-fields-invalid')
                    for field in ('subtitle', 'description', 'originalAirDate'):
                        need(item[field] is None or type(item[field]) is str,
                             'guide-details-string-type-invalid')
                    for field in ('seasonNumber', 'episodeNumber'):
                        need(item[field] is None or
                             (type(item[field]) is int and item[field] >= 1),
                             'guide-details-number-type-invalid')
                    for field in ('isNew', 'isRepeat'):
                        need(item[field] is None or type(item[field]) is bool,
                             'guide-details-flag-type-invalid')
                    need({field: item[field] for field in DETAILS} == expected_details(index),
                         'guide-details-exact-detail-values-invalid')
                    for field, maximum in (('subtitle', 200), ('description', 500)):
                        need(item[field] is None or units(item[field]) <= maximum,
                             'guide-details-output-unit-cap-invalid')
                checks.extend(['guide-details-all-fields-and-native-identities',
                               'guide-details-independent-string-caps',
                               'guide-details-supplementary-boundaries',
                               'guide-details-null-number-date-flags-whitespace'])
                channels = host.rows('SELECT id,enabled FROM channels WHERE source_id=?', (source,))
                checked(len(channels) == 2 and all(c['enabled'] == 0 for c in channels),
                        'guide-details-two-disabled-physical-feeds')
                for airing in airings:
                    feeds = await call('list_feeds', {
                        **common, 'limit': 10, 'airing_id': airing['id']})
                    checked(feeds == http('/find/airings/' + urllib.parse.quote(
                        airing['id'], safe='') + '/feeds', query(10))
                        and feeds.get('nextCursor') is None
                        and type(feeds.get('totalCount')) is int and feeds['totalCount'] == 2
                        and len(feeds.get('items', [])) == 2
                        and {f['id'] for f in feeds['items']} == {c['id'] for c in channels}
                        and all(f.get('enabled') is False
                                and f.get('sourceName') == EXPECTED_SOURCE for f in feeds['items']),
                        'guide-details-airing-two-feed-parity')
                checked(metadata.snapshot(host.db) == stable and provider.counts() == hits,
                        'guide-details-post-refresh-readonly')
                result.update(metadataRequests=2, physicalFeeds=2, airings=26)
                return stable
    finally:
        logger.removeHandler(diagnostics)
        need(not diagnostics.failed, 'guide-details-sdk-diagnostics')


def exercise(artifact, root, result):
    # Reuse the supplied real setup/DPAPI/network/state/media/log cleanup runner.
    # Overrides are confined to this invocation and restored even on failure.
    original_protocol = stdio.protocol
    original_provider = metadata.Metadata
    original_host = core.Host

    class DetailsHost(original_host):
        def __init__(self, artifact, root, env):
            clean = sanitized_env(env)
            clean.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                         Dvr__LocalMcpEnabled='true', Dvr__LocalMcpScope='metadata',
                         DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
            super().__init__(artifact, root, clean)

        def request(self, method, path, body=None):
            if method == 'POST' and path == '/sources':
                need(type(body) is dict, 'guide-details-source-payload-invalid')
                body = {**body, 'name': SOURCE}
            return super().request(method, path, body)

    try:
        stdio.protocol = protocol
        metadata.Metadata = DetailsMetadata
        core.Host = DetailsHost
        stdio.exercise(artifact, root, result)
    finally:
        stdio.protocol = original_protocol
        metadata.Metadata = original_provider
        core.Host = original_host


def label(error):
    if isinstance(error, BaseExceptionGroup):
        for child in error.exceptions:
            selected = label(child)
            if selected != 'fixture-runtime-or-prerequisite-failure':
                return selected
        return 'fixture-runtime-or-prerequisite-failure'
    value = str(error)
    return value if isinstance(error, AssertionError) and re.fullmatch(
        '[a-z0-9.-]{1,120}', value) else 'fixture-runtime-or-prerequisite-failure'


def main():
    result = {'passed': False, 'scope': 'private-guide-details-official-sdk-stdio',
              'checks': [], 'count': 0, 'cleanupVerified': False,
              'successfulSdkCalls': 0, 'largestSdkEnvelopeBytes': 0}
    root = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        need(Path(sys.executable).resolve() == stdio.PYTHON.resolve(),
             'private-sdk-python-required')
        need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        need(artifact.is_relative_to(core.SCRATCH.resolve())
             and artifact != core.SCRATCH.resolve(), 'candidate-not-private-scratch')
        for path in (stdio.SERVER, stdio.PYTHON, core.DOT,
                     artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        with tempfile.TemporaryDirectory(prefix='guide-details-stdio-',
                                         dir=core.SCRATCH) as folder:
            root = core.beneath(Path(folder), core.SCRATCH)
            exercise(artifact, root, result)
        result['passed'] = True
    except Exception as error:
        result['failure'] = label(error)
    finally:
        result['count'] = len(result['checks'])
        result['cleanupVerified'] = root is not None and not root.exists()
        if root is not None and root.exists():
            result.update(passed=False, cleanupFailure='private-root-removal-failed')
    print(json.dumps(result, ensure_ascii=True, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
