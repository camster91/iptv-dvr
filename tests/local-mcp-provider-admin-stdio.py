"""Owned native provider administration qualification through the official SDK."""
from __future__ import annotations

import asyncio
from copy import deepcopy
import importlib.metadata
import importlib.util
import json
import logging
import os
from pathlib import Path
import re
import subprocess
import sys


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


g = load('provider_admin_sdk_guards', 'local-mcp-provider-refresh-guards-http.py')
s = load('provider_admin_sdk_control', 'local-mcp-control-stdio.py')
ACTOR = 'expected_actor_user_id'
VERSION = 'expected_source_version'
MAX_VERSION = 9223372036854775807
FIELDS = {'sourceId', 'name', 'enabled', 'version', 'lastImportMs',
          'playlistConfigured', 'epgConfigured', 'needsSecretProvisioning'}


def known(error):
    if isinstance(error, AssertionError) and re.fullmatch('[a-z0-9-]{1,120}', str(error)):
        return str(error)
    if isinstance(error, BaseExceptionGroup):
        for child in error.exceptions:
            found = known(child)
            if found:
                return found
    return None


def without_sources(snapshot):
    value = deepcopy(snapshot)
    value[0][0]['sources'] = []
    return value


def validate(listed):
    tools = {tool.name: tool for tool in listed.tools}
    g.need({'list_providers', 'get_provider', 'update_provider'} <= tools.keys(),
           'mcp-provider-admin-tools-missing')
    # Favorites adds three tools to the prior24; machine playback adds four.
    # Keep exact inventory/uniqueness and require every vertical's additions.
    g.need(len(tools) == len(listed.tools) == 31
           and {'list_favorites', 'get_favorite', 'set_favorite',
                'create_playback_lease', 'get_playback_lease',
                'renew_playback_lease', 'release_playback_lease'} <= tools.keys(),
           'mcp-provider-admin-inventory-invalid')
    actor = tools['health'].input_schema['properties'][ACTOR]
    identifier = {'type': 'string', 'minLength': 1, 'maxLength': 128,
                  'pattern': '^[A-Za-z0-9_-]{1,128}$'}
    expected = {
        'list_providers': ({ACTOR: actor, 'after': {
            'type': ['string', 'null'], 'minLength': 1, 'maxLength': 128,
            'pattern': '^[A-Za-z0-9_-]{1,128}$'}}, {ACTOR}),
        'get_provider': ({ACTOR: actor, 'provider_id': identifier},
                         {ACTOR, 'provider_id'}),
        'update_provider': ({ACTOR: actor, 'provider_id': identifier,
            VERSION: {'type': 'integer', 'minimum': 1, 'maximum': MAX_VERSION},
            'name': {'type': 'string', 'minLength': 1, 'maxLength': 100,
                     'description': '1..100 UTF-16 units, at most 400 UTF-8 bytes; no control characters or invalid surrogates; preserved without trimming.'},
            'enabled': {'type': 'boolean'},
            'clear_playlist': {'type': 'boolean'},
            'clear_epg': {'type': 'boolean'}},
            {ACTOR, 'provider_id', VERSION, 'name', 'enabled',
             'clear_playlist', 'clear_epg'}),
    }
    for name, (props, required) in expected.items():
        tool = tools[name]
        schema = tool.input_schema
        g.need(schema.get('type') == 'object'
               and schema.get('properties') == props
               and set(schema.get('required', [])) == required
               and len(schema.get('required', [])) == len(required)
               and schema.get('additionalProperties') is False
               and all('default' not in prop for prop in props.values()),
               'mcp-provider-admin-schema-invalid')
        hint = tool.annotations
        write = name == 'update_provider'
        g.need(hint is not None and hint.read_only_hint is (not write)
               and hint.destructive_hint is write
               and hint.open_world_hint is False
               and hint.idempotent_hint is (not write),
               'mcp-provider-admin-hints-invalid')
    description = (tools['update_provider'].description or '').lower()
    g.need(all(word in description for word in (
        'exact actor', 'provider', 'observed version', 'rename', 'enable',
        'clear', 'urls', 'credentials', 'stored secrets', 'deferred cleanup',
        'never automatically retry', 'refresh versions', 'fill', 'unknown outcome')),
        'mcp-provider-admin-description-invalid')


