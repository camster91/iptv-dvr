"""Synthetic Release UI/API/SQLite/capture/restart qualification. Windows only."""
from contextlib import closing
from pathlib import Path
import ctypes
import hashlib
import http.cookiejar
import json
import os
import queue
import re
import secrets
import shutil
import signal
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
from typing import Any

REPO = Path(__file__).resolve().parents[1]
SCRATCH = Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
DOT = Path(os.environ.get('DVR_FIXTURE_DOTNET') or shutil.which('dotnet') or REPO / '.tools/dotnet/dotnet.exe')
HARNESS = REPO / 'tests/ProviderHarness/bin/Release/net10.0/ProviderHarness.dll'
FF = Path(os.environ.get('DVR_TEST_FFMPEG') or shutil.which('ffmpeg') or 'ffmpeg')
FP = FF.with_name('ffprobe' + FF.suffix)
EVIDENCE = REPO / 'docs/evidence/core-flow-live'

def need(value, label):
    if not value:
        raise AssertionError(label)

def beneath(path, root):
    p, r = Path(path).resolve(), Path(root).resolve()
    need(p != r and p.is_relative_to(r), 'path-outside-owned-root')
    return p

def digest(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()

def port():
    while True:
        with socket.socket() as s:
            s.bind(('127.0.0.1', 0))
            value = s.getsockname()[1]
        if value != 18743:
            return value

def memory_guard():
    if os.name != 'nt':
        return
    class Memory(ctypes.Structure):
        _fields_ = [('length', ctypes.c_ulong), ('load', ctypes.c_ulong)] + [(n, ctypes.c_ulonglong) for n in ('total', 'available', 'page', 'pageAvailable', 'virtual', 'virtualAvailable', 'extended')]
    m = Memory()
    m.length = ctypes.sizeof(m)
    need(ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(m)), 'memory-query-failed')
    need(m.available > 3 * 1024**3, 'available-memory-must-exceed-3GiB')

def child_env():
    env = {k: v for k, v in os.environ.items() if not k.lower().startswith(('dvr_', 'aspnetcore_', 'dotnet_'))}
    env.update(TEMP=str(SCRATCH), TMP=str(SCRATCH), TMPDIR=str(SCRATCH), DOTNET_ROOT=str(DOT.parent))
    # These scripts were written for one recording at a time; ones that need more set their own.
    env['Dvr__MaxConcurrentIngests'] = '1'
    env['Dvr__PlexChannels'] = 'false'
    return env

def alone():
    return {'creationflags': subprocess.CREATE_NO_WINDOW} if os.name == 'nt' else {'start_new_session': True}

