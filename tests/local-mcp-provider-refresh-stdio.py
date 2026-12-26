"""One owned native fixture for the actor-bound provider SDK refresh tracer."""
from __future__ import annotations

import asyncio
import importlib.metadata
import importlib.util
import json
import logging
import os
from pathlib import Path
import re
import subprocess
import sys
import time


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


g = load('provider_sdk_guards', 'local-mcp-provider-refresh-guards-http.py')
s = load('provider_sdk_control', 'local-mcp-control-stdio.py')
ACTOR = 'expected_actor_user_id'
VERSION = 'expected_source_version'
MAX_VERSION = 9223372036854775807


def known(error):
    if isinstance(error, AssertionError) and re.fullmatch('[a-z0-9-]{1,120}', str(error)):
        return str(error)
    if isinstance(error, BaseExceptionGroup):
        for child in error.exceptions:
            found = known(child)
            if found:
                return found
    return None


def validate(listed):
    tools = {tool.name: tool for tool in listed.tools}
    g.need('refresh_provider' in tools, 'mcp-provider-refresh-tool-missing')
    s.validate_tools(listed)
    g.need(len(tools) == len(listed.tools) and {
        'recording_readiness', 'commit_recording_intent', 'get_recording_intent',
        'list_channels', 'update_channel'} <= tools.keys(), 'mcp-prior-tools-missing')
    tool = tools['refresh_provider']
    schema = tool.input_schema
    props = schema.get('properties', {})
    fields = {ACTOR, 'provider_id', VERSION}
    g.need(schema.get('type') == 'object' and set(props) == fields
           and set(schema.get('required', [])) == fields
           and len(schema.get('required', [])) == 3
           and schema.get('additionalProperties') is False
           and all('default' not in props[field] for field in fields),
           'mcp-provider-refresh-schema-invalid')
    actor = tools['health'].input_schema['properties'][ACTOR]
    g.need(props[ACTOR] == actor and props['provider_id'] == {
        'type': 'string', 'minLength': 1, 'maxLength': 128,
        'pattern': '^[a-zA-Z0-9_-]{1,128}$'} and props[VERSION] == {
        'type': 'integer', 'minimum': 1, 'maximum': MAX_VERSION},
        'mcp-provider-refresh-preconditions-invalid')
    hint = tool.annotations
    g.need(hint is not None and hint.read_only_hint is False
           and hint.destructive_hint is True and hint.open_world_hint is True
           and hint.idempotent_hint is False, 'mcp-provider-refresh-hints-invalid')
    description = (tool.description or '').lower()
    g.need(all(word in description for word in ('caller', 'actor', 'provider', 'observed', 'version'))
           and 'never automatically retry' in description
           and 'never' in description and 'fill' in description,
           'mcp-provider-refresh-description-invalid')


