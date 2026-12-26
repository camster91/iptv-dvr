"""Actual pinned SDK channel tracer; explicit private native Windows artifact only.
Parent owns execution. No storage approval, capture, operational retry or release claim.
The UPDATE ABORT case establishes native unchanged readback, not COMMIT acknowledgement.
"""
from __future__ import annotations

import asyncio
from contextlib import closing
import importlib.metadata
import importlib.util
import json
import logging
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import uuid


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


budget = load('channel_stdio_budget', 'local-mcp-channel-page-budget-http.py')
support = load('channel_stdio_support', 'local-mcp-control-stdio.py')
recording = budget.recording
fixture, auth, core, base, writes, need = (budget.fixture, budget.auth, budget.core,
                                        budget.base, budget.writes, budget.need)
PYTHON, SERVER, BRIDGE = support.PYTHON, support.SERVER, support.BRIDGE
ACTOR = 'expected_actor_user_id'
LIST = {ACTOR, 'source_id', 'search', 'limit', 'cursor'}
UPDATE = {ACTOR, 'feed_id', 'expected_feed_version', 'expected_source_id',
          'expected_source_version', 'enabled', 'guide_action', 'guide_key'}
CHECKS = []
FAILURES = frozenset({'mcp-channel-tools-missing', 'mcp-channel-schema-invalid',
    'mcp-channel-hints-invalid', 'mcp-channel-result-invalid',
    'mcp-channel-state-changed', 'mcp-channel-diagnostic',
    'mcp-channel-fixture-failed', 'available-memory-must-exceed-3GiB',
    'mcp-channel-preserved-guide-receipt-fidelity'})


def check(ok, label):
    need(ok, label)
    CHECKS.append(label)


def snapshot(host):
    return (writes.database(host), fixture.inventory(host), auth.secret_files(host.state))


def private(value, host, key):
    support.private(value, host, key)
    need(len(budget.freeze(value)) <= 262144, 'mcp-channel-result-invalid')
    def walk(item):
        if isinstance(item, dict):
            for name, child in item.items():
                normalized = name.replace('_', '').lower()
                need(not any(word in normalized for word in (
                    'sourceref', 'hash', 'credential', 'authorization')),
                    'mcp-channel-result-invalid')
                walk(child)
        elif isinstance(item, (list, tuple)):
            for child in item:
                walk(child)
        elif isinstance(item, str):
            need(not any(text in item.lower() for text in (
                'http://', 'https://', str(host.root).lower(), 'credential.dpapi',
                key.hex().lower())), 'mcp-channel-result-invalid')
    walk(value)


def schemas(listed):
    tools = {t.name: t for t in listed.tools}
    # Required initial RED: initialization/listing precede any channel invocation.
    need({'list_channels', 'update_channel'} <= set(tools), 'mcp-channel-tools-missing')
    CHECKS.append('channel-tools-discovered')
    support.validate_tools(listed)
    need(len(tools) == len(listed.tools) and {
        'recording_readiness', 'commit_recording_intent', 'get_recording_intent'
    } <= set(tools), 'mcp-channel-schema-invalid')
    for name, fields, required in (
        ('list_channels', LIST, {ACTOR, 'source_id'}),
        ('update_channel', UPDATE, UPDATE)):
        tool = tools[name]
        schema = tool.input_schema
        props = schema.get('properties', {})
        req = schema.get('required', [])
        need(schema.get('type') == 'object' and set(props) == fields
             and len(req) == len(required) and set(req) == required
             and schema.get('additionalProperties') is False,
             'mcp-channel-schema-invalid')
        for field in required:
            need('default' not in props[field], 'mcp-channel-schema-invalid')
        for field in fields - {'cursor', 'guide_key'}:
            expected = ('integer' if field in {'limit', 'expected_feed_version',
                        'expected_source_version'} else 'boolean' if field == 'enabled'
                        else 'string')
            need(props[field].get('type') == expected, 'mcp-channel-schema-invalid')
        hint = tool.annotations
        mutation = name == 'update_channel'
        need(hint is not None and hint.read_only_hint is (not mutation)
             and hint.destructive_hint is mutation and hint.open_world_hint is False
             and hint.idempotent_hint is (not mutation), 'mcp-channel-hints-invalid')
    props = tools['list_channels'].input_schema['properties']
    need(props['search'].get('default') == '' and props['limit'].get('default') == 20
         and props['limit'].get('minimum') == 1 and props['limit'].get('maximum') == 40
         and props['cursor'].get('type') in (['string', 'null'], ['null', 'string'])
         and 'default' in props['cursor'] and props['cursor']['default'] is None,
         'mcp-channel-schema-invalid')
    props = tools['update_channel'].input_schema['properties']
    need(props['guide_action'].get('enum') == ['preserve', 'set', 'clear']
         and props['guide_key'].get('type') in (['string', 'null'], ['null', 'string'])
         and all(props[f].get('minimum') == 1 and
                 props[f].get('maximum') == 9223372036854775807
                 for f in ('expected_feed_version', 'expected_source_version')),
         'mcp-channel-schema-invalid')
    CHECKS.append('channel-strict-schemas-and-hints')


