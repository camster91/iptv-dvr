"""Standalone Release regression: python tests/healthy-active-future-http.py CANDIDATE.
Real Windows setup/DPAPI/ACL and real supervisor capture; no production state.
Expected RED on d668450: ingest-ownership-unverified for the valid +6h review.
"""
from __future__ import annotations

from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ctypes
import importlib.util
from io import BufferedReader
from typing import Any
import json
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

SPEC = importlib.util.spec_from_file_location('healthy_capture_core', Path(__file__).with_name('core-flow-live.py'))
assert SPEC and SPEC.loader
core = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(core)
need = core.need


class Provider:
    def __init__(self, root, env):
        self.root, self.env = root, env
        self.now = datetime.now(timezone.utc).replace(microsecond=0)
        self.lock = threading.Lock()
        self.active = self.peak = self.opens = 0
        self.hits = {}
        self.children = []
        self.errors = []
        self.closing = threading.Event()
        self.server = ThreadingHTTPServer(('127.0.0.1', 0), self.handler())
        self.server.daemon_threads = True
        self.base = 'http://127.0.0.1:' + str(self.server.server_port)
        need(self.server.server_port != 18743, 'provider-selected-production-port')
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def counts(self):
        with self.lock:
            return (dict(self.hits), self.opens, self.active, self.peak)

    def handler(self):
        fixture = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, format, *args):
                pass

            def do_GET(self):
                path = self.path.split('?')[0]
                with fixture.lock:
                    fixture.hits[path] = fixture.hits.get(path, 0) + 1
                if path == '/playlist.m3u':
                    body = ('#EXTM3U\n#EXTINF:-1 tvg-id="healthy.capture",Healthy Capture\n'
                            + fixture.base + '/stream.ts\n').encode()
                    kind = 'application/vnd.apple.mpegurl'
                elif path == '/guide.xml':
                    def stamp(value):
                        return value.strftime('%Y%m%d%H%M%S +0000')
                    body = '<tv><channel id="healthy.capture"><display-name>Healthy Capture</display-name></channel>'
                    for title, start, end in (
                        ('Healthy Current', fixture.now - timedelta(seconds=5), fixture.now + timedelta(minutes=8)),
                        ('Healthy Future', fixture.now + timedelta(hours=6), fixture.now + timedelta(hours=6, minutes=30)),
                        ('Healthy Overlap', fixture.now - timedelta(seconds=3), fixture.now + timedelta(minutes=7))):
                        body += (f'<programme channel="healthy.capture" start="{stamp(start)}" stop="{stamp(end)}">'
                                 f'<title>{title}</title><category>Series</category></programme>')
                    body = (body + '</tv>').encode()
                    kind = 'application/xml'
                elif path == '/stream.ts':
                    self.stream()
                    return
                else:
                    self.send_error(404)
                    return
                self.send_response(200)
                self.send_header('Content-Type', kind)
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                try:
                    self.wfile.write(body)
                except (BrokenPipeError, ConnectionResetError):
                    pass

            def stream(self):
                producer = None
                counted = False
                log = None
                try:
                    with fixture.lock:
                        if fixture.closing.is_set():
                            return
                        fixture.opens += 1
                        serial = fixture.opens
                        log = (fixture.root / f'producer-{serial}.log').open('wb')
                        # Continuous timestamps, one-second keyframes and real-time
                        # pacing; finite ten-minute lifetime, no short-file looping.
                        producer = subprocess.Popen([
                            str(core.FF), '-hide_banner', '-loglevel', 'error', '-nostdin',
                            '-re', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=25',
                            '-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000',
                            '-t', '600', '-c:v', 'libx264', '-preset', 'ultrafast',
                            '-g', '25', '-keyint_min', '25', '-sc_threshold', '0',
                            '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-f', 'mpegts',
                            '-flush_packets', '1', 'pipe:1'],
                            env=fixture.env, stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=log,
                            creationflags=subprocess.CREATE_NO_WINDOW)
                        fixture.children.append(producer)
                        fixture.active += 1
                        fixture.peak = max(fixture.peak, fixture.active)
                        counted = True
                    self.connection.settimeout(5)
                    self.send_response(200)
                    self.send_header('Content-Type', 'video/mp2t')
                    self.send_header('Connection', 'close')
                    self.end_headers()
                    assert isinstance(producer.stdout, BufferedReader)
                    deadline = time.monotonic() + 610
                    while not fixture.closing.is_set() and time.monotonic() < deadline:
                        block = producer.stdout.read1(188 * 64)
                        if not block:
                            break
                        self.wfile.write(block)
                        self.wfile.flush()
                except (BrokenPipeError, ConnectionResetError, TimeoutError):
                    pass
                except Exception:
                    with fixture.lock:
                        fixture.errors.append('provider-handler-failed')
                finally:
                    if producer is not None:
                        try:
                            core.stop(producer)
                        except Exception:
                            with fixture.lock:
                                fixture.errors.append('producer-cleanup-failed')
                        if producer.stdout is not None:
                            producer.stdout.close()
                    if log is not None:
                        log.close()
                    if counted:
                        with fixture.lock:
                            fixture.active -= 1
                    self.close_connection = True

        return Handler

    def close(self):
        self.closing.set()
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)
        with self.lock:
            children = list(self.children)
        for child in children:
            core.stop(child)
        deadline = time.monotonic() + 12
        while self.counts()[2] and time.monotonic() < deadline:
            time.sleep(.1)
        need(not self.thread.is_alive() and self.counts()[2] == 0,
             'provider-thread-cleanup-failed')
        need(all(p.poll() is not None for p in children) and not self.errors,
             'provider-owned-process-cleanup-failed')


