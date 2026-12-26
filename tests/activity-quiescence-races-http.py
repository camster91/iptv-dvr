"""Private native HTTP coverage: drain timeout and browser lease census.

The recording/job pair is a synthetic lifecycle fixture, not admitted scheduling
or playable/decoded media. Browser leases and authentication are genuine HTTP.
No SDK work or production edits.
"""
from __future__ import annotations

from concurrent.futures import Future
import copy
import http.cookiejar
import importlib.util
import json
import os
from pathlib import Path
import sys
import threading
import time
import urllib.request
import uuid

SPEC = importlib.util.spec_from_file_location(
    'activity_quiescence_http', Path(__file__).with_name('activity-quiescence-http.py'))
assert SPEC is not None and SPEC.loader is not None
a = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(a)
g, need = a.g, a.need
CASES = ('drain-timeout-pending-import', 'browser-playback-census')


def login_fixture(host, server, configured):
    login = {}
    original = host.request

    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/session':
            payload = args[0] if args else kwargs.get('body')
            if isinstance(payload, dict):
                login.update(username=payload.get('username'),
                             password=payload.get('password'))
        return original(method, path, *args, **kwargs)

    try:
        host.request = capture
        try:
            fixture = g.setup(host, server, configured)
        finally:
            host.request = original
        need(set(login) == {'username', 'password'} and all(
            isinstance(value, str) and value for value in login.values()),
            'race-genuine-login-unavailable')
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        return fixture
    finally:
        host.request = original
        login.clear()


def authenticated_opener(host):
    jars = [handler.cookiejar for handler in host.opener.handlers
            if hasattr(handler, 'cookiejar')]
    need(len(jars) == 1, 'race-cookiejar-not-unique')
    jar = http.cookiejar.CookieJar()
    for cookie in jars[0]:
        jar.set_cookie(copy.copy(cookie))
    need(any(cookie.name == 'dvr_session' for cookie in jar),
         'race-genuine-session-missing')
    return urllib.request.build_opener(
        urllib.request.ProxyHandler({}), g.support.NoRedirect(),
        urllib.request.HTTPCookieProcessor(jar))


def launch(operation):
    future = Future()

    def run():
        try:
            future.set_result(operation())
        except BaseException as error:
            future.set_exception(error)

    thread = threading.Thread(target=run, daemon=True)
    return thread, future


def activity(host, state, leases=0, scheduled=0):
    status, dto = a.request(host, 'GET', '/activity')
    need(status == 200 and isinstance(dto, dict), 'race-activity-get-invalid')
    need(dto.get('quiescenceState') == state
         and dto.get('browserPlaybackLeases') == leases
         and dto.get('futureScheduledJobs') == scheduled
         and dto.get('canStop') is False
         and dto.get('stopAuthorization') == 'unavailable'
         and type(dto.get('machinePlaybackLeases')) is int
         and dto['machinePlaybackLeases'] == 0
         and dto.get('machinePlaybackState') == 'supported'
         and dto.get('admissionCoverage') == 'http-and-hosted-producers',
         'race-activity-census-invalid')
    for field in ('activeOperations', 'browserPlaybackLeases',
                  'unreleasedIngestLeases', 'unresolvedFinalizationOutputs',
                  'activeJobs', 'futureScheduledJobs'):
        need(type(dto.get(field)) is int and dto[field] >= 0,
             'race-activity-count-invalid')
    need(dto['unreleasedIngestLeases'] == dto['unresolvedFinalizationOutputs']
         == dto['activeJobs'] == 0, 'race-unexpected-native-work')
    if state == 'held':
        need(dto['activeOperations'] == 0, 'race-held-operation-count-invalid')
    return dto


