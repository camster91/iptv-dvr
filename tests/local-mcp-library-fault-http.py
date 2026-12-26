"""Private native cancel atomicity qualification; Python 3.11, Windows only.

Run against an arbitrary private Scratch candidate. No automatic transport retry.
"""
from __future__ import annotations
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import Request

SPEC = importlib.util.spec_from_file_location(
    'library_write_fixture', Path(__file__).with_name('local-mcp-control-writes-http.py'))
assert SPEC is not None and SPEC.loader is not None
writes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(writes)
fixture, auth, core, need, base = writes.fixture, writes.auth, writes.core, writes.need, writes.base
CHECKS, STATUSES = [], []
TRIGGER = 'private_native_cancel_fault'
LIMIT = 16384


def checked(label, condition):
    need(condition, label)
    CHECKS.append(label)


def sql(host, statement, args=()):
    path = core.beneath(host.db, host.root)
    need(path.is_file(), 'private-database-missing')
    with closing(sqlite3.connect(path, timeout=5)) as db:
        with db:
            db.execute(statement, args)


def ui(host, method, path, value=None):
    data = None if value is None else json.dumps(value, allow_nan=False).encode()
    headers = {'Accept': 'application/json', 'Origin': host.origin}
    if data is not None:
        headers.update({'Content-Type': 'application/json', 'X-DVR-CSRF': host.token})
    request = Request(host.origin + path, data=data, headers=headers, method=method)
    try:
        response = host.opener.open(request, timeout=15)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read(LIMIT + 1)
        need(len(raw) <= LIMIT, 'browser-response-not-finite')
        return response.code, raw


def object_bytes(raw):
    need(isinstance(raw, bytes) and len(raw) <= LIMIT, 'response-not-finite')
    value = json.loads(raw)
    need(isinstance(value, dict), 'response-not-object')
    return value


def cookies(host):
    return [c for handler in host.opener.handlers if hasattr(handler, 'cookiejar')
            for c in handler.cookiejar]


def unchanged(before, after, browser=False):
    # Only an existing authenticated browser session's idle timestamp may move.
    expected = {t: [dict(r) for r in rows] for t, rows in before.items()}
    if browser:
        for old in expected.get('sessions', []):
            matches = [r for r in after.get('sessions', []) if r.get('id') == old.get('id')]
            need(len(matches) == 1, 'browser-session-set-changed')
            for field in ('last_seen_ms', 'last_access_ms', 'idle_expires_ms'):
                if field in old:
                    old[field] = matches[0][field]
    for rows in expected.values():
        rows.sort(key=lambda r: repr(sorted(r.items())))
    need(expected == after, 'unexpected-database-change')


def pair(snapshot, job, recording, state, version, label):
    j = writes.row(snapshot, 'jobs', job)
    r = writes.row(snapshot, 'recordings', recording)
    checked(label, j['state'] == state and j['version'] == version
            and r['status'] == ('growing' if state == 'scheduled' else state)
            and r['version'] == version)


def install_fault(host, recording):
    need(re.fullmatch('[a-z0-9-]+', recording) is not None, 'fixture-id-invalid')
    sql(host, 'CREATE TRIGGER ' + TRIGGER + " BEFORE UPDATE OF status ON recordings "
        "WHEN OLD.id='" + recording + "' AND NEW.status='cancelled' "
        "BEGIN SELECT RAISE(ABORT,'private-native-cancel-fault'); END")


def drop_fault(host):
    sql(host, 'DROP TRIGGER IF EXISTS ' + TRIGGER)


def success_delta(before, after, job, recording, browser):
    expected = {t: [dict(r) for r in rows] for t, rows in before.items()}
    j, r = writes.row(after, 'jobs', job), writes.row(after, 'recordings', recording)
    need(j['reason'] == 'cancelled-by-user' and r['capture_phase'] == 'cancelled'
         and type(r['finished_ms']) is int and r['finished_ms'] > 0,
         'cancel-success-fields-invalid')
    writes.row(expected, 'jobs', job).update(state='cancelled', version=2, reason=j['reason'])
    writes.row(expected, 'recordings', recording).update(
        status='cancelled', version=2, capture_phase='cancelled', finished_ms=r['finished_ms'])
    unchanged(expected, after, browser)


