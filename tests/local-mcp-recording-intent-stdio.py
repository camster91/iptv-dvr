"""Actual pinned SDK recording intent tracer on private native Windows fixtures.

Initially RED at initialized list_tools: mcp-recording-tools-missing.
The owned BEFORE INSERT fault is not a transport or COMMIT acknowledgement fault.
Parent owns execution; no operational retry follows an unknown outcome.
"""
from __future__ import annotations

import asyncio
import importlib.metadata
import importlib.util
import json
import logging
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import uuid


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


fault = load('intent_stdio_fault', 'local-mcp-recording-intent-fault-http.py')
support = load('intent_stdio_support', 'local-mcp-control-stdio.py')
positive = fault.positive
fixture, auth, core, writes, need = fault.fixture, fault.auth, fault.core, fault.writes, fault.need
PYTHON, SERVER, BRIDGE = support.PYTHON, support.SERVER, support.BRIDGE
ACTOR = 'expected_actor_user_id'
MAP = {
    ACTOR: 'expectedActorUserId', 'airing_id': 'airingId', 'feed_id': 'feedId',
    'pre_padding_seconds': 'prePaddingSeconds', 'post_padding_seconds': 'postPaddingSeconds',
    'activate_feed': 'activateFeed',
    'acknowledge_unverified_compatibility': 'acknowledgeUnverifiedCompatibility',
    'acknowledge_late_start': 'acknowledgeLateStart', 'client_intent_key': 'clientIntentKey',
    'expected_catalogue_version': 'expectedCatalogueVersion',
    'expected_settings_version': 'expectedSettingsVersion',
}
SELECTION = set(MAP) - {'client_intent_key', 'expected_catalogue_version', 'expected_settings_version'}
FIELDS = {'recording_readiness': SELECTION, 'commit_recording_intent': set(MAP),
          'get_recording_intent': {ACTOR, 'client_intent_key'}}
CHECKS = []
SAFE_FAILURES = {'mcp-recording-tools-missing', 'mcp-recording-schema-invalid',
    'mcp-recording-hints-invalid', 'mcp-recording-sdk-diagnostic', 'mcp-storage-blocker-fidelity',
    'mcp-recording-result-invalid', 'mcp-recording-acceptance-failed',
    'available-memory-must-exceed-3GiB'}


def check(condition, label):
    need(condition, label)
    CHECKS.append(label)


def snapshot(host):
    return (writes.database(host), fixture.inventory(host), auth.secret_files(host.state),
            auth.secret_files(host.state, 'local-mcp'))


def private(value, host, key):
    # Existing walker examines decoded strings as well as encoded JSON, so Windows
    # backslash escaping and tuple-to-JSON conversion cannot hide private paths.
    support.private(value, host, key)
    raw = json.dumps(value, ensure_ascii=False, allow_nan=False)
    need(len(raw.encode('utf-8')) <= 262144, 'mcp-recording-result-invalid')
    def walk(item):
        if isinstance(item, dict):
            for child in item.values():
                walk(child)
        elif isinstance(item, (list, tuple)):
            for child in item:
                walk(child)
        elif isinstance(item, str):
            need(not any(s in item.lower() for s in (
                'http://', 'https://', 'owned recording fault fixture', 'credential.dpapi',
                str(host.root).lower())), 'mcp-recording-result-invalid')
    walk(value)


def validate_tools(listed):
    tools = {tool.name: tool for tool in listed.tools}
    # This gate deliberately precedes all new-tool invocations and schema checks.
    check(set(FIELDS) <= set(tools), 'mcp-recording-tools-missing')
    need(len(tools) == len(listed.tools), 'mcp-recording-schema-invalid')
    for name, fields in FIELDS.items():
        schema = tools[name].input_schema
        props = schema.get('properties', {})
        required = schema.get('required', [])
        need(schema.get('type') == 'object' and set(props) == fields
             and len(required) == len(fields) and set(required) == fields
             and schema.get('additionalProperties') is False, 'mcp-recording-schema-invalid')
        for field in fields:
            expected = ('boolean' if field in {'activate_feed',
                'acknowledge_unverified_compatibility', 'acknowledge_late_start'} else
                'integer' if field.endswith('_seconds') or field == 'expected_settings_version'
                else 'string')
            need(props[field].get('type') == expected and 'default' not in props[field],
                 'mcp-recording-schema-invalid')
        hint = tools[name].annotations
        mutation = name == 'commit_recording_intent'
        # Commit schedules capture which can access a provider, immediately or later.
        # Durable exact-key/body replay makes commit idempotent, not harmless.
        need(hint is not None and hint.read_only_hint is (not mutation)
             and hint.destructive_hint is mutation and hint.open_world_hint is mutation
             and hint.idempotent_hint is True, 'mcp-recording-hints-invalid')
    CHECKS.append('mcp-recording-strict-schemas-and-hints')


