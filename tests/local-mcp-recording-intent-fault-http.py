"""Private native recording intent fault qualification; Windows Python 3.11.

Explicit private candidate only. BEFORE receipt INSERT ABORT is not a COMMIT
acknowledgement fault. Discarding a real reply body is not a network failure.
Only verified original-key GET plus native rows establishes recovery.
"""
from __future__ import annotations
from contextlib import closing, contextmanager
import http.client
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
import urllib.request
import uuid
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'recording_positive', Path(__file__).with_name('local-mcp-recording-intents-http.py'))
assert SPEC is not None and SPEC.loader is not None
positive = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(positive)
fixture, auth, core, base, writes, need = (
    positive.fixture, positive.auth, positive.core, positive.base,
    positive.writes, positive.need)
PREFIX = positive.PREFIX
CHECKS = []
TRIGGER = 'owned_recording_intent_fault'


def checked(label, condition):
    need(condition, label)
    CHECKS.append(label)


def sql(host, statement):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            db.execute(statement)


def dto(response):
    need(response[1] in ('application/json', 'application/problem+json')
         and len(response[2]) <= 16384, 'response-not-finite-json')
    return positive.decode(response)


@contextmanager
def ready(host):
    # Run only the existing base setup, never the recording exercise which
    # publishes a job and stops its Host and provider.
    login = {}
    original_request = host.request
    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup':
            value = args[0]
            login.update(username=value['username'], password=value['password'])
        return original_request(method, path, *args, **kwargs)
    host.request = capture
    try:
        base.exercise(host)
    finally:
        host.request = original_request
    need(set(login) == {'username', 'password'}, 'private-login-unavailable')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    need(len(key) == 32, 'native-key-size-invalid')
    users = host.rows('SELECT id FROM users')
    need(len(users) == 1, 'private-actor-not-unique')
    actor = users[0]['id']
    server = positive.metadata.Metadata()
    thread = threading.Thread(target=server.serve_forever,
                              kwargs={'poll_interval': .1}, daemon=True)
    thread.start()
    hits = secrets_before = machine_before = None
    try:
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        core.memory_guard()
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        login.clear()
        source = host.request('POST', '/sources', {
            'name': 'Owned recording fault fixture', 'enabled': True,
            'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})['id']
        client = auth.Client(host.origin)
        csrf = client.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'anonymous-csrf-not-200')
        client.csrf = dto(csrf).get('csrfToken')
        need(isinstance(client.csrf, str) and len(client.csrf) >= 32
             and any(c.name == 'dvr_csrf' and c.value == client.csrf for c in client.jar),
             'anonymous-csrf-cookie-missing')
        def request(method, target, raw=b''):
            proof = auth.request_proof(key, method, target, raw)
            response = client.rawsend(method, target, raw, proof)
            auth.verify_response(response, key, proof)
            return response
        version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        response = request('POST', '/api/local-mcp/v1/control/providers/' + source + '/refresh',
                           positive.freeze({'expectedActorUserId': actor, 'expectedSourceVersion': version}))
        need(response[0] == 200, 'private-metadata-import-failed')
        dto(response)
        hits = server.counts()
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'private-metadata-network-invalid')
        secrets_before = auth.secret_files(host.state)
        machine_before = auth.secret_files(host.state, 'local-mcp')
        airings = host.rows('SELECT id,start_ms,end_ms FROM guide_airings WHERE current=1')
        feeds = host.rows('SELECT id,enabled FROM channels WHERE source_id=? ORDER BY id', (source,))
        need(len(airings) == 1 and len(feeds) == 2 and all(f['enabled'] == 0 for f in feeds),
             'private-selection-invalid')
        airing, feed = airings[0], feeds[0]
        need(airing['start_ms'] > int(time.time() * 1000) + 5 * 3600000,
             'private-airing-not-safely-future')
        settings = host.request('GET', '/settings')
        need(settings['storageRoot'] == str(host.media), 'private-storage-root-mismatch')
        available = settings['availableFreeBytes']
        need(type(available) is int and available > 16777216, 'private-space-insufficient')
        reserve = min(67108864, available // 2)
        host.request('PATCH', '/settings', {
            'freeSpaceReserveBytes': reserve, 'quotaBytes': reserve + 268435456,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True})
        need(host.media.is_dir() and not any(host.media.iterdir()), 'private-storage-approval-failed')
        need(host.rows('SELECT retention_enabled FROM settings WHERE id=1') ==
             [{'retention_enabled': 0}], 'private-retention-enabled')
        host.request('DELETE', '/session')
        selection = {'airingId': airing['id'], 'feedId': feed['id'],
                     'prePaddingSeconds': 60, 'postPaddingSeconds': 120,
                     'activateFeed': True, 'acknowledgeUnverifiedCompatibility': True,
                     'acknowledgeLateStart': False}
        query = {'expectedActorUserId': actor, **{
            k: str(v).lower() if type(v) is bool else str(v) for k, v in selection.items()}}
        before, files = writes.database(host), fixture.inventory(host)
        response = request('GET', PREFIX + 'recording-readiness?' + urlencode(query))
        need(response[0] == 200, 'private-readiness-status-invalid')
        review = dto(response)
        need(set(review) == positive.REVIEW and review['confirmationAllowed'] is True
             and review['blockers'] == [] and review['activationRequired'] is True
             and review['airingId'] == airing['id'] and review['feedId'] == feed['id']
             and review['compatibility'] == 'unverified' and review['lateStart'] is False
             and isinstance(review['catalogueVersion'], str)
             and re.fullmatch('[0-9a-fA-F]{64}', review['catalogueVersion'])
             and type(review['settingsVersion']) is int and review['settingsVersion'] > 0,
             'private-selection-not-ready')
        need(writes.database(host) == before and fixture.inventory(host) == files,
             'readiness-mutated-state')
        need(all(not before[t] for t in ('jobs', 'recordings', 'recording_intents')),
             'fixture-already-published')
        intent = {'expectedActorUserId': actor, 'clientIntentKey': str(uuid.uuid4()),
                  **selection, 'expectedCatalogueVersion': review['catalogueVersion'],
                  'expectedSettingsVersion': review['settingsVersion']}
        target = PREFIX + 'recording-intents/' + intent['clientIntentKey'] + '?' + urlencode(
            {'expectedActorUserId': actor})
        yield request, client, key, intent, target, airing
        need(not any(c.name == 'dvr_session' for c in client.jar), 'machine-session-leak')
    finally:
        login.clear()
        core.stop(host.p)
        need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)
        need(not thread.is_alive(), 'metadata-thread-survived')
        need(server.counts()['stream'] == server.counts()['other'] == 0, 'unexpected-provider-fetch')
        if hits is not None:
            need(server.counts() == hits, 'provider-refetched')
        need(credential.read_bytes() == encrypted, 'native-credential-changed')
        if secrets_before is not None:
            need(auth.secret_files(host.state) == secrets_before, 'provider-secrets-changed')
        if machine_before is not None:
            need(auth.secret_files(host.state, 'local-mcp') == machine_before, 'machine-files-changed')
        need(not host.media.exists() or not any(host.media.rglob('*')), 'media-created')
        need(host.rows('SELECT COUNT(*) n FROM ingest_leases')[0]['n'] == 0, 'ingest-acquired')
        need(host.rows('SELECT COUNT(*) n FROM jobs WHERE start_ms<=?',
                       (int(time.time() * 1000) + 4 * 3600000,))[0]['n'] == 0,
             'producer-not-safely-future')
        key = None


