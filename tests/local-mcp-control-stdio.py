"""Official SDK full-control tracer on an owned native Windows fixture.
Parent owns execution. No providers, capture, deployment, or automatic retries.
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
import time

SPEC = importlib.util.spec_from_file_location(
    'stdio_control_writes', Path(__file__).with_name('local-mcp-control-writes-http.py'))
assert SPEC is not None and SPEC.loader is not None
writes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(writes)
fixture, base, auth, core, need = (writes.fixture, writes.base, writes.auth,
                                  writes.core, writes.need)
PYTHON = core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe'
SERVER = core.REPO / 'tools/dvr-mcp/server.py'
BRIDGE = core.REPO / 'tools/dvr-mcp/call.py'
CHECKS = []
ACTOR = 'expected_actor_user_id'
READS = {'control_capabilities', 'health', 'settings', 'list_jobs', 'list_recordings'}
FIELDS = {
    'control_capabilities': set(), 'health': {ACTOR}, 'settings': {ACTOR},
    'list_jobs': {ACTOR, 'limit', 'cursor'},
    'list_recordings': {ACTOR, 'limit', 'cursor'},
    'set_recording_keep': {ACTOR, 'recording_id', 'expected_recording_version', 'keep'},
    'cancel_job': {ACTOR, 'job_id', 'expected_job_version', 'expected_recording_version'},
    'approve_storage': {ACTOR, 'expected_settings_version', 'expected_storage_root',
        'free_space_reserve_bytes', 'quota_bytes', 'approve_storage_root',
        'approve_storage_policy'},
}
METADATA = {'status', 'providers', 'find_shows', 'list_airings', 'list_feeds', 'refresh_guide'}


def check(condition, label):
    need(condition, label)
    CHECKS.append(label)


class Diagnostics(logging.Handler):
    def __init__(self):
        super().__init__(logging.WARNING)
        self.failed = False

    def emit(self, record):
        self.failed = True


def private(value, host, key, allow_root=False):
    raw = json.dumps(value, ensure_ascii=False, allow_nan=False).encode('utf-8')
    need(len(raw) <= 262144, 'mcp-result-too-large')
    forbidden = [key, key.hex().encode(), host.origin.encode(),
                 str(host.state).encode(), str(host.db).encode()]
    if not allow_root:
        forbidden.append(str(host.media).encode())
    need(not any(item in raw for item in forbidden), 'mcp-private-value-disclosed')
    def walk(item):
        if isinstance(item, dict):
            for name, child in item.items():
                normalized = name.replace('_', '').lower()
                # Exact boolean presence flag from provider receipts; it carries no secret material.
                if name in ('needsSecretProvisioning', 'needs_secret_provisioning'):
                    need(type(child) is bool, 'mcp-private-field-disclosed')
                    continue
                need(not any(word in normalized for word in (
                    'secret', 'password', 'token', 'hmac', 'fingerprint',
                    'digest', 'streamref', 'playlistref', 'epgref',
                    'episodekey', 'identityalias', 'url')),
                    'mcp-private-field-disclosed')
                walk(child)
        elif isinstance(item, list):
            for child in item:
                walk(child)
        elif isinstance(item, str):
            need('db:' not in item, 'mcp-private-value-disclosed')
            blocked = [host.origin, str(host.state), str(host.db)]
            if not allow_root:
                blocked.append(str(host.media))
            need(not any(value in item for value in blocked), 'mcp-private-value-disclosed')
    walk(value)


def child_env(host):
    env = {k: v for k, v in core.child_env().items()
           if not k.lower().startswith(('dvr', 'python'))}
    env.update(TEMP=str(host.root), TMP=str(host.root), TMPDIR=str(host.root),
               PYTHONNOUSERSITE='1', PYTHONUNBUFFERED='1')
    return env


def arguments(host):
    return ['--scope', 'full', '--base-url', host.origin,
            '--state-root', str(host.state)]


def validate_tools(listed):
    tools = {t.name: t for t in listed.tools}
    check(len(tools) == len(listed.tools) and
          METADATA | set(FIELDS) <= set(tools), 'mcp-full-tool-minimum')
    for name, fields in FIELDS.items():
        tool = tools[name]
        schema = tool.input_schema
        props = schema.get('properties', {})
        required = fields - ({'limit', 'cursor'} if name.startswith('list_') else set())
        need(schema.get('type') == 'object' and set(props) == fields
             and set(schema.get('required', [])) == required
             and schema.get('additionalProperties') is False,
             'mcp-full-schema-invalid')
        for field in required:
            need('default' not in props[field], 'mcp-required-default-invalid')
            expected = ('boolean' if field in ('keep', 'approve_storage_root',
                        'approve_storage_policy') else 'integer' if
                        field.endswith('_version') or field.endswith('_bytes') else 'string')
            need(props[field].get('type') == expected, 'mcp-full-schema-type-invalid')
        if 'limit' in fields:
            need(props['limit'].get('type') == 'integer'
                 and props['limit'].get('minimum') == 1
                 and props['limit'].get('maximum') == 40
                 and props['cursor'].get('type') == 'string',
                 'mcp-pagination-schema-invalid')
        hint = tool.annotations
        need(hint is not None and hint.read_only_hint is (name in READS)
             and hint.destructive_hint is (name not in READS)
             and hint.open_world_hint is False, 'mcp-full-annotations-invalid')
    hint = tools['refresh_guide'].annotations
    check(hint is not None and hint.read_only_hint is False
          and hint.destructive_hint is True and hint.open_world_hint is True
          and hint.idempotent_hint is False, 'mcp-refresh-hints')


async def protocol(host, actor, key):
    from mcp import ClientSession
    from mcp.client.stdio import StdioServerParameters, stdio_client
    params = StdioServerParameters(command=str(PYTHON),
        args=[str(SERVER), *arguments(host)], env=child_env(host))
    diagnostics = Diagnostics()
    logger = logging.getLogger('mcp.client.stdio')
    logger.addHandler(diagnostics)
    initialized = False
    try:
        with (host.root / 'sdk-private.log').open('w', encoding='utf-8') as log:
            try:
                async with stdio_client(params, errlog=log) as (read, write):
                    async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                        await asyncio.wait_for(session.initialize(), 15)
                        initialized = True
                        check(True, 'mcp-full-initialized')
                        validate_tools(await asyncio.wait_for(session.list_tools(), 15))

                        async def call(name, args, error=None, allow_root=False):
                            answer = await asyncio.wait_for(session.call_tool(
                                name, args, read_timeout_seconds=20.0), 25)
                            dumped = answer.model_dump(by_alias=True, mode='json')
                            private(dumped, host, key, allow_root)
                            dto = answer.structured_content
                            need(type(dto) is dict, 'mcp-structured-result-required')
                            need(answer.is_error is (error is not None), 'mcp-result-error-invalid')
                            if error is not None:
                                need(dto == {'code': error}, 'mcp-error-fidelity-invalid')
                            return dto

                        before = writes.database(host)
                        encrypted = (host.state / 'local-mcp/credential.dpapi').read_bytes()
                        caps = await call('control_capabilities', {})
                        check(caps.get('scope') == 'full' and caps.get('actorUserId') == actor,
                              'mcp-frozen-actor-capabilities')
                        omitted = await session.call_tool('control_capabilities')
                        need(omitted.is_error is False and omitted.structured_content == caps,
                             'mcp-omitted-empty-arguments')
                        await call('cancel_job', {ACTOR: actor, 'job_id': 'missing-private-job',
                            'expected_job_version': 1, 'expected_recording_version': 1}, 'job-not-found')
                        await call('set_recording_keep', {ACTOR: actor,
                            'recording_id': 'missing-private-recording',
                            'expected_recording_version': 1, 'keep': True}, 'recording-not-found')
                        await call('health', {ACTOR: actor})
                        settings = await call('settings', {ACTOR: actor}, allow_root=True)
                        for name in ('list_jobs', 'list_recordings'):
                            dto = await call(name, {ACTOR: actor, 'limit': 1})
                            need(type(dto.get('items')) is list and len(dto['items']) == 1,
                                 'mcp-page-invalid')
                            cursor = dto.get('nextCursor')
                            need(type(cursor) is str and cursor, 'mcp-page-cursor-required')
                            await call(name, {ACTOR: actor, 'limit': 1, 'cursor': cursor})
                        check(writes.database(host) == before and not host.media.exists()
                              and (host.state / 'local-mcp/credential.dpapi').read_bytes() == encrypted,
                              'mcp-reads-preserve-state')

                        # Prepare only after MCP is alive. Match the native producer shape.
                        future = int(time.time() * 1000) + 3600000
                        with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
                            with db:
                                db.execute("UPDATE jobs SET state='scheduled',start_ms=?,end_ms=?,version=version+1 WHERE id=?",
                                           (future, future + 3600000, 'guard-job-001'))
                                db.execute("UPDATE recordings SET status='growing',capture_phase='scheduled',started_ms=NULL,finished_ms=NULL,version=version+1 WHERE id=?",
                                           ('guard-recording-001',))
                        rec = 'guard-recording-000'
                        valid = {ACTOR: actor, 'recording_id': rec,
                                 'expected_recording_version': 1, 'keep': True}
                        baseline = writes.database(host)
                        invalid = [dict(valid, keep=1), dict(valid, extra='private-invalid-marker')]
                        invalid += [{k: v for k, v in valid.items() if k != field} for field in valid]
                        invalid += [dict(valid, expected_recording_version=True)]
                        for probe in invalid:
                            await call('set_recording_keep', probe, 'invalid-arguments')
                        # Wrong actor is well-typed and must fail closed at the backend.
                        wrong = dict(valid, **{ACTOR: 'private-other-actor'})
                        answer = await asyncio.wait_for(session.call_tool('set_recording_keep', wrong), 25)
                        private(answer.model_dump(by_alias=True, mode='json'), host, key)
                        need(answer.is_error is True and type(answer.structured_content) is dict
                             and re.fullmatch('[a-z0-9-]{1,80}', answer.structured_content.get('code', '')),
                             'mcp-wrong-actor-error-invalid')
                        check(writes.database(host) == baseline, 'mcp-invalid-writes-preserve-state')
                        dto = await call('set_recording_keep', valid)
                        need(dto == {'recordingId': rec, 'recordingVersion': 2, 'keep': True},
                             'mcp-keep-receipt-invalid')
                        writes.assert_delta(baseline, writes.database(host),
                            [('recordings', rec, {'version': 2, 'keep_flag': 1})])
                        stable = writes.database(host)
                        await call('set_recording_keep', valid, 'recording-version-changed')
                        check(writes.database(host) == stable, 'mcp-keep-replay-conflict')

                        job, recording = 'guard-job-001', 'guard-recording-001'
                        jv = writes.row(stable, 'jobs', job)['version']
                        rv = writes.row(stable, 'recordings', recording)['version']
                        dto = await call('cancel_job', {ACTOR: actor, 'job_id': job,
                            'expected_job_version': jv, 'expected_recording_version': rv})
                        after = writes.database(host)
                        jr, rr = writes.row(after, 'jobs', job), writes.row(after, 'recordings', recording)
                        check(dto.get('jobId') == job and dto.get('recordingId') == recording
                              and dto.get('state') == jr['state'] == rr['status'] == 'cancelled'
                              and type(dto.get('jobVersion')) is int and dto['jobVersion'] == jr['version'] == jv + 1
                              and type(dto.get('recordingVersion')) is int
                              and dto['recordingVersion'] == rr['version'] == rv + 1,
                              'mcp-scheduled-cancel-receipt')
                        literal, version = settings.get('storageRoot'), settings.get('version')
                        need(type(literal) is str and core.beneath(Path(literal), host.root) == host.media
                             and type(version) is int and version > 0, 'mcp-storage-settings-invalid')
                        request = {ACTOR: actor, 'expected_settings_version': version,
                            'expected_storage_root': literal, 'free_space_reserve_bytes': 1048576,
                            'quota_bytes': 1073741824, 'approve_storage_root': True,
                            'approve_storage_policy': True}
                        dto = await call('approve_storage', request, allow_root=True)
                        current = writes.row(writes.database(host), 'settings', 1)
                        check(dto.get('settingsVersion') == current['version'] == version + 1
                              and dto.get('storageRoot') == literal
                              and dto.get('storageRootApproved') is True
                              and dto.get('storagePolicyApproved') is True
                              and dto.get('freeSpaceReserveBytes') == current['reserve_bytes'] == 1048576
                              and dto.get('quotaBytes') == current['quota_bytes'] == 1073741824
                              and current['storage_approved'] == 1 and current['retention_enabled'] == 0
                              and all(current[k] for k in ('root_volume', 'root_file_id'))
                              and host.media.is_dir() and not any(host.media.iterdir()),
                              'mcp-native-storage-approved')
                        stable = writes.database(host)
                        # Exact backend conflict code is compared through signed HTTP.
                        payload = {'expectedActorUserId': actor, 'expectedSettingsVersion': version,
                            'expectedStorageRoot': literal, 'freeSpaceReserveBytes': 1048576,
                            'quotaBytes': 1073741824, 'approveStorageRoot': True, 'approveStoragePolicy': True}
                        client = auth.Client(host.origin)
                        csrf = client.send('GET', '/api/v1/csrf')
                        client.csrf = auth.object_body(csrf)['csrfToken']
                        response = writes.signed_post(client, fixture.PREFIX + 'settings/storage', key,
                            json.dumps(payload, separators=(',', ':')).encode())
                        need(response[0] == 409, 'storage-comparison-conflict-required')
                        code = fixture.error_body(response).get('code')
                        need(type(code) is str and re.fullmatch('[a-z0-9-]{1,80}', code),
                             'storage-comparison-code-invalid')
                        await call('approve_storage', request, code, allow_root=True)
                        check(writes.database(host) == stable, 'mcp-storage-replay-conflict')
                        return caps
            except Exception:
                if not initialized:
                    raise AssertionError('mcp-full-scope-unavailable') from None
                raise
    finally:
        logger.removeHandler(diagnostics)
        if initialized:
            need(not diagnostics.failed, 'mcp-sdk-transport-diagnostic')


def bridge(host, actor, key, caps):
    need(BRIDGE.is_file(), 'mcp-bridge-helper-missing')
    before = writes.database(host)
    def run(request):
        with (host.root / 'bridge-private.out').open('w+b') as out, \
             (host.root / 'bridge-private.log').open('w+b') as err:
            process = subprocess.Popen([str(PYTHON), str(BRIDGE), *arguments(host)],
                stdin=subprocess.PIPE, stdout=out, stderr=err, env=child_env(host))
            try:
                process.communicate(json.dumps(request, allow_nan=False).encode(), timeout=40)
            finally:
                if process.poll() is None:
                    core.stop(process)
                need(process.poll() is not None, 'owned-bridge-stop-unverified')
            need(out.tell() <= 262144 and err.tell() <= 262144, 'bridge-output-too-large')
            out.seek(0)
            value = json.loads(out.read())
            private(value, host, key)
            need(type(value) is dict and type(value.get('isError')) is bool
                 and type(value.get('content')) is list
                 and type(value.get('structuredContent')) is dict,
                 'bridge-sdk-result-shape-invalid')
            return value
    value = run({'tool': 'control_capabilities', 'arguments': {}})
    cap_dto = value['structuredContent']
    if not isinstance(cap_dto, dict):
        raise AssertionError('bridge-sdk-result-shape-invalid')
    check(value['isError'] is False and cap_dto == caps
          and cap_dto.get('actorUserId') == actor,
          'bridge-full-capabilities')
    value = run({'tool': 'set_recording_keep', 'arguments': {
        ACTOR: actor, 'recording_id': 'guard-recording-000',
        'expected_recording_version': 1, 'keep': True}})
    check(value['isError'] is True and value['structuredContent'] == {
        'code': 'recording-version-changed'}, 'bridge-error-fidelity')
    check(writes.database(host) == before, 'bridge-preserves-state')


def exercise(host):
    base.exercise(host)
    fixture.seed(host)
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    actor = host.rows('SELECT id FROM users')[0]['id']
    sessions = host.rows('SELECT * FROM sessions')
    secrets = auth.secret_files(host.state)
    try:
        caps = asyncio.run(asyncio.wait_for(protocol(host, actor, key), 240))
        bridge(host, actor, key, caps)
    finally:
        need(host.rows('SELECT * FROM sessions') == sessions, 'mcp-created-session')
        need(credential.read_bytes() == encrypted and auth.secret_files(host.state) == secrets,
             'mcp-changed-credentials')
        if host.media.exists():
            need(host.media.is_dir() and not any(host.media.iterdir()), 'mcp-created-media')
        for path in host.root.glob('*private.*'):
            raw = path.read_bytes()
            need(key not in raw and key.hex().encode() not in raw, 'mcp-key-in-log')


def main():
    result: dict[str, object] = {'passed': False, 'checkNames': CHECKS,
        'count': 0, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        need(Path(sys.executable).resolve() == PYTHON.resolve(), 'private-sdk-python-required')
        need(importlib.metadata.version('mcp') == '2.3.0', 'pinned-mcp-sdk-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (PYTHON, SERVER, core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='control-stdio-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
            Dvr__LocalMcpEnabled='true', DVR_ALLOW_SYNTHETIC_LOOPBACK='false',
            DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        def known_assertion(value):
            if isinstance(value, AssertionError) and str(value) == 'available-memory-must-exceed-3GiB':
                return 'insufficient-available-memory'
            if isinstance(value, AssertionError) and re.fullmatch(
                    '(?:mcp|bridge)-[a-z0-9-]{1,110}', str(value)):
                return str(value)
            if isinstance(value, BaseExceptionGroup):
                for child in value.exceptions:
                    found = known_assertion(child)
                    if found is not None:
                        return found
            return None
        label = str(error)
        result['failure'] = known_assertion(error) or (label if isinstance(error, AssertionError)
            and re.fullmatch('[a-z0-9-]{1,120}', label) else 'control-stdio-acceptance-failed')
    finally:
        try:
            if host is not None:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