def bridge(host, key, args, expected):
    before = snapshot(host)
    with (host.root / 'bridge-private.out').open('w+b') as out, \
            (host.root / 'bridge-private.log').open('w+b') as err:
        process = subprocess.Popen([str(PYTHON), str(BRIDGE), *support.arguments(host)],
            stdin=subprocess.PIPE, stdout=out, stderr=err, env=support.child_env(host))
        try:
            process.communicate(positive.freeze({'tool': 'get_recording_intent',
                                                'arguments': args}), timeout=50)
        finally:
            if process.poll() is None:
                core.stop(process)
            need(process.poll() is not None, 'mcp-recording-result-invalid')
        out.seek(0)
        err.seek(0)
        raw, diagnostics = out.read(262145), err.read(262145)
        need(process.returncode == 0 and diagnostics == b'' and len(raw) <= 262144,
             'mcp-recording-result-invalid')
        value = positive.decode((200, '', raw, []))
        private(value, host, key)
        need(value.get('isError') is False and value.get('structuredContent') == expected
             and isinstance(value.get('content'), list), 'mcp-recording-result-invalid')
    check(snapshot(host) == before, 'bridge-original-key-receipt-preserves-state')
    # Root process termination is not proof that every SDK descendant PID exited.


async def protocol(host, key, intent, airing, unknown, output, request):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    frozen = dict(intent)
    original = positive.freeze(frozen)
    args = {field: frozen[target] for field, target in MAP.items()}
    frozen_args = positive.freeze(args)
    receipt_args = {ACTOR: frozen['expectedActorUserId'],
                    'client_intent_key': frozen['clientIntentKey']}
    need(str(uuid.UUID(frozen['clientIntentKey'])) == frozen['clientIntentKey'],
         'mcp-recording-result-invalid')
    params = StdioServerParameters(command=str(PYTHON),
        args=[str(SERVER), *support.arguments(host)], env=support.child_env(host))
    logger = logging.getLogger('mcp.client.stdio')
    diagnostics = support.Diagnostics()
    logger.addHandler(diagnostics)
    try:
        with (host.root / 'sdk-private.log').open('w', encoding='utf-8') as log:
            async with stdio_client(params, errlog=log) as (read, write):
                async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                    await asyncio.wait_for(session.initialize(), 15)
                    CHECKS.append('mcp-recording-actual-sdk-initialized')
                    validate_tools(await asyncio.wait_for(session.list_tools(), 15))
                    async def call(name, values, error=False, expected=None, label='mcp-recording-result-invalid'):
                        answer = await asyncio.wait_for(session.call_tool(
                            name, values, read_timeout_seconds=20.0), 25)
                        private(answer.model_dump(by_alias=True, mode='json'), host, key)
                        dto = answer.structured_content
                        need(type(dto) is dict and answer.is_error is error, label)
                        if expected is not None:
                            need(dto == expected, label)
                        return dto
                    before = snapshot(host)
                    caps = await call('control_capabilities', {})
                    need(caps.get('scope') == 'full'
                         and caps.get('actorUserId') == frozen['expectedActorUserId'],
                         'mcp-recording-result-invalid')
                    if not unknown:
                        from urllib.parse import urlencode
                        policy = host.rows('SELECT storage_approved,version FROM settings WHERE id=1')[0]
                        positive.mutate(host, 'UPDATE settings SET storage_approved=0,version=version+1 WHERE id=?', (1,))
                        try:
                            query = {'expectedActorUserId': frozen['expectedActorUserId']}
                            for source, target in MAP.items():
                                if source not in SELECTION or source == ACTOR:
                                    continue
                                value = args[source]
                                query[target] = str(value).lower() if type(value) is bool else str(value)
                            response = request('GET', positive.PREFIX + 'recording-readiness?' + urlencode(query))
                            need(response[0] == 200, 'mcp-storage-blocker-fidelity')
                            expected_blocked = positive.decode(response)
                            need(expected_blocked['confirmationAllowed'] is False
                                 and 'storage-policy-not-configured' in expected_blocked['blockers'],
                                 'mcp-storage-blocker-fidelity')
                            stable_blocked = snapshot(host)
                            await call('recording_readiness', {k: args[k] for k in SELECTION},
                                       expected=expected_blocked, label='mcp-storage-blocker-fidelity')
                            check(snapshot(host) == stable_blocked, 'mcp-storage-blocker-read-only')
                        finally:
                            # Private fixture restoration only, not operational policy/version repair.
                            positive.mutate(host, 'UPDATE settings SET storage_approved=?,version=? WHERE id=1',
                                            (policy['storage_approved'], policy['version']))
                    review = await call('recording_readiness', {k: args[k] for k in SELECTION})
                    need(set(review) == positive.REVIEW and review == {
                        'airingId': frozen['airingId'], 'feedId': frozen['feedId'],
                        'confirmationAllowed': True, 'blockers': [], 'activationRequired': True,
                        'compatibility': 'unverified', 'lateStart': False,
                        'catalogueVersion': frozen['expectedCatalogueVersion'],
                        'settingsVersion': frozen['expectedSettingsVersion']},
                        'mcp-recording-result-invalid')
                    check(snapshot(host) == before, 'mcp-recording-readiness-preserves-state')
                    if unknown:
                        fault.sql(host, 'CREATE TRIGGER ' + fault.TRIGGER +
                            ' BEFORE INSERT ON recording_intents '
                            "WHEN NEW.client_key='" + frozen['clientIntentKey'] +
                            "' AND NEW.state='committed' BEGIN SELECT RAISE(ABORT,'owned-intent-fault'); END")
                        try:
                            stable = snapshot(host)
                            expected = {'type': 'about:blank', 'code': 'recording-intent-unavailable',
                                'title': 'recording-intent-unavailable', 'status': 409,
                                'clientIntentKey': frozen['clientIntentKey'], 'state': 'unknown',
                                'reconciliationRequired': True}
                            await call('commit_recording_intent', args, True, expected)
                            output.update(blockedUnknown=True, reconciliationRequired=True)
                            missing = {'type': 'about:blank', 'code': 'recording-intent-not-found',
                                       'title': 'recording-intent-not-found', 'status': 404}
                            await call('get_recording_intent', receipt_args, True, missing)
                            check(snapshot(host) == stable, 'mcp-native-before-insert-unknown-rolled-back')
                            output['originalKeyReceiptMissing'] = True
                        finally:
                            fault.sql(host, 'DROP TRIGGER ' + fault.TRIGGER)
                        return None
                    refused_args = dict(args, client_intent_key=str(uuid.uuid4()),
                        expected_settings_version=args['expected_settings_version'] + 1)
                    refused_raw = positive.freeze(refused_args)
                    refused = {'type': 'about:blank', 'code': 'recording-review-stale',
                        'title': 'recording-review-stale', 'status': 409,
                        'clientIntentKey': refused_args['client_intent_key'], 'state': 'refused'}
                    await call('commit_recording_intent', refused_args, True, refused)
                    after = snapshot(host)
                    db0, db1 = before[0], after[0]
                    added = [r for r in db1['recording_intents'] if r not in db0['recording_intents']]
                    need(all(db1[t] == db0[t] for t in db0 if t != 'recording_intents')
                         and len(added) == 1 and len(db1['recording_intents']) == 1
                         and added[0]['saved_status'] == 409 and added[0]['state'] == 'refused'
                         and json.loads(added[0]['saved_payload']) == refused
                         and after[1:] == before[1:], 'mcp-recording-result-invalid')
                    await call('get_recording_intent', {ACTOR: args[ACTOR],
                        'client_intent_key': refused_args['client_intent_key']}, False, refused)
                    await call('commit_recording_intent', refused_args, True, refused)
                    need(positive.freeze(refused_args) == refused_raw and snapshot(host) == after,
                         'mcp-recording-result-invalid')
                    CHECKS.append('mcp-durable-refusal-full-core-read-and-replay')
                    committed = await call('commit_recording_intent', args)
                    need(set(committed) == positive.COMMITTED
                         and committed['clientIntentKey'] == frozen['clientIntentKey']
                         and committed['state'] == 'committed' and committed['feedId'] == frozen['feedId']
                         and committed['resultCode'] == 'scheduled-with-unverified-compatibility'
                         and all(isinstance(committed[n], str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', committed[n])
                                 for n in ('jobId', 'recordingId', 'programmeId')), 'mcp-recording-result-invalid')
                    current = writes.database(host)
                    need(len(current['jobs']) == len(current['recordings']) == 1
                         and len(current['recording_intents']) == 2, 'mcp-recording-result-invalid')
                    job, rec = current['jobs'][0], current['recordings'][0]
                    receipts = [r for r in current['recording_intents'] if r['client_key'] == frozen['clientIntentKey']]
                    need(job['id'] == committed['jobId'] and job['recording_id'] == rec['id'] == committed['recordingId']
                         and job['programme_id'] == committed['programmeId'] and job['channel_id'] == frozen['feedId']
                         and job['state'] == 'scheduled' and job['start_ms'] == airing['start_ms'] - 60000
                         and job['end_ms'] == airing['end_ms'] + 120000 and rec['job_id'] == job['id']
                         and rec['status'] == 'growing' and rec['capture_phase'] == 'scheduled'
                         and rec['started_ms'] is None and rec['has_media'] == 0
                         and len(receipts) == 1 and receipts[0]['user_id'] == frozen['expectedActorUserId']
                         and receipts[0]['state'] == 'committed' and receipts[0]['saved_status'] == 201
                         and receipts[0]['job_id'] == job['id']
                         and json.loads(receipts[0]['saved_payload']) == committed, 'mcp-recording-result-invalid')
                    stable = snapshot(host)
                    await call('get_recording_intent', receipt_args, False, committed)
                    await call('commit_recording_intent', args, False, committed)
                    await call('commit_recording_intent', dict(args, post_padding_seconds=121), True,
                        {'type': 'about:blank', 'code': 'recording-intent-body-conflict',
                         'title': 'recording-intent-body-conflict', 'status': 409})
                    check(snapshot(host) == stable and positive.freeze(args) == frozen_args
                          and positive.freeze(intent) == original, 'mcp-frozen-commit-read-replay-conflict')
                    return receipt_args, committed
    finally:
        logger.removeHandler(diagnostics)
        need(not diagnostics.failed, 'mcp-recording-sdk-diagnostic')
        for path in host.root.glob('*private.*'):
            need(path.stat().st_size <= 262144, 'mcp-recording-result-invalid')
            raw = path.read_bytes()
            need(key not in raw and key.hex().encode() not in raw, 'mcp-recording-result-invalid')


def failure(error):
    if isinstance(error, AssertionError) and str(error) in SAFE_FAILURES:
        return str(error)
    if isinstance(error, BaseExceptionGroup):
        labels = [failure(child) for child in error.exceptions]
        if 'mcp-recording-tools-missing' in labels:
            return 'mcp-recording-tools-missing'
        return next((label for label in labels if label != 'mcp-recording-acceptance-failed'),
                    'mcp-recording-acceptance-failed')
    return 'mcp-recording-acceptance-failed'


def main():
    result = {'passed': False, 'checkNames': CHECKS, 'count': 0,
              'cleanupVerified': False, 'cases': []}
    roots, hosts = [], []
    try:
        need(os.name == 'nt' and len(sys.argv) == 2, 'mcp-recording-acceptance-failed')
        need(Path(sys.executable).resolve() == PYTHON.resolve()
             and importlib.metadata.version('mcp') == '2.3.0', 'mcp-recording-acceptance-failed')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'mcp-recording-acceptance-failed')
        for path in (PYTHON, SERVER, BRIDGE, core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'mcp-recording-acceptance-failed')
        for unknown in (False, True):
            output = {'case': 'native-before-insert-unknown' if unknown else 'success', 'passed': False}
            result['cases'].append(output)
            try:
                core.memory_guard()
                root = core.beneath(Path(tempfile.mkdtemp(prefix='intent-stdio-', dir=core.SCRATCH)), core.SCRATCH)
                roots.append(root)
                env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
                env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                           DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
                host = core.Host(artifact, root, env)
                hosts.append(host)
                with fault.ready(host) as (request, _, key, intent, _, airing):
                    recovered = asyncio.run(asyncio.wait_for(protocol(host, key, intent, airing, unknown, output, request), 180))
                    if recovered is not None:
                        bridge(host, key, *recovered)
                output['passed'] = True
            except Exception as error:
                output['failure'] = failure(error)
                if output['failure'] == 'mcp-recording-tools-missing':
                    break
        result['passed'] = len(result['cases']) == 2 and all(c['passed'] for c in result['cases'])
        if not result['passed']:
            result['failure'] = next(c['failure'] for c in result['cases'] if not c['passed'])
    except Exception as error:
        result['failure'] = failure(error)
    finally:
        failed = False
        for host in hosts:
            try:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            except Exception:
                failed = True
        for root in roots:
            try:
                need(root.resolve() != core.SCRATCH.resolve(), 'cleanup-root-invalid')
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            except Exception:
                failed = True
        result['cleanupVerified'] = not failed and all(not root.exists() for root in roots)
        if not result['cleanupVerified']:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
