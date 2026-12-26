"""Actual SDK stdio tracer against an owned packaged Host and metadata fixture.
Run with .tools/dvr-mcp-runtime/Scripts/python.exe and one CANDIDATE argument.
No deployment, browser cookies, provider media, or automatic POST retries.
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
import secrets
import sys
import tempfile
import threading
import urllib.parse
import urllib.request

SPEC = importlib.util.spec_from_file_location(
    'stdio_metadata', Path(__file__).with_name('local-mcp-metadata-http.py'))
assert SPEC is not None and SPEC.loader is not None
metadata = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(metadata)
auth, core, need = metadata.auth, metadata.core, metadata.need
SERVER = core.REPO / 'tools/dvr-mcp/server.py'
PYTHON = core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe'
QUERY = {'search', 'limit', 'from_utc_ms', 'to_utc_ms', 'cursor'}
TOOLS = {
    'status': (set(), set()),
    'providers': (set(), set()),
    'find_shows': (QUERY, set()),
    'list_airings': (QUERY | {'group_id'}, {'group_id'}),
    'list_feeds': (QUERY | {'airing_id'}, {'airing_id'}),
    'refresh_guide': ({'source_id', 'expected_version'},
                      {'source_id', 'expected_version'}),
}


class TransportDiagnostics(logging.Handler):
    """SDK parser diagnostics are failures; never print their contents."""
    def __init__(self):
        super().__init__(logging.WARNING)
        self.failed = False

    def emit(self, record):
        self.failed = True


def private(value, sentinels, key):
    raw = json.dumps(value, ensure_ascii=False).encode('utf-8')
    need(len(raw) <= 262144, 'mcp-result-too-large')
    need(not any(s.encode() in raw for s in sentinels)
         and key not in raw and key.hex().encode() not in raw,
         'mcp-private-value-disclosed')
    def walk(item):
        if isinstance(item, dict):
            for name, child in item.items():
                normalized = name.replace('_', '').lower()
                need(not any(word in normalized for word in
                     ('url', 'secret', 'streamref', 'playlistref', 'epgref',
                      'fingerprint', 'digest', 'hmac', 'episodekey', 'identityalias')),
                     'mcp-private-field-disclosed')
                walk(child)
        elif isinstance(item, list):
            for child in item:
                walk(child)
        elif isinstance(item, str):
            need('db:' not in item, 'mcp-private-value-disclosed')
    walk(value)


async def protocol(host, provider, source, machine, key, sentinels, log, result):
    # Imports intentionally follow the missing-server guard in main().
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    from mcp.shared.exceptions import MCPError as McpError

    def api(suffix):
        response = machine.signedrequest('GET', metadata.PREFIX + suffix, key)
        need(response[0] == 200, 'comparison-api-not-200')
        value = auth.object_body(response)
        private(value, sentinels, key)
        return value

    initial = metadata.snapshot(host.db)
    zero = provider.counts()
    need(zero == dict.fromkeys(zero, 0), 'save-fetched-metadata')
    env = {k: v for k, v in core.child_env().items()
           if not k.lower().startswith(('dvr', 'python'))}
    env.update(TEMP=str(host.root), TMP=str(host.root), TMPDIR=str(host.root),
               PYTHONNOUSERSITE='1', PYTHONUNBUFFERED='1')
    params = StdioServerParameters(command=str(PYTHON), args=[str(SERVER),
        '--base-url', host.origin, '--state-root', str(host.state)], env=env)
    diagnostics = TransportDiagnostics()
    logger = logging.getLogger('mcp.client.stdio')
    logger.addHandler(diagnostics)
    try:
        # SDK owns this process. Both contexts unwind before fixture cleanup,
        # including cancellation from the enclosing wait_for.
        async with stdio_client(params, errlog=log) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=135.0) as session:
                await asyncio.wait_for(session.initialize(), timeout=15)
                listed = await asyncio.wait_for(session.list_tools(), timeout=15)
                need(len(listed.tools) == 6
                     and {t.name for t in listed.tools} == set(TOOLS),
                     'mcp-tool-list-not-exact')
                for tool in listed.tools:
                    properties, required = TOOLS[tool.name]
                    schema = tool.input_schema
                    need(schema.get('type') == 'object'
                         and set(schema.get('properties', {})) == properties
                         and set(schema.get('required', [])) == required,
                         'mcp-tool-schema-invalid')
                    annotation = tool.annotations
                    need(annotation is not None
                         and annotation.read_only_hint is (tool.name != 'refresh_guide')
                         and annotation.destructive_hint is (tool.name == 'refresh_guide')
                         and annotation.open_world_hint is (tool.name == 'refresh_guide'),
                         'mcp-tool-annotations-invalid')

                async def call(name, arguments):
                    answer = await asyncio.wait_for(session.call_tool(
                        name, arguments, read_timeout_seconds=135.0), timeout=140)
                    # Inspect text content privately as well as structured output.
                    rendered = str(answer.content).encode('utf-8')
                    need(not any(s.encode() in rendered for s in sentinels)
                         and key not in rendered and key.hex().encode() not in rendered,
                         'mcp-content-private-value-disclosed')
                    need(answer.is_error is not True
                         and isinstance(answer.structured_content, dict),
                         'mcp-call-not-structured-success')
                    private(answer.structured_content, sentinels, key)
                    return answer.structured_content

                async def refuse(name, arguments):
                    try:
                        answer = await asyncio.wait_for(session.call_tool(
                            name, arguments, read_timeout_seconds=10.0), timeout=15)
                    except McpError:
                        pass
                    else:
                        need(answer.is_error is True, 'mcp-invalid-call-accepted')
                        rendered = str(answer.content).encode('utf-8')
                        need(not any(s.encode() in rendered for s in sentinels)
                             and key not in rendered and key.hex().encode() not in rendered,
                             'mcp-refusal-private-value-disclosed')
                        if answer.structured_content is not None:
                            private(answer.structured_content, sentinels, key)

                status = await call('status', {})
                need(status == api('/status') == {'enabled': True, 'metadataOnly': True}
                     and type(status['enabled']) is bool
                     and type(status['metadataOnly']) is bool,
                     'mcp-status-invalid')
                providers = await call('providers', {})
                need(providers == api('/providers')
                     and providers.get('nextCursor') is None
                     and len(providers.get('items', [])) == 1,
                     'mcp-providers-invalid')
                saved = providers['items'][0]
                version = saved.get('version')
                need(saved.get('id') == source and saved.get('enabled') is True
                     and type(version) is int and 0 < version <= 9223372036854775807,
                     'mcp-provider-version-invalid')
                options = {'search': "Anna's Inn", 'limit': 10,
                    'from_utc_ms': int((provider.start - timedelta(hours=1)).timestamp() * 1000),
                    'to_utc_ms': int((provider.end + timedelta(hours=1)).timestamp() * 1000),
                    'cursor': None}
                query = urllib.parse.urlencode({'search': options['search'],
                    'limit': options['limit'], 'fromUtcMs': options['from_utc_ms'],
                    'toUtcMs': options['to_utc_ms']})
                empty = await call('find_shows', options)
                need(empty == api('/find?' + query) and empty.get('items') == [],
                     'mcp-find-before-refresh-invalid')
                await refuse('owned_unknown_tool', {})
                await refuse('refresh_guide', {'source_id': source,
                    'expected_version': version, 'url': provider.urls[0]})
                need(metadata.snapshot(host.db) == initial and provider.counts() == zero,
                     'mcp-discovery-or-refusal-mutated-state-or-network')

                receipt = await call('refresh_guide', {
                    'source_id': source, 'expected_version': version})
                need(set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
                     and receipt['sourceId'] == source and receipt['metadataOnly'] is True
                     and type(receipt['version']) is int and receipt['version'] == version + 1
                     and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0,
                     'mcp-refresh-receipt-invalid')
                rows = host.rows('SELECT version,last_import_ms,last_import_error FROM sources WHERE id=?',
                                 (source,))
                need(rows == [{'version': receipt['version'],
                    'last_import_ms': receipt['lastImportMs'], 'last_import_error': None}],
                    'mcp-receipt-sqlite-mismatch')
                stable = metadata.snapshot(host.db)
                hits = provider.counts()
                need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
                     'mcp-refresh-network-counts-invalid')
                groups = await call('find_shows', options)
                need(groups == api('/find?' + query)
                     and groups.get('nextCursor') is None and len(groups['items']) == 1,
                     'mcp-find-invalid')
                group = groups['items'][0]
                need(group['title'] == "Anna's Inn" and group['airingCount'] == 1,
                     'mcp-group-invalid')
                airings = await call('list_airings', {**options, 'group_id': group['id']})
                need(airings == api('/find/groups/' + urllib.parse.quote(group['id'], safe='')
                                   + '/airings?' + query)
                     and airings.get('nextCursor') is None and len(airings['items']) == 1,
                     'mcp-airings-invalid')
                airing = airings['items'][0]
                need(airing['feedCount'] == 2
                     and airing['startUtcMs'] == int(provider.start.timestamp() * 1000)
                     and airing['endUtcMs'] == int(provider.end.timestamp() * 1000),
                     'mcp-airing-invalid')
                feeds = await call('list_feeds', {**options, 'airing_id': airing['id']})
                need(feeds == api('/find/airings/' + urllib.parse.quote(airing['id'], safe='')
                                 + '/feeds?' + query), 'mcp-feeds-api-mismatch')
                channels = host.rows('SELECT id,enabled FROM channels WHERE source_id=?', (source,))
                need(feeds.get('nextCursor') is None and feeds.get('totalCount') == 2
                     and len(feeds['items']) == len(channels) == 2
                     and {f['id'] for f in feeds['items']} == {c['id'] for c in channels}
                     and all(f.get('enabled') is False for f in feeds['items'])
                     and all(c['enabled'] == 0 for c in channels),
                     'mcp-physical-feeds-invalid')
                need(metadata.snapshot(host.db) == stable and provider.counts() == hits,
                     'mcp-search-mutated-state-or-network')
                result.update(metadataRequests=2, physicalFeeds=2)
                return stable
    finally:
        logger.removeHandler(diagnostics)
        need(not diagnostics.failed, 'mcp-stdio-sdk-transport-diagnostic')


def exercise(artifact, root, result):
    env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
    env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
               Dvr__LocalMcpEnabled='true', DVR_TEST_FAKE_SECRET_STORE='false',
               DVR_TEST_SKIP_ACL='false')
    host = core.Host(artifact, root, env)
    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args, **kwargs):
            return None
    host.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}),
        NoRedirect(), urllib.request.HTTPCookieProcessor())
    provider = metadata.Metadata()
    thread = threading.Thread(target=provider.serve_forever,
                              kwargs={'poll_interval': .1}, daemon=True)
    baseline = stable = encrypted = key = None
    credential = host.state / 'local-mcp/credential.dpapi'
    sentinels = list(provider.urls)
    thread.start()
    try:
        host.start()
        need(host.request('GET', '/setup') == {'setupRequired': True}, 'fixture-not-fresh')
        host.token = host.request('GET', '/csrf')['csrfToken']
        password = secrets.token_urlsafe(30)
        capability = (host.state / 'setup-capability.txt').read_text().strip()
        sentinels.extend([password, capability])
        login = {'username': 'stdio-fixture-admin', 'password': password}
        host.request('POST', '/setup', {**login, 'bootstrapCapability': capability})
        host.request('POST', '/session', login)
        saved = host.request('POST', '/sources', {'name': 'Owned stdio fixture',
            'enabled': True, 'playlistUrl': provider.urls[0], 'epgUrl': provider.urls[1]})
        source = saved['id']
        need(isinstance(source, str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', source),
             'saved-provider-id-invalid')
        baseline = metadata.snapshot(host.db)
        encrypted = credential.read_bytes()
        key = auth.unprotect(credential)
        machine = metadata.Machine(host.origin)
        # This anonymous comparison client never receives the fixture admin jar.
        with (root / 'stdio-private.log').open('w', encoding='utf-8') as log:
            stable = asyncio.run(asyncio.wait_for(protocol(host, provider, source,
                machine, key, sentinels, log, result), timeout=240))
    finally:
        # asyncio.run has unwound SDK contexts before any owned fixture removal.
        try:
            core.stop(host.p)
        finally:
            provider.shutdown()
            provider.server_close()
            thread.join(timeout=5)
            for log in host.logs:
                log.close()
        need(not thread.is_alive(), 'metadata-server-thread-survived')
        need(host.p is None or host.p.poll() is not None, 'owned-host-survived')
        need(provider.counts()['stream'] == 0, 'mcp-opened-provider-media')
        if baseline is not None:
            after = metadata.snapshot(host.db)
            excluded = metadata.CATALOGUE | {'sources'}
            need({k: v for k, v in baseline.items() if k not in excluded}
                 == {k: v for k, v in after.items() if k not in excluded},
                 'mcp-mutated-business-or-auth-rows')
            columns = [r['name'] for r in host.rows('PRAGMA table_info(sources)')]
            keep = [i for i, name in enumerate(columns) if name not in
                    {'version', 'last_import_ms', 'last_import_error', 'catalog_generation'}]
            need([tuple(r[i] for i in keep) for r in baseline['sources']] ==
                 [tuple(r[i] for i in keep) for r in after['sources']],
                 'mcp-mutated-provider-configuration')
            if stable is not None:
                need(after == stable, 'mcp-post-import-state-changed')
        if encrypted is not None:
            need(credential.read_bytes() == encrypted, 'mcp-key-ciphertext-changed')
        need(not host.media.exists(), 'mcp-created-media-root')
        for path in root.glob('*.log'):
            logs = path.read_bytes()
            need(not any(s.encode() in logs for s in sentinels), 'mcp-private-value-in-log')
            if key is not None:
                need(key not in logs and key.hex().encode() not in logs, 'mcp-key-in-log')
        key = None


def main():
    result = {'passed': False, 'scope': 'stdio-server-artifact-guard'}
    root = None
    try:
        # Meaningful first RED before SDK imports, DPAPI, or any fixture spawn.
        need(SERVER.is_file(), 'mcp-stdio-server-missing')
        result['scope'] = 'private-packaged-host-sdk-stdio-tracer'
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'usage-local-mcp-stdio.py-candidate')
        need(Path(sys.executable).resolve() == PYTHON.resolve(), 'private-sdk-python-required')
        need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(p.resolve()) for p in
                 (core.REPO / 'artifacts', core.SCRATCH)), 'candidate-outside-owned-roots')
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        for path in (PYTHON, core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        result['artifactSha256'] = core.digest(artifact / 'Dvr.Host.dll')
        with tempfile.TemporaryDirectory(prefix='dvr-verify-mcp-stdio-',
                                         dir=core.SCRATCH) as folder:
            root = core.beneath(Path(folder), core.SCRATCH)
            exercise(artifact, root, result)
        result['passed'] = True
    except Exception as error:
        def annotation_failure(value):
            if isinstance(value, AssertionError):
                return str(value) == 'mcp-tool-annotations-invalid'
            return isinstance(value, BaseExceptionGroup) and any(
                annotation_failure(child) for child in value.exceptions)
        label = str(error)
        result['failure'] = ('mcp-tool-annotations-invalid' if annotation_failure(error)
            else label if isinstance(error, AssertionError) and re.fullmatch(
                '[a-z0-9.-]{1,120}', label) else 'fixture-runtime-or-prerequisite-failure')
    finally:
        if root is not None:
            result['cleanupVerified'] = not root.exists()
            if root.exists():
                result.update(passed=False, cleanupFailure='private-root-removal-failed')
    print(json.dumps(result))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