def drain_timeout(host, server, case, checks, work):
    actor, source, key, machine, _ = login_fixture(host, server, True)
    checks.append('genuine-native-setup-browser-relogin-configured-source')
    a.read_activity(host, 'open')
    baseline = host.rows('SELECT * FROM sources WHERE id=?', (source,))
    need(len(baseline) == 1 and baseline[0]['version'] == 1
         and server.counts() == g.ZERO, 'race-import-baseline-invalid')
    server.hold_path = '/playlist.m3u'
    thread, pending = launch(lambda: g.send(
        machine, key, g.envelope(actor, source, key, 1)))
    work.update(thread=thread, future=pending)
    thread.start()
    begin_thread = None
    try:
        need(server.entered.wait(timeout=5), 'race-network-barrier-not-entered')
        need(not pending.done(), 'race-import-not-pending')
        checks.append('actual-playlist-http-barrier-proves-import-pending')
        opener = authenticated_opener(host)
        begin_thread, begun = launch(lambda: a.request(
            host, 'POST', '/activity/quiescence',
            {'drainTimeoutMs': 200, 'holdMs': 1000}, opener=opener))
        begin_thread.start()
        deadline = time.monotonic() + 2
        while True:
            status, dto = a.request(host, 'GET', '/activity')
            need(status == 200 and isinstance(dto, dict),
                 'race-draining-probe-invalid')
            if dto.get('quiescenceState') == 'draining':
                need(type(dto.get('activeOperations')) is int
                     and dto['activeOperations'] >= 1 and not pending.done(),
                     'race-draining-without-existing-operation')
                break
            need(not begun.done() and time.monotonic() < deadline,
                 'race-draining-not-observed')
        a.refusal(a.request(host, 'POST', '/sources', {
            'id': source, 'name': 'Owned refused race rename', 'enabled': True}),
            503, 'activity-quiescing')
        need(host.rows('SELECT * FROM sources WHERE id=?', (source,)) == baseline,
             'race-refused-source-mutation-persisted')
        checks.append('observed-draining-refuses-authenticated-source-mutation')
        a.refusal(begun.result(timeout=3), 503, 'activity-drain-timeout')
        begin_thread.join(timeout=1)
        need(not begin_thread.is_alive(), 'race-begin-thread-survived')
        dto = activity(host, 'open')
        need(dto['activeOperations'] >= 1 and not pending.done()
             and not server.barrier_expired.is_set(),
             'race-timeout-did-not-reopen-pending-import')
        checks.append('finite-drain-timeout-reopens-while-original-import-pending')
        server.release.set()
        response = pending.result(timeout=30)
        receipt = g.support.decode(response)
        need(response[0] == 200 and receipt.get('sourceId') == source
             and receipt.get('version') == 2
             and receipt.get('metadataOnly') is True,
             'race-original-signed-import-not-successful')
        thread.join(timeout=2)
        rows = host.rows('SELECT * FROM sources WHERE id=?', (source,))
        need(not thread.is_alive() and len(rows) == 1
             and rows[0]['version'] == 2
             and rows[0]['last_import_ms'] == receipt.get('lastImportMs')
             and server.counts() == g.support.HITS
             and server.counts()['stream'] == server.counts()['other'] == 0
             and not server.barrier_expired.is_set(),
             'race-original-import-final-invariants-invalid')
        checks.append('original-signed-import-publishes-version-two-zero-streams')
    finally:
        server.release.set()
        if begin_thread is not None:
            begin_thread.join(timeout=6)
            need(not begin_thread.is_alive(), 'race-begin-cleanup-thread-survived')


def insert_fixture_row(host, table, values):
    # Restrict SQL to these private lifecycle tables and explicit known columns.
    need(table in ('jobs', 'recordings'), 'race-fixture-table-invalid')
    schema = host.rows('PRAGMA table_info(' + table + ')')
    names = {row['name'] for row in schema}
    need({'id', 'state' if table == 'jobs' else 'status'} <= names,
         'race-fixture-schema-invalid')
    required = {row['name'] for row in schema
                if row['notnull'] and row['dflt_value'] is None}
    need(required <= set(values), 'race-fixture-required-column-unsupported')
    columns = [name for name in values if name in names]
    need(all(name.replace('_', '').isalnum() for name in columns),
         'race-fixture-column-invalid')
    sql = ('INSERT INTO ' + table + '(' + ','.join(columns) + ') VALUES('
           + ','.join('?' for _ in columns) + ')')
    need(g.execute(host, sql, tuple(values[name] for name in columns)) == 1,
         'race-fixture-insert-not-unique')


