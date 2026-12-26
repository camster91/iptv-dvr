"""Official SDK favorites tracer on an owned native Windows fixture.
Parent owns execution; no automatic retries or release acceptance claims.
"""
from __future__ import annotations

import asyncio
import importlib.metadata
import importlib.util
import json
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


guards = load('favorites_native_guards', 'local-mcp-provider-refresh-guards-http.py')
support = load('favorites_stdio_support', 'local-mcp-control-stdio.py')
core, need = guards.core, guards.need
ACTOR = 'expected_actor_user_id'
FAVORITES = {'list_favorites', 'get_favorite', 'set_favorite'}
METADATA = {'status', 'providers', 'find_shows', 'list_airings', 'list_feeds', 'refresh_guide'}
EXACT = {'guideId', 'isFavorite', 'version', 'available'}
ITEM = EXACT | {'name', 'sourceName'}


def preserved(host):
    state, schema = guards.snapshot(host)
    # Preserve every other table and all native file/media/schema observations.
    tables = dict(state[0])
    need('guide_favorites' in tables, 'mcp-favorites-table-missing')
    del tables['guide_favorites']
    return (tables, *state[1:]), schema


def finite_failure(error):
    if isinstance(error, AssertionError) and re.fullmatch('[a-z0-9-]{1,120}', str(error)):
        return str(error)
    if isinstance(error, BaseExceptionGroup):
        for child in error.exceptions:
            found = finite_failure(child)
            if found:
                return found
    return None


def validate_result(value, host, key, error=False):
    # Bound and inspect the complete content + structuredContent envelope.
    support.private(value, host, key)
    need(type(value) is dict and value.get('isError') is error
         and type(value.get('structuredContent')) is dict
         and type(value.get('content')) is list and bool(value['content']),
         'mcp-favorite-result-envelope-invalid')
    dto = value['structuredContent']
    texts = [part.get('text') for part in value['content']
             if type(part) is dict and part.get('type') == 'text']
    need(len(texts) == 1 and type(texts[0]) is str,
         'mcp-favorite-text-result-invalid')
    need(json.loads(texts[0]) == dto, 'mcp-favorite-dual-result-mismatch')
    if error:
        need(set(dto) == {'code'} and type(dto['code']) is str
             and re.fullmatch('[a-z0-9-]{1,80}', dto['code']),
             'mcp-favorite-typed-error-required')
    return dto


def exact(dto, guide, favorite, version):
    need(set(dto) == EXACT and dto['guideId'] == guide
         and dto['isFavorite'] is favorite and type(dto['version']) is int
         and dto['version'] == version and dto['available'] is True,
         'mcp-favorite-exact-result-invalid')


def page(dto, guide, favorite, version):
    need(set(dto) == {'items', 'nextCursor', 'catalogueVersion'}
         and type(dto['items']) is list
         and (dto['nextCursor'] is None or type(dto['nextCursor']) is str)
         and type(dto['catalogueVersion']) is str and len(dto['catalogueVersion']) == 64,
         'mcp-favorite-list-result-invalid')
    for item in dto['items']:
        need(type(item) is dict and set(item) == ITEM
             and type(item['guideId']) is str
             and type(item['name']) is str and type(item['sourceName']) is str
             and type(item['isFavorite']) is bool
             and type(item['version']) is int and item['version'] >= 0
             and type(item['available']) is bool,
             'mcp-favorite-list-item-invalid')
    matches = [item for item in dto['items'] if item['guideId'] == guide]
    need(len(matches) == 1, 'mcp-favorite-list-target-missing')
    exact({k: matches[0][k] for k in EXACT}, guide, favorite, version)


