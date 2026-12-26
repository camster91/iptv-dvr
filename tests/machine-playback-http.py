"""Private native machine playback lease HTTP contract tracer.

Synthetic nonmedia lifecycle fixture: the job/recording is not admitted
scheduling, playable media, a stream, or a decode test. Authentication, DPAPI,
HMAC requests, browser login, SQLite readback and elapsed expiry are genuine.
One bounded callback runs through the existing private Host lifecycle runner.
No product edits. Run with pinned project Python and a private scratch candidate.
"""
from __future__ import annotations

from datetime import datetime, timezone
import importlib.util
import json
import os
from pathlib import Path
import sys
import time
import uuid

SPEC = importlib.util.spec_from_file_location(
    'machine_playback_races',
    Path(__file__).with_name('activity-quiescence-races-http.py'))
assert SPEC is not None and SPEC.loader is not None
r = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(r)
a, g, need = r.a, r.g, r.need
PREFIX = '/api/local-mcp/v1/control'
BASE = PREFIX + '/playback-leases'
MISSING = 'machine-playback-route-missing-expected-red'
FIELDS = {'id', 'recordingId', 'ownerId', 'actorUserId', 'actorAuthVersion',
          'state', 'expiresAtUtc', 'leaseSeconds', 'renewAfterSeconds'}
COLUMNS = {'id', 'recording_id', 'owner_id', 'actor_user_id',
           'actor_auth_version', 'expires_ms', 'ended_ms'}


def utc_ms(value):
    try:
        need(isinstance(value, str), 'machine-playback-expiry-type-invalid')
        parsed = datetime.fromisoformat(value.replace('Z', '+00:00'))
        need(parsed.tzinfo is not None and parsed.utcoffset() ==
             timezone.utc.utcoffset(parsed), 'machine-playback-expiry-zone-invalid')
        return round(parsed.timestamp() * 1000)
    except (ValueError, TypeError, OverflowError):
        raise AssertionError('machine-playback-expiry-invalid') from None