def atomic_fault(host, request, client, key, intent, target, airing):
    intent_key = intent['clientIntentKey']
    need(str(uuid.UUID(intent_key)) == intent_key, 'private-key-invalid')
    sql(host, 'CREATE TRIGGER ' + TRIGGER + ' BEFORE INSERT ON recording_intents '
        "WHEN NEW.client_key='" + intent_key + "' AND NEW.state='committed' "
        "BEGIN SELECT RAISE(ABORT,'owned-intent-fault'); END")
    try:
        before, files = writes.database(host), fixture.inventory(host)
        secrets_before = auth.secret_files(host.state)
        machine_before = auth.secret_files(host.state, 'local-mcp')
        response = request('POST', PREFIX + 'recording-intents', positive.freeze(intent))
        checked('native-before-receipt-abort-unknown', response[0] == 409 and dto(response) == {
            'type': 'about:blank', 'code': 'recording-intent-unavailable',
            'title': 'recording-intent-unavailable', 'status': 409,
            'clientIntentKey': intent_key, 'state': 'unknown', 'reconciliationRequired': True})
        checked('native-publication-fully-rolled-back', writes.database(host) == before)
        response = request('GET', target)
        need(response[0] == 404, 'fault-original-key-not-missing')
        positive.problem(dto(response), 404, 'recording-intent-not-found')
        checked('completed-native-fault-original-key-missing', writes.database(host) == before)
        checked('fault-files-and-secrets-unchanged', fixture.inventory(host) == files
                and auth.secret_files(host.state) == secrets_before
                and auth.secret_files(host.state, 'local-mcp') == machine_before)
        # No POST retry: this completed request and bounded native fault do not
        # authorize retry after an arbitrary unknown transport outcome.
    finally:
        sql(host, 'DROP TRIGGER ' + TRIGGER)