def sql(host, statement):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            db.execute(statement)


def bridge(host, key, args, expected):
    # Create owned output files before the no-effect snapshot.
    with (host.root / 'bridge-private.out').open('w+b') as out, \
            (host.root / 'bridge-private.log').open('w+b') as err:
        before = snapshot(host)
        process = subprocess.Popen([str(PYTHON), str(BRIDGE), *support.arguments(host)],
            stdin=subprocess.PIPE, stdout=out, stderr=err, env=support.child_env(host))
        try:
            process.communicate(budget.freeze({'tool': 'list_channels', 'arguments': args}),
                                timeout=50)
        finally:
            if process.poll() is None:
                core.stop(process)
            need(process.poll() is not None, 'mcp-channel-result-invalid')
        out.seek(0)
        err.seek(0)
        raw, diagnostics = out.read(262145), err.read(262145)
        need(process.returncode == 0 and diagnostics == b'' and len(raw) <= 262144,
             'mcp-channel-result-invalid')
        value = json.loads(raw)
        private(value, host, key)
        need(value.get('isError') is False and value.get('structuredContent') == expected
             and isinstance(value.get('content'), list), 'mcp-channel-result-invalid')
        need(snapshot(host) == before, 'mcp-channel-state-changed')
    CHECKS.append('catalogue-helper-dual-envelope-read-only')


def install_preserved_legacy(host, feed, actor):
    from urllib.request import Request
    guide = 'A' * 90000
    before = snapshot(host)
    need(any(r['user_id'] == actor and r['revoked_ms'] is None
             for r in before[0]['sessions']), 'mcp-channel-fixture-failed')
    raw = budget.freeze({'enabled': False, 'guideKey': guide})
    need(len(raw) < 262144, 'mcp-channel-fixture-failed')
    req = Request(host.origin + '/api/v1/channels/' + feed['id'], data=raw,
                  method='PATCH', headers={'Origin': host.origin,
                  'X-DVR-CSRF': host.token, 'Content-Type': 'application/json'})
    with host.opener.open(req, timeout=20) as response:
        need(response.status == 200, 'mcp-channel-fixture-failed')
        raw_reply = response.read(1048577)
        need(len(raw_reply) <= 1048576, 'mcp-channel-fixture-failed')
        reply = json.loads(raw_reply)
    after = snapshot(host)
    native = host.rows('SELECT id,name,guide_key,suggested_guide_key,guide_override_state,'
                       'enabled,version FROM channels WHERE id=?', (feed['id'],))[0]
    need(type(reply) is dict and reply == native
         and native == {'id': feed['id'], 'name': feed['name'],
             'guide_key': guide, 'suggested_guide_key': feed['suggested_guide_key'],
             'guide_override_state': 'manual', 'enabled': 0, 'version': 2},
         'mcp-channel-fixture-failed')
    sessions = []
    for old in before[0]['sessions']:
        current = writes.row(after[0], 'sessions', old['id'])
        if old != current:
            need({k for k in old if old[k] != current[k]} == {'idle_expires_ms'}
                 and current['user_id'] == actor and current['revoked_ms'] is None
                 and old['idle_expires_ms'] <= current['idle_expires_ms']
                 <= current['absolute_expires_ms'], 'mcp-channel-state-changed')
            sessions.append(('sessions', current['id'],
                             {'idle_expires_ms': current['idle_expires_ms']}))
    need(len(sessions) <= 1, 'mcp-channel-state-changed')
    writes.assert_delta(before[0], after[0], [('channels', feed['id'], {
        'version': 2, 'guide_key': guide, 'guide_override_state': 'manual'})] + sessions)
    need(after[1:] == before[1:], 'mcp-channel-state-changed')
    CHECKS.append('legacy-preserve-receipt-authenticated-ui-install')
    return guide


