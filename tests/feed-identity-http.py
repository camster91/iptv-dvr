"""Isolated feed identity RED tests. Stdlib only; Windows real DPAPI.
Usage: python tests/feed-identity-http.py CANDIDATE [LEGACY]
Only owned synthetic state is inspected. No Find endpoints or stream probes.
"""
from pathlib import Path
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import base64
from contextlib import closing
from typing import Any, cast
import ctypes
from ctypes import wintypes
import datetime as dt
import http.cookiejar
import json
import os
import re
import secrets
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request

REPO = Path(__file__).resolve().parents[1]
DOT = Path(os.environ.get('DVR_FIXTURE_DOTNET', REPO / '.tools/dotnet/dotnet.exe'))
SCRATCH = Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
FAILURES = []
OWNED: "Host | None" = None
START = dt.datetime.now(dt.timezone.utc).replace(microsecond=0) + dt.timedelta(hours=6)
COUNTS = {'stream': 0}
LOCK = threading.Lock()
MODE = 'single'
BASE = ''

def check(value, label):
    if not value:
        FAILURES.append(label)
        print('FAIL ' + label, flush=True)
    else:
        print('PASS ' + label, flush=True)

def require(value, label):
    if not value:
        raise RuntimeError(label)

def entries(mode):
    hd: tuple[str, str, str, str] = ('shared', 'Fixture HD', 'hd', 'HD')
    rows = [hd]
    if mode != 'single':
        rows = [hd, ('shared', 'Fixture FHD', 'fhd', 'FHD'), ('shifted', 'Fixture +1', 'shifted', 'HD'), ('regional', 'Fixture Region', 'regional', 'HD'), ('shared', 'Fixture HD Alias', 'hd', 'HD'), ('missing', 'Fixture No Guide', 'missing', 'SD')]
    if mode == 'renamed':
        rows = [(g, n.replace('Fixture', 'Updated'), u, q) for g, n, u, q in rows]
    if mode == 'conflict':
        rows.append(('regional', 'Contradictory HD', 'hd', 'HD'))
    if mode == 'rotation':
        rows = [(g, n, 'rotated' if u == 'hd' else u, q) for g, n, u, q in rows]
    if mode == 'missing':
        rows = [r for r in rows if r[2] != 'hd']
    return rows

def url(key):
    return BASE + '/stream/' + key + '.ts?auth=fixture-secret-marker&quality=' + key

def playlist(mode):
    if mode == 'over':
        # About 5 MiB; distinct URLs, empty guide, no programme cross product.
        return ('#EXTM3U\n' + ''.join('#EXTINF:-1,Bounded\n' + BASE + '/stream/bound-' + str(i) + '.ts\n' for i in range(50001))).encode()
    return ('#EXTM3U\n' + ''.join('#EXTINF:-1 tvg-id="' + g + '" group-title="News, East" tvg-language="en-CA" tvg-quality="' + q + '",' + n + '\n' + url(u) + '\n' for g, n, u, q in entries(mode))).encode()

def xml():
    def stamp(value):
        return value.strftime('%Y%m%d%H%M%S +0000')
    parts = []
    for guide, hours, episode in [('shared', 0, 'EPFIX.1'), ('shifted', 1, 'EPFIX.2'), ('regional', 2, 'EPFIX.3')]:
        start = START + dt.timedelta(hours=hours)
        parts.append('<programme channel="' + guide + '" start="' + stamp(start) + '" stop="' + stamp(start + dt.timedelta(hours=1)) + '"><title>Synthetic Fixture</title><category>Series</category><episode-num system="dd_progid">' + episode + '</episode-num></programme>')
    return ('<tv>' + ''.join(parts) + '</tv>').encode()