async def protocol(host, server, actor, source, key, checks):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    params = StdioServerParameters(command=str(s.PYTHON),
        args=[str(s.SERVER), *s.arguments(host)], env=s.child_env(host))
    diagnostics = s.Diagnostics()
    logger = logging.getLogger('mcp.client.stdio')
    logger.addHandler(diagnostics)
    try:
        with (host.root / 'sdk-private.log').open('w', encoding='utf-8') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                    await asyncio.wait_for(session.initialize(), 15)
                    listed = await asyncio.wait_for(session.list_tools(), 15)
                    validate(listed)
                    checks.append('mcp-provider-admin-discovered-contract')

                    async def call(name, arguments, error=None):
                        answer = await asyncio.wait_for(session.call_tool(
                            name, arguments, read_timeout_seconds=20.0), 25)
                        value = answer.model_dump(by_alias=True, mode='json')
                        s.private(value, host, key)
                        g.need(len(json.dumps(value, ensure_ascii=False,
                            allow_nan=False).encode('utf-8')) <= 262144,
                            'mcp-provider-admin-result-too-large')
                        g.need(type(answer.is_error) is bool
                               and answer.is_error is (error is not None)
                               and type(answer.structured_content) is dict,
                               'mcp-provider-admin-result-invalid')
                        if error is not None:
                            g.need(answer.structured_content == {'code': error},
                                   'mcp-provider-admin-error-fidelity')
                        return answer.structured_content

                    baseline = g.snapshot(host)
                    original = dict(g.support.writes.row(baseline[0][0], 'sources', source))
                    page = await call('list_providers', {ACTOR: actor})
                    expected = {'sourceId': source, 'name': original['name'],
                        'enabled': True, 'version': 1,
                        'lastImportMs': original['last_import_ms'],
                        'playlistConfigured': True, 'epgConfigured': True,
                        'needsSecretProvisioning': False}
                    g.need(page == {'items': [expected], 'nextAfter': None,
                                    'unsupportedIds': 0}
                           and set(page['items'][0]) == FIELDS,
                           'mcp-provider-admin-list-invalid')
                    g.need(await call('get_provider', {ACTOR: actor,
                               'provider_id': source}) == expected,
                           'mcp-provider-admin-get-invalid')
                    missing = 'missing-provider-admin-fixture'
                    if missing == source:
                        missing += '-other'
                    await call('get_provider', {ACTOR: actor, 'provider_id': missing},
                               'provider-not-found')
                    g.need(g.snapshot(host) == baseline and server.counts() == g.ZERO,
                           'mcp-provider-admin-read-side-effect')
                    checks.append('mcp-provider-admin-list-get-native')
                    valid = {ACTOR: actor, 'provider_id': source, VERSION: 1,
                        'name': ' Renamed owned provider ', 'enabled': False,
                        'clear_playlist': False, 'clear_epg': False}
                    receipt = await call('update_provider', valid)
                    expected.update(name=valid['name'], enabled=False, version=2)
                    g.need(receipt == expected, 'mcp-provider-admin-update-receipt')
                    stable = g.snapshot(host)
                    current = dict(g.support.writes.row(stable[0][0], 'sources', source))
                    g.need(current == dict(original, name=valid['name'], enabled=0, version=2)
                           and without_sources(stable) == without_sources(baseline)
                           and server.counts() == g.ZERO,
                           'mcp-provider-admin-update-side-effect')
                    checks.append('mcp-provider-admin-rename-disable-preserves-references')
                    other = '00000000-0000-4000-8000-000000000001'
                    if other == actor:
                        other = '00000000-0000-4000-8000-000000000002'
                    for args, code in ((valid, 'provider-version-changed'),
                        (dict(valid, **{ACTOR: other, VERSION: 2}), 'machine-actor-changed')):
                        await call('update_provider', args, code)
                        g.need(g.snapshot(host) == stable and server.counts() == g.ZERO,
                               'mcp-provider-admin-refusal-side-effect')
                    invalid = [{k: v for k, v in valid.items() if k != field}
                               for field in valid]
                    invalid += [dict(valid, **{VERSION: value}) for value in
                                (True, '1', 0, 1.0, MAX_VERSION + 1)]
                    invalid += [dict(valid, name=value) for value in
                                ('', '\u0007x', '\u0085x', 'x' * 101,
                                 '\U0001f600' * 51)]
                    # A lone surrogate cannot be UTF-8 encoded onto the stdio JSON-RPC
                    # transport; the official SDK client aborts before sending. The client
                    # validator rejects it locally; a native admin-name surrogate probe is
                    # still a tracked gap (only the refresh actor is natively probed).
                    invalid += [dict(valid, provider_id='../x'),
                                dict(valid, playlist_url='https://x.invalid/'),
                                dict(valid, enabled=1), dict(valid, clear_epg=0)]
                    for args in invalid:
                        await call('update_provider', args, 'invalid-arguments')
                        g.need(g.snapshot(host) == stable and server.counts() == g.ZERO,
                               'mcp-provider-admin-invalid-side-effect')
                    for name, args in (
                        ('list_providers', {ACTOR: actor, 'after': '../x'}),
                        ('get_provider', {ACTOR: actor, 'provider_id': '../x'})):
                        await call(name, args, 'invalid-arguments')
                        g.need(g.snapshot(host) == stable and server.counts() == g.ZERO,
                               'mcp-provider-admin-invalid-read-side-effect')
                    checks.append('mcp-provider-admin-invalid-and-stale-no-effects')
                    receipt = await call('update_provider', dict(valid,
                        **{VERSION: 2, 'clear_epg': True}))
                    expected.update(version=3, epgConfigured=False,
                                    needsSecretProvisioning=True)
                    cleared = g.snapshot(host)
                    row = dict(g.support.writes.row(cleared[0][0], 'sources', source))
                    g.need(receipt == expected
                           and row == dict(current, version=3, epg_ref=None)
                           and without_sources(cleared) == without_sources(stable)
                           and server.counts() == g.ZERO,
                           'mcp-provider-admin-clear-secret-preservation-invalid')
                    checks.append('mcp-provider-admin-clear-epg-deferred-cleanup')
                    for index in range(41):
                        g.execute(host,
                            'INSERT INTO sources(id,name,enabled,version) VALUES(?,?,0,1)',
                            ('zz-page-%02d' % index, 'Pagination fixture'))
                    before = g.snapshot(host)
                    ids = sorted(row['id'] for row in host.rows('SELECT id FROM sources'))
                    first = await call('list_providers', {ACTOR: actor, 'after': None})
                    g.need(len(first['items']) == 40
                           and first['nextAfter'] == first['items'][-1]['sourceId']
                           and first['unsupportedIds'] == 0,
                           'mcp-provider-admin-first-page-invalid')
                    second = await call('list_providers', {
                        ACTOR: actor, 'after': first['nextAfter']})
                    g.need(len(second['items']) == 2 and second['nextAfter'] is None
                           and second['unsupportedIds'] == 0
                           and [item['sourceId'] for item in
                                first['items'] + second['items']] == ids
                           and g.snapshot(host) == before and server.counts() == g.ZERO,
                           'mcp-provider-admin-pagination-invalid')
                    checks.append('mcp-provider-admin-pagination-over-forty')
    finally:
        logger.removeHandler(diagnostics)
    g.need(not diagnostics.failed, 'mcp-provider-admin-sdk-diagnostic')
    checks.append('mcp-provider-admin-sdk-diagnostics-quiet')


