"""Private Windows native HMAC/DPAPI control acceptance tracer; Python 3.11."""
from __future__ import annotations
from contextlib import closing
import importlib.util
import json
import math
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'local_mcp_control_base', Path(__file__).with_name('local-mcp-control-http.py'))
assert SPEC is not None and SPEC.loader is not None
base = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(base)
auth, core, need = base.auth, base.core, base.need
PREFIX = '/api/local-mcp/v1/control/'
CHECKS = []
CANARY = 'PRIVATE_CONTROL_GUARD_CANARY'
TITLE = '<untrusted>&"' + 'z' * 5000
JOB_FIELDS = {'id', 'channelId', 'programmeId', 'title', 'startMs', 'endMs',
              'state', 'recordingId', 'version', 'createdMs'}
REC_FIELDS = {'id', 'jobId', 'title', 'status', 'startedMs', 'finishedMs',
              'keep', 'gapCount', 'hasMedia', 'version', 'deletionState',
              'coverageUncertain', 'capturePhase'}


def finite(value):
    if isinstance(value, dict):
        for item in value.values():
            finite(item)
    elif isinstance(value, list):
        for item in value:
            finite(item)
    elif isinstance(value, float):
        need(math.isfinite(value), 'nonfinite-response-number')


def body(result):
    value = auth.object_body(result)
    # object_body deliberately tolerates constants; acceptance must reject them.
    def reject(_):
        raise AssertionError('nonfinite-response-number')
    json.loads(result[2], parse_constant=reject)
    finite(value)
    base.private_body(value)
    need(CANARY not in json.dumps(value), 'private-canary-disclosed')
    return value


def error_body(result):
    value = body(result)
    need(set(value) <= {'type', 'title', 'status', 'code', 'requestId'},
         'error-extra-fields')
    code = value.get('code')
    need(isinstance(code, str) and re.fullmatch('[a-z][a-z0-9-]{0,79}', code),
         'error-code-not-finite')
    need(value.get('status', result[0]) == result[0]
         and value.get('title', code) == code
         and value.get('type', 'about:blank') == 'about:blank',
         'error-envelope-invalid')
    if 'requestId' in value:
        need(isinstance(value['requestId'], str) and re.fullmatch(
            '[A-Za-z0-9_-]{1,128}', value['requestId']), 'error-request-id-invalid')
    return value


def inventory(host):
    return sorted(str(p.relative_to(host.state)) for p in host.state.rglob('*')
                  if p.is_file() and p.name not in
                  {'dvr.sqlite3', 'dvr.sqlite3-wal', 'dvr.sqlite3-shm'})


def invariant(host, credential, encrypted):
    need(credential.read_bytes() == encrypted, 'dpapi-ciphertext-changed')
    need(not host.media.exists(), 'media-root-created')
    need(host.rows('SELECT COUNT(*) n FROM sessions')[0]['n'] == 0,
         'browser-session-created')
    for table in ('sources', 'channels', 'programmes', 'stream_secrets',
                  'ingest_leases', 'playback_leases', 'recording_segments',
                  'recording_epochs', 'finalization_outputs'):
        need(host.rows('SELECT COUNT(*) n FROM ' + table)[0]['n'] == 0,
             'unexpected-producer-or-stream-state')


def probe(host, client, key, credential, encrypted, name, path, statuses=(200,),
          method='GET', signed=True, legacy=False):
    before = base.snapshot(host.db)
    files = inventory(host)
    secrets = auth.secret_files(host.state)
    try:
        result = (client.signedrequest(method, path, key, legacy=legacy)
                  if signed else client.send(method, path))
        need(result[0] in statuses, 'unexpected-probe-status')
        value = body(result) if result[0] == 200 else error_body(result)
        need(not any(c.name == 'dvr_session' for c in client.jar),
             'browser-session-created')
        CHECKS.append(name)
        return value
    finally:
        need(base.snapshot(host.db) == before, 'probe-mutated-database')
        need(inventory(host) == files, 'probe-created-state-files')
        need(auth.secret_files(host.state) == secrets, 'probe-changed-secret-files')
        invariant(host, credential, encrypted)


def mutate(host, sql, args=()):
    core.beneath(host.db, host.root)
    with closing(sqlite3.connect(host.db, timeout=5)) as db:
        with db:
            db.execute(sql, args)


