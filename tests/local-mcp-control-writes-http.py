"""Private native Keep/cancel HTTP acceptance; Python 3.11, Windows only.

First mutation slice only. Conflicts test intent versions, not durable receipts.
Unknown HTTP delivery is failure: never acquire a new version and resend.
"""
from __future__ import annotations
from contextlib import closing
import importlib.util
import json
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
    'control_write_fixture', Path(__file__).with_name('local-mcp-control-guards.py'))
assert SPEC is not None and SPEC.loader is not None
fixture = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fixture)
auth, core, need, base = fixture.auth, fixture.core, fixture.need, fixture.base
PREFIX = fixture.PREFIX
CHECKS = []


def database(host):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        db.row_factory = sqlite3.Row
        with db:
            tables = [r[0] for r in db.execute(
                "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
            return {t: sorted([dict(r) for r in db.execute(
                'SELECT * FROM "' + t.replace('"', '""') + '"')],
                key=lambda r: repr(sorted(r.items()))) for t in tables}


def row(snapshot, table, identity):
    matches = [r for r in snapshot[table] if r.get('id') == identity]
    need(len(matches) == 1, 'private-row-not-unique')
    return matches[0]


def assert_delta(before, after, changes):
    expected = {t: [dict(r) for r in rows] for t, rows in before.items()}
    for table, identity, fields in changes:
        row(expected, table, identity).update(fields)
    for rows in expected.values():
        rows.sort(key=lambda r: repr(sorted(r.items())))
    need(after == expected, 'unexpected-database-change')


def signed_post(client, path, key, payload, legacy=False):
    # Payload is already frozen exact bytes, including duplicate-key probes.
    proof = auth.request_proof(key, 'POST', path, payload)
    result = client.rawsend('POST', path, payload, proof)
    if not legacy:
        auth.verify_response(result, key, proof)
    return result


def exercise(host):
    base.exercise(host)  # Real setup and restart with exact existing actor.
    fixture.seed(host)  # Terminal private rows; no provider or producer.
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    client = auth.Client(host.origin)
    actor = host.rows('SELECT id FROM users')[0]['id']
    csrf_result = client.send('GET', '/api/v1/csrf')
    need(csrf_result[0] == 200, 'csrf-prerequisite-not-200')
    csrf = auth.object_body(csrf_result).get('csrfToken')
    need(isinstance(csrf, str) and len(csrf) >= 32, 'csrf-invalid')
    need(any(c.name == 'dvr_csrf' and c.value == csrf for c in client.jar),
         'csrf-cookie-missing')
    client.csrf = csrf
    original = {k: host.env[k] for k in ('Dvr__LocalMcpScope',
                'Dvr__LocalMcpActorUserId', 'Dvr__LocalMcpActorAuthVersion')}

    def post(label, target, value, statuses=(422,), changes=None, legacy=False):
        payload = value if isinstance(value, bytes) else json.dumps(
            value, separators=(',', ':'), allow_nan=False).encode('utf-8')
        before = database(host)
        baseline = base.snapshot(host.db)
        files, secrets = fixture.inventory(host), auth.secret_files(host.state)
        fixture.invariant(host, credential, encrypted)
        expected = None
        try:
            result = signed_post(client, target, key, payload, legacy)
            # signedrequest authenticates the response before status/DTO handling.
            if label == 'first-keep':
                need(result[0] == 200, 'machine-control-keep-missing')
            if label == 'scheduled-cancel':
                need(result[0] == 200, 'actual-scheduled-booking-not-cancellable')
            need(result[0] in statuses, 'unexpected-write-status')
            dto = fixture.body(result) if result[0] == 200 else fixture.error_body(result)
            if result[0] == 200:
                if changes is None:
                    raise AssertionError('unexpected-write-success')
                expected = changes(before, dto)
                assert_delta(before, database(host), expected)
            else:
                need(database(host) == before and base.snapshot(host.db) == baseline,
                     'rejected-write-mutated-database')
            CHECKS.append(label)
            return dto
        finally:
            if expected is None:
                need(database(host) == before, 'failed-write-mutated-database')
            need(fixture.inventory(host) == files, 'write-created-state-files')
            need(auth.secret_files(host.state) == secrets, 'write-changed-secret-files')
            need(not any(c.name == 'dvr_session' for c in client.jar),
                 'browser-session-created')
            fixture.invariant(host, credential, encrypted)

    rec = 'guard-recording-000'
    keep_path = PREFIX + 'recordings/' + rec + '/keep'
    keep = {'expectedActorUserId': actor, 'expectedRecordingVersion': 1, 'keep': True}

    def kept(version, flag):
        def verify(before, dto):
            need(dto.get('recordingId') == rec and dto.get('keep') is flag
                 and type(dto.get('recordingVersion')) is int
                 and dto['recordingVersion'] == version, 'keep-readback-invalid')
            need(row(before, 'recordings', rec)['version'] == version - 1,
                 'keep-baseline-version-invalid')
            return [('recordings', rec, {'version': version, 'keep_flag': int(flag)})]
        return verify

    post('first-keep', keep_path, keep, (200,), kept(2, True))
    post('fresh-nonce-old-intent-conflict', keep_path, keep, (409,))
    unkeep = dict(keep, expectedRecordingVersion=2, keep=False)
    post('unkeep', keep_path, unkeep, (200,), kept(3, False))
    current = dict(keep, expectedRecordingVersion=3)

    def invalid_cases(label, target, valid, versions):
        post(label + '-wrong-actor', target,
             dict(valid, expectedActorUserId='private-other-actor'), (409,))
        for field in valid:
            missing = dict(valid)
            del missing[field]
            post(label + '-missing-' + field, target, missing)
            for number, value in enumerate((None, 1, False) if field == 'expectedActorUserId'
                                           else (None, 0, 1) if field == 'keep'
                                           else (None, True, 1.0, '1', 0, -1)):
                post(f'{label}-type-{field}-{number}', target, dict(valid, **{field: value}))
        post(label + '-unknown-field', target, dict(valid, extra=True))
        raw = json.dumps(valid, separators=(',', ':'))
        post(label + '-duplicate-field', target,
             (raw[:-1] + ',"expectedActorUserId":' + json.dumps(actor) + '}').encode())
        post(label + '-query', target + '?extra=1', valid)
        for field in versions:
            post(label + '-stale-' + field, target, dict(valid, **{field: 1}), (409,))

    invalid_cases('keep', keep_path, current, ('expectedRecordingVersion',))
    post('unknown-recording', PREFIX + 'recordings/private-missing/keep', current, (404,))
    for suffix in ('keep', 'unkeep'):
        post('legacy-' + suffix, '/api/v1/recordings/' + rec + '/' + suffix,
             current, (401,), legacy=True)

    job, cancel_rec = 'guard-job-001', 'guard-recording-001'
    cancel_path = PREFIX + 'jobs/' + job + '/cancel'
    # Private future-only reclassification, unrelated to capture admission.
    future = int(time.time() * 1000) + 3600000
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            db.execute("UPDATE jobs SET state='scheduled',start_ms=?,end_ms=?,"
                       'version=version+1 WHERE id=?', (future, future + 3600000, job))
            db.execute("UPDATE recordings SET status='growing',capture_phase='scheduled',started_ms=NULL,finished_ms=NULL,"
                       'version=version+1 WHERE id=?', (cancel_rec,))
    observed = database(host)
    jv = row(observed, 'jobs', job)['version']
    rv = row(observed, 'recordings', cancel_rec)['version']
    cancel = {'expectedActorUserId': actor, 'expectedJobVersion': jv,
              'expectedRecordingVersion': rv}
    invalid_cases('cancel', cancel_path, cancel,
                  ('expectedJobVersion', 'expectedRecordingVersion'))
    post('legacy-cancel', '/api/v1/jobs/' + job + '/cancel', cancel, (401,), legacy=True)

    def cancelled(before, dto):
        need(dto.get('jobId') == job and dto.get('recordingId') == cancel_rec
             and dto.get('state') == 'cancelled'
             and type(dto.get('jobVersion')) is int and dto['jobVersion'] == jv + 1
             and type(dto.get('recordingVersion')) is int
             and dto['recordingVersion'] == rv + 1, 'cancel-readback-invalid')
        after = database(host)
        jr, rr = row(after, 'jobs', job), row(after, 'recordings', cancel_rec)
        need(jr['state'] == 'cancelled' and rr['status'] == 'cancelled'
             and jr['version'] == jv + 1 and rr['version'] == rv + 1,
             'cancel-not-atomic')
        jf = {'state': 'cancelled', 'version': jv + 1}
        rf = {'status': 'cancelled', 'version': rv + 1}
        if jr['reason'] != row(before, 'jobs', job)['reason']:
            need(jr['reason'] in ('cancelled-by-user', 'cancelled'), 'cancel-reason-invalid')
            jf['reason'] = jr['reason']
        for field in ('finished_ms', 'capture_phase'):
            if rr[field] != row(before, 'recordings', cancel_rec)[field]:
                need((field == 'finished_ms' and type(rr[field]) is int and rr[field] > 0)
                     or (field == 'capture_phase' and rr[field] == 'cancelled'),
                     'cancel-recording-field-invalid')
                rf[field] = rr[field]
        return [('jobs', job, jf), ('recordings', cancel_rec, rf)]

    post('scheduled-cancel', cancel_path, cancel, (200,), cancelled)
    post('cancel-old-intent-conflict', cancel_path, cancel, (409,))
    for state in ('failed', 'recording'):
        # An active job paired with a terminal recording cannot start a producer.
        fixture.mutate(host, 'UPDATE jobs SET state=? WHERE id=?', (state, 'guard-job-002'))
        snap = database(host)
        request = {'expectedActorUserId': actor,
                   'expectedJobVersion': row(snap, 'jobs', 'guard-job-002')['version'],
                   'expectedRecordingVersion': row(snap, 'recordings', 'guard-recording-002')['version']}
        post('cancel-refuses-' + state, PREFIX + 'jobs/guard-job-002/cancel', request, (409,))
    fixture.mutate(host, "UPDATE jobs SET state='failed' WHERE id=?", ('guard-job-002',))

    def restart(binding):
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        for field in original:
            host.env.pop(field, None)
        host.env.update(binding)
        need(base.launch(host) == {'setupRequired': False}, 'restart-setup-unhealthy')
        fixture.invariant(host, credential, encrypted)

    for label, binding in (('default-scope', {k: v for k, v in original.items()
                                            if k != 'Dvr__LocalMcpScope'}),
                           ('metadata-scope', dict(original, Dvr__LocalMcpScope='metadata')),
                           ('invalid-grant', dict(original, Dvr__LocalMcpActorAuthVersion='bad'))):
        try:
            restart(binding)
            post(label + '-keep', keep_path, current, (403,))
            post(label + '-cancel', cancel_path, cancel, (403,))
        finally:
            restart(original)
    fixture.mutate(host, 'UPDATE users SET auth_version=2 WHERE id=?', (actor,))
    try:
        post('live-revocation-keep', keep_path, current, (403, 409))
        post('live-revocation-cancel', cancel_path, cancel, (403, 409))
    finally:
        fixture.mutate(host, 'UPDATE users SET auth_version=1 WHERE id=?', (actor,))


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
        root = core.beneath(Path(tempfile.mkdtemp(prefix='control-writes-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                   DVR_ALLOW_SYNTHETIC_LOOPBACK='false', DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'control-write-acceptance-failed'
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