async def protocol(host, key, actor, source, rows, source_version, case_name):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    params = StdioServerParameters(command=str(PYTHON),
        args=[str(SERVER), *support.arguments(host)], env=support.child_env(host))
    diagnostics = support.Diagnostics()
    logger = logging.getLogger('mcp.client.stdio')
    logger.addHandler(diagnostics)
    try:
        with (host.root / 'sdk-private.log').open('w', encoding='utf-8') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                    await asyncio.wait_for(session.initialize(), 15)
                    CHECKS.append(case_name + '-sdk-initialized')
                    schemas(await asyncio.wait_for(session.list_tools(), 15))
                    async def call(name, args, code=None):
                        answer = await asyncio.wait_for(session.call_tool(
                            name, args, read_timeout_seconds=20.0), 25)
                        private(answer.model_dump(by_alias=True, mode='json'), host, key)
                        need(answer.is_error is (code is not None)
                             and type(answer.structured_content) is dict,
                             'mcp-channel-result-invalid')
                        dto = answer.structured_content
                        if code is not None:
                            need(dto == {'code': code}, 'mcp-channel-result-invalid')
                        return dto
                    args = {ACTOR: actor, 'source_id': source, 'limit': 40}
                    if case_name == 'legacy-preserve-receipt':
                        feed = rows[0]
                        guide = install_preserved_legacy(host, feed, actor)
                        stable = snapshot(host)
                        command = {ACTOR: actor, 'feed_id': feed['id'],
                            'expected_feed_version': 2, 'expected_source_id': source,
                            'expected_source_version': source_version, 'enabled': False,
                            'guide_action': 'preserve', 'guide_key': None}
                        frozen = budget.freeze(command)
                        # Exactly one SDK command; inspect committed state before DTO assertions.
                        answer = await asyncio.wait_for(session.call_tool(
                            'update_channel', command, read_timeout_seconds=20.0), 25)
                        model = answer.model_dump(by_alias=True, mode='json')
                        private(model, host, key)
                        after = snapshot(host)
                        writes.assert_delta(stable[0], after[0], [
                            ('channels', feed['id'], {'version': 3})])
                        current = host.rows('SELECT * FROM channels WHERE id=?',
                                            (feed['id'],))[0]
                        need(current == dict(feed, version=3, guide_key=guide,
                                 guide_override_state='manual', enabled=0)
                             and after[1:] == stable[1:]
                             and budget.freeze(command) == frozen,
                             'mcp-channel-state-changed')
                        CHECKS.append('legacy-preserve-receipt-single-command-commit-readback')
                        expected = {'feedId': feed['id'], 'feedVersion': 3,
                            'sourceId': source, 'sourceVersion': source_version,
                            'enabled': False, 'guideKey': guide,
                            'guideOverrideState': 'manual'}
                        check(answer.is_error is False
                              and type(answer.structured_content) is dict
                              and answer.structured_content == expected
                              and type(answer.structured_content['feedVersion']) is int
                              and type(answer.structured_content['sourceVersion']) is int
                              and answer.structured_content['enabled'] is False
                              and len(budget.freeze(model)) <= 262144,
                              'mcp-channel-preserved-guide-receipt-fidelity')
                        return
                    if case_name == 'oversized-mapping':
                        # Independent authenticated UI setup, never a retry of unknown.
                        budget.install_legacy(host, rows, actor)
                        stable = snapshot(host)
                        await call('list_channels', dict(args, limit=1),
                                   'machine-channel-item-too-large')
                        check(snapshot(host) == stable, 'oversize-finite-refusal-read-only')
                        return
                    before = snapshot(host)
                    oracle = {r['id']: r for r in rows}
                    seen, cursors, cursor, first = [], set(), None, None
                    for unused in range(46):
                        page = await call('list_channels', dict(args, **(
                            {'cursor': cursor} if cursor is not None else {})))
                        need(set(page) == {'sourceId', 'sourceVersion', 'items', 'nextCursor'}
                             and page['sourceId'] == source
                             and type(page['sourceVersion']) is int
                             and page['sourceVersion'] == source_version
                             and type(page['items']) is list and 1 <= len(page['items']) <= 40,
                             'mcp-channel-result-invalid')
                        if first is None:
                            first = page
                        for item in page['items']:
                            budget.validate_item(item, oracle)
                            seen.append(item['id'])
                        cursor = page['nextCursor']
                        if cursor is None:
                            break
                        need(type(cursor) is str and 0 < len(cursor) <= 4096
                             and cursor not in cursors, 'mcp-channel-result-invalid')
                        cursors.add(cursor)  # Forward original opaque token unchanged.
                    need(cursor is None and seen == [r['id'] for r in rows]
                         and len(set(seen)) == 45 and len(cursors) > 0,
                         'mcp-channel-result-invalid')
                    default = await call('list_channels', {ACTOR: actor, 'source_id': source})
                    need(default == await call('list_channels', dict(args, search='', limit=20,
                                                                        cursor=None)),
                         'mcp-channel-result-invalid')
                    check(snapshot(host) == before, 'catalogue-budget-pages-read-only')
                    bridge(host, key, args, first)
                    feed = rows[0]
                    command = {ACTOR: actor, 'feed_id': feed['id'], 'expected_feed_version': 1,
                        'expected_source_id': source, 'expected_source_version': source_version,
                        'enabled': True, 'guide_action': 'set', 'guide_key': 'Guidé SDK'}
                    frozen = budget.freeze(command)
                    invalid = [{k: v for k, v in command.items() if k != field} for field in command]
                    invalid += [dict(command, **{field: value}) for field, value in (
                        ('enabled', 1), ('enabled', None), ('expected_feed_version', True),
                        ('expected_feed_version', 1.0), ('expected_feed_version', '1'),
                        ('expected_source_version', 0), ('expected_source_version', 2**63),
                        ('guide_action', None), ('guide_action', 'other'), ('guide_key', None),
                        ('guide_key', ''), ('guide_key', 'bad\x00key'), ('guide_key', 'Ω' * 2048),
                        ('feed_id', '../other'), ('extra', True))]
                    invalid += [dict(command, guide_action=a, guide_key='shared')
                                for a in ('preserve', 'clear')]
                    stable = snapshot(host)
                    for probe in invalid:
                        await call('update_channel', probe, 'invalid-arguments')
                    for probe in (dict(args, limit=True), dict(args, limit=41),
                                  dict(args, search=None), dict(args, extra=True),
                                  {'source_id': source}, {ACTOR: actor}):
                        await call('list_channels', probe, 'invalid-arguments')
                    check(snapshot(host) == stable, 'catalogue-invalid-arguments-preserve-state')
                    receipt = await call('update_channel', command)
                    need(receipt == {'feedId': feed['id'], 'feedVersion': 2, 'sourceId': source,
                        'sourceVersion': source_version, 'enabled': True, 'guideKey': 'Guidé SDK',
                        'guideOverrideState': 'manual'} and type(receipt['feedVersion']) is int
                        and type(receipt['sourceVersion']) is int and receipt['enabled'] is True,
                        'mcp-channel-result-invalid')
                    after = snapshot(host)
                    writes.assert_delta(stable[0], after[0], [('channels', feed['id'], {
                        'version': 2, 'enabled': 1, 'guide_key': 'Guidé SDK',
                        'guide_override_state': 'manual'})])
                    need(after[1:] == stable[1:], 'mcp-channel-state-changed')
                    await call('update_channel', command, 'channel-version-changed')
                    wrong = uuid.uuid4().hex
                    need(wrong not in {source, actor, *oracle}, 'mcp-channel-result-invalid')
                    await call('update_channel', dict(command, expected_feed_version=2,
                        expected_source_id=wrong), 'channel-source-changed')
                    await call('list_channels', dict(args, cursor=first['nextCursor']),
                               'machine-control-cursor-stale')
                    check(snapshot(host) == after and budget.freeze(command) == frozen,
                          'catalogue-explicit-cas-and-stale-refusals')
                    trigger = 'owned_sdk_channel_' + uuid.uuid4().hex
                    need(re.fullmatch('[A-Za-z0-9_-]{1,256}', feed['id']) is not None,
                         'mcp-channel-result-invalid')
                    sql(host, 'CREATE TRIGGER ' + trigger + ' BEFORE UPDATE ON channels '
                        "WHEN OLD.id='" + feed['id'] + "' BEGIN SELECT RAISE(ABORT,'owned-channel-fault'); END")
                    try:
                        unknown = dict(command, expected_feed_version=2, enabled=False,
                                       guide_action='preserve', guide_key=None)
                        original = budget.freeze(unknown)
                        stable = snapshot(host)
                        await call('update_channel', unknown, 'machine-command-outcome-unknown')
                        check(snapshot(host) == stable and budget.freeze(unknown) == original,
                              'catalogue-native-update-abort-unknown-unchanged-readback')
                        # No POST, version replacement or operational retry follows unknown.
                    finally:
                        sql(host, 'DROP TRIGGER ' + trigger)
    finally:
        logger.removeHandler(diagnostics)
        need(not diagnostics.failed, 'mcp-channel-diagnostic')