def seed(host, *, count=43, title=TITLE):
    need(host.rows('SELECT COUNT(*) n FROM jobs')[0]['n'] == 0
         and host.rows('SELECT COUNT(*) n FROM recordings')[0]['n'] == 0,
         'seed-requires-empty-business-state')
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            for n in range(count):
                job, rec = f'guard-job-{n:03}', f'guard-recording-{n:03}'
                db.execute('INSERT INTO jobs(id,channel_id,programme_id,title,'
                           'start_ms,end_ms,state,reason,recording_id,version,created_ms) '
                           'VALUES(?,?,NULL,?,?,?,\'failed\',?,?,1,?)',
                           (job, 'guard-channel', title, 1, 2, CANARY, rec, 1))
                db.execute('INSERT INTO recordings(id,job_id,title,status,started_ms,'
                           'finished_ms,keep_flag,gap_count,has_media,published_path,'
                           'version,deletion_state,coverage_uncertain,capture_phase) '
                           'VALUES(?,?,?,\'failed\',1,2,0,0,0,?,1,\'none\',0,\'failed\')',
                           (rec, job, title, CANARY))


def exercise(host):
    base.exercise(host)
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    client = auth.Client(host.origin)
    actor = host.rows('SELECT id FROM users')[0]['id']
    original = {k: host.env[k] for k in ('Dvr__LocalMcpScope',
                'Dvr__LocalMcpActorUserId', 'Dvr__LocalMcpActorAuthVersion')}
    def get(name, path, statuses=(200,), **kwargs):
        return probe(host, client, key, credential, encrypted, name, path,
                     statuses, **kwargs)
    def path(op, **extra):
        return PREFIX + op + '?' + urlencode({'expectedActorUserId': actor, **extra})
    caps = get('full-capabilities-actor', PREFIX + 'capabilities')
    need(caps.get('actorUserId') == actor and caps.get('scope') == 'full',
         'capabilities-actor-mismatch')
    get('missing-actor', PREFIX + 'settings', (422,))
    for label, other in (('different-actor', 'guard-other-actor'),
                         ('wrong-case-actor', actor.swapcase())):
        need(other != actor, 'actor-case-fixture-unsuitable')
        get(label, PREFIX + 'settings?expectedActorUserId=' + other, (409,))
    for label, query in (
        ('duplicate-query', 'expectedActorUserId=' + actor + '&expectedActorUserId=' + actor),
        ('encoded-name', '%65xpectedActorUserId=' + actor),
        ('unexpected-query', 'expectedActorUserId=' + actor + '&extra=1')):
        get(label, PREFIX + 'settings?' + query, (422,))
    for op in ('jobs', 'recordings'):
        for limit in ('0', '41', '01', '-1'):
            get(op + '-invalid-limit-' + limit, path(op, limit=limit), (422,))
        get(op + '-invalid-cursor', path(op, cursor='!'), (422,))
    for alias in ('%73ettings', 'settings%2f', '%2e/settings'):
        get('encoded-path-' + alias, PREFIX + alias + '?expectedActorUserId=' + actor,
            (404, 422))
    # CSRF is deliberately secret-bearing prerequisite input, not a control DTO.
    csrf_result = client.send('GET', '/api/v1/csrf')
    need(csrf_result[0] == 200, 'csrf-prerequisite-not-200')
    csrf = auth.object_body(csrf_result).get('csrfToken')
    need(isinstance(csrf, str) and len(csrf) >= 32, 'csrf-invalid')
    need(any(c.name == 'dvr_csrf' and c.value == csrf for c in client.jar),
         'csrf-cookie-missing')
    client.csrf = csrf
    for op in ('capabilities', 'health', 'settings', 'jobs', 'recordings'):
        target = PREFIX + op if op == 'capabilities' else path(op)
        get('wrong-method-' + op, target, (405,), method='POST')
    get('unsigned-capabilities', PREFIX + 'capabilities', (401,), signed=False)
    for op in ('settings', 'health', 'jobs', 'recordings'):
        get('legacy-denial-' + op, '/api/v1/' + op, (401,), legacy=True)
    def restart(binding):
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        for k in original:
            host.env.pop(k, None)
        host.env.update(binding)
        need(base.launch(host) == {'setupRequired': False}, 'restart-setup-unhealthy')
        invariant(host, credential, encrypted)
    cases = [('Dvr__LocalMcpScope', v) for v in (None, 'metadata', 'UNKNOWN', 'FULL')]
    cases += [('Dvr__LocalMcpActorUserId', None)]
    cases += [('Dvr__LocalMcpActorAuthVersion', v) for v in (None, '0', '-1', 'bad')]
    for index, (field, value) in enumerate(cases):
        binding = dict(original)
        binding.pop(field) if value is None else binding.update({field: value})
        try:
            restart(binding)
            for op in ('capabilities', 'health', 'settings', 'jobs', 'recordings'):
                get(f'binding-{index}-{op}', PREFIX + op if op == 'capabilities'
                    else path(op), (403,))
        finally:
            restart(original)
        get(f'binding-{index}-restored', PREFIX + 'capabilities')
    seed(host)
    for op, allowed, prefix in (('jobs', JOB_FIELDS, 'guard-job-'),
                                ('recordings', REC_FIELDS, 'guard-recording-')):
        seen, cursor = [], None
        for page in range(4):
            query = {'limit': '40'}
            if cursor is not None:
                query['cursor'] = cursor
            value = get(f'{op}-page-{page}', path(op, **query))
            need(set(value) == {'items', 'nextCursor'}, 'page-fields-invalid')
            items = value['items']
            need(isinstance(items, list) and 0 < len(items) <= 40, 'page-size-invalid')
            for item in items:
                need(isinstance(item, dict) and set(item) == allowed, 'dto-fields-invalid')
                need(type(item['version']) is int and item['version'] == 1,
                     'dto-version-invalid')
                title = item['title']
                need(isinstance(title, str) and 0 < len(title) < len(TITLE)
                     and title.startswith('<untrusted>') and title != item['id'],
                     'dto-title-not-clipped-text')
                need(item['id'] not in seen, 'paging-duplicate')
                seen.append(item['id'])
                if op == 'jobs':
                    need(item['state'] == 'failed' and item['programmeId'] is None
                         and item['channelId'] == 'guard-channel', 'job-dto-untruthful')
                else:
                    need(item['status'] == item['capturePhase'] == 'failed'
                         and item['keep'] is False and item['hasMedia'] is False
                         and item['coverageUncertain'] is False
                         and item['deletionState'] == 'none', 'recording-dto-untruthful')
            cursor = value['nextCursor']
            if cursor is None:
                break
            need(isinstance(cursor, str) and cursor == items[-1]['id'], 'cursor-invalid')
        need(cursor is None and seen == [prefix + f'{n:03}' for n in range(43)],
             'paging-exact-coverage-failed')
    # Controlled row projections; capture_phase remains the failed fixture value.
    for n, job_state, recording_status in (
        (0, 'blocked', 'growing'),
        (1, 'finalizing', 'finalizing'),
        (2, 'future-private-state', 'future-private-state')):
        mutate(host, 'UPDATE jobs SET state=? WHERE id=?',
               (job_state, f'guard-job-{n:03}'))
        mutate(host, 'UPDATE recordings SET status=? WHERE id=?',
               (recording_status, f'guard-recording-{n:03}'))
    for op, prefix, field, expected in (
        ('jobs', 'guard-job-', 'state', ['blocked', 'finalizing', 'unknown']),
        ('recordings', 'guard-recording-', 'status', ['growing', 'finalizing', 'unknown'])):
        value = get(op + '-lifecycle-projection', path(op, limit='3'))
        need(set(value) == {'items', 'nextCursor'}, 'lifecycle-page-fields-invalid')
        items = value['items']
        need(isinstance(items, list) and len(items) == 3,
             'lifecycle-page-size-invalid')
        need([item['id'] for item in items] == [prefix + f'{n:03}' for n in range(3)],
             'lifecycle-projection-ids-invalid')
        need([item[field] for item in items] == expected,
             op + '-lifecycle-projection-states-invalid')
        need(value['nextCursor'] == prefix + '002', 'lifecycle-cursor-invalid')
    mutate(host, 'UPDATE users SET auth_version=2 WHERE id=?', (actor,))
    for op in ('capabilities', 'settings'):
        get('live-version-revocation-' + op, PREFIX + op if op == 'capabilities'
            else path(op), (403, 409))
    mutate(host, 'UPDATE users SET auth_version=1 WHERE id=?', (actor,))
    for op in ('capabilities', 'settings'):
        get('live-version-recovery-' + op, PREFIX + op if op == 'capabilities' else path(op))
    mutate(host, 'DELETE FROM users WHERE id=?', (actor,))
    for op in ('capabilities', 'settings'):
        get('live-deleted-actor-' + op, PREFIX + op if op == 'capabilities'
            else path(op), (403, 409))


def main():
    result: dict[str, object] = {'passed': False, 'checkNames': CHECKS,
                                'count': 0, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for p in (core.DOT, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                  artifact / 'wwwroot/index.html'):
            need(p.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='control-guards-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                   DVR_ALLOW_SYNTHETIC_LOOPBACK='false', DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'control-guard-acceptance-failed'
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