def playback_census(host, server, case, checks, work):
    # Set before g.setup starts the owned child. No fixture environment override.
    host.env['Dvr__PlaybackLeaseSeconds'] = '6'
    host.env['Dvr__PlaybackRenewSeconds'] = '2'
    _, source, key, _, _ = login_fixture(host, server, False)
    key = None
    a.read_activity(host, 'open')
    rid, jid = uuid.uuid4().hex, uuid.uuid4().hex
    now = int(time.time() * 1000)
    # Future scheduled job prevents dispatch; growing/scheduled is intentionally
    # synthetic. No stream, media file, scheduling admission or decode is claimed.
    insert_fixture_row(host, 'jobs', {
        'id': jid, 'recording_id': rid, 'programme_id': None,
        'channel_id': 'synthetic-unresolved-channel', 'title': 'Owned synthetic lease census',
        'state': 'scheduled', 'start_ms': now + 86400000,
        'end_ms': now + 86460000, 'created_ms': now,
        'pre_padding_seconds': 0, 'post_padding_seconds': 0,
        'version': 1})
    insert_fixture_row(host, 'recordings', {
        'id': rid, 'job_id': jid, 'title': 'Owned synthetic lease census',
        'status': 'growing', 'capture_phase': 'scheduled',
        'deletion_state': 'none', 'has_media': 0, 'created_ms': now,
        'started_ms': None, 'finished_ms': None, 'keep_flag': 0,
        'gap_count': 0, 'coverage_uncertain': 0, 'version': 1})
    checks.append('synthetic-private-scheduled-job-growing-recording-no-media')

    def create():
        status, dto = a.request(host, 'POST',
                                '/recordings/' + rid + '/playback-sessions', {})
        need(status == 201 and isinstance(dto, dict)
             and isinstance(dto.get('id'), str)
             and dto.get('recordingId') == rid and dto.get('leaseSeconds') == 6,
             'race-genuine-playback-lease-create-invalid')
        return dto['id']

    def end(identity):
        status, _ = a.request(host, 'DELETE', '/playback-sessions/' + identity)
        need(status == 204, 'race-genuine-playback-lease-delete-invalid')

    first, second = create(), create()
    need(first != second, 'race-playback-identities-not-distinct')
    activity(host, 'open', 2, 1)
    end(first)
    activity(host, 'open', 1, 1)
    checks.append('two-genuine-browser-leases-count-two-delete-one-count-one')
    identity = None
    try:
        status, dto = a.request(host, 'POST', '/activity/quiescence',
                               {'drainTimeoutMs': 1000, 'holdMs': 30000})
        need(status == 200 and isinstance(dto, dict)
             and dto.get('browserPlaybackLeases') == 1
             and dto.get('canStop') is False
             and isinstance(dto.get('id'), str),
             'race-playback-held-receipt-invalid')
        identity = dto['id']
        need(uuid.UUID(identity).int != 0, 'race-playback-hold-id-invalid')
        activity(host, 'held', 1, 1)
        before = host.rows('SELECT * FROM playback_leases ORDER BY id')
        a.refusal(a.request(host, 'POST',
                            '/recordings/' + rid + '/playback-sessions', {}),
                  503, 'activity-quiescing')
        a.refusal(a.request(host, 'POST',
                            '/playback-sessions/' + second + '/renew', {}),
                  503, 'activity-quiescing')
        need(host.rows('SELECT * FROM playback_leases ORDER BY id') == before,
             'race-held-playback-create-or-renew-mutated-leases')
        activity(host, 'held', 1, 1)
        checks.append('held-census-retains-one-no-stop-create-renew-refused-unchanged')
    finally:
        if identity is not None:
            status, _ = a.request(host, 'DELETE', '/activity/quiescence/' + identity)
            need(status == 204, 'race-playback-hold-release-invalid')
    end(second)
    activity(host, 'open', 0, 1)
    third = create()
    activity(host, 'open', 1, 1)
    deadline = time.monotonic() + 8
    while True:
        status, dto = a.request(host, 'GET', '/activity')
        need(status == 200 and isinstance(dto, dict)
             and dto.get('quiescenceState') == 'open'
             and dto.get('canStop') is False,
             'race-expiry-activity-invalid')
        count = dto.get('browserPlaybackLeases')
        need(type(count) is int and count in (0, 1), 'race-expiry-count-invalid')
        if count == 0:
            break
        need(time.monotonic() < deadline, 'race-six-second-lease-expiry-timeout')
        time.sleep(.025)
    rows = host.rows('SELECT ended_ms,expires_ms FROM playback_leases WHERE id=?',
                     (third,))
    need(len(rows) == 1 and rows[0]['ended_ms'] is None
         and rows[0]['expires_ms'] <= int(time.time() * 1000)
         and server.counts() == g.ZERO,
         'race-expiry-or-zero-stream-invariants-invalid')
    activity(host, 'open', 0, 1)
    checks.append('real-six-second-lease-expiration-no-expiry-mutation-zero-streams')


def main():
    result = {'passed': False, 'scope': 'private-native-activity-race-coverage',
              'cases': [], 'count': 0, 'cleanupVerified': False}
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
        for name, callback in zip(CASES, (drain_timeout, playback_census)):
            result['cases'].append(g.run_case(artifact, name, callback))
        result['count'] = sum(case['count'] for case in result['cases'])
        result['cleanupVerified'] = all(
            case['cleanupVerified'] for case in result['cases'])
        result['passed'] = len(result['cases']) == len(CASES) and all(
            case['passed'] for case in result['cases'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