def qualify(host, server, case, checks, work):
    host.env['Dvr__PlaybackLeaseSeconds'] = '6'
    host.env['Dvr__PlaybackRenewSeconds'] = '2'
    actor, source, key, machine, _ = r.login_fixture(host, server, False)
    need(server.counts() == g.ZERO, 'machine-playback-setup-network-invalid')
    checks.append('genuine-native-host-dpapi-hmac-setup-and-browser-login')
    sources = host.rows('SELECT * FROM sources ORDER BY id')
    catalogue = {table: host.rows('SELECT * FROM ' + table)
                 for table in ('channels', 'programmes', 'stream_secrets',
                               'guide_airings')}
    sessions = host.rows('SELECT id FROM sessions ORDER BY id')
    need(bool(sessions), 'machine-playback-browser-session-baseline-missing')

    def invariants():
        need(host.rows('SELECT id FROM sessions ORDER BY id') == sessions,
             'machine-playback-browser-session-inserted')
        need(host.rows('SELECT * FROM sources ORDER BY id') == sources,
             'machine-playback-sources-changed')
        need(all(host.rows('SELECT * FROM ' + table) == rows
                 for table, rows in catalogue.items()),
             'machine-playback-catalogue-changed')
        need(server.counts() == g.ZERO,
             'machine-playback-metadata-or-stream-network-used')

    def signed(method, target, body=None, raw=None):
        need(not (body is not None and raw is not None),
             'machine-playback-test-body-ambiguous')
        payload = raw if raw is not None else (
            b'' if body is None else g.support.freeze(body))
        proof = g.auth.request_proof(key, method, target, payload)
        before_sessions = host.rows('SELECT * FROM sessions ORDER BY id')
        # Machine.rawsend rejects query strings. Use the actual base transport,
        # preserving its cookies/CSRF and the proof for the full literal target.
        response = g.auth.Client.rawsend(machine, method, target, payload, proof)
        g.auth.verify_response(response, key, proof)
        need(host.rows('SELECT * FROM sessions ORDER BY id') == before_sessions,
             'machine-playback-machine-mutated-browser-sessions')
        need(not any(c.name == 'dvr_session' for c in machine.jar),
             'machine-playback-machine-session-cookie-created')
        invariants()
        return response

    # Qualify working signed authentication and an existing strict body parser
    # before interpreting a missing feature route as RED.
    response = signed('GET', PREFIX + '/capabilities')
    capabilities = g.support.decode(response)
    need(response[0] == 200 and isinstance(capabilities, dict)
         and capabilities.get('actorUserId') == actor
         and capabilities.get('actorAuthVersion') == 1
         and capabilities.get('scope') == 'full',
         'machine-playback-signed-auth-baseline-invalid')
    g.refusal(signed('POST', PREFIX + '/recordings/' + uuid.uuid4().hex + '/keep',
                     {'expectedActorUserId': actor,
                      'expectedRecordingVersion': 1, 'keep': True,
                      'unexpected': True}),
              422, 'machine-control-body-invalid')
    checks.append('signed-full-actor-and-existing-strict-body-parser-qualified')

    rid, jid = uuid.uuid4().hex, uuid.uuid4().hex
    now = int(time.time() * 1000)
    r.insert_fixture_row(host, 'jobs', {
        'id': jid, 'recording_id': rid, 'programme_id': None,
        'channel_id': 'synthetic-unresolved-channel',
        'title': 'Synthetic nonmedia machine lease lifecycle fixture',
        'state': 'scheduled', 'start_ms': now + 86400000,
        'end_ms': now + 86460000, 'created_ms': now,
        'pre_padding_seconds': 0, 'post_padding_seconds': 0, 'version': 1})
    jobs = host.rows('SELECT * FROM jobs WHERE id=?', (jid,))
    need(len(jobs) == 1 and jobs[0]['recording_id'] == rid
         and jobs[0]['state'] == 'scheduled',
         'machine-playback-synthetic-job-readback-invalid')
    r.insert_fixture_row(host, 'recordings', {
        'id': rid, 'job_id': jid,
        'title': 'Synthetic nonmedia machine lease lifecycle fixture',
        'status': 'growing', 'capture_phase': 'scheduled',
        'deletion_state': 'none', 'has_media': 0, 'created_ms': now,
        'started_ms': None, 'finished_ms': None, 'keep_flag': 1,
        'gap_count': 0, 'coverage_uncertain': 0, 'version': 1})
    recording = host.rows('SELECT * FROM recordings WHERE id=?', (rid,))
    need(len(recording) == 1 and recording[0]['keep_flag'] == 1
         and recording[0]['has_media'] == 0
         and recording[0]['deletion_state'] == 'none',
         'machine-playback-synthetic-recording-readback-invalid')
    checks.append('synthetic-nonmedia-lifecycle-fixture-kept-recording')
    owner = 'Owned.literal-' + uuid.uuid4().hex
    need(owner != actor, 'machine-playback-owner-not-independent')

    def body(who=owner, expected=actor, create=False):
        value = {'expectedActorUserId': expected, 'ownerId': who}
        if create:
            value['recordingId'] = rid
        return value

    # First feature request is the valid create, with all prerequisites qualified.
    response = signed('POST', BASE, body(create=True))
    if response[0] in (404, 405):
        checks.append('qualified-first-valid-create-observed-finite-missing-route')
        raise AssertionError(MISSING)
    need(response[0] == 201, 'machine-playback-first-create-not-201')

    schema = host.rows('PRAGMA table_info(machine_playback_leases)')
    need({row['name'] for row in schema} == COLUMNS,
         'machine-playback-separate-table-schema-invalid')

    def rows():
        return host.rows('SELECT * FROM machine_playback_leases ORDER BY id')

    def browser_rows():
        return host.rows('SELECT * FROM playback_leases ORDER BY id')

    def row(identity):
        found = host.rows('SELECT * FROM machine_playback_leases WHERE id=?',
                          (identity,))
        need(len(found) == 1, 'machine-playback-native-row-not-unique')
        return found[0]

    def receipt(response, status, state, who=owner, identity=None):
        dto = g.support.decode(response)
        need(response[0] == status and isinstance(dto, dict)
             and set(dto) == FIELDS, 'machine-playback-receipt-shape-invalid')
        need(isinstance(dto['id'], str) and bool(dto['id'])
             and (identity is None or dto['id'] == identity)
             and dto['recordingId'] == rid and dto['ownerId'] == who
             and dto['actorUserId'] == actor
             and type(dto['actorAuthVersion']) is int
             and dto['actorAuthVersion'] == 1 and dto['state'] == state
             and type(dto['leaseSeconds']) is int and dto['leaseSeconds'] == 6
             and type(dto['renewAfterSeconds']) is int
             and dto['renewAfterSeconds'] == 2,
             'machine-playback-receipt-values-invalid')
        native = row(dto['id'])
        need(native['id'] == dto['id'] and native['recording_id'] == rid
             and native['owner_id'] == who and native['actor_user_id'] == actor
             and native['actor_auth_version'] == 1
             and native['expires_ms'] == utc_ms(dto['expiresAtUtc'])
             and type(native['expires_ms']) is int,
             'machine-playback-receipt-native-readback-invalid')
        need((native['ended_ms'] is not None) == (state == 'released'),
             'machine-playback-ended-state-invalid')
        if state == 'expired':
            need(native['expires_ms'] <= int(time.time() * 1000),
                 'machine-playback-expiry-not-elapsed')
        return dto

    first = receipt(response, 201, 'active')
    identity = first['id']
    need(len(rows()) == 1 and browser_rows() == [],
         'machine-playback-first-create-cross-table-invalid')
    checks.append('first-machine-create-native-row-no-browser-lease-or-session')

    def target(identity, who=owner, expected=actor):
        return (BASE + '/' + identity + '?expectedActorUserId=' + expected
                + '&ownerId=' + who)

    def status(identity, state='active', who=owner):
        before = rows()
        dto = receipt(signed('GET', target(identity, who)), 200, state,
                      who, identity)
        need(rows() == before, 'machine-playback-status-mutated-native-rows')
        return dto

    def create(who=owner):
        before_browser = browser_rows()
        dto = receipt(signed('POST', BASE, body(who, create=True)),
                      201, 'active', who)
        need(browser_rows() == before_browser,
             'machine-playback-create-inserted-browser-lease')
        return dto

    def release(identity, who=owner):
        before = row(identity)
        dto = receipt(signed('POST', BASE + '/' + identity + '/release',
                             body(who)), 200, 'released', who, identity)
        after = row(identity)
        need(after['expires_ms'] == before['expires_ms']
             and type(after['ended_ms']) is int
             and (before['ended_ms'] is None
                  or after['ended_ms'] == before['ended_ms']),
             'machine-playback-release-native-readback-invalid')
        return dto

    def refused(method, path, payload, expected_status, code=None):
        before, browsers = rows(), browser_rows()
        response = signed(method, path, payload)
        if code is None:
            dto = g.support.decode(response)
            need(response[0] == expected_status and isinstance(dto, dict)
                 and isinstance(dto.get('code'), str) and bool(dto['code']),
                 'machine-playback-finite-refusal-invalid')
        else:
            g.refusal(response, expected_status, code)
        need(rows() == before and browser_rows() == browsers,
             'machine-playback-refusal-mutated-native-leases')

    def census(machine_count, browser_count):
        before, browsers = rows(), browser_rows()
        code, dto = a.request(host, 'GET', '/activity')
        need(code == 200 and isinstance(dto, dict)
             and type(dto.get('machinePlaybackLeases')) is int
             and dto['machinePlaybackLeases'] == machine_count
             and dto.get('machinePlaybackState') == 'supported'
             and type(dto.get('browserPlaybackLeases')) is int
             and dto['browserPlaybackLeases'] == browser_count
             and dto.get('canStop') is False
             and dto.get('stopAuthorization') == 'unavailable'
             and dto.get('futureScheduledJobs') == 1,
             'machine-playback-activity-census-invalid')
        need(rows() == before and browser_rows() == browsers,
             'machine-playback-census-implicitly-cleaned-leases')
        invariants()

    def browser_create():
        code, dto = a.request(host, 'POST',
                             '/recordings/' + rid + '/playback-sessions', {})
        need(code == 201 and isinstance(dto, dict)
             and isinstance(dto.get('id'), str) and dto.get('leaseSeconds') == 6,
             'machine-playback-genuine-browser-create-invalid')
        native = host.rows('SELECT * FROM playback_leases WHERE id=?',
                           (dto['id'],))
        need(len(native) == 1 and native[0]['recording_id'] == rid
             and native[0]['ended_ms'] is None
             and native[0]['expires_ms'] == utc_ms(dto['expiresAtUtc']),
             'machine-playback-browser-create-readback-invalid')
        return dto['id']

    browser = browser_create()
    census(1, 1)
    need(status(identity) == first, 'machine-playback-status-receipt-changed')
    checks.append('kept-recording-eligible-shared-browser-machine-separate-census')
    wrong_owner = owner.swapcase()
    for method, path, payload in (
            ('GET', target(identity, wrong_owner), None),
            ('POST', BASE + '/' + identity + '/renew', body(wrong_owner)),
            ('POST', BASE + '/' + identity + '/release', body(wrong_owner))):
        refused(method, path, payload, 404, 'playback-lease-not-found')
    for method, path, payload in (
            ('GET', target(identity, expected=actor.swapcase()), None),
            ('POST', BASE, body(expected=actor.swapcase(), create=True)),
            ('POST', BASE + '/' + identity + '/renew',
             body(expected=actor.swapcase())),
            ('POST', BASE + '/' + identity + '/release',
             body(expected=actor.swapcase()))):
        # Native actor IDs are lowercase GUID literals; require a distinct case.
        need(actor.swapcase() != actor, 'machine-playback-actor-case-fixture-invalid')
        refused(method, path, payload, 409, 'machine-actor-changed')
    checks.append('ordinal-owner-and-expected-actor-refusals-preserve-all-leases')

    time.sleep(.03)
    renewed = receipt(signed('POST', BASE + '/' + identity + '/renew', body()),
                      200, 'active', identity=identity)
    need(utc_ms(renewed['expiresAtUtc']) > utc_ms(first['expiresAtUtc']),
         'machine-playback-owner-renew-did-not-extend')
    checks.append('matching-owner-renew-native-expiry-extended')

    # Another actor's persisted lease cannot be adopted by this actor, even with
    # a matching caller-chosen owner literal. Only this private fixture is edited.
    native = row(identity)
    foreign_actor = uuid.uuid4().hex
    need(foreign_actor != actor, 'machine-playback-foreign-actor-collision')
    need(g.execute(host, 'UPDATE machine_playback_leases SET actor_user_id=? '
                   'WHERE id=?', (foreign_actor, identity)) == 1,
         'machine-playback-foreign-actor-fixture-write-invalid')
    need(row(identity) == dict(native, actor_user_id=foreign_actor),
         'machine-playback-foreign-actor-fixture-readback-invalid')
    for method, path, payload in (
            ('GET', target(identity), None),
            ('POST', BASE + '/' + identity + '/renew', body()),
            ('POST', BASE + '/' + identity + '/release', body())):
        refused(method, path, payload, 404, 'playback-lease-not-found')
    need(g.execute(host, 'UPDATE machine_playback_leases SET actor_user_id=? '
                   'WHERE id=?', (actor, identity)) == 1,
         'machine-playback-foreign-actor-restore-invalid')
    need(row(identity) == native, 'machine-playback-foreign-actor-restore-readback')
    checks.append('other-actor-ownership-cannot-be-acquired')

    # Exact body contract; duplicate properties are deliberately sent as bytes.
    invalid = [dict(body(create=True), extra=True),
               {'expectedActorUserId': actor, 'recordingId': rid},
               body('', create=True), body('x' * 129, create=True),
               dict(body(create=True), ownerId=7)]
    for payload in invalid:
        refused('POST', BASE, payload, 422)
    for operation in ('renew', 'release'):
        refused('POST', BASE + '/' + identity + '/' + operation,
                dict(body(), recordingId=rid), 422)
        before = rows()
        raw = ('{"expectedActorUserId":' + json.dumps(actor)
               + ',"ownerId":' + json.dumps(owner)
               + ',"ownerId":' + json.dumps(owner) + '}').encode('utf-8')
        response = signed('POST', BASE + '/' + identity + '/' + operation,
                          raw=raw)
        need(response[0] == 422 and rows() == before,
             'machine-playback-duplicate-body-not-rejected-unchanged')
    max_owner = 'O' * 128
    maximum = create(max_owner)
    release(maximum['id'], max_owner)
    checks.append('exact-bodies-duplicate-fields-owner-boundary-qualified')

    # Pending deletion must deny both caller types, including existing renewals.
    before_recording = host.rows('SELECT * FROM recordings WHERE id=?', (rid,))[0]
    need(g.execute(host, "UPDATE recordings SET deletion_state='pending' WHERE id=?",
                   (rid,)) == 1, 'machine-playback-pending-fixture-write-invalid')
    need(host.rows('SELECT * FROM recordings WHERE id=?', (rid,)) ==
         [dict(before_recording, deletion_state='pending')],
         'machine-playback-pending-fixture-readback-invalid')
    refused('POST', BASE, body(create=True), 409, 'recording-not-playable')
    refused('POST', BASE + '/' + identity + '/renew', body(),
            409, 'recording-not-playable')
    for path in ('/recordings/' + rid + '/playback-sessions',
                 '/playback-sessions/' + browser + '/renew'):
        before, browsers = rows(), browser_rows()
        code, dto = a.request(host, 'POST', path, {})
        need(code == 409 and isinstance(dto, dict)
             and dto.get('code') == 'recording-not-playable'
             and rows() == before and browser_rows() == browsers,
             'machine-playback-browser-pending-denial-invalid')
    need(g.execute(host, "UPDATE recordings SET deletion_state='none' WHERE id=?",
                   (rid,)) == 1, 'machine-playback-pending-restore-invalid')
    need(host.rows('SELECT * FROM recordings WHERE id=?', (rid,)) ==
         [before_recording], 'machine-playback-pending-restore-readback-invalid')
    checks.append('shared-deletion-pending-denies-browser-machine-create-and-renew')

    released = release(identity)
    need(release(identity) == released,
         'machine-playback-release-not-idempotent')
    status(identity, 'released')
    refused('POST', BASE + '/' + identity + '/renew', body(),
            410, 'playback-lease-expired')
    code, _ = a.request(host, 'DELETE', '/playback-sessions/' + browser)
    need(code == 204, 'machine-playback-browser-release-invalid')
    native_browser = host.rows('SELECT * FROM playback_leases WHERE id=?', (browser,))
    need(len(native_browser) == 1 and type(native_browser[0]['ended_ms']) is int,
         'machine-playback-browser-release-readback-invalid')
    census(0, 0)
    checks.append('matching-release-idempotent-original-expiry-no-renew-resurrection')

    # Bounded capacity fixture uses only the explicitly contracted table columns.
    # Long private expiries avoid conflating transport speed with capacity.
    before_capacity = rows()
    capacity_prefix = 'capacity-' + uuid.uuid4().hex + '-'
    capacity_expiry = int(time.time() * 1000) + 60000
    need(g.execute(host, '''WITH RECURSIVE n(i) AS (
        SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<128)
        INSERT INTO machine_playback_leases
        (id,recording_id,owner_id,actor_user_id,actor_auth_version,expires_ms,ended_ms)
        SELECT ? || i,?,?,?,?,?,NULL FROM n''',
        (capacity_prefix, rid, owner, actor, 1, capacity_expiry)) in (-1, 128),
        'machine-playback-capacity-fixture-write-invalid')
    capacity_rows = rows()
    added = [item for item in capacity_rows if item['id'].startswith(capacity_prefix)]
    need(len(added) == 128 and len(capacity_rows) == len(before_capacity) + 128
         and all(item['recording_id'] == rid and item['owner_id'] == owner
                 and item['actor_user_id'] == actor
                 and item['actor_auth_version'] == 1
                 and item['expires_ms'] == capacity_expiry
                 and item['ended_ms'] is None for item in added),
         'machine-playback-capacity-fixture-readback-invalid')
    census(128, 0)
    started = time.monotonic()
    refused('POST', BASE, body(create=True), 409, 'playback-capacity-exceeded')
    need(time.monotonic() - started < 5,
         'machine-playback-capacity-refusal-not-bounded')
    # Release one through the real endpoint; the next create must be admitted.
    release(added[0]['id'])
    admitted = create()
    census(128, 0)
    release(admitted['id'])
    ended = int(time.time() * 1000)
    need(g.execute(host, 'UPDATE machine_playback_leases SET ended_ms=? '
                   'WHERE substr(id,1,?)=? AND ended_ms IS NULL',
                   (ended, len(capacity_prefix), capacity_prefix)) == 127,
         'machine-playback-capacity-private-cleanup-invalid')
    need(all(item['ended_ms'] is not None for item in rows()
             if item['id'].startswith(capacity_prefix)),
         'machine-playback-capacity-cleanup-readback-invalid')
    census(0, 0)
    checks.append('128-active-server-capacity-immediate-conflict-release-reopens-slot')

    revoked = create()
    revoked_id = revoked['id']
    users = host.rows('SELECT * FROM users WHERE id=?', (actor,))
    need(len(users) == 1 and users[0]['auth_version'] == 1,
         'machine-playback-actor-revocation-baseline-invalid')
    need(g.execute(host, 'UPDATE users SET auth_version=2 WHERE id=? '
                   'AND auth_version=1', (actor,)) == 1,
         'machine-playback-actor-revocation-write-invalid')
    need(host.rows('SELECT * FROM users WHERE id=?', (actor,)) ==
         [dict(users[0], auth_version=2)],
         'machine-playback-actor-revocation-readback-invalid')
    try:
        for method, path, payload in (
                ('GET', target(revoked_id), None),
                ('POST', BASE, body(create=True)),
                ('POST', BASE + '/' + revoked_id + '/renew', body()),
                ('POST', BASE + '/' + revoked_id + '/release', body())):
            refused(method, path, payload, 403, 'machine-actor-revoked')
        need(row(revoked_id)['expires_ms'] > int(time.time() * 1000),
             'machine-playback-revocation-test-overran-active-fixture')
        census(1, 0)
        checks.append('revoked-actor-all-operations-refused-no-new-rows-still-counted')
    finally:
        # Restore only this synthetic private fixture so real release can clean up.
        need(g.execute(host, 'UPDATE users SET auth_version=1 WHERE id=? '
                       'AND auth_version=2', (actor,)) == 1,
             'machine-playback-private-actor-restore-invalid')
        need(host.rows('SELECT * FROM users WHERE id=?', (actor,)) == users,
             'machine-playback-private-actor-restore-readback-invalid')
    release(revoked_id)
    census(0, 0)

    expiring = create()
    expiring_id = expiring['id']
    before_expiry = rows()
    census(1, 0)
    deadline = time.monotonic() + 9
    while int(time.time() * 1000) <= utc_ms(expiring['expiresAtUtc']):
        need(time.monotonic() < deadline,
             'machine-playback-six-second-expiry-timeout')
        time.sleep(.05)
    need(rows() == before_expiry,
         'machine-playback-elapsed-expiry-implicitly-mutated-rows')
    expired = status(expiring_id, 'expired')
    need(expired['expiresAtUtc'] == expiring['expiresAtUtc'],
         'machine-playback-expired-status-lost-original-expiry')
    refused('POST', BASE + '/' + expiring_id + '/renew', body(),
            410, 'playback-lease-expired')
    census(0, 0)
    need(rows() == before_expiry and row(expiring_id)['ended_ms'] is None,
         'machine-playback-expiry-or-refusal-cleaned-native-row')
    checks.append('actual-six-second-expiry-status-readonly-no-renew-resurrection')
    need(host.rows('SELECT * FROM jobs WHERE id=?', (jid,)) == jobs
         and host.rows('SELECT * FROM recordings WHERE id=?', (rid,)) == recording,
         'machine-playback-final-synthetic-lifecycle-mutated')
    invariants()
    checks.append('final-native-sources-catalogue-sessions-zero-network-invariants')
    key = None


def main():
    result = {'passed': False, 'scope': 'private-native-machine-playback-http',
              'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() ==
             (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        need(artifact.is_relative_to(g.core.SCRATCH.resolve()),
             'candidate-not-private-scratch')
        for path in (g.core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')

        def traced(host, server, name, checks, work):
            try:
                qualify(host, server, name, checks, work)
            except AssertionError as error:
                if str(error) == MISSING:
                    result['observedFailure'] = MISSING
                raise

        case = g.run_case(artifact, 'machine-playback-http', traced)
        result.update(passed=case['passed'], case=case,
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