def schemas(listed):
    tools = {tool.name: tool for tool in listed.tools}
    need(FAVORITES <= set(tools), 'mcp-favorite-tools-missing')
    need(len(tools) == len(listed.tools), 'mcp-favorite-duplicate-tools')
    fields = {
        'list_favorites': {ACTOR, 'search', 'limit', 'cursor'},
        'get_favorite': {ACTOR, 'guide_id'},
        'set_favorite': {ACTOR, 'guide_id', 'is_favorite', 'expected_version'},
    }
    for name, expected in fields.items():
        tool = tools[name]
        schema = tool.input_schema
        props = schema.get('properties', {})
        required = {ACTOR} if name == 'list_favorites' else expected
        need(schema.get('type') == 'object' and set(props) == expected
             and set(schema.get('required', [])) == required
             and schema.get('additionalProperties') is False,
             'mcp-favorite-schema-invalid')
        for field in required:
            kind = ('boolean' if field == 'is_favorite' else
                    'integer' if field == 'expected_version' else 'string')
            need(props[field].get('type') == kind and 'default' not in props[field],
                 'mcp-favorite-required-schema-invalid')
        if name == 'list_favorites':
            need(props['search'].get('type') == 'string'
                 and props['search'].get('default') == ''
                 and props['limit'].get('type') == 'integer'
                 and props['limit'].get('default') == 20
                 and props['limit'].get('minimum') == 1
                 and props['limit'].get('maximum') == 40
                 and 'default' in props['cursor'] and props['cursor']['default'] is None
                 and props['cursor'].get('type') in (['string','null'],['null','string']),
                 'mcp-favorite-pagination-schema-invalid')
        if name == 'set_favorite':
            need(props['expected_version'].get('minimum') == 0,
                 'mcp-favorite-version-schema-invalid')
        hints = tool.annotations
        need(hints is not None and hints.read_only_hint is (name != 'set_favorite')
             and hints.destructive_hint is False
             and hints.open_world_hint is False,
             'mcp-favorite-hints-invalid')