def discarded_reply(host, request, client, key, intent, target, airing):
    path, raw = PREFIX + 'recording-intents', positive.freeze(intent)
    before, files = writes.database(host), fixture.inventory(host)
    proof = auth.request_proof(key, 'POST', path, raw)
    cookie_request = urllib.request.Request(client.origin + path, method='POST')
    client.jar.add_cookie_header(cookie_request)
    cookie = cookie_request.get_header('Cookie')
    need(bool(cookie), 'anonymous-cookie-missing')
    with closing(http.client.HTTPConnection('127.0.0.1', client.port, timeout=5)) as connection:
        connection.putrequest('POST', path, skip_accept_encoding=True)
        for name, value in [('Accept', 'application/json'), ('Origin', client.origin),
                            ('X-DVR-CSRF', client.csrf), ('Content-Type', 'application/json'),
                            ('Cookie', cookie), *proof]:
            connection.putheader(name, value)
        connection.putheader('Content-Length', str(len(raw)))
        connection.endheaders(raw)  # Exactly one POST, with the frozen bytes.
        response = connection.getresponse()
        try:
            need(response.status == 201, 'discarded-real-response-status-invalid')
            # Headers alone are unverified and establish no deliverable receipt.
            # Intentionally do not read, parse, or verify the discarded body.
        finally:
            response.close()
    response = request('GET', target)
    need(response[0] == 200, 'original-key-recovery-status-invalid')
    committed = dto(response)
    need(set(committed) == positive.COMMITTED and committed['clientIntentKey'] == intent['clientIntentKey']
         and committed['state'] == 'committed' and committed['feedId'] == intent['feedId']
         and committed['resultCode'] == 'scheduled-with-unverified-compatibility'
         and all(isinstance(committed[n], str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', committed[n])
                 for n in ('jobId', 'recordingId', 'programmeId')), 'recovered-receipt-invalid')
    after = writes.database(host)
    need(set(after) == set(before) and all(after[t] == before[t] for t in before
         if t not in {'channels', 'programmes', 'jobs', 'recordings', 'recording_intents'}),
         'recovery-unrelated-database-change')
    for table in ('jobs', 'recordings', 'recording_intents'):
        need(len(after[table]) == 1 and not before[table], 'recovery-native-count-invalid')
    job, recording, receipt = (after[t][0] for t in ('jobs', 'recordings', 'recording_intents'))
    need(job['id'] == committed['jobId'] and job['recording_id'] == committed['recordingId']
         and job['programme_id'] == committed['programmeId'] and job['channel_id'] == intent['feedId']
         and job['state'] == 'scheduled' and job['start_ms'] == airing['start_ms'] - 60000
         and job['end_ms'] == airing['end_ms'] + 120000
         and recording['id'] == committed['recordingId'] and recording['job_id'] == job['id']
         and recording['status'] == 'growing' and recording['capture_phase'] == 'scheduled'
         and recording['started_ms'] is None and recording['has_media'] == 0,
         'recovery-native-producers-invalid')
    need(receipt['user_id'] == intent['expectedActorUserId']
         and receipt['client_key'] == intent['clientIntentKey'] and receipt['state'] == 'committed'
         and receipt['saved_status'] == 201 and receipt['job_id'] == job['id']
         and receipt['programme_id'] == committed['programmeId'] and receipt['channel_id'] == intent['feedId']
         and receipt['result_code'] == committed['resultCode']
         and positive.decode((201, '', receipt['saved_payload'], [])) == committed,
         'recovery-native-receipt-invalid')
    need(host.rows('SELECT id FROM programmes WHERE airing_id=? AND channel_id=?',
                   (airing['id'], intent['feedId'])) == [{'id': committed['programmeId']}],
         'recovery-projection-invalid')
    expected = [dict(r) for r in before['channels']]
    selected = writes.row({'channels': expected}, 'channels', intent['feedId'])
    selected.update(enabled=1, version=selected['version'] + 1)
    need(sorted(expected, key=lambda r: r['id']) == sorted(after['channels'], key=lambda r: r['id']),
         'recovery-channel-activation-invalid')
    checked('client-discarded-real-response', True)
    checked('verified-original-key-native-committed-recovery', fixture.inventory(host) == files)


def main():
    result = {'passed': False, 'checkNames': CHECKS, 'count': 0, 'cleanupVerified': False}
    roots, hosts = [], []
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (core.DOT, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        for case in (atomic_fault, discarded_reply):
            core.memory_guard()
            root = core.beneath(Path(tempfile.mkdtemp(prefix='recording-fault-', dir=core.SCRATCH)), core.SCRATCH)
            roots.append(root)
            env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
            env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                       DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
            host = core.Host(artifact, root, env)
            hosts.append(host)
            with ready(host) as args:
                case(host, *args)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'recording-fault-fixture-failed'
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
        result['cleanupVerified'] = not failed and all(not r.exists() for r in roots)
        if not result['cleanupVerified']:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