def request(host, method, path, body=None, actor=None):
    headers = {'Origin': host.origin, 'X-DVR-CSRF': host.token,
               'Content-Type': 'application/json'}
    if actor is not None:
        headers['X-DVR-Expected-User'] = actor
    data = None if method == 'GET' else json.dumps(body or {}).encode()
    req = urllib.request.Request(host.origin + '/api/v1' + path,
                                 method=method, data=data, headers=headers)
    try:
        response = host.opener.open(req, timeout=20)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        raw = response.read(1048577)
        need(len(raw) <= 1048576, 'response-too-large')
        try:
            parsed = json.loads(raw) if raw else None
        except (ValueError, UnicodeDecodeError):
            parsed = None
        return response.status, parsed


def ok(host, method, path, body=None, expected=200, actor=None) -> Any:
    status, result = request(host, method, path, body, actor)
    need(status == expected, 'prerequisite-http-status-failed')
    if expected != 204:
        if not isinstance(result, dict):
            raise AssertionError('prerequisite-json-object-missing')
    return result


def live_process(pid):
    # Passive liveness only, never an ownership decision or a kill target.
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenProcess.argtypes = [ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
    kernel.OpenProcess.restype = ctypes.c_void_p
    kernel.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = kernel.OpenProcess(0x1000, False, pid)
    need(handle, 'capture-process-observation-unavailable')
    try:
        code = ctypes.c_ulong()
        need(kernel.GetExitCodeProcess(handle, ctypes.byref(code)), 'capture-process-query-failed')
        need(code.value == 259, 'capture-process-not-live')
    finally:
        kernel.CloseHandle(handle)


def business_snapshot(host, *, refusal=False):
    # Capture is allowed to append sealed segments and update media progress.
    # Every other table is compared completely, with sessions alone excluded
    # because authentication renews them on GET.
    excluded = {'sessions', 'recordings', 'recording_segments', 'recording_epochs'}
    if refusal:
        excluded.add('recording_intents')
    with closing(sqlite3.connect(host.db.as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        db.execute('BEGIN')
        tables = db.execute("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name").fetchall()
        return {name: sorted(db.execute('SELECT * FROM "' + name.replace('"', '""') + '"').fetchall(), key=repr)
                for (name,) in tables if name not in excluded}


def run(artifact, root, evidence):
    env = core.child_env()
    env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root))
    host = core.Host(artifact, root, env)
    provider = None
    cleanup_ok = False
    try:
        provider = Provider(root, env)
        host.start()
        host.token = ok(host, 'GET', '/csrf')['csrfToken']
        password = secrets.token_urlsafe(30)
        capability = core.beneath(host.state / 'setup-capability.txt', root).read_text().strip()
        ok(host, 'POST', '/setup', {'username': 'healthy-fixture', 'password': password,
                                   'bootstrapCapability': capability}, expected=201)
        ok(host, 'POST', '/session', {'username': 'healthy-fixture', 'password': password})
        identity = ok(host, 'GET', '/session')
        need(set(identity) == {'userId'}, 'session-public-identity-contract-changed')
        actor = identity['userId']
        need(host.rows('SELECT id FROM users') == [{'id': actor}], 'actor-not-authenticated-user')
        source = ok(host, 'POST', '/sources', {
            'name': 'Healthy synthetic capture', 'playlistUrl': provider.base + '/playlist.m3u',
            'epgUrl': provider.base + '/guide.xml', 'enabled': True}, expected=201)
        host.source = source['id']
        ok(host, 'POST', '/sources/' + host.source + '/imports')
        need(provider.counts()[1] == 0, 'metadata-opened-stream')
        settings = ok(host, 'GET', '/settings')
        available = settings['availableFreeBytes']
        need(type(available) is int and available > 512 * 1024**2, 'insufficient-fixture-disk')
        reserve = min(67108864, available // 2)
        ok(host, 'PATCH', '/settings', {
            'freeSpaceReserveBytes': reserve, 'quotaBytes': reserve + 268435456,
            'expectedStorageRoot': settings['storageRoot'],
            'approveStorageRoot': True, 'approveStoragePolicy': True}, expected=204)
        need(host.media.is_dir(), 'real-storage-approval-failed')

        def selection(title):
            groups = ok(host, 'GET', '/find?' + urllib.parse.urlencode({'search': title}))['items']
            need(len(groups) == 1, 'exact-fixture-group-missing')
            airings = ok(host, 'GET', '/find/groups/' + groups[0]['id'] + '/airings')['items']
            need(len(airings) == 1, 'exact-fixture-airing-missing')
            airing = airings[0]
            feeds = ok(host, 'GET', '/find/airings/' + airing['id'] + '/feeds')['items']
            need(len(feeds) == 1, 'exact-fixture-feed-missing')
            return airing, feeds[0]

        current, feed = selection('Healthy Current')
        future, future_feed = selection('Healthy Future')
        overlap, overlap_feed = selection('Healthy Overlap')
        need(feed['id'] == future_feed['id'] == overlap_feed['id'], 'fixture-feed-identity-mismatch')
        need(future['startUtcMs'] > int(time.time() * 1000) + 5 * 3600000,
             'future-airing-not-six-hours-ahead')

        def review(airing, late=False):
            query = {'airingId': airing['id'], 'feedId': feed['id'],
                     'prePaddingSeconds': 0, 'postPaddingSeconds': 0,
                     'activateFeed': 'true', 'acknowledgeUnverifiedCompatibility': 'true',
                     'acknowledgeLateStart': str(late).lower()}
            result = ok(host, 'GET', '/recording-readiness?' + urllib.parse.urlencode(query))
            need(result.get('airingId') == airing['id'] and result.get('feedId') == feed['id']
                 and result.get('compatibility') == 'unverified', 'valid-selection-review-contract-failed')
            need(result['settingsVersion'] == host.rows('SELECT version FROM settings WHERE id=1')[0]['version'],
                 'review-settings-version-not-current')
            return result

        def commit_body(airing, advisory, late=False):
            return {'clientIntentKey': str(uuid.uuid4()), 'airingId': airing['id'], 'feedId': feed['id'],
                    'expectedCatalogueVersion': advisory['catalogueVersion'],
                    'expectedSettingsVersion': advisory['settingsVersion'], 'activateFeed': True,
                    'acknowledgeUnverifiedCompatibility': True, 'acknowledgeLateStart': late,
                    'prePaddingSeconds': 0, 'postPaddingSeconds': 0}

        initial = review(current, True)
        need(initial['confirmationAllowed'] and initial['blockers'] == [], 'initial-capture-admission-blocked')
        active = ok(host, 'POST', '/recording-intents', commit_body(current, initial, True), 201, actor)
        host.verify_receipt(active)

        def capture():
            rows = host.rows('SELECT * FROM ingest_leases WHERE job_id=?', (active['jobId'],))
            jobs = host.rows('SELECT state FROM jobs WHERE id=?', (active['jobId'],))
            segments = host.rows('SELECT id FROM recording_segments WHERE recording_id=?', (active['recordingId'],))
            if len(rows) != 1 or jobs != [{'state': 'recording'}] or not segments:
                return None
            lease = rows[0]
            if not (lease['state'] == 'active' and lease['worker_state'] == 'running'
                    and lease['worker_phase'] == 'capture' and lease['child_pid']
                    and lease['child_started_ms'] and lease['child_path']
                    and lease['owner_pid'] == host.p.pid and lease['owner_started_ms']
                    and lease['worker_generation'] > 0 and lease['released_ms'] is None):
                return None
            live_process(lease['child_pid'])
            return lease

        deadline = time.monotonic() + 60
        lease = None
        while time.monotonic() < deadline:
            need(host.p.poll() is None, 'host-exited-during-capture')
            lease = capture()
            if lease:
                break
            time.sleep(.25)
        if lease is None:
            raise AssertionError('actual-active-process-and-sealed-media-not-established')
        sealed = host.sealed(active['recordingId'])
        need(provider.counts()[1:] == (1, 1, 1), 'stable-single-upstream-not-established')
        before = business_snapshot(host)
        hits = provider.counts()
        # Overlap remains forbidden even when the current worker is healthy.
        blocked = review(overlap, True)
        need(blocked['confirmationAllowed'] is False and 'one-ingest-conflict' in blocked['blockers'],
             'overlap-advisory-did-not-refuse')
        advisory = review(future)
        need(business_snapshot(host) == before, 'preview-mutated-business-state')
        need(provider.counts() == hits, 'preview-opened-or-refetched-provider')
        need(capture() == lease, 'preview-disturbed-active-worker-tuple')
        after_sealed = host.sealed(active['recordingId'])
        need(all(after_sealed.get(k) == v for k, v in sealed.items()), 'preview-changed-sealed-media')
        evidence.update({'activeCaptureEstablished': True, 'sealedSegments': len(sealed),
                         'futureReviewBlockers': advisory['blockers'],
                         'futureConfirmationAllowed': advisory['confirmationAllowed'], 'providerPeak': hits[3]})
        print(json.dumps(evidence), flush=True)
        if not advisory['confirmationAllowed']:
            need(advisory['blockers'] == ['ingest-ownership-unverified'],
                 'unexpected-red-valid-future-selection-has-unrelated-blockers')
        # Deliberate positive assertion: current reviewed artifact must fail here.
        need(advisory['confirmationAllowed'] is True and advisory['blockers'] == [],
             'healthy-active-capture-blocks-nonoverlapping-future-booking')
        need(advisory['lateStart'] is False and advisory['activationRequired'] is False,
             'future-review-consent-state-incorrect')
        # Change one fixture-owned persisted field, never the native worker.
        # Keep refusal receipts as evidence; restore only the injected field.
        need(host.db.resolve().is_relative_to(root.resolve()), 'negative-sql-outside-fixture')
        controls = (
            ('worker_generation', lease['worker_generation'] + 1),
            ('owner_started_ms', lease['owner_started_ms'] + 10000),
            ('child_started_ms', lease['child_started_ms'] + 10000),
            ('child_path', str(root / 'never-created-worker.exe')),
            ('worker_phase', 'remux'),
            ('worker_state', 'starting'),
        )
        qualified = []
        for field, changed in controls:
            need(capture() == lease and provider.counts() == hits,
                 'negative-control-prerequisite-worker-changed')
            receipts_before = host.rows('SELECT * FROM recording_intents ORDER BY user_id,client_key')
            # The established capture may append segments. Its recording row
            # must remain exact: initial media discovery has already completed.
            recordings_before = host.rows('SELECT * FROM recordings ORDER BY id')
            injected = False
            try:
                with closing(sqlite3.connect(host.db, timeout=5)) as db:
                    changed_rows = db.execute(
                        f'UPDATE ingest_leases SET {field}=? WHERE id=? AND {field} IS ?',
                        (changed, lease['id'], lease[field])).rowcount
                    injected = changed_rows == 1
                    db.commit()
                need(injected, 'negative-control-injection-failed')
                expected_lease = {**lease, field: changed}
                need(host.rows('SELECT * FROM ingest_leases WHERE id=?', (lease['id'],))
                     == [expected_lease], 'negative-control-did-not-change-exact-field')
                before_refusal = business_snapshot(host, refusal=True)
                refused_review = review(future)
                need(refused_review['confirmationAllowed'] is False
                     and refused_review['blockers'] == ['ingest-ownership-unverified'],
                     'negative-review-did-not-refuse-only-ownership')
                need(refused_review['lateStart'] is False
                     and refused_review['activationRequired'] is False,
                     'negative-review-selection-or-consents-changed')
                refused_body = commit_body(future, refused_review)
                need(not host.rows('SELECT client_key FROM recording_intents WHERE client_key=?',
                                   (refused_body['clientIntentKey'],)), 'negative-key-already-exists')
                refused = ok(host, 'POST', '/recording-intents', refused_body, 409, actor)
                need(refused.get('code') == 'ingest-ownership-unverified'
                     and refused.get('state') == 'refused'
                     and refused.get('clientIntentKey') == refused_body['clientIntentKey'],
                     'negative-post-did-not-refuse-ownership')
                need(ok(host, 'GET', '/recording-intents/' + refused_body['clientIntentKey'],
                        actor=actor) == refused, 'negative-refusal-readback-changed')
                saved_refusal = host.rows('SELECT * FROM recording_intents WHERE client_key=?',
                                          (refused_body['clientIntentKey'],))
                need(len(saved_refusal) == 1 and saved_refusal[0]['user_id'] == actor
                     and saved_refusal[0]['state'] == 'refused'
                     and saved_refusal[0]['job_id'] is None
                     and saved_refusal[0]['programme_id'] is None
                     and saved_refusal[0]['saved_status'] == 409
                     and saved_refusal[0]['result_code'] == 'ingest-ownership-unverified',
                     'negative-refusal-not-persisted-exactly')
                receipts_after = host.rows('SELECT * FROM recording_intents ORDER BY user_id,client_key')
                need(sorted(receipts_after, key=repr)
                     == sorted(receipts_before + saved_refusal, key=repr),
                     'negative-post-changed-other-receipts')
                need(business_snapshot(host, refusal=True) == before_refusal
                     and host.rows('SELECT * FROM recordings ORDER BY id') == recordings_before,
                     'negative-refusal-mutated-business-state')
                need(provider.counts() == hits and host.p.poll() is None,
                     'negative-refusal-disturbed-provider-or-host')
                live_process(lease['child_pid'])
                preserved = host.sealed(active['recordingId'])
                need(all(preserved.get(k) == v for k, v in sealed.items()),
                     'negative-refusal-changed-sealed-media')
            finally:
                if injected:
                    with closing(sqlite3.connect(host.db, timeout=5)) as db:
                        restored = db.execute(
                            f'UPDATE ingest_leases SET {field}=? WHERE id=? AND {field} IS ?',
                            (lease[field], lease['id'], changed)).rowcount
                        db.commit()
                    need(restored == 1, 'negative-control-exact-restore-failed')
            need(capture() == lease and provider.counts() == hits,
                 'negative-control-did-not-preserve-live-capture')
            restored_review = review(future)
            need(restored_review['confirmationAllowed'] is True
                 and restored_review['blockers'] == [], 'negative-control-restore-not-admissible')
            qualified.append(field)
        evidence['ownershipNegativeControls'] = qualified
        # Refresh authoritative versions after the controls, before the original
        # positive POST. Refused keys remain permanently distinct from this key.
        advisory = review(future)
        need(advisory['confirmationAllowed'] is True and advisory['blockers'] == [],
             'positive-review-after-controls-blocked')
        body = commit_body(future, advisory)
        receipt = ok(host, 'POST', '/recording-intents', body, 201, actor)
        need(receipt.get('state') == 'committed' and receipt.get('clientIntentKey') == body['clientIntentKey']
             and receipt.get('resultCode') == 'scheduled-with-unverified-compatibility',
             'future-commit-receipt-contract-failed')
        host.verify_receipt(receipt)
        need(receipt['jobId'] != active['jobId'], 'future-intent-adopted-current-job')
        saved = host.rows('SELECT user_id,state,job_id FROM recording_intents WHERE client_key=?',
                          (body['clientIntentKey'],))
        need(saved == [{'user_id': actor, 'state': 'committed', 'job_id': receipt['jobId']}],
             'future-receipt-not-persisted')
        need(ok(host, 'GET', '/recording-intents/' + body['clientIntentKey'], actor=actor) == receipt,
             'future-receipt-readback-changed')
        deadline = time.monotonic() + 4
        while time.monotonic() < deadline:
            need(capture() == lease and provider.counts() == hits, 'future-booking-disturbed-current-ingest')
            time.sleep(.25)
        need(host.rows('SELECT state,start_ms,end_ms FROM jobs WHERE id=?', (receipt['jobId'],)) == [
            {'state': 'scheduled', 'start_ms': future['startUtcMs'], 'end_ms': future['endUtcMs']}],
             'future-job-not-persisted-with-exact-window')
        need(host.rows('SELECT has_media,started_ms FROM recordings WHERE id=?', (receipt['recordingId'],)) == [
            {'has_media': 0, 'started_ms': None}], 'future-job-started-ingest')
        need(len(host.rows('SELECT id FROM ingest_leases')) == 1, 'future-job-acquired-extra-lease')
        final_sealed = host.sealed(active['recordingId'])
        need(all(final_sealed.get(k) == v for k, v in sealed.items()), 'future-booking-changed-sealed-media')
        need(host.rows('PRAGMA integrity_check')[0]['integrity_check'] == 'ok', 'sqlite-integrity-failed')
    finally:
        failures = []
        try:
            core.stop(host.p)
        except Exception:
            failures.append('host-cleanup-failed')
        if provider is not None:
            try:
                provider.close()
            except Exception:
                failures.append('provider-cleanup-failed')
        for log in host.logs:
            log.close()
        cleanup_ok = not failures
        evidence['ownedProcessesStopped'] = cleanup_ok
        need(cleanup_ok, 'owned-cleanup-failed-private-root-retained')


def main():
    evidence = {'passed': False, 'scope': 'owned synthetic Release HTTP capture regression'}
    root = None
    try:
        need(os.name == 'nt' and len(sys.argv) == 2, 'usage-windows-python-test-candidate')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(p.resolve()) for p in (core.REPO / 'artifacts', core.SCRATCH)),
             'candidate-outside-artifacts-or-scratch')
        for path in (core.DOT, core.FF, core.FP, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json'):
            need(path.is_file(), 'required-tool-or-artifact-missing')
        need(core.SCRATCH.is_dir(), 'explicit-scratch-missing')
        core.memory_guard()
        root = Path(tempfile.mkdtemp(prefix='dvr-verify-healthy-active-', dir=core.SCRATCH)).resolve()
        core.beneath(root, core.SCRATCH)
        try:
            run(artifact, root, evidence)
            evidence['passed'] = True
        finally:
            # Never remove private state while a fixture-owned tree may survive.
            if evidence.get('ownedProcessesStopped'):
                core.beneath(root, core.SCRATCH)
                shutil.rmtree(root)
                need(not root.exists(), 'private-root-cleanup-failed')
                evidence['privateRootRemoved'] = True
    except Exception as error:
        # Do not print urllib errors, credentials, transport URLs or raw DB rows.
        evidence['failure'] = str(error) if isinstance(error, AssertionError) else 'fixture-runtime-failure'
    print(json.dumps(evidence), flush=True)
    return 0 if evidence['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