async def protocol(host, server, actor, key, guide, baseline, hits, checks):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client

    arguments = support.arguments(host)
    need(arguments == ['--scope', 'full', '--base-url', host.origin,
                       '--state-root', str(host.state)], 'mcp-favorite-full-arguments-invalid')

    def unchanged():
        need(preserved(host) == baseline and server.counts() == hits,
             'mcp-favorite-unrelated-state-changed')

    params = StdioServerParameters(command=str(support.PYTHON),
        args=[str(support.SERVER), *arguments], env=support.child_env(host))
    with (host.root / 'favorites-sdk-private.log').open('w', encoding='utf-8') as log:
        async with stdio_client(params, errlog=log) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                await asyncio.wait_for(session.initialize(), 15)
                # Discovery precedes all tool calls: absent product work is a precise RED.
                schemas(await asyncio.wait_for(session.list_tools(), 15))
                checks.append('mcp-favorite-tools-discovered')

                async def call(name, args, error=False):
                    answer = await asyncio.wait_for(session.call_tool(
                        name, args, read_timeout_seconds=20.0), 25)
                    dto = validate_result(answer.model_dump(by_alias=True, mode='json'),
                                          host, key, error)
                    unchanged()
                    return dto

                target = {ACTOR: actor, 'guide_id': guide}

                async def fault(operation, favorite, version):
                    trigger = 'private_favorites_sdk_fault_' + operation.lower()
                    guards.execute(host, 'CREATE TRIGGER ' + trigger + ' BEFORE '
                        + operation + ' ON guide_favorites '
                        "BEGIN SELECT RAISE(ABORT,'private-favorites-sqlite-fault'); END")
                    try:
                        stable = guards.snapshot(host)
                        need(any(row[0] == 'trigger' and row[1] == trigger
                                 for row in stable[1]), 'mcp-favorite-fault-trigger-missing')
                        command = dict(target, is_favorite=not favorite,
                                       expected_version=version)
                        # Direct official SDK call: the installed trigger deliberately
                        # differs from the outer protocol's schema baseline.
                        answer = await asyncio.wait_for(session.call_tool(
                            'set_favorite', command, read_timeout_seconds=20.0), 25)
                        dto = validate_result(answer.model_dump(by_alias=True, mode='json'),
                                              host, key, True)
                        need(dto == {'code': 'machine-command-outcome-unknown'},
                             'mcp-favorite-fault-error-fidelity-invalid')
                        need(guards.snapshot(host) == stable,
                             'mcp-favorite-sdk-fault-mutated-state')
                        answer = await asyncio.wait_for(session.call_tool(
                            'get_favorite', target, read_timeout_seconds=20.0), 25)
                        exact(validate_result(answer.model_dump(by_alias=True, mode='json'),
                                              host, key), guide, favorite, version)
                        # Independent signed backend request, not a resend: a no-op
                        # would succeed, so use the same intended transition once
                        # through each transport while the fault remains installed.
                        machine = guards.client(host)
                        path = '/api/local-mcp/v1/control/favorites/' + guide
                        raw = guards.support.freeze({'expectedActorUserId': actor,
                            'isFavorite': not favorite, 'expectedVersion': version})
                        proof = guards.auth.request_proof(key, 'POST', path, raw)
                        response = guards.send(machine, key, (path, raw, proof))
                        guards.refusal(response, 503, 'machine-command-outcome-unknown')
                        query = path + '?expectedActorUserId=' + actor
                        proof = guards.auth.request_proof(key, 'GET', query, b'')
                        response = guards.auth.Client.rawsend(machine, 'GET', query, b'', proof)
                        guards.auth.verify_response(response, key, proof)
                        need(response[0] == 200, 'mcp-favorite-fault-signed-read-status')
                        exact(guards.support.decode(response), guide, favorite, version)
                        need(guards.snapshot(host) == stable and server.counts() == hits,
                             'mcp-favorite-fault-mutated-native-state')
                        checks.append('mcp-favorite-' + operation.lower()
                                      + '-abort-sdk-and-signed-503-exact-unchanged')
                    finally:
                        guards.execute(host, 'DROP TRIGGER IF EXISTS ' + trigger)
                    unchanged()

                exact(await call('get_favorite', target), guide, False, 0)
                await fault('INSERT', False, 0)
                write_args = dict(target, is_favorite=True, expected_version=0)
                exact(await call('set_favorite', write_args), guide, True, 1)
                exact(await call('get_favorite', target), guide, True, 1)
                await fault('UPDATE', True, 1)
                page(await call('list_favorites', {ACTOR: actor}), guide, True, 1)
                stable = guards.snapshot(host)
                exact(await call('set_favorite', dict(write_args, expected_version=1)),
                      guide, True, 1)
                need(guards.snapshot(host) == stable, 'mcp-favorite-noop-mutated-state')
                await call('set_favorite', write_args, True)
                need(guards.snapshot(host) == stable, 'mcp-favorite-conflict-mutated-state')
                checks.extend(['mcp-favorite-star-get-list', 'mcp-favorite-noop',
                               'mcp-favorite-stale-conflict'])

                # Real helper, one process per request, no retries. Keep the target starred
                # for the list probe and use the idempotent set to preserve its version.
                for name, args in (
                    ('list_favorites', {ACTOR: actor}),
                    ('get_favorite', target),
                    ('set_favorite', dict(write_args, expected_version=1)),
                ):
                    dto = bridge(host, key, name, args)
                    if name == 'list_favorites':
                        page(dto, guide, True, 1)
                    else:
                        exact(dto, guide, True, 1)
                    need(guards.snapshot(host) == stable,
                         'mcp-favorite-helper-mutated-state')
                    unchanged()
                checks.append('mcp-favorite-real-helper-all-three')
                exact(await call('set_favorite', dict(target, is_favorite=False,
                                                      expected_version=1)),
                      guide, False, 2)
                exact(await call('get_favorite', target), guide, False, 2)
                stable = guards.snapshot(host)
                await call('get_favorite', dict(target, **{ACTOR: 'private-other-actor'}), True)
                need(guards.snapshot(host) == stable, 'mcp-favorite-actor-refusal-mutated-state')
                checks.extend(['mcp-favorite-unstar', 'mcp-favorite-actor-mismatch-refused'])

    metadata_args = list(arguments)
    metadata_args[metadata_args.index('--scope') + 1] = 'metadata'
    params = StdioServerParameters(command=str(support.PYTHON),
        args=[str(support.SERVER), *metadata_args], env=support.child_env(host))
    with (host.root / 'favorites-metadata-private.log').open('w', encoding='utf-8') as log:
        async with stdio_client(params, errlog=log) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                await asyncio.wait_for(session.initialize(), 15)
                listed = await asyncio.wait_for(session.list_tools(), 15)
                need(len(listed.tools) == 6 and {t.name for t in listed.tools} == METADATA,
                     'mcp-favorite-metadata-scope-expanded')
    unchanged()
    checks.append('mcp-favorite-original-six-metadata-scope')

    # Revoke while the full SDK session is alive, so the backend must enforce it.
    params = StdioServerParameters(command=str(support.PYTHON),
        args=[str(support.SERVER), *arguments], env=support.child_env(host))
    with (host.root / 'favorites-revoked-private.log').open('w', encoding='utf-8') as log:
        async with stdio_client(params, errlog=log) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                await asyncio.wait_for(session.initialize(), 15)
                need(guards.execute(host, 'UPDATE users SET auth_version=2 '
                                    'WHERE id=? AND auth_version=1', (actor,)) == 1,
                     'mcp-favorite-actor-revocation-not-unique')
                revoked = guards.snapshot(host)
                answer = await asyncio.wait_for(session.call_tool('get_favorite',
                    {ACTOR: actor, 'guide_id': guide}, read_timeout_seconds=20.0), 25)
                dto = validate_result(answer.model_dump(by_alias=True, mode='json'), host, key, True)
                need(dto == {'code': 'machine-actor-revoked'},
                     'mcp-favorite-revocation-code-invalid')
                need(guards.snapshot(host) == revoked and server.counts() == hits,
                     'mcp-favorite-revoked-read-mutated-state')
    checks.append('mcp-favorite-live-actor-revocation-refused')