def exercise(host, case_name):
    login = {}
    original = host.request
    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup':
            login.update(username=args[0]['username'], password=args[0]['password'])
        return original(method, path, *args, **kwargs)
    host.request = capture
    try:
        base.exercise(host)
    finally:
        host.request = original
    need(set(login) == {'username', 'password'}, 'mcp-channel-fixture-failed')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted, key = credential.read_bytes(), auth.unprotect(credential)
    server, thread, hits, secrets = budget.metadata.Metadata(), None, None, None
    try:
        names, guide = budget.expanded_metadata(server)
        thread = threading.Thread(target=server.serve_forever,
                                  kwargs={'poll_interval': .1}, daemon=True)
        thread.start()
        core.stop(host.p)
        need(host.p.poll() is not None, 'mcp-channel-fixture-failed')
        core.memory_guard()
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        login.clear()
        users = host.rows('SELECT id FROM users')
        need(len(users) == 1, 'mcp-channel-fixture-failed')
        actor = users[0]['id']
        source = host.request('POST', '/sources', {'name': 'Owned SDK channel fixture',
            'enabled': True, 'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})['id']
        client = auth.Client(host.origin)
        csrf = client.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'mcp-channel-fixture-failed')
        client.csrf = auth.object_body(csrf)['csrfToken']
        version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        path = '/api/local-mcp/v1/control/providers/' + source + '/refresh'
        raw = budget.freeze({'expectedActorUserId': actor, 'expectedSourceVersion': version})
        proof = auth.request_proof(key, 'POST', path, raw)
        reply = client.rawsend('POST', path, raw, proof)
        auth.verify_response(reply, key, proof)
        need(reply[0] == 200 and not any(c.name == 'dvr_session' for c in client.jar),
             'mcp-channel-fixture-failed')
        recording.decode(reply)
        hits, secrets = server.counts(), auth.secret_files(host.state)
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'mcp-channel-fixture-failed')
        rows = host.rows('SELECT * FROM channels WHERE source_id=? ORDER BY id COLLATE BINARY', (source,))
        need(len(rows) == 45 and sorted(r['name'] for r in rows) == sorted(names)
             and all(r['version'] == 1 and r['enabled'] == 0 and r['guide_key'] == guide
                     and r['suggested_guide_key'] == guide for r in rows),
             'mcp-channel-fixture-failed')
        airings = host.rows('SELECT start_ms FROM guide_airings WHERE current=1')
        need(airings and all(r['start_ms'] > int(time.time() * 1000) + 5 * 3600000
                             for r in airings), 'mcp-channel-fixture-failed')
        sv = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        asyncio.run(asyncio.wait_for(protocol(host, key, actor, source, rows, sv, case_name), 240))
    finally:
        login.clear()
        core.stop(host.p)
        need(host.p is None or host.p.poll() is not None, 'mcp-channel-fixture-failed')
        if thread is not None:
            server.shutdown()
        server.server_close()
        if thread is not None:
            thread.join(timeout=5)
            need(not thread.is_alive(), 'mcp-channel-fixture-failed')
        counts = server.counts()
        need(counts['stream'] == counts['other'] == 0 and (hits is None or counts == hits),
             'mcp-channel-fixture-failed')
        need(credential.read_bytes() == encrypted and
             (secrets is None or auth.secret_files(host.state) == secrets)
             and not host.media.exists(), 'mcp-channel-state-changed')
        for table in ('jobs', 'recordings', 'ingest_leases'):
            need(host.rows('SELECT COUNT(*) n FROM ' + table)[0]['n'] == 0,
                 'mcp-channel-state-changed')
        for path in host.root.glob('*private.*'):
            raw = path.read_bytes()
            need(len(raw) <= 262144 and key not in raw and key.hex().encode() not in raw,
                 'mcp-channel-diagnostic')
        key = None


