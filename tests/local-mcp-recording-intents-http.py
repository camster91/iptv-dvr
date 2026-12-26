"""Private native recording vertical tracer; Windows, Python 3.11 stdlib.
New machine contracts, initially expected RED. No production media operations.
Run explicitly with one private candidate artifact argument.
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
import threading
import time
import uuid
from urllib.parse import urlencode


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


storage = load('recording_machine_storage', 'local-mcp-storage-control-http.py')
metadata = load('recording_machine_metadata', 'local-mcp-metadata-http.py')
writes = storage.writes
fixture, auth, core, base, need = (storage.fixture, storage.auth, storage.core,
                                  storage.base, storage.need)
PREFIX = fixture.PREFIX
CHECKS = []
SELECTION = {'airingId', 'feedId', 'prePaddingSeconds', 'postPaddingSeconds',
             'activateFeed', 'acknowledgeUnverifiedCompatibility', 'acknowledgeLateStart'}
REVIEW = {'airingId', 'feedId', 'confirmationAllowed', 'blockers', 'activationRequired',
          'compatibility', 'lateStart', 'catalogueVersion', 'settingsVersion'}
COMMITTED = {'clientIntentKey', 'state', 'jobId', 'recordingId', 'programmeId',
             'feedId', 'resultCode'}
PROBLEM = {'type', 'code', 'title', 'status'}


def freeze(value):
    return json.dumps(value, separators=(',', ':'), allow_nan=False).encode('utf-8')


def decode(response):
    def unique(pairs):
        result = {}
        for name, value in pairs:
            need(name not in result, 'response-duplicate-field')
            result[name] = value
        return result
    def nonfinite(value):
        raise AssertionError('response-nonfinite-number')
    value = json.loads(response[2], object_pairs_hook=unique, parse_constant=nonfinite)
    need(isinstance(value, dict), 'response-object-required')
    return value


def problem(dto, status, code):
    if code.startswith('machine-'):
        need(dto == {'code': code}, 'machine-problem-shape-invalid')
        return
    need(set(dto) == PROBLEM and dto['type'] == 'about:blank'
         and dto['code'] == dto['title'] == code
         and type(dto['status']) is int and dto['status'] == status,
         'machine-problem-shape-invalid')


def mutate(host, sql, args):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            need(db.execute(sql, args).rowcount == 1, 'private-seed-row-not-unique')


def exercise(host):
    # Observe this fixture's actual setup inputs, without replacing authentication,
    # randomness, DPAPI, ACL enforcement, HTTP, or any server service.
    login = {}
    original_request = host.request
    def setup_request(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup':
            value = args[0]
            login.update(username=value['username'], password=value['password'])
        return original_request(method, path, *args, **kwargs)
    host.request = setup_request
    try:
        base.exercise(host)
    finally:
        host.request = original_request
    need(set(login) == {'username', 'password'}, 'private-login-unavailable')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    actor = host.rows('SELECT id FROM users')[0]['id']
    server = metadata.Metadata()
    thread = threading.Thread(target=server.serve_forever,
                              kwargs={'poll_interval': .1}, daemon=True)
    thread.start()
    hits = secrets_before = None
    try:
        # Existing native fixture start explicitly permits its owned synthetic
        # loopback metadata. Programmes remain six hours future; streams are 410.
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        core.memory_guard()
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        login.clear()
        source = host.request('POST', '/sources', {
            'name': 'Owned recording intent fixture', 'enabled': True,
            'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})['id']
        client = auth.Client(host.origin)
        csrf = client.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'anonymous-csrf-not-200')
        client.csrf = auth.object_body(csrf).get('csrfToken')
        need(isinstance(client.csrf, str) and len(client.csrf) >= 32
             and any(c.name == 'dvr_csrf' and c.value == client.csrf for c in client.jar),
             'anonymous-csrf-cookie-missing')

        def request(method, target, raw=b''):
            # Freeze raw body first; authenticate response before parsing/status.
            proof = auth.request_proof(key, method, target, raw)
            response = client.rawsend(method, target, raw, proof)
            auth.verify_response(response, key, proof)
            return response

        version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        refresh = request('POST', '/api/local-mcp/v1/control/providers/' + source + '/refresh',
                          freeze({'expectedActorUserId': actor, 'expectedSourceVersion': version}))
        need(refresh[0] == 200, 'private-metadata-import-failed')
        hits = server.counts()
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'private-metadata-network-invalid')
        secrets_before = auth.secret_files(host.state)
        airings = host.rows('SELECT id,start_ms,end_ms FROM guide_airings WHERE current=1')
        feeds = host.rows('SELECT id,enabled FROM channels WHERE source_id=? ORDER BY id', (source,))
        need(len(airings) == 1 and len(feeds) == 2 and all(f['enabled'] == 1 for f in feeds),
             'private-import-selection-invalid')
        for item in feeds:
            updated = host.request('PATCH', '/channels/' + item['id'], {'enabled': False})
            need(updated['enabled'] is False or updated['enabled'] == 0, 'fixture-feed-disable-failed')
        airing, feed = airings[0], feeds[0]
        need(airing['start_ms'] > int(time.time() * 1000) + 5 * 3600000,
             'private-airing-not-safely-future')
        selection = {'airingId': airing['id'], 'feedId': feed['id'],
                     'prePaddingSeconds': 60, 'postPaddingSeconds': 120,
                     'activateFeed': True, 'acknowledgeUnverifiedCompatibility': True,
                     'acknowledgeLateStart': False}
        need(set(selection) == SELECTION, 'selection-contract-invalid')

        def review_target(expected=actor, values=None):
            chosen = selection if values is None else values
            pairs = [('expectedActorUserId', expected)]
            for name in ('airingId', 'feedId', 'prePaddingSeconds', 'postPaddingSeconds',
                         'activateFeed', 'acknowledgeUnverifiedCompatibility', 'acknowledgeLateStart'):
                value = chosen[name]
                pairs.append((name, str(value).lower() if type(value) is bool else str(value)))
            return PREFIX + 'recording-readiness?' + urlencode(pairs)

        def receipt_target(intent_key, expected=actor):
            return PREFIX + 'recording-intents/' + intent_key + '?' + urlencode(
                {'expectedActorUserId': expected})

        def unchanged(label, method, target, raw=b'', status=200, code=None):
            before = writes.database(host)
            files = fixture.inventory(host)
            try:
                response = request(method, target, raw)
                if label == 'first-readiness':
                    # HMAC has already been verified above. A current missing
                    # route must be the actual authenticated finite dispatcher error.
                    if response[0] == 404:
                        problem(decode(response), 404, 'machine-route-not-found')
                    need(response[0] != 404, 'machine-recording-readiness-missing')
                need(response[0] == status, 'recording-http-status-invalid')
                dto = decode(response)
                if code is not None:
                    problem(dto, status, code)
                CHECKS.append(label)
                return dto
            finally:
                need(writes.database(host) == before, 'read-or-rejection-mutated-database')
                need(fixture.inventory(host) == files, 'read-or-rejection-created-files')

        def validate_review(dto):
            need(set(dto) == REVIEW and dto['airingId'] == airing['id']
                 and dto['feedId'] == feed['id']
                 and type(dto['confirmationAllowed']) is bool
                 and type(dto['activationRequired']) is bool
                 and dto['compatibility'] == 'unverified' and dto['lateStart'] is False
                 and isinstance(dto['blockers'], list)
                 and all(isinstance(c, str) and re.fullmatch('[a-z][a-z0-9-]{0,79}', c)
                         for c in dto['blockers'])
                 and isinstance(dto['catalogueVersion'], str)
                 and re.fullmatch('[0-9a-fA-F]{64}', dto['catalogueVersion'])
                 and type(dto['settingsVersion']) is int and dto['settingsVersion'] > 0,
                 'recording-review-shape-invalid')
            need(dto['settingsVersion'] == host.rows('SELECT version FROM settings WHERE id=1')[0]['version'],
                 'recording-review-settings-version-invalid')

        blocked = unchanged('first-readiness', 'GET', review_target())
        validate_review(blocked)
        need(blocked['confirmationAllowed'] is False and blocked['blockers']
             and blocked['activationRequired'] is True and not host.media.exists(),
             'unapproved-review-not-truthfully-blocked')
        # Exact existing authenticated UI approval flow, solely for this root.
        settings = host.request('GET', '/settings')
        need(settings['storageRoot'] == str(host.media), 'private-root-disclosure-mismatch')
        available = settings['availableFreeBytes']
        need(type(available) is int and available > 16777216, 'private-disk-space-insufficient')
        reserve = min(67108864, available // 2)
        host.request('PATCH', '/settings', {
            'freeSpaceReserveBytes': reserve, 'quotaBytes': reserve + 268435456,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True})
        need(host.media.is_dir() and not any(host.media.iterdir()), 'private-storage-approval-failed')
        need(host.rows('SELECT retention_enabled FROM settings WHERE id=1') == [{'retention_enabled': 0}],
             'private-approval-enabled-retention')
        host.request('DELETE', '/session')
        review = unchanged('approved-readiness', 'GET', review_target())
        validate_review(review)
        need(review['confirmationAllowed'] is True and review['blockers'] == []
             and review['activationRequired'] is True, 'approved-selection-not-ready')
        intent = {'expectedActorUserId': actor, 'clientIntentKey': str(uuid.uuid4()),
                  **selection, 'expectedCatalogueVersion': review['catalogueVersion'],
                  'expectedSettingsVersion': review['settingsVersion']}
        original = freeze(intent)
        post_path = PREFIX + 'recording-intents'

        # One durable saved refusal, guaranteed stale before activation/publication.
        refused_body = dict(intent, clientIntentKey=str(uuid.uuid4()),
                            expectedSettingsVersion=review['settingsVersion'] + 1)
        refused_raw = freeze(refused_body)
        before = writes.database(host)
        response = request('POST', post_path, refused_raw)
        need(response[0] == 409, 'saved-refusal-status-invalid')
        refused = decode(response)
        need(set(refused) == PROBLEM | {'clientIntentKey', 'state'}
             and refused == {'type': 'about:blank', 'code': 'recording-review-stale',
                             'title': 'recording-review-stale', 'status': 409,
                             'clientIntentKey': refused_body['clientIntentKey'], 'state': 'refused'},
             'saved-refusal-payload-invalid')
        after = writes.database(host)
        need(set(after) == set(before) and all(after[t] == before[t] for t in before
                                             if t != 'recording_intents'),
             'saved-refusal-changed-producers')
        old_receipts = before['recording_intents']
        added = [r for r in after['recording_intents'] if r not in old_receipts]
        need(len(after['recording_intents']) == len(old_receipts) + 1 and len(added) == 1
             and all(r in after['recording_intents'] for r in old_receipts),
             'saved-refusal-row-count-invalid')
        saved = added[0]
        need(saved['user_id'] == actor and saved['client_key'] == refused_body['clientIntentKey']
             and saved['state'] == 'refused' and saved['saved_status'] == 409
             and saved['result_code'] == 'recording-review-stale'
             and saved['job_id'] is None and saved['programme_id'] is None
             and saved['channel_id'] == feed['id'] and json.loads(saved['saved_payload']) == refused,
             'saved-refusal-row-invalid')
        need(unchanged('saved-refusal-read', 'GET', receipt_target(refused_body['clientIntentKey'])) == refused,
             'saved-refusal-readback-changed')
        need(unchanged('saved-refusal-replay', 'POST', post_path, refused_raw, 409) == refused,
             'saved-refusal-replay-changed')

        before = writes.database(host)
        response = request('POST', post_path, original)
        need(response[0] == 201, 'machine-recording-intent-commit-missing')
        committed = decode(response)
        need(set(committed) == COMMITTED and committed['clientIntentKey'] == intent['clientIntentKey']
             and committed['state'] == 'committed' and committed['feedId'] == feed['id']
             and committed['resultCode'] == 'scheduled-with-unverified-compatibility'
             and all(isinstance(committed[n], str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', committed[n])
                     for n in ('jobId', 'recordingId', 'programmeId')),
             'committed-receipt-invalid')
        after = writes.database(host)
        need(set(after) == set(before) and all(after[t] == before[t] for t in before
             if t not in {'channels', 'programmes', 'jobs', 'recordings', 'recording_intents'}),
             'commit-changed-unrelated-tables')
        for table in ('jobs', 'recordings', 'recording_intents'):
            need(len(after[table]) == len(before[table]) + 1
                 and all(r in after[table] for r in before[table]), 'commit-row-count-invalid')
        jobs = host.rows('SELECT * FROM jobs')
        recordings = host.rows('SELECT * FROM recordings')
        need(len(jobs) == len(recordings) == 1, 'commit-created-duplicate-producers')
        job, recording = jobs[0], recordings[0]
        need(job['id'] == committed['jobId'] and job['recording_id'] == committed['recordingId']
             and job['channel_id'] == feed['id'] and job['programme_id'] == committed['programmeId']
             and job['state'] == 'scheduled' and job['start_ms'] == airing['start_ms'] - 60000
             and job['end_ms'] == airing['end_ms'] + 120000
             and recording['id'] == committed['recordingId'] and recording['job_id'] == job['id']
             and recording['status'] == 'growing' and recording['capture_phase'] == 'scheduled'
             and recording['started_ms'] is None and recording['has_media'] == 0,
             'scheduled-native-producer-shape-invalid')
        need(host.rows('SELECT id FROM programmes WHERE airing_id=? AND channel_id=?',
                       (airing['id'], feed['id'])) == [{'id': committed['programmeId']}],
             'commit-projection-mismatch')
        expected_channels = [dict(r) for r in before['channels']]
        selected = writes.row({'channels': expected_channels}, 'channels', feed['id'])
        selected.update(enabled=1, version=selected['version'] + 1)
        need(sorted(expected_channels, key=lambda r: r['id']) ==
             sorted(after['channels'], key=lambda r: r['id']), 'commit-feed-activation-invalid')
        receipt = host.rows('SELECT * FROM recording_intents WHERE user_id=? AND client_key=?',
                            (actor, intent['clientIntentKey']))
        need(len(receipt) == 1 and receipt[0]['state'] == 'committed'
             and receipt[0]['saved_status'] == 201 and receipt[0]['job_id'] == job['id']
             and receipt[0]['programme_id'] == committed['programmeId']
             and receipt[0]['channel_id'] == feed['id']
             and json.loads(receipt[0]['saved_payload']) == committed,
             'committed-persistence-mismatch')
        CHECKS.append('future-exact-feed-commit')
        need(unchanged('committed-read', 'GET', receipt_target(intent['clientIntentKey'])) == committed,
             'committed-readback-changed')
        need(unchanged('exact-body-replay', 'POST', post_path, original) == committed,
             'committed-replay-changed')
        unchanged('changed-padding-same-key', 'POST', post_path,
                  freeze(dict(intent, postPaddingSeconds=121)), 409, 'recording-intent-body-conflict')
        unchanged('missing-receipt', 'GET', receipt_target(str(uuid.uuid4())),
                  status=404, code='recording-intent-not-found')
        wrong = uuid.uuid4().hex
        need(wrong != actor, 'wrong-actor-probe-collision')
        unchanged('wrong-actor-read', 'GET', receipt_target(intent['clientIntentKey'], wrong),
                  status=409, code='machine-actor-changed')
        unchanged('wrong-actor-post', 'POST', post_path,
                  freeze(dict(intent, expectedActorUserId=wrong)), 409, 'machine-actor-changed')
        unchanged('wrong-actor-readiness', 'GET', review_target(wrong),
                  status=409, code='machine-actor-changed')
        # Small strict structural probes; signed bytes are never reconstructed.
        for field, value in (('activateFeed', 1), ('prePaddingSeconds', True),
                             ('postPaddingSeconds', 120.0)):
            unchanged('strict-' + field.lower(), 'POST', post_path,
                      freeze(dict(intent, clientIntentKey=str(uuid.uuid4()), **{field: value})),
                      422, 'machine-control-body-invalid')
        duplicate = original[:-1] + b',"activateFeed":true}'
        unchanged('duplicate-body-field', 'POST', post_path, duplicate,
                  422, 'machine-control-body-invalid')
        for label, target in (
            ('uppercase-key', receipt_target(intent['clientIntentKey'].upper())),
            ('escaped-key', receipt_target('%' + format(ord(intent['clientIntentKey'][0]), '02X')
                                           + intent['clientIntentKey'][1:]))):
            unchanged(label, 'GET', target, status=422, code='machine-control-target-invalid')
        unchanged('duplicate-readiness-query', 'GET', review_target() + '&activateFeed=true',
                  status=422, code='machine-control-query-invalid')
        mutate(host, 'UPDATE users SET auth_version=2 WHERE id=? AND auth_version=1', (actor,))
        try:
            for label, method, target, raw in (
                ('revoked-readiness', 'GET', review_target(), b''),
                ('revoked-commit', 'POST', post_path, original),
                ('revoked-read', 'GET', receipt_target(intent['clientIntentKey']), b'')):
                unchanged(label, method, target, raw, 403, 'machine-actor-revoked')
        finally:
            # Private fixture restoration only; never operational actor rebinding.
            mutate(host, 'UPDATE users SET auth_version=1 WHERE id=? AND auth_version=2', (actor,))
        need(not any(c.name == 'dvr_session' for c in client.jar), 'machine-created-session')
    finally:
        login.clear()
        core.stop(host.p)
        need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)
        need(not thread.is_alive(), 'metadata-thread-survived')
        need(server.counts()['stream'] == 0 and server.counts()['other'] == 0,
             'recording-tracer-fetched-stream')
        if hits is not None:
            need(server.counts() == hits, 'recording-workflow-refetched-provider')
        need(credential.read_bytes() == encrypted, 'machine-credential-changed')
        if secrets_before is not None:
            need(auth.secret_files(host.state) == secrets_before, 'recording-workflow-changed-secrets')
        need(not host.media.exists() or not any(host.media.rglob('*')), 'recording-workflow-created-media')
        need(host.rows('SELECT COUNT(*) n FROM ingest_leases')[0]['n'] == 0,
             'recording-workflow-acquired-ingest')
        need(host.rows('SELECT COUNT(*) n FROM jobs WHERE start_ms<=?',
                       (int(time.time() * 1000) + 4 * 3600000,))[0]['n'] == 0,
             'recording-job-outside-safe-future')


def main():
    result = {'passed': False, 'count': 0, 'checkNames': CHECKS, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='recording-machine-', dir=core.SCRATCH)), core.SCRATCH)
        env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_TEST_FAKE_SECRET_STORE='false',
                   DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'recording-machine-fixture-failed'
    finally:
        try:
            if host is not None:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                need(root.resolve() != core.SCRATCH.resolve(), 'cleanup-root-invalid')
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