def exercise(host):
    need(base.launch(host) == {'setupRequired': True}, 'fixture-not-fresh')
    host.token = host.request('GET', '/csrf')['csrfToken']
    capability = core.beneath(host.state / 'setup-capability.txt', host.root).read_text().strip()
    need(bool(capability), 'private-capability-missing')
    password = secrets.token_urlsafe(32)
    host.request('POST', '/setup', {'username': 'private-fixture', 'password': password,
                                  'bootstrapCapability': capability})
    status, raw = ui(host, 'POST', '/api/v1/session',
                     {'username': 'private-fixture', 'password': password})
    need(status == 200, 'legitimate-login-failed')
    del password, capability, raw
    need(any(c.name == 'dvr_session' for c in cookies(host)), 'legitimate-session-cookie-missing')
    users = host.rows('SELECT id,auth_version FROM users')
    need(len(users) == 1 and users[0]['auth_version'] == 1, 'created-actor-invalid')
    actor = users[0]['id']
    need(isinstance(actor, str) and bool(actor), 'created-actor-invalid')
    need(isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
    core.stop(host.p)
    need(host.p.poll() is not None, 'owned-host-stop-unverified')
    host.env.update(Dvr__LocalMcpScope='full', Dvr__LocalMcpActorUserId=actor,
                    Dvr__LocalMcpActorAuthVersion='1')
    need(base.launch(host) == {'setupRequired': False}, 'same-state-restart-failed')
    credential = core.beneath(host.state / 'local-mcp/credential.dpapi', host.root)
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    need(len(key) == 32, 'native-key-size-invalid')
    client = auth.Client(host.origin)
    csrf = client.send('GET', '/api/v1/csrf')
    need(csrf[0] == 200, 'anonymous-csrf-failed')
    client.csrf = auth.object_body(csrf).get('csrfToken')
    need(isinstance(client.csrf, str) and len(client.csrf) >= 32
         and any(c.name == 'dvr_csrf' and c.value == client.csrf for c in client.jar),
         'anonymous-csrf-cookie-invalid')
    future = int(time.time() * 1000) + 3600000
    for n in range(2):
        job, recording = f'private-fault-job-{n}', f'private-fault-recording-{n}'
        sql(host, 'INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,version,created_ms) '
            "VALUES(?,?,?,?,?,'scheduled',?,1,?)",
            (job, 'private-no-source', 'Private fixture', future, future + 3600000, recording, future - 3600000))
        sql(host, 'INSERT INTO recordings(id,job_id,title,status,capture_phase,deletion_state,version) '
            "VALUES(?,?,?,'growing','scheduled','none',1)", (recording, job, 'Private fixture'))
    for machine in (False, True):
        n = int(machine)
        job, recording = f'private-fault-job-{n}', f'private-fault-recording-{n}'
        label = 'machine' if machine else 'browser'
        path = (writes.PREFIX if machine else '/api/v1/') + 'jobs/' + job + '/cancel'
        payload = json.dumps({'expectedActorUserId': actor, 'expectedJobVersion': 1,
                              'expectedRecordingVersion': 1}, separators=(',', ':')).encode()

        def send():
            if not machine:
                return ui(host, 'POST', path, {})
            proof = auth.request_proof(key, 'POST', path, payload)
            response = client.rawsend('POST', path, payload, proof)
            auth.verify_response(response, key, proof)
            dto = auth.object_body(response)
            encoded = json.dumps(dto, allow_nan=False).encode()
            need(len(encoded) <= LIMIT, 'machine-response-not-finite')
            return response[0], encoded

        install_fault(host, recording)
        try:
            before = writes.database(host)
            files, secret_files = fixture.inventory(host), auth.secret_files(host.state)
            status, raw = send()
            STATUSES.append({'check': label + '-fault', 'status': status})
            after = writes.database(host)
            pair(after, job, recording, 'scheduled', 1, label + '-cancel-not-atomic')
            unchanged(before, after, not machine)
            checked(label + '-fault-status', status == 503)
            dto = object_bytes(raw)
            need(dto.get('code') == 'machine-command-outcome-unknown', 'fault-code-invalid')
            need(b'private-native-cancel-fault' not in raw and b'sqlite' not in raw.lower(),
                 'fault-diagnostics-exposed')
            checked(label + '-finite-outcome-unknown', True)
        finally:
            drop_fault(host)
        # Completed fault and independent state read precede this deliberate request.
        before = writes.database(host)
        status, raw = send()
        STATUSES.append({'check': label + '-deliberate-success', 'status': status})
        checked(label + '-success-status', status == 200)
        dto = object_bytes(raw)
        expected = ({'jobId': job, 'recordingId': recording, 'state': 'cancelled',
                     'jobVersion': 2, 'recordingVersion': 2} if machine
                    else {'id': job, 'state': 'cancelled'})
        checked(label + '-exact-cancel-dto', dto == expected)
        after = writes.database(host)
        pair(after, job, recording, 'cancelled', 2, label + '-success-versions')
        success_delta(before, after, job, recording, not machine)
        if machine:
            before = after
            status, raw = send()
            STATUSES.append({'check': 'machine-old-intent', 'status': status})
            checked('machine-old-intent-conflict', status == 409)
            unchanged(before, writes.database(host))
        checked(label + '-state-file-inventory', fixture.inventory(host) == files)
        checked(label + '-secret-file-inventory', auth.secret_files(host.state) == secret_files)
        need(not any(c.name == 'dvr_session' for c in client.jar), 'machine-session-leak')
        need(credential.read_bytes() == encrypted, 'dpapi-ciphertext-changed')
        need(not host.media.exists(), 'media-root-created')
        need(host.rows('SELECT COUNT(*) n FROM sessions')[0]['n'] == 1,
             'legitimate-browser-session-set-changed')
        for table in ('sources', 'channels', 'programmes', 'stream_secrets',
                      'ingest_leases', 'playback_leases', 'recording_segments',
                      'recording_epochs', 'finalization_outputs'):
            need(host.rows('SELECT COUNT(*) n FROM ' + table)[0]['n'] == 0,
                 'unexpected-producer-or-stream-state')


def main():
    result: dict[str, object] = {'passed': False, 'checkNames': CHECKS,
                                'httpStatuses': STATUSES, 'count': 0, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for p in (core.DOT, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(p.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='library-fault-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                   DVR_ALLOW_SYNTHETIC_LOOPBACK='false', DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch('[a-z0-9-]{1,120}', label) else 'private-fault-qualification-failed'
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