def bridge(host, key, name, args):
    with (host.root / 'favorites-helper-private.out').open('w+b') as out, \
         (host.root / 'favorites-helper-private.log').open('w+b') as err:
        process = subprocess.Popen([str(support.PYTHON), str(support.BRIDGE),
            *support.arguments(host)], stdin=subprocess.PIPE, stdout=out, stderr=err,
            env=support.child_env(host))
        try:
            process.communicate(json.dumps({'tool': name, 'arguments': args},
                                           allow_nan=False).encode(), timeout=40)
        finally:
            if process.poll() is None:
                core.stop(process)
            need(process.poll() is not None, 'mcp-favorite-helper-stop-unverified')
        need(process.returncode == 0, 'mcp-favorite-helper-exit-invalid')
        need(os.fstat(out.fileno()).st_size <= 262144
             and os.fstat(err.fileno()).st_size <= 262144,
             'mcp-favorite-helper-output-too-large')
        out.seek(0)
        return validate_result(json.loads(out.read()), host, key)


def qualify(host, server, case, checks, work):
    try:
        actor, source, key, machine, probe = guards.setup(host, server, True)
        response = guards.send(machine, key, guards.envelope(actor, source, key, 1))
        receipt = guards.support.decode(response)
        need(response[0] == 200 and set(receipt) ==
             {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
             and receipt['sourceId'] == source
             and type(receipt['version']) is int and receipt['version'] == 2
             and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0
             and receipt['metadataOnly'] is True,
             'mcp-favorite-synthetic-import-invalid')
        rows = host.rows('SELECT id FROM source_guides')
        need(bool(rows) and type(rows[0]['id']) is str,
             'mcp-favorite-imported-guide-missing')
        need(server.counts() == guards.support.HITS,
             'mcp-favorite-import-network-invalid')
        checks.append('mcp-favorite-native-signed-import')
        baseline, hits = preserved(host), server.counts()
        asyncio.run(asyncio.wait_for(protocol(host, server, actor, key, rows[0]['id'],
                                             baseline, hits, checks), 240))
    except BaseException as error:
        # run_case's generic label may mask newly added assertion names.
        work['favoritesFailure'] = finite_failure(error) or 'mcp-favorites-qualification-failed'
        raise


def main():
    result = {'passed': False, 'scope': 'private-native-favorites-stdio',
              'cases': [], 'count': 0, 'cleanupVerified': False}
    failure = {}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() == support.PYTHON.resolve(),
             'pinned-project-python-required')
        need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(core.SCRATCH.is_dir() and artifact.is_relative_to(core.SCRATCH.resolve()),
             'candidate-not-private-scratch')
        for path in (support.PYTHON, support.SERVER, support.BRIDGE, core.DOT,
                     artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')

        def capture(host, server, case, checks, work):
            try:
                qualify(host, server, case, checks, work)
            finally:
                if 'favoritesFailure' in work:
                    failure['label'] = work['favoritesFailure']

        case = guards.run_case(artifact, 'favorites', capture)
        if 'label' in failure:
            case['failure'] = failure['label']
        result.update(cases=[case], passed=case['passed'], count=case['count'],
                      cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = finite_failure(error) or 'mcp-favorites-preflight-failed'
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