class Provider(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass
    def do_GET(self):
        path = self.path.split('?')[0]
        with LOCK:
            COUNTS[path] = COUNTS.get(path, 0) + 1
            if path.startswith('/stream/'):
                COUNTS['stream'] += 1
        if path == '/playlist.m3u':
            body = playlist(MODE)
        elif path == '/guide.xml':
            body = xml()
        else:
            self.send_response(410)
            self.end_headers()
            return
        try:
            self.send_response(200)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass

def private(db, sql, args=()) -> list[dict[str, Any]]:
    # Never open a default path and never connect writable.
    require(db.is_file(), 'Owned fixture database missing')
    with closing(sqlite3.connect(db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as con:
        con.row_factory = sqlite3.Row
        return [dict(r) for r in con.execute(sql, args)]

def unprotect(blob):
    class Blob(ctypes.Structure):
        _fields_ = [('size', wintypes.DWORD), ('data', ctypes.POINTER(ctypes.c_ubyte))]
    raw = (ctypes.c_ubyte * len(blob)).from_buffer_copy(blob)
    source = Blob(len(blob), raw)
    target = Blob()
    crypt = ctypes.WinDLL('crypt32', use_last_error=True)
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    crypt.CryptUnprotectData.argtypes = [ctypes.POINTER(Blob), ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(Blob)]
    crypt.CryptUnprotectData.restype = wintypes.BOOL
    kernel.LocalFree.argtypes = [ctypes.c_void_p]
    kernel.LocalFree.restype = ctypes.c_void_p
    require(crypt.CryptUnprotectData(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(target)), 'Owned DPAPI readback failed')
    try:
        return ctypes.string_at(target.data, target.size).decode('utf-8')
    finally:
        ctypes.memset(target.data, 0, target.size)
        kernel.LocalFree(target.data)

def chosen_url(host, channel):
    ref = channel['stream_ref']
    if ref.startswith('db:'):
        rows = private(host.db, 'SELECT protected_base64 FROM stream_secrets WHERE reference=?', (ref,))
        require(len(rows) == 1, 'Referenced encrypted fixture secret missing')
        blob = base64.b64decode(rows[0]['protected_base64'])
    else:
        require(re.fullmatch(r'[A-Za-z0-9-]{1,100}', ref) is not None, 'Unexpected private reference format')
        blob = (host.state / 'secrets' / (ref + '.dpapi')).read_bytes()
    return unprotect(blob)

def public_safe(value):
    if isinstance(value, dict):
        for key, item in value.items():
            normalized = key.replace('_', '').lower()
            if any(s in normalized for s in ('streamref', 'streamurl', 'playlistref', 'epgref', 'digest', 'identityalias')) or normalized.endswith('url'):
                return False
            if not public_safe(item):
                return False
    elif isinstance(value, list):
        return all(public_safe(x) for x in value)
    elif isinstance(value, str):
        return 'fixture-secret-marker' not in value and BASE not in value and 'db:stream-' not in value
    return True

class Host:
    def __init__(self, artifact, root):
        self.artifact = artifact
        self.root = root
        self.state = root / 'state'
        self.db = self.state / 'dvr.sqlite3'
        self.proc = None
        self.log = None
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
        self.token = ''
    def start(self):
        global OWNED
        require(OWNED is None, 'Only one owned app host may run')
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        self.origin = 'http://127.0.0.1:' + str(port)
        env = {k: v for k, v in os.environ.items() if not k.lower().startswith(('dvr_', 'dvr__', 'aspnetcore_', 'dotnet_'))}
        env.update({'DVR_STATE_ROOT': str(self.state), 'DVR_MEDIA_ROOT': str(self.root / 'media'), 'Dvr__ListenUrl': self.origin, 'Dvr__PublicOrigin': '', 'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'true', 'ASPNETCORE_ENVIRONMENT': 'Production', 'DOTNET_ROOT': str(DOT.parent)})
        self.log = (self.root / ('host-' + secrets.token_hex(4) + '.log')).open('wb')
        self.proc = subprocess.Popen([str(DOT), str(self.artifact / 'Dvr.Host.dll')], cwd=self.artifact, env=env, stdin=subprocess.DEVNULL, stdout=self.log, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
        OWNED = self
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            require(self.proc.poll() is None, 'Owned host exited before readiness')
            try:
                if self.request('GET', '/setup')[0] == 200:
                    self.token = self.get('/csrf')['csrfToken']
                    return
            except (OSError, urllib.error.URLError):
                pass
            time.sleep(.1)
        raise RuntimeError('Owned host readiness timeout')
    def stop(self):
        global OWNED
        if self.proc is not None:
            if self.proc.poll() is None:
                self.proc.terminate()
                try:
                    self.proc.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    self.proc.kill()
                    self.proc.wait(timeout=5)
            self.proc = None
        if self.log is not None:
            self.log.close()
            self.log = None
        if OWNED is self:
            OWNED = None
    def request(self, method, path, payload=None) -> tuple[int, Any]:
        headers = {'Origin': self.origin, 'X-DVR-CSRF': self.token, 'Content-Type': 'application/json'}
        data = None if method == 'GET' else (b'' if payload is None else json.dumps(payload).encode())
        req = urllib.request.Request(self.origin + '/api/v1' + path, method=method, data=data, headers=headers)
        try:
            response = self.opener.open(req, timeout=110)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            raw = response.read(1048577)
            require(len(raw) <= 1048576, 'API response exceeded fixture bound')
            return cast(int, response.status), json.loads(raw) if raw else None
    def get(self, path) -> Any:
        status, body = self.request('GET', path)
        require(status == 200, 'Authenticated metadata GET failed')
        return body
    def authenticate(self, username, password):
        if self.get('/setup')['setupRequired']:
            capability = (self.state / 'setup-capability.txt').read_text().strip()
            require(self.request('POST', '/setup', {'username': username, 'password': password, 'bootstrapCapability': capability})[0] == 201, 'Owned setup failed')
        require(self.request('POST', '/session', {'username': username, 'password': password})[0] == 200, 'Owned login failed')
    def source(self):
        status, body = self.request('POST', '/sources', {'id': None, 'name': 'Synthetic identity fixture', 'playlistUrl': BASE + '/playlist.m3u', 'epgUrl': BASE + '/guide.xml', 'enabled': True, 'clearPlaylist': False, 'clearEpg': False})
        require(status == 201, 'Owned source creation failed')
        return body['id']
    def import_source(self, source):
        return self.request('POST', '/sources/' + source + '/imports')
    def rows(self):
        return private(self.db, 'SELECT * FROM channels')
    def guide(self):
        return self.get('/guide?includeDisabled=true&limit=200')

def check_private(host):
    markers = [url(k).encode() for k in ('hd', 'fhd', 'shifted', 'regional', 'missing', 'rotated')]
    markers.append(b'fixture-secret-marker')
    safe = True
    for path in host.state.rglob('*'):
        if path.is_file() and (path.name.startswith('dvr.sqlite3') or path.suffix == '.dpapi'):
            raw = path.read_bytes()
            safe = safe and not any(m in raw for m in markers)
    for row in private(host.db, 'SELECT protected_base64 FROM stream_secrets'):
        safe = safe and not any(m in base64.b64decode(row['protected_base64']) for m in markers)
    check(safe, 'protected fixture URL files and database contain no plaintext stream credentials')

def references(host, original, programme, job, rule, source_key):
    rows = host.rows()
    old = next((c for c in rows if c['id'] == original), None)
    check(old is not None and old['source_key'] == source_key, 'legacy feed ID and source_key preserved')
    if old:
        check(chosen_url(host, old) == url('hd'), 'legacy selected full URL preserved without last-writer reassignment')
    jobs = private(host.db, 'SELECT id,channel_id,programme_id FROM jobs WHERE id=?', (job,))
    rules = private(host.db, 'SELECT id,channel_id FROM series_rules WHERE id=?', (rule,))
    check(len(jobs) == 1 and jobs[0]['channel_id'] == original and jobs[0]['programme_id'] == programme, 'legacy job ID and exact feed/programme references preserved')
    check(len(rules) == 1 and rules[0]['channel_id'] == original, 'legacy rule ID and exact feed reference preserved')
    check(len(private(host.db, 'SELECT id FROM programmes WHERE id=? AND channel_id=?', (programme, original))) == 1, 'referenced legacy programme retained')

def candidate_case(candidate, root):
    global MODE
    host = Host(candidate, root)
    try:
        MODE = 'all'
        host.start()
        host.authenticate('fixture-admin', secrets.token_urlsafe(24))
        source = host.source()
        status, result = host.import_source(source)
        require(status == 200, 'Candidate initial synthetic import failed')
        check(result.get('candidateChannels') == 6, 'six parser presentations reported')
        channels = host.get('/channels')
        guide = host.guide()
        check(len(channels['items']) == 5, 'five distinct physical feeds including shared-guide HD and FHD')
        check(all(c['enabled'] for c in channels['items']), 'new physical feeds are eligible')
        check(all(set(c) == {'id', 'name', 'guide_key', 'suggested_guide_key', 'guide_override_state', 'enabled', 'version'} for c in channels['items']), 'phase-one channels DTO remains unchanged')
        check(len(guide['programmes']) == 3, 'legacy guide has one projection per guide airing, not per variant')
        check(len({p['start_ms'] for p in guide['programmes']}) == 3 and len({p['episode_key'] for p in guide['programmes']}) == 3, 'shifted and regional guide windows and identities stay distinct')
        check(not any(p['channel_name'] == 'Fixture No Guide' for p in guide['programmes']), 'no-guide feed has no invented programme')
        check(public_safe(channels) and public_safe(guide) and public_safe(host.get('/sources')), 'public metadata DTOs contain no URLs, secret references or private digests')
        tables = {r['name'] for r in private(host.db, "SELECT name FROM sqlite_master WHERE type='table'")}
        check('feed_presentations' in tables, 'feed_presentations table required to retain duplicate raw presentations')
        if 'feed_presentations' in tables:
            check(private(host.db, 'SELECT COUNT(*) AS n FROM feed_presentations')[0]['n'] == 6, 'six raw presentations retained privately')
        check('guide_airings' in tables, 'canonical guide_airings table required for nonmultiplying schedules')
        if 'guide_airings' in tables:
            cols = {r['name'] for r in private(host.db, 'PRAGMA table_info(guide_airings)')}
            check('current' in cols, 'canonical airing current-state contract exists')
            if 'current' in cols:
                check(private(host.db, 'SELECT COUNT(*) AS n FROM guide_airings WHERE current=1')[0]['n'] == 3, 'three current canonical guide airings')
        before = {chosen_url(host, c): c['id'] for c in host.rows()}
        MODE = 'renamed'
        require(host.import_source(source)[0] == 200, 'Presentation update import failed')
        check(before == {chosen_url(host, c): c['id'] for c in host.rows()}, 'unchanged full URLs keep IDs across presentation updates')
        snapshot = sorted((p['id'], p['channel_id'], p['title'], p['start_ms'], p['end_ms']) for p in host.guide()['programmes'])
        MODE = 'over'
        status, error = host.import_source(source)
        check(status == 422 and isinstance(error, dict) and re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(error.get('code', ''))) is not None, '50001-entry playlist explicitly refused with finite error')
        check(before == {chosen_url(host, c): c['id'] for c in host.rows()}, 'over-limit refusal leaves physical catalogue unchanged')
        check(snapshot == sorted((p['id'], p['channel_id'], p['title'], p['start_ms'], p['end_ms']) for p in host.guide()['programmes']), 'over-limit refusal leaves published guide unchanged')
        check_private(host)
        check(host.get('/health')['activeLocalIngests'] == 0, 'candidate fixture has no active ingest')
    finally:
        host.stop()

def migration_case(candidate, legacy, root):
    global MODE
    username, password = 'fixture-admin', secrets.token_urlsafe(24)
    old = Host(legacy, root)
    new = None
    try:
        MODE = 'single'
        old.start()
        old.authenticate(username, password)
        source = old.source()
        require(old.import_source(source)[0] == 200, 'Legacy bootstrap import failed')
        rows = old.rows()
        require(len(rows) == 1, 'Legacy bootstrap must have exactly one synthetic feed')
        channel = rows[0]
        channel_id, source_key = channel['id'], channel['source_key']
        encrypted_reference = channel['stream_ref']  # Private memory only; never printed.
        require(chosen_url(old, channel) == url('hd'), 'Legacy encrypted URL does not match fixture')
        programme = old.guide()['programmes'][0]
        require(programme['title'] == 'Synthetic Fixture' and programme['start_ms'] > int(time.time() * 1000) + 4 * 3600000, 'Scheduling fixture is not safely synthetic and hours future')
        require(old.request('PATCH', '/channels/' + channel_id, {'enabled': True})[0] == 200, 'Explicit test feed enable failed')
        require(old.request('PATCH', '/settings', {'freeSpaceReserveBytes': 1048576, 'quotaBytes': 67108864, 'approveStorageRoot': True, 'approveStoragePolicy': True})[0] == 204, 'Explicit owned fixture storage approval failed')
        status, job = old.request('POST', '/schedules', {'programmeId': programme['id'], 'prePaddingSeconds': 0, 'postPaddingSeconds': 0})
        require(status in (200, 201), 'Legacy future job creation failed')
        status, rule = old.request('POST', '/series-rules', {'programmeId': programme['id'], 'prePaddingSeconds': 0, 'postPaddingSeconds': 0})
        require(status == 201, 'Legacy future rule creation failed')
        require(bool(encrypted_reference), 'Legacy encrypted reference missing')
        old.stop()
        MODE = 'all'
        new = Host(candidate, root)
        new.start()
        new.authenticate(username, password)
        require(new.import_source(source)[0] == 200, 'Candidate migration import failed')
        references(new, channel_id, programme['id'], job['id'], rule['id'], source_key)
        check(len(new.rows()) == 5, 'migration retains five distinct physical feeds')
        check(all(c['enabled'] for c in new.rows() if c['id'] != channel_id), 'new migration sibling feeds are eligible')
        check(next(c for c in new.rows() if c['id'] == channel_id)['enabled'] == 1, 'exact-match migration preserves explicit enable')
        published = sorted((p['id'], p['channel_id'], p['title'], p['start_ms'], p['end_ms']) for p in new.guide()['programmes'])
        MODE = 'conflict'
        status, error = new.import_source(source)
        check(status == 422 and isinstance(error, dict) and re.fullmatch(r'[a-z][a-z0-9-]{0,79}', str(error.get('code', ''))) is not None, 'contradictory same-URL guide presentations refuse publication with finite error')
        check(published == sorted((p['id'], p['channel_id'], p['title'], p['start_ms'], p['end_ms']) for p in new.guide()['programmes']), 'contradiction preserves previous published guide')
        references(new, channel_id, programme['id'], job['id'], rule['id'], source_key)
        MODE = 'all'
        require(new.import_source(source)[0] == 200, 'Recovery from contradictory fixture failed')
        MODE = 'rotation'
        require(new.import_source(source)[0] == 200, 'URL rotation fixture import failed')
        references(new, channel_id, programme['id'], job['id'], rule['id'], source_key)
        rotated = [c for c in new.rows() if chosen_url(new, c) == url('rotated')]
        check(len(rotated) == 1 and rotated[0]['id'] != channel_id and rotated[0]['enabled'], 'unexplained rotation creates a distinct eligible feed')
        retained = next((c for c in new.rows() if c['id'] == channel_id), {})
        check(retained.get('catalog_state') in ('orphan', 'legacy-unresolved'), 'missing old URL remains inactive rather than silently reassigned')
        check(not any(p['channel_id'] == channel_id for p in new.guide()['programmes']), 'historical orphan projections are absent from guide results')
        check(len(new.guide()['programmes']) == 3, 'guide returns only three current active projections after rotation')
        MODE = 'missing'
        require(new.import_source(source)[0] == 200, 'Missing-feed reimport failed')
        references(new, channel_id, programme['id'], job['id'], rule['id'], source_key)
        check(public_safe(new.get('/channels')) and public_safe(new.guide()) and public_safe(new.get('/jobs')), 'migration public DTOs do not expose private stream identity')
        check_private(new)
        check(new.get('/health')['activeLocalIngests'] == 0, 'future migration references never start ingest')
    finally:
        old.stop()
        if new:
            new.stop()

def main():
    global BASE
    require(os.name == 'nt', 'This fixture requires Windows real DPAPI')
    require(len(sys.argv) in (2, 3), 'Usage: feed-identity-http.py CANDIDATE [LEGACY]')
    candidate = (REPO / sys.argv[1]).resolve()
    legacy = (REPO / (sys.argv[2] if len(sys.argv) == 3 else 'artifacts/IPTV-DVR-win-x64-rc11')).resolve()
    require(DOT.is_file(), 'Project-private dotnet missing')
    require(all((p / 'Dvr.Host.dll').is_file() for p in (candidate, legacy)), 'Candidate or legacy artifact missing')
    require(SCRATCH.is_dir(), 'Scratch directory missing')
    provider = ThreadingHTTPServer(('127.0.0.1', 0), Provider)
    provider.daemon_threads = True
    thread = threading.Thread(target=provider.serve_forever, daemon=True)
    thread.start()
    BASE = 'http://127.0.0.1:' + str(provider.server_port)
    try:
        with tempfile.TemporaryDirectory(prefix='dvr-verify-feed-identity-', dir=SCRATCH) as folder:
            root = Path(folder)
            for name, operation in [('candidate', lambda p: candidate_case(candidate, p)), ('migration', lambda p: migration_case(candidate, legacy, p))]:
                target = root / name
                target.mkdir()
                try:
                    operation(target)
                except Exception:
                    # Do not print exceptions containing private database values, URLs or credentials.
                    check(False, name + ' fixture prerequisite or runtime failure; inspect owned execution under debugger if needed')
                finally:
                    if OWNED:
                        OWNED.stop()
        check(True, 'owned fixture processes stopped and temporary state removed')
    finally:
        if OWNED:
            OWNED.stop()
        provider.shutdown()
        provider.server_close()
        thread.join(timeout=5)
    check(COUNTS['stream'] == 0, 'no actual synthetic stream route was fetched')
    print('RESULT failed=' + str(len(FAILURES)), flush=True)
    return 1 if FAILURES else 0

if __name__ == '__main__':
    sys.exit(main())