def stop(p):
    if p is None or p.poll() is not None:
        return
    if os.name != 'nt':
        os.killpg(p.pid, signal.SIGKILL)  # The DVR and what it started; each one gets a group of its own.
        p.wait(timeout=10)
        return
    # Only this Popen-owned PID and its descendants; never kill by executable name.
    r = subprocess.run(['taskkill.exe', '/PID', str(p.pid), '/T', '/F'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15)
    p.wait(timeout=10)
    # The child may exit normally between poll() and taskkill (e.g. Node after
    # reporting a failed assertion). Read back its exit; nonzero taskkill alone
    # is not evidence of a surviving owned process.
    need(p.poll() is not None, 'owned-process-tree-stop-failed')

def ready(url, p):
    until = time.monotonic() + 30
    while time.monotonic() < until:
        need(p.poll() is None, 'owned-process-exited-before-ready')
        try:
            with urllib.request.urlopen(url, timeout=1) as r:
                if r.status == 200:
                    return
        except OSError:
            pass
        time.sleep(.15)
    raise AssertionError('owned-readiness-timeout')

class Host:
    def __init__(self, artifact, root, env):
        self.artifact, self.root, self.env = artifact, root, env
        self.state, self.media = beneath(root / 'state', root), beneath(root / 'media', root)
        self.db = beneath(self.state / 'dvr.sqlite3', root)
        self.origin = 'http://127.0.0.1:' + str(port())
        self.p = None
        self.logs = []
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
        self.token = ''
        self.source = ''
    def start(self):
        env = dict(self.env)
        env.update({'DVR_STATE_ROOT': str(self.state), 'DVR_MEDIA_ROOT': str(self.media), 'Dvr__ListenUrl': self.origin, 'Dvr__PublicOrigin': '', 'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'true', 'Dvr__FfmpegPath': str(FF), 'Dvr__FfprobePath': str(FP), 'Dvr__PlaybackLeaseSeconds': self.env.get('Dvr__PlaybackLeaseSeconds', '6'), 'Dvr__PlaybackRenewSeconds': self.env.get('Dvr__PlaybackRenewSeconds', '2'), 'ASPNETCORE_ENVIRONMENT': 'Production'})
        log = (self.root / ('host-' + str(len(self.logs)) + '.log')).open('wb')
        self.logs.append(log)
        # A finished download has its own program; a plain build needs dotnet.
        own = next((p for p in (self.artifact / 'Dvr.Host.exe', self.artifact / 'Dvr.Host') if p.is_file()), None)
        self.p = subprocess.Popen([str(own)] if own else [str(DOT), str(self.artifact / 'Dvr.Host.dll')], cwd=self.artifact, env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, **alone())
        ready(self.origin + '/api/v1/setup', self.p)
    def request(self, method, path, body=None) -> Any:
        data = None if method == 'GET' else json.dumps(body or {}).encode()
        req = urllib.request.Request(self.origin + '/api/v1' + path, data=data, method=method, headers={'Origin': self.origin, 'X-DVR-CSRF': self.token, 'Content-Type': 'application/json'})
        with self.opener.open(req, timeout=20) as r:
            raw = r.read(1048577)
            need(len(raw) <= 1048576, 'response-too-large')
            return json.loads(raw) if raw else None
    def rows(self, sql, args=()):
        need(self.db.is_file(), 'owned-database-missing')
        with closing(sqlite3.connect(self.db.as_uri() + '?mode=ro', uri=True, timeout=5)) as con:
            con.row_factory = sqlite3.Row
            return [dict(r) for r in con.execute(sql, args)]
    def sealed(self, rid):
        rows = self.rows('SELECT * FROM recording_segments WHERE recording_id=? ORDER BY epoch,ordinal', (rid,))
        need(rows, 'no-committed-segments')
        result = {}
        for row in rows:
            p = beneath(self.media / row['relative_path'], self.media)
            need(p.is_file() and p.stat().st_size == row['byte_length'], 'sealed-file-size-mismatch')
            result[row['id']] = (row, digest(p))
        return result
    def verify_receipt(self, receipt):
        for key in ('feedId', 'programmeId', 'jobId', 'recordingId'):
            need(isinstance(receipt.get(key), str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', receipt[key]), 'invalid-authoritative-id')
        rows = self.rows('SELECT j.channel_id,j.programme_id,j.recording_id,r.job_id,p.channel_id AS programme_feed FROM jobs j JOIN recordings r ON r.id=j.recording_id JOIN programmes p ON p.id=j.programme_id WHERE j.id=?', (receipt['jobId'],))
        need(len(rows) == 1, 'receipt-job-missing')
        r = rows[0]
        need((r['channel_id'], r['programme_id'], r['recording_id'], r['job_id'], r['programme_feed']) == (receipt['feedId'], receipt['programmeId'], receipt['recordingId'], receipt['jobId'], receipt['feedId']), 'receipt-sqlite-identity-mismatch')
        need(self.rows('SELECT COUNT(*) n FROM channels WHERE enabled=1')[0]['n'] == 1, 'unexpected-feed-activation')
        need(self.rows('SELECT source_id FROM channels WHERE id=?', (receipt['feedId'],))[0]['source_id'] == self.source, 'wrong-source-identity')


def run(artifact, root, result):
    env = child_env()
    env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root))
    host = Host(artifact, root, env)
    provider = browser = None
    handles = []
    logpath = root / 'provider.log'
    try:
        fixture = beneath(root / 'synthetic.ts', root)
        subprocess.run([str(FF), '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=25', '-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000', '-t', '4', '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-f', 'mpegts', str(fixture)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=30, env=env)
        probe = subprocess.run([str(FP), '-v', 'error', '-count_frames', '-show_entries', 'stream=codec_name,nb_read_frames', '-of', 'json', str(fixture)], capture_output=True, check=True, timeout=20, env=env)
        streams = json.loads(probe.stdout)['streams']
        frames = sum(int(s.get('nb_read_frames', '0')) for s in streams if s['codec_name'] == 'h264')
        need(frames >= 90 and any(s['codec_name'] == 'aac' for s in streams), 'fixture-real-decode-failed')
        pp = port()
        while 'http://127.0.0.1:' + str(pp) == host.origin:
            pp = port()
        logpath = root / 'provider.log'
        log = logpath.open('wb'); handles.append(log)
        provider = subprocess.Popen([str(DOT), str(HARNESS), str(pp), str(fixture), '150'], cwd=REPO, env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
        upstream = 'http://127.0.0.1:' + str(pp)
        ready(upstream + '/playlist.m3u', provider)
        host.start()
        username, password = 'synthetic-admin', secrets.token_urlsafe(30)
        host.token = host.request('GET', '/csrf')['csrfToken']
        capability = beneath(host.state / 'setup-capability.txt', root).read_text().strip()
        host.request('POST', '/setup', {'username': username, 'password': password, 'bootstrapCapability': capability})
        host.request('POST', '/session', {'username': username, 'password': password})
        source = host.request('POST', '/sources', {'name': 'Synthetic capture fixture', 'playlistUrl': upstream + '/playlist.m3u', 'epgUrl': upstream + '/guide.xml', 'enabled': True})
        host.source = source['id']
        host.request('POST', '/sources/' + source['id'] + '/imports')
        imported = host.request('GET', '/channels')['items']
        need(imported and all(channel['enabled'] for channel in imported), 'new-feeds-not-eligible')
        need(host.rows('SELECT COUNT(*) n FROM jobs')[0]['n'] == 0, 'import-scheduled-a-recording')
        # Re-create the previous import default on one disposable fixture row.
        legacy = imported[0]['id']
        stop(host.p)
        with closing(sqlite3.connect(host.db)) as con, con:
            con.execute('UPDATE channels SET enabled=0, version=1 WHERE id=?', (legacy,))
        host.start()
        need(host.rows('SELECT enabled, version FROM channels WHERE id=?', (legacy,)) == [{'enabled': 1, 'version': 2}], 'legacy-import-not-enabled')
        for channel in imported:
            host.request('PATCH', '/channels/' + channel['id'], {'enabled': False})
        stop(host.p)
        host.start()
        host.request('POST', '/sources/' + source['id'] + '/imports')
        need(not any(channel['enabled'] for channel in host.request('GET', '/channels')['items']), 'explicit-disable-lost')
        need(host.rows('SELECT storage_approved FROM settings')[0]['storage_approved'] == 0, 'storage-autoapproved-before-ui')
        log.flush(); need('STREAM_OPEN' not in logpath.read_text(), 'metadata-opened-stream')
        stderr = (root / 'browser.log').open('wb'); handles.append(stderr)
        browser = subprocess.Popen(['node', str(REPO / 'tests/core-flow-live-browser.mjs')], cwd=REPO, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=stderr, text=True, encoding='utf-8', creationflags=subprocess.CREATE_NO_WINDOW)
        messages = queue.Queue()
        browser_input, browser_output = browser.stdin, browser.stdout
        assert browser_input is not None and browser_output is not None
        def read():
            for line in browser_output:
                if len(line) > 16384:
                    messages.put(None); return
                try:
                    messages.put(json.loads(line))
                except ValueError:
                    messages.put(None)
            messages.put(None)
        threading.Thread(target=read, daemon=True).start()
        def send(value):
            browser_input.write(json.dumps(value) + '\n'); browser_input.flush()
        send({'kind': 'fixture', 'origin': host.origin, 'username': username, 'password': password, 'title': 'Synthetic Recovery Test', 'storageRoot': str(host.media)})
        deadline, sealed, receipt, done = time.monotonic() + 190, None, None, False
        while not done:
            need(time.monotonic() < deadline, 'browser-protocol-timeout')
            try:
                msg = messages.get(timeout=min(10, max(.1, deadline - time.monotonic())))
            except queue.Empty:
                need(browser.poll() is None, 'browser-exited'); continue
            need(isinstance(msg, dict) and msg.get('protocol') == 'core-flow-live/1', 'invalid-browser-protocol')
            if msg.get('kind') == 'restart-ready':
                need(sealed is None, 'duplicate-restart-request')
                receipt = msg['receipt']; host.verify_receipt(receipt)
                sealed = host.sealed(receipt['recordingId'])
                stop(host.p); host.start()
                send({'kind': 'restart-complete'})
            elif msg.get('kind') == 'complete':
                need(sealed is not None and receipt == msg['receipt'], 'restart-not-qualified')
                result.update(msg['evidence']); done = True
            else:
                if msg.get('kind') == 'failure': result['browserEvidence'] = msg.get('evidence', {})
                raise AssertionError('browser-check-failed-' + str(msg.get('check', 'unknown'))[:80])
        need(browser.wait(timeout=15) == 0, 'browser-exit-failed')
        assert receipt is not None and sealed is not None
        host.verify_receipt(receipt)
        after = host.sealed(receipt['recordingId'])
        need(all(after.get(k) == v for k, v in sealed.items()), 'sealed-metadata-or-bytes-changed')
        epochs = len({v[0]['epoch'] for v in after.values()})
        need(epochs >= 2, 'restart-did-not-create-second-epoch')
        need(host.rows('PRAGMA integrity_check')[0]['integrity_check'] == 'ok', 'sqlite-integrity-failed')
        need(host.rows('SELECT COUNT(*) n FROM playback_leases WHERE ended_ms IS NULL AND expires_ms>?', (int(time.time()*1000),))[0]['n'] == 0, 'local-playback-lease-not-closed')
        log.flush(); text = logpath.read_text(errors='replace')
        peaks = [int(x) for x in re.findall(r'STREAM_OPEN request=\d+ active=\d+ peak=(\d+)', text)]
        need(peaks and max(peaks) == 1, 'provider-concurrency-not-one')
        result.update({'fixtureDecodedFrames': frames, 'epochs': epochs, 'sealedSegmentsUnchanged': len(sealed), 'providerPeak': max(peaks), 'sqliteIntegrity': 'ok'})
    except Exception:
        if host.db.is_file():
            diagnostics = {}
            for table, wanted in {'jobs': ['state','reason','start_ms','end_ms'], 'recordings': ['status','has_media','capture_phase','coverage_uncertain','gap_count'], 'ingest_leases': ['state','worker_state','worker_phase','worker_assignment_state','released_ms'], 'gaps': ['cause'], 'recording_segments': ['epoch','ordinal','byte_length','duration_seconds']}.items():
                available = {row['name'] for row in host.rows('PRAGMA table_info(' + table + ')')}
                columns = [name for name in wanted if name in available]
                records = host.rows('SELECT ' + ','.join(columns) + ' FROM ' + table)
                diagnostics[table] = [{key: (value if not isinstance(value, str) or re.fullmatch('[A-Za-z0-9_.-]{0,100}', value) else 'redacted') for key, value in record.items()} for record in records]
            result['diagnostics'] = diagnostics
        if logpath.is_file():
            text = logpath.read_text(errors='replace')
            result['observedStreamOpens'] = text.count('STREAM_OPEN')
            result['observedProviderPeaks'] = [int(value) for value in re.findall(r'peak=(\d+)', text)]
        raise
    finally:
        failures = []
        for p in (browser, host.p, provider):
            try:
                stop(p)
            except Exception:
                failures.append('owned-process-cleanup-failed')
        for f in handles + host.logs:
            f.close()
        need(not failures, 'owned-process-survived-cleanup')


def main():
    result = {'passed': False, 'scope': 'synthetic pipeline; Release artifact; real Windows DPAPI/ACL; actual React; not real-provider/phone/Cloudflare/Plex qualification'}
    try:
        need(os.name == 'nt' and len(sys.argv) == 2, 'usage-windows-python-core-flow-live.py-candidate')
        artifact = (REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(r.resolve()) for r in (REPO / 'artifacts', SCRATCH)), 'candidate-outside-artifacts-or-scratch')
        for p in (DOT, HARNESS, FF, FP, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(p.is_file(), 'required-artifact-or-tool-missing')
        need(shutil.which('node') and os.environ.get('PLAYWRIGHT_MODULE') and Path(os.environ['PLAYWRIGHT_MODULE']).exists(), 'cached-node-playwright-required')
        need(os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH') and Path(os.environ['PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH']).is_file(), 'cached-headless-shell-required')
        memory_guard()
        result['artifactSha256'] = digest(artifact / 'Dvr.Host.dll')
        result['webrootIndexSha256'] = digest(artifact / 'wwwroot/index.html')
        with tempfile.TemporaryDirectory(prefix='dvr-verify-core-flow-', dir=SCRATCH) as folder:
            root = Path(folder).resolve()
            beneath(root, SCRATCH)
            run(artifact, root, result)
        need(not root.exists(), 'disposable-fixture-removal-failed')
        result.update({'passed': True, 'cleanupVerified': True})
    except Exception as ex:
        # Exception bodies may contain URLs or credentials. Retain only controlled assertion labels.
        result['failure'] = str(ex) if isinstance(ex, AssertionError) and re.fullmatch('[A-Za-z0-9_. /;-]{1,160}', str(ex)) else 'fixture-runtime-or-prerequisite-failure'
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    (EVIDENCE / 'result.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
    print(json.dumps(result))
    return 0 if result['passed'] else 1

if __name__ == '__main__':
    sys.exit(main())