def failure(error):
    if isinstance(error, AssertionError) and str(error) in FAILURES:
        return 'insufficient-available-memory' if str(error) == 'available-memory-must-exceed-3GiB' else str(error)
    if isinstance(error, BaseExceptionGroup):
        labels = [failure(child) for child in error.exceptions]
        if 'mcp-channel-tools-missing' in labels:
            return 'mcp-channel-tools-missing'
        return next((s for s in labels if s != 'mcp-channel-fixture-failed'), 'mcp-channel-fixture-failed')
    return 'mcp-channel-fixture-failed'


def main():
    result = {'passed': False, 'cases': [], 'checkNames': CHECKS, 'cleanupVerified': False}
    cleanup = True
    try:
        need(os.name == 'nt' and len(sys.argv) == 2
             and Path(sys.executable).resolve() == PYTHON.resolve()
             and importlib.metadata.version('mcp') == '2.3.0', 'mcp-channel-fixture-failed')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'mcp-channel-fixture-failed')
        for path in (PYTHON, SERVER, BRIDGE, core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'mcp-channel-fixture-failed')
        for case_name in ('catalogue-and-control', 'oversized-mapping',
                          'legacy-preserve-receipt'):
            root = host = None
            output = {'case': case_name, 'passed': False, 'cleanupVerified': False}
            result['cases'].append(output)
            try:
                core.memory_guard()
                root = core.beneath(Path(tempfile.mkdtemp(prefix='channel-stdio-', dir=core.SCRATCH)), core.SCRATCH)
                env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
                env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                           DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
                host = core.Host(artifact, root, env)
                exercise(host, case_name)
                output['passed'] = True
            except Exception as error:
                output['failure'] = failure(error)
            finally:
                try:
                    if host is not None:
                        need(host.p is None or isinstance(host.p, subprocess.Popen), 'mcp-channel-fixture-failed')
                        core.stop(host.p)
                        need(host.p is None or host.p.poll() is not None, 'mcp-channel-fixture-failed')
                        for log in host.logs:
                            log.close()
                    if root is not None:
                        need(root.resolve() != core.SCRATCH.resolve(), 'mcp-channel-fixture-failed')
                        shutil.rmtree(core.beneath(root, core.SCRATCH))
                    output['cleanupVerified'] = root is None or not root.exists()
                except Exception:
                    cleanup = False
                    output.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
            if output.get('failure') == 'mcp-channel-tools-missing':
                break
        result['passed'] = len(result['cases']) == 3 and all(
            c['passed'] and c['cleanupVerified'] for c in result['cases'])
        if not result['passed']:
            result['failure'] = next((c.get('failure', 'mcp-channel-fixture-failed')
                for c in result['cases'] if not c['passed']), 'mcp-channel-fixture-failed')
    except Exception as error:
        result['failure'] = failure(error)
    result['cleanupVerified'] = cleanup and all(c['cleanupVerified'] for c in result['cases'])
    result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