def preserved(before, after):
    old, new = before[0], after[0]
    g.need(before[1] == after[1], 'mcp-provider-schema-changed')
    g.need(set(old[0]) == set(new[0]), 'mcp-provider-table-set-changed')
    for table in old[0]:
        if table not in g.support.CATALOGUE and table != 'sources':
            g.need(old[0][table] == new[0][table], 'mcp-provider-unrelated-rows-changed')
    g.need(len(old) == len(new), 'mcp-provider-state-shape-changed')
    for index in range(1, len(old)):
        if index == 1:
            expected_inventory = sorted(old[index] + [str(Path('secrets') / g.KEYFILE)])
            g.need(new[index] == expected_inventory, 'mcp-provider-private-inventory-changed')
        elif index == 2:
            expected = dict(new[index])
            g.need(g.KEYFILE in expected, 'mcp-provider-catalogue-key-missing')
            expected.pop(g.KEYFILE)
            g.need(expected == old[index], 'mcp-provider-private-files-changed')
        else:
            g.need(old[index] == new[index], 'mcp-provider-noncatalogue-state-changed')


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
                    checks.append('mcp-provider-refresh-discovered-and-contract-checked')

                    async def call(name, arguments, error=None):
                        answer = await asyncio.wait_for(session.call_tool(
                            name, arguments, read_timeout_seconds=20.0), 25)
                        value = answer.model_dump(by_alias=True, mode='json')
                        s.private(value, host, key)
                        g.need(len(json.dumps(value, ensure_ascii=False,
                            allow_nan=False).encode('utf-8')) <= 262144,
                            'mcp-provider-result-too-large')
                        g.need(type(answer.is_error) is bool
                               and answer.is_error is (error is not None)
                               and type(answer.structured_content) is dict,
                               'mcp-provider-result-shape-invalid')
                        dto = answer.structured_content
                        if error:
                            g.need(dto == {'code': error}, 'mcp-provider-error-fidelity-invalid')
                        return dto

                    before = g.snapshot(host)
                    await call('refresh_guide', {'source_id': source, 'expected_version': 1},
                               'machine-actor-bound-refresh-required')
                    g.need(g.snapshot(host) == before and server.counts() == g.ZERO,
                           'mcp-provider-legacy-fence-side-effect')
                    checks.append('mcp-provider-legacy-full-refresh-fenced')
                    valid = {ACTOR: actor, 'provider_id': source, VERSION: 1}
                    receipt = await call('refresh_provider', valid)
                    g.need(set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
                           and receipt['sourceId'] == source
                           and type(receipt['version']) is int and receipt['version'] == 2
                           and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0
                           and receipt['metadataOnly'] is True, 'mcp-provider-receipt-invalid')
                    stable = g.snapshot(host)
                    preserved(before, stable)
                    rows = stable[0][0]
                    old_source = dict(g.support.writes.row(before[0][0], 'sources', source))
                    current = dict(g.support.writes.row(rows, 'sources', source))
                    g.need(current['version'] == 2
                           and current['last_import_ms'] == receipt['lastImportMs']
                           and current['last_import_error'] is None,
                           'mcp-provider-native-receipt-mismatch')
                    g.need(current['catalog_generation'] == old_source['catalog_generation'] + 1,
                           'mcp-provider-catalogue-generation-invalid')
                    for field in ('version', 'last_import_ms', 'catalog_generation'):
                        old_source.pop(field)
                        current.pop(field)
                    g.need(current == old_source, 'mcp-provider-source-rewritten')
                    catalogue_key = g.auth.unprotect(host.state / 'secrets' / g.KEYFILE)
                    g.need(len(catalogue_key) == 32 and catalogue_key != key,
                           'mcp-provider-native-catalogue-key-invalid')
                    catalogue_key = None
                    g.need(len(rows['channels']) == 2
                           and all(row['enabled'] == 0 for row in rows['channels'])
                           and len(rows['guide_airings']) == 1
                           and rows['guide_airings'][0]['start_ms'] > int(time.time() * 1000) + 18000000
                           and all(rows[table] == [] for table in
                                   ('jobs', 'recordings', 'ingest_leases'))
                           and not host.media.exists()
                           and server.counts() == g.support.HITS,
                           'mcp-provider-publication-effects-invalid')
                    checks.append('mcp-provider-explicit-native-metadata-publication')
                    hits = server.counts()
                    invalid = [{k: v for k, v in valid.items() if k != field} for field in valid]
                    invalid += [dict(valid, **{VERSION: value}) for value in
                                (True, '1', 1.0, 0, MAX_VERSION + 1)]
                    invalid += [dict(valid, provider_id='../escape'), dict(valid, url='invalid')]
                    for arguments in invalid:
                        await call('refresh_provider', arguments, 'invalid-arguments')
                        g.need(g.snapshot(host) == stable and server.counts() == hits,
                               'mcp-provider-invalid-arguments-side-effect')
                    checks.append('mcp-provider-invalid-arguments-no-native-or-network-effects')
                    for arguments, code in ((valid, 'provider-version-changed'),
                        (dict(valid, **{ACTOR: '00000000-0000-4000-8000-000000000001', VERSION: 2}),
                         'machine-actor-changed')):
                        await call('refresh_provider', arguments, code)
                        g.need(g.snapshot(host) == stable and server.counts() == hits,
                               'mcp-provider-precondition-side-effect')
                        checks.append('mcp-provider-' + code)

                    original = server.guide
                    try:
                        server.guide = b'<tv><programme'
                        await call('refresh_provider', dict(valid, **{VERSION: 2}),
                                   'guide-invalid-xml')
                    finally:
                        server.guide = original
                    after = g.snapshot(host)
                    failed_rows = after[0][0]
                    failed_source = dict(g.support.writes.row(failed_rows, 'sources', source))
                    stable_source = dict(g.support.writes.row(rows, 'sources', source))
                    g.need(failed_source['version'] == 2
                           and failed_source['catalog_generation'] == stable_source['catalog_generation']
                           and all(failed_rows[table] == [] for table in
                                   ('jobs', 'recordings', 'ingest_leases'))
                           and all(failed_rows[table] == rows[table] for table in
                                   ('channels', 'guide_airings')),
                           'mcp-provider-import-failure-publication-effects')
                    g.need(after == stable, 'mcp-provider-import-failure-state-changed')
                    g.need(server.counts() == {
                        kind: count + (1 if kind in ('playlist', 'guide') else 0)
                        for kind, count in hits.items()},
                        'mcp-provider-import-failure-network-effects')
                    checks.append('mcp-provider-import-failure-finite-code')

                    spec = importlib.util.spec_from_file_location(
                        'provider_sdk_refresh_receipt_client', s.SERVER.parent / 'client.py')
                    g.need(spec is not None and spec.loader is not None,
                           'mcp-provider-client-import-unavailable')
                    client = importlib.util.module_from_spec(spec)
                    spec.loader.exec_module(client)
                    args = dict(valid)
                    dto = {'sourceId': source, 'version': 2,
                           'lastImportMs': 1, 'metadataOnly': True}
                    for status, value in (
                        (200, dict(dto, version=5)),
                        (200, {'code': 'provider-version-changed'}),
                        (500, {'code': 'guide-invalid-xml'}),
                        (500, {'code': 'import-failed'}),
                        (504, {'code': 'metadata-refresh-cancelled'}),
                        (408, {'code': 'metadata-refresh-timeout'}),
                    ):
                        try:
                            client.validate_provider_refresh_reply(args, status, value)
                        except client.SafeError as error:
                            g.need(error.code == 'response-invalid',
                                   'mcp-provider-invalid-receipt-code')
                        else:
                            g.need(False, 'mcp-provider-invalid-receipt-accepted')
                    g.need(client.validate_provider_refresh_reply(args, 200, dto) is dto,
                           'mcp-provider-valid-receipt-rejected')
                    for status, code in (
                        (422, 'guide-invalid-xml'),
                        (422, 'import-failed'),
                        (408, 'metadata-refresh-cancelled'),
                        (504, 'metadata-refresh-timeout'),
                        (409, 'provider-version-changed'),
                        (500, 'unrecognized-provider-failure'),
                    ):
                        try:
                            client.validate_provider_refresh_reply(args, status, {'code': code})
                        except client.SafeError as error:
                            g.need(error.code == (code if code != 'unrecognized-provider-failure'
                                                  else 'server-operation-failed'),
                                   'mcp-provider-refusal-code-invalid')
                        else:
                            g.need(False, 'mcp-provider-refusal-accepted')
                    checks.append('mcp-provider-receipt-version-bound')
    finally:
        logger.removeHandler(diagnostics)
    g.need(not diagnostics.failed, 'mcp-provider-sdk-diagnostic')
    checks.append('mcp-provider-sdk-diagnostics-quiet')