def qualify_sdk(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    try:
        asyncio.run(protocol(host, server, actor, source, key, checks))
    except BaseException as error:
        raise AssertionError(known(error) or 'mcp-provider-admin-sdk-failed') from None
    with (host.root / 'bridge-private.out').open('w+b') as out, \
         (host.root / 'bridge-private.log').open('w+b') as err:
        before = g.snapshot(host)
        process = subprocess.Popen([str(s.PYTHON), str(s.BRIDGE), *s.arguments(host)],
            stdin=subprocess.PIPE, stdout=out, stderr=err, env=s.child_env(host))
        try:
            process.communicate(json.dumps({'tool': 'list_providers',
                'arguments': {ACTOR: actor}}, allow_nan=False).encode(), timeout=180)
        finally:
            if process.poll() is None:
                g.core.stop(process)
            g.need(process.poll() is not None, 'mcp-provider-admin-helper-stop-unverified')
        g.need(process.returncode == 0 and err.tell() == 0
               and 0 < out.tell() <= 262144, 'mcp-provider-admin-helper-output-invalid')
        out.seek(0)
        value = json.loads(out.read())
        from mcp.types import CallToolResult
        answer = CallToolResult.model_validate(value)
        s.private(value, host, key)
        dto = answer.structured_content
        g.need(value.get('isError') is False and type(dto) is dict
               and set(dto) == {'items', 'nextAfter', 'unsupportedIds'}
               and len(dto['items']) == 40
               and dto['nextAfter'] == dto['items'][-1]['sourceId']
               and dto['unsupportedIds'] == 0
               and g.snapshot(host) == before and server.counts() == g.ZERO,
               'mcp-provider-admin-helper-result-invalid')
    checks.append('mcp-provider-admin-helper-sdk-fidelity')
    for path in host.root.glob('*private.*'):
        raw = path.read_bytes()
        g.need(key not in raw and key.hex().encode() not in raw,
               'mcp-provider-admin-key-in-log')
    key = None


def main():
    result = {'passed': False, 'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        g.need(os.name == 'nt', 'windows-real-dpapi-required')
        g.need(Path(sys.executable).resolve() == s.PYTHON.resolve(),
               'pinned-project-python-required')
        g.need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        g.need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        g.need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        g.need(artifact.is_relative_to(g.core.SCRATCH.resolve()),
               'candidate-not-private-scratch')
        for path in (s.PYTHON, s.SERVER, s.BRIDGE, g.core.DOT,
                     artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            g.need(path.is_file(), 'required-artifact-or-tool-missing')
        case = g.run_case(artifact, 'provider-admin-sdk', qualify_sdk)
        result.update(passed=case['passed'], case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = known(error) or 'mcp-provider-admin-sdk-fixture-failed'
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
