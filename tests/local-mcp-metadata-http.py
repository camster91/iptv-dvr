"""Owned metadata refresh -> Find -> airings -> physical feeds tracer.
Windows stdlib; explicit invocation: python tests/local-mcp-metadata-http.py CANDIDATE
Future metadata contract, not deployment acceptance. Never opens provider media.
"""
from __future__ import annotations

from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
import http.client
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import sqlite3
import sys
import tempfile
import threading
import time
from typing import cast
import urllib.parse
import urllib.request

SPEC = importlib.util.spec_from_file_location(
    'metadata_auth', Path(__file__).with_name('local-mcp-http.py'))
assert SPEC is not None and SPEC.loader is not None
auth = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(auth)
core, need = auth.core, auth.need
PREFIX = '/api/local-mcp/v1'
# Fail closed on changes to any other table, including future business tables.
CATALOGUE = {'channels', 'programmes', 'source_guides', 'guide_airings',
             'feed_presentations', 'feed_identity_aliases', 'stream_secrets'}


def snapshot(path):
    # All rows, including auth bookkeeping, compared privately in memory.
    # No hashes, rows, credentials or exception bodies are emitted.
    with closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True,
                                timeout=5)) as db:
        db.execute('BEGIN')
        tables = [r[0] for r in db.execute(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
        return {name: sorted(db.execute('SELECT * FROM "' +
                name.replace('"', '""') + '"').fetchall(), key=repr)
                for name in tables}


class Machine(auth.Client):
    """Private anonymous jar; direct socket, bounded reads, no POST retry."""
    omit_csrf = False
    wrong_origin = False

    def rawsend(self, method, path, raw=b'', proof=None):
        need(path.startswith('/api/') and '#' not in path, 'request-path-invalid')
        need(len(raw) <= 4096, 'request-too-large')
        headers = [('Accept', 'application/json')]
        if method not in ('GET', 'HEAD', 'OPTIONS'):
            need(self.csrf is not None, 'csrf-prerequisite-missing')
            headers += [('Origin', 'https://rejected.invalid' if self.wrong_origin
                         else self.origin), ('Content-Type', 'application/json')]
            if not self.omit_csrf:
                headers.append(('X-DVR-CSRF', self.csrf))
        headers.extend(proof or [])
        req = urllib.request.Request(self.origin + path, method=method)
        self.jar.add_cookie_header(req)
        cookie = req.get_header('Cookie')
        if cookie:
            headers.append(('Cookie', cookie))
        with closing(http.client.HTTPConnection('127.0.0.1', self.port,
                                                timeout=135)) as connection:
            connection.putrequest(method, path, skip_accept_encoding=True)
            for name, value in headers:
                connection.putheader(name, value)
            connection.putheader('Content-Length', str(len(raw)))
            connection.endheaders(raw)
            with connection.getresponse() as response:
                self.jar.extract_cookies(response, req)
                need(not any(c.name == 'dvr_session' for c in self.jar),
                     'machine-session-cookie-present')
                data = response.read(262145)
                need(len(data) <= 262144, 'response-too-large')
                return (response.status, response.headers.get_content_type(),
                        data, response.getheaders())


class Metadata(HTTPServer):
    def __init__(self):
        super().__init__(('127.0.0.1', 0), Handler)
        self.hits = {'playlist': 0, 'guide': 0, 'stream': 0, 'other': 0}
        self.lock = threading.Lock()
        self.base = 'http://127.0.0.1:' + str(self.server_port)
        self.urls = [self.base + p for p in
                     ('/playlist.m3u', '/guide.xml', '/stream/a', '/stream/b')]
        self.start = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(hours=6)
        self.end = self.start + timedelta(minutes=30)
        self.playlist = ('#EXTM3U\n' + ''.join(
            f'#EXTINF:-1 tvg-id="shared",Fixture {i}\n{url}\n'
            for i, url in enumerate(self.urls[2:]))).encode()
        self.guide = (f'<tv><programme channel="shared" '
                      f'start="{self.start:%Y%m%d%H%M%S} +0000" '
                      f'stop="{self.end:%Y%m%d%H%M%S} +0000">'
                      "<title>Anna's Inn</title><category>Series</category>"
                      '</programme></tv>').encode()

    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(2)
        return connection, address

    def handle_error(self, request, client_address):
        # Never let socket/request exception details reach stderr.
        pass

    def counts(self):
        with self.lock:
            return dict(self.hits)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def do_GET(self):
        path = self.path.split('?', 1)[0]
        kind = {'/playlist.m3u': 'playlist', '/guide.xml': 'guide'}.get(
            path, 'stream' if path.startswith('/stream') else 'other')
        server = cast(Metadata, self.server)
        with server.lock:
            server.hits[kind] += 1
        body = (server.playlist if kind == 'playlist' else
                server.guide if kind == 'guide' else b'')
        self.send_response(200 if kind in ('playlist', 'guide') else 410)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)


def exercise(artifact, root, result):
    env = core.child_env()
    # core.child_env does not strip Dvr__ configuration spellings.
    env = {k: v for k, v in env.items() if not k.lower().startswith('dvr')}
    env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
               Dvr__LocalMcpEnabled='true', DVR_TEST_FAKE_SECRET_STORE='false',
               DVR_TEST_SKIP_ACL='false')
    host = core.Host(artifact, root, env)
    # No ambient proxies or redirects, including the fixture administrator.
    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args, **kwargs):
            return None
    host.opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), NoRedirect(),
        urllib.request.HTTPCookieProcessor())
    server = Metadata()
    thread = threading.Thread(target=server.serve_forever,
                              kwargs={'poll_interval': .1}, daemon=True)
    baseline = encrypted = key = stable = None
    credential = host.state / 'local-mcp/credential.dpapi'
    sentinels = list(server.urls)
    thread.start()
    try:
        # Host.start opts into synthetic loopback in this child environment only.
        # Real native DPAPI and ACL enforcement remain enabled.
        host.start()
        need(host.request('GET', '/setup') == {'setupRequired': True},
             'fixture-not-fresh')
        host.token = host.request('GET', '/csrf')['csrfToken']
        password = secrets.token_urlsafe(30)
        capability = (host.state / 'setup-capability.txt').read_text().strip()
        sentinels.extend([password, capability])
        login = {'username': 'metadata-fixture-admin', 'password': password}
        host.request('POST', '/setup', {**login, 'bootstrapCapability': capability})
        host.request('POST', '/session', login)
        saved = host.request('POST', '/sources', {
            'name': 'Owned metadata fixture', 'enabled': True,
            'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})
        source = saved['id']
        need(isinstance(source, str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', source),
             'saved-provider-id-invalid')
        baseline = snapshot(host.db)
        encrypted = credential.read_bytes()
        key = auth.unprotect(credential)
        machine = Machine(host.origin)

        def private(value):
            if isinstance(value, dict):
                for field, item in value.items():
                    normalized = field.replace('_', '').lower()
                    need(not any(word in normalized for word in
                         ('url', 'secret', 'streamref', 'playlistref', 'epgref',
                          'fingerprint', 'digest', 'hmac', 'episodekey', 'identityalias')),
                         'machine-private-field-disclosed')
                    private(item)
            elif isinstance(value, list):
                for item in value:
                    private(item)
            elif isinstance(value, str):
                need(not any(s in value for s in sentinels) and 'db:' not in value,
                     'machine-private-value-disclosed')
            # Provider/guide names are untrusted strings, not instructions.

        def request(method, suffix, body=None):
            response = machine.signedrequest(method, PREFIX + suffix, key, body)
            # signedrequest verifies exact response bytes before interpretation.
            need(response[0] != 404 or suffix != refresh,
                 'machine-metadata-refresh-route-missing')
            value = auth.object_body(response)
            private(value)
            return response[0], value

        refresh = '/providers/' + source + '/refresh'
        status, providers = request('GET', '/providers')
        need(status == 200 and providers.get('nextCursor') is None
             and len(providers.get('items', [])) == 1, 'machine-provider-list-invalid')
        provider = providers['items'][0]
        need(set(provider) == {'id', 'name', 'enabled', 'version', 'lastImportMs', 'errorCode'}
             and provider['id'] == source and provider['enabled'] is True
             and provider['name'] == 'Owned metadata fixture'
             and type(provider['version']) is int, 'machine-provider-dto-invalid')
        version = provider['version']
        csrf = machine.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'anonymous-csrf-not-200')
        machine.csrf = auth.object_body(csrf).get('csrfToken')
        need(isinstance(machine.csrf, str) and len(machine.csrf) >= 32
             and any(c.name == 'dvr_csrf' and c.value == machine.csrf
                     for c in machine.jar), 'anonymous-csrf-cookie-missing')
        need(server.counts() == dict.fromkeys(server.hits, 0), 'save-fetched-metadata')
        # Retain the original successful envelope verbatim for restart replay.
        committed_raw = json.dumps({'expectedVersion': version},
                                   separators=(',', ':')).encode('utf-8')
        committed_proof = auth.request_proof(key, 'POST', PREFIX + refresh, committed_raw)
        committed_response = machine.rawsend('POST', PREFIX + refresh,
                                             committed_raw, committed_proof)
        auth.verify_response(committed_response, key, committed_proof)
        need(committed_response[0] != 404, 'machine-metadata-refresh-route-missing')
        status, receipt = committed_response[0], auth.object_body(committed_response)
        private(receipt)
        need(status == 200 and set(receipt) ==
             {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
             and receipt['sourceId'] == source and receipt['metadataOnly'] is True
             and type(receipt['version']) is int and receipt['version'] == version + 1
             and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0,
             'metadata-refresh-receipt-invalid')
        row = host.rows('SELECT version,last_import_ms,last_import_error FROM sources WHERE id=?',
                        (source,))[0]
        need(row == {'version': receipt['version'], 'last_import_ms': receipt['lastImportMs'],
                     'last_import_error': None}, 'refresh-sqlite-receipt-mismatch')
        stable = snapshot(host.db)
        hits = server.counts()
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'refresh-network-counts-invalid')
        # Restart immediately to keep the ORIGINAL timestamp inside admission.
        # This proves the committed version fence, not durable nonce replay
        # protection or exactly-once handling of failed/uncommitted attempts.
        original_origin = host.origin
        core.stop(host.p)
        host.start()
        need(host.origin == original_origin, 'restart-origin-changed')
        need(credential.read_bytes() == encrypted, 'restart-key-ciphertext-changed')
        need(snapshot(host.db) == stable and server.counts() == hits,
             'restart-mutated-state-or-network')
        original_ms = int(dict(committed_proof)['X-DVR-MCP-Time'])
        need(0 <= time.time_ns() // 1_000_000 - original_ms < 30_000,
             'committed-replay-window-expired')
        replay = machine.rawsend('POST', PREFIX + refresh,
                                 committed_raw, committed_proof)
        auth.verify_response(replay, key, committed_proof)
        refusal = auth.object_body(replay)
        private(refusal)
        need(replay[0] == 409 and refusal.get('code') == 'provider-version-changed',
             'committed-restart-replay-not-version-fenced')
        need(snapshot(host.db) == stable and server.counts() == hits,
             'committed-restart-replay-mutated-state-or-network')
        result['committedRestartReplay'] = 'signed-409-provider-version-changed'
        values = {'search': "Anna's Inn", 'limit': 10,
                  'fromUtcMs': int((server.start - timedelta(hours=1)).timestamp() * 1000),
                  'toUtcMs': int((server.end + timedelta(hours=1)).timestamp() * 1000)}
        def page(suffix):
            status, body = request('GET', suffix + '?' + urllib.parse.urlencode(values))
            need(status == 200 and body.get('nextCursor') is None
                 and isinstance(body.get('items'), list), 'machine-find-page-invalid')
            return body
        group = page('/find')['items']
        need(len(group) == 1 and group[0]['title'] == "Anna's Inn"
             and group[0]['airingCount'] == 1, 'machine-find-group-invalid')
        airings = page('/find/groups/' + urllib.parse.quote(group[0]['id'], safe='') + '/airings')['items']
        need(len(airings) == 1 and airings[0]['feedCount'] == 2
             and airings[0]['startUtcMs'] == int(server.start.timestamp() * 1000)
             and airings[0]['endUtcMs'] == int(server.end.timestamp() * 1000),
             'machine-airing-invalid')
        feeds = page('/find/airings/' + urllib.parse.quote(airings[0]['id'], safe='') + '/feeds')
        channels = host.rows('SELECT id,enabled FROM channels WHERE source_id=?', (source,))
        need(feeds.get('totalCount') == 2 and len(feeds['items']) == len(channels) == 2
             and {f['id'] for f in feeds['items']} == {c['id'] for c in channels}
             and all(f.get('enabled') is True for f in feeds['items'])
             and all(c['enabled'] == 1 for c in channels), 'machine-physical-feeds-invalid')
        for body, statuses, code in (
            ({'expectedVersion': version}, (409,), 'provider-version-changed'),
            ({'expectedVersion': 0}, (422,), 'provider-version-invalid'),
            ({'expectedVersion': -1}, (422,), 'provider-version-invalid'),
            ({'expectedVersion': True}, (422,), 'provider-version-invalid'),
            ({'expectedVersion': '1'}, (422,), 'provider-version-invalid'),
            ({'expectedVersion': 9223372036854775808}, (422,), 'provider-version-invalid'),
            ({'expectedVersion': receipt['version'] + 1}, (409,), 'provider-version-changed'),
            ({'expectedVersion': receipt['version'], 'url': server.urls[0]}, (400, 422), None)):
            status, refusal = request('POST', refresh, body)
            need(status in statuses and re.fullmatch('[a-z][a-z0-9-]{0,79}',
                 str(refusal.get('code', ''))) is not None
                 and (code is None or refusal['code'] == code), 'refresh-refusal-invalid')
            need(snapshot(host.db) == stable and server.counts() == hits,
                 'refresh-refusal-mutated-state-or-network')
        for flag in ('omit_csrf', 'wrong_origin'):
            setattr(machine, flag, True)
            try:
                raw = json.dumps({'expectedVersion': receipt['version']}).encode()
                proof = auth.request_proof(key, 'POST', PREFIX + refresh, raw)
                response = machine.rawsend('POST', PREFIX + refresh, raw, proof)
                # Global pre-auth denials may be unsigned. Do not trust their JSON.
                need(response[0] == 403, 'global-write-protection-not-403')
                need(not any(s.encode() in response[2] for s in sentinels),
                     'preauth-private-value-disclosed')
            finally:
                setattr(machine, flag, False)
            need(snapshot(host.db) == stable and server.counts() == hits,
                 'preauth-refusal-mutated-state-or-network')
        result['metadataRequests'] = hits['playlist'] + hits['guide']
        result['physicalFeeds'] = len(feeds['items'])
    finally:
        try:
            core.stop(host.p)
        finally:
            server.shutdown()
            server.server_close()
            thread.join(timeout=5)
            for log in host.logs:
                log.close()
        need(not thread.is_alive(), 'metadata-server-thread-survived')
        need(host.p is None or host.p.poll() is not None, 'owned-host-survived')
        need(server.counts()['stream'] == 0, 'metadata-opened-stream')
        if baseline is not None:
            after = snapshot(host.db)
            need({k: v for k, v in baseline.items() if k not in CATALOGUE | {'sources'}}
                 == {k: v for k, v in after.items() if k not in CATALOGUE | {'sources'}},
                 'metadata-mutated-business-or-auth-rows')
            # Sources allow only the documented import publication fields.
            columns = [r['name'] for r in host.rows('PRAGMA table_info(sources)')]
            keep = [i for i, name in enumerate(columns) if name not in
                    {'version', 'last_import_ms', 'last_import_error', 'catalog_generation'}]
            need([tuple(r[i] for i in keep) for r in baseline['sources']] ==
                 [tuple(r[i] for i in keep) for r in after['sources']],
                 'refresh-mutated-provider-configuration')
            if stable is not None:
                need(after == stable, 'post-import-operations-mutated-state')
            else:
                need(after == baseline, 'unsuccessful-refresh-mutated-state')
        if encrypted is not None:
            need(credential.read_bytes() == encrypted, 'dpapi-keyfile-changed')
        need(not host.media.exists(), 'metadata-created-media-root')
        for path in root.glob('host-*.log'):
            logs = path.read_bytes()
            need(not any(s.encode() in logs for s in sentinels), 'private-value-in-log')
            if key is not None:
                need(key not in logs and key.hex().encode() not in logs, 'machine-key-in-log')
        key = None


def main():
    result = {'passed': False, 'scope': 'private-metadata-http-tracer'}
    root = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'usage-local-mcp-metadata-http.py-candidate')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(p.resolve()) for p in
                 (core.REPO / 'artifacts', core.SCRATCH)), 'candidate-outside-owned-roots')
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        with tempfile.TemporaryDirectory(prefix='dvr-verify-mcp-metadata-',
                                         dir=core.SCRATCH) as folder:
            root = core.beneath(Path(folder), core.SCRATCH)
            exercise(artifact, root, result)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9.-]{1,120}', label) else 'fixture-runtime-or-prerequisite-failure'
    finally:
        if root is not None:
            result['cleanupVerified'] = not root.exists()
            if root.exists():
                result.update(passed=False, cleanupFailure='private-root-removal-failed')
    print(json.dumps(result))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