def qualify_sdk(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    try:
        asyncio.run(protocol(host, server, actor, source, key, checks))
    except BaseException as error:
        raise AssertionError(known(error) or 'mcp-provider-sdk-failed') from None
    with (host.root / 'bridge-private.out').open('w+b') as out, \
         (host.root / 'bridge-private.log').open('w+b') as err:
        before, hits = g.snapshot(host), server.counts()
        process = subprocess.Popen([str(s.PYTHON), str(s.BRIDGE), *s.arguments(host)],
            stdin=subprocess.PIPE, stdout=out, stderr=err, env=s.child_env(host))
        try:
            process.communicate(json.dumps({'tool': 'refresh_provider', 'arguments': {
                ACTOR: actor, 'provider_id': source, VERSION: 1}}, allow_nan=False).encode(), timeout=180)
        finally:
            if process.poll() is None:
                g.core.stop(process)
            g.need(process.poll() is not None, 'mcp-provider-helper-stop-unverified')
        g.need(process.returncode == 0 and err.tell() == 0 and 0 < out.tell() <= 262144,
               'mcp-provider-helper-exit-or-output-invalid')
        out.seek(0)
        value = json.loads(out.read())
        from mcp.types import CallToolResult
        result = CallToolResult.model_validate(value)
        s.private(value, host, key)
        g.need(type(value.get('isError')) is bool and result.is_error is True
               and type(value.get('content')) is list
               and value.get('structuredContent') == {'code': 'provider-version-changed'},
               'mcp-provider-helper-error-fidelity-invalid')
        g.need(g.snapshot(host) == before and server.counts() == hits,
               'mcp-provider-helper-side-effect')
    checks.append('mcp-provider-helper-stale-version-sdk-fidelity')
    for path in host.root.glob('*private.*'):
        raw = path.read_bytes()
        g.need(key not in raw and key.hex().encode() not in raw, 'mcp-provider-key-in-log')
    key = None


def main():
    result = {'passed': False, 'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        g.need(os.name == 'nt', 'windows-real-dpapi-required')
        g.need(Path(sys.executable).resolve() == s.PYTHON.resolve(), 'pinned-project-python-required')
        g.need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        g.need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        g.need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        g.need(artifact.is_relative_to(g.core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (s.PYTHON, s.SERVER, s.BRIDGE, g.core.DOT,
                     artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            g.need(path.is_file(), 'required-artifact-or-tool-missing')
        case = g.run_case(artifact, 'provider-sdk', qualify_sdk)
        result.update(passed=case['passed'], case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = known(error) or 'mcp-provider-sdk-fixture-failed'
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
