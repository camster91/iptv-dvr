"""First local MCP HTTP auth tracer. Windows Python 3.11 stdlib.
Explicit invocation: python tests/local-mcp-http.py CANDIDATE
Uses an empty private Host: no provider, login, browser or capture.
"""
from __future__ import annotations

from contextlib import closing
import ctypes
from ctypes import wintypes
import hashlib
import hmac
import http.client
import http.cookiejar
import secrets
import struct
import importlib.util
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

SPEC = importlib.util.spec_from_file_location(
    'local_mcp_core', Path(__file__).with_name('core-flow-live.py'))
assert SPEC is not None and SPEC.loader is not None
core = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(core)
need = core.need


def framed(fields):
    parts = []
    for field in fields:
        encoded = field.encode('utf-8')
        parts.extend((struct.pack('!I', len(encoded)), encoded))
    return b''.join(parts)


def mac(key, fields):
    need(len(key) == 32, 'hmac-key-size-invalid')
    return hmac.new(key, framed(fields), hashlib.sha256).hexdigest()


def request_proof(key, method, path, raw=b'', *, timestamp=None, nonce=None):
    stamp = str(time.time_ns() // 1_000_000) if timestamp is None else timestamp
    nonce = secrets.token_hex(16) if nonce is None else nonce
    signature = mac(key, ['dvr-mcp-v1', 'request', method.upper(), path,
                          stamp, nonce, hashlib.sha256(raw).hexdigest()])
    return [('X-DVR-MCP-Time', stamp), ('X-DVR-MCP-Nonce', nonce),
            ('X-DVR-MCP-Signature', signature)]


def verify_response(result, key, proof):
    status, _, raw, headers = result
    signatures = [v for k, v in headers
                  if k.lower() == 'x-dvr-mcp-response-signature']
    need(len(signatures) == 1 and
         re.fullmatch('[0-9a-f]{64}', signatures[0]) is not None,
         'response-proof-invalid')
    original = dict(proof)
    expected = mac(key, ['dvr-mcp-v1', 'response',
                        original['X-DVR-MCP-Time'],
                        original['X-DVR-MCP-Nonce'], str(status),
                        hashlib.sha256(raw).hexdigest()])
    need(hmac.compare_digest(expected, signatures[0]), 'response-proof-invalid')


def response_protocol_unit_checks():
    # Local byte-buffer protocol checks only; not spoof-listener acceptance.
    key = bytes(range(32))
    proof = request_proof(key, 'GET', '/api/local-mcp/v1/status',
                          timestamp='1700000000000', nonce='01' * 16)
    raw = b'{"enabled":true,"metadataOnly":true}'
    signature = mac(key, ['dvr-mcp-v1', 'response', '1700000000000',
                          '01' * 16, '200', hashlib.sha256(raw).hexdigest()])
    headers = [('X-DVR-MCP-Response-Signature', signature)]
    good = (200, 'application/json', raw, headers)
    verify_response(good, key, proof)
    for bad in (
        (200, 'application/json', raw, []),
        (200, 'application/json', raw,
         [('X-DVR-MCP-Response-Signature', '0' * 64)]),
        (200, 'application/json', raw + b' ', headers),
        (401, 'application/json', raw, headers),
        (200, 'application/json', raw, headers + headers),
    ):
        try:
            verify_response(bad, key, proof)
        except AssertionError as error:
            if str(error) != 'response-proof-invalid':
                raise
        else:
            raise AssertionError('response-protocol-unit-guard-failed')


class Client:
    def __init__(self, origin):
        match = re.fullmatch(r'http://127\.0\.0\.1:([0-9]+)', origin)
        if match is None:
            raise AssertionError('fixture-origin-invalid')
        self.port = int(match.group(1))
        need(1 <= self.port <= 65535, 'fixture-port-invalid')
        self.origin = origin
        self.jar = http.cookiejar.CookieJar()
        self.csrf: str | None = None

    def rawsend(self, method, path, raw=b'', proof=None):
        need(path.startswith('/api/') and '#' not in path,
             'request-path-invalid')
        need(len(raw) <= 4096, 'request-too-large')
        headers = [('Accept', 'application/json')]
        if method not in ('GET', 'HEAD', 'OPTIONS'):
            if self.csrf is None:
                raise AssertionError('csrf-prerequisite-missing')
            headers.extend([('Origin', self.origin), ('X-DVR-CSRF', self.csrf),
                            ('Content-Type', 'application/json')])
        if proof is not None:
            headers.extend(proof)
        # CookieJar is private to this fixture; never imports browser cookies.
        req = urllib.request.Request(self.origin + path, method=method)
        self.jar.add_cookie_header(req)
        cookie = req.get_header('Cookie')
        if cookie is not None:
            headers.append(('Cookie', cookie))
        # Direct literal socket: no ambient proxy, redirects or retries.
        # putheader preserves duplicate proof fields for negative tests.
        with closing(http.client.HTTPConnection('127.0.0.1', self.port,
                                                timeout=5)) as connection:
            connection.putrequest(method, path, skip_accept_encoding=True)
            for name, value in headers:
                connection.putheader(name, value)
            connection.putheader('Content-Length', str(len(raw)))
            connection.endheaders(raw)
            with connection.getresponse() as response:
                response_headers = response.getheaders()
                # Check issuance even when later proof/JSON validation fails.
                self.jar.extract_cookies(response, req)
                need(not any(c.name == 'dvr_session' for c in self.jar),
                     'machine-auth-issued-browser-session')
                data = response.read(262145)
                need(len(data) <= 262144, 'response-too-large')
                return (response.status, response.headers.get_content_type(),
                        data, response_headers)

    def send(self, method, path):
        return self.rawsend(method, path)

    def signedrequest(self, method, path, key, body=None, *, legacy=False):
        raw = (b'' if method in ('GET', 'HEAD', 'OPTIONS') else
               json.dumps(body, separators=(',', ':'),
                          ensure_ascii=False).encode('utf-8'))
        proof = request_proof(key, method, path, raw)
        result = self.rawsend(method, path, raw, proof)
        if not legacy:
            # Verify exact bytes/status before interpreting any metadata/error.
            verify_response(result, key, proof)
        return result


def object_body(result):
    _, content_type, raw, _ = result
    need(content_type in ('application/json', 'application/problem+json'),
         'response-not-json')
    try:
        def unique(pairs):
            value = {}
            for key, item in pairs:
                need(key not in value, 'duplicate-json-field')
                value[key] = item
            return value
        value = json.loads(raw, object_pairs_hook=unique,
                           parse_constant=lambda _: None)
    except (ValueError, UnicodeError):
        raise AssertionError('response-invalid-json') from None
    need(isinstance(value, dict), 'response-not-object')
    return value


def unauthorized(result):
    # Owned-host HTTP assertion only. Unverified error bodies are inspected for
    # disclosure/schema regressions, never accepted as authenticated metadata.
    need(result[0] == 401, 'machine-auth-must-return-401')
    body = object_body(result)
    need(set(body) <= {'type', 'title', 'status', 'code', 'requestId'},
         'auth-error-disclosed-extra-fields')
    code = body.get('code')
    need(isinstance(code, str) and re.fullmatch('[a-z][a-z0-9-]{0,79}', code),
         'auth-error-code-not-finite')
    need(body.get('title', code) == code
         and body.get('type', 'about:blank') == 'about:blank'
         and body.get('status', 401) == 401,
         'auth-error-envelope-invalid')
    if 'requestId' in body:
        need(isinstance(body['requestId'], str)
             and re.fullmatch('[A-Za-z0-9_-]{1,128}', body['requestId']),
             'auth-error-request-id-invalid')


def unprotect(path):
    # The Host alone creates this file. Never write a plaintext credential.
    encrypted = path.read_bytes()
    need(0 < len(encrypted) <= 16384, 'credential-file-size-invalid')

    class Blob(ctypes.Structure):
        _fields_ = [('size', wintypes.DWORD), ('data', ctypes.c_void_p)]

    crypt = ctypes.WinDLL('crypt32', use_last_error=True)
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    crypt.CryptUnprotectData.argtypes = [ctypes.POINTER(Blob), ctypes.c_void_p,
        ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD,
        ctypes.POINTER(Blob)]
    crypt.CryptUnprotectData.restype = wintypes.BOOL
    kernel.LocalFree.argtypes = [ctypes.c_void_p]
    kernel.LocalFree.restype = ctypes.c_void_p
    buffer = ctypes.create_string_buffer(encrypted)
    source = Blob(len(encrypted), ctypes.cast(buffer, ctypes.c_void_p))
    output = Blob()
    need(crypt.CryptUnprotectData(ctypes.byref(source), None, None, None,
                                 None, 1, ctypes.byref(output)),
         'real-dpapi-unprotect-failed')
    try:
        need(output.size == 32, 'credential-clear-size-invalid')
        return ctypes.string_at(output.data, output.size)
    finally:
        if output.data:
            ctypes.memset(output.data, 0, output.size)
            kernel.LocalFree(output.data)


def snapshot(db_path):
    # Compare actual rows in memory; never print rows, ciphertext or hashes.
    # Auth tables use counts only: no password/session/bootstrap hash reads.
    auth = {'users', 'sessions', 'setup_state', 'auth_attempts'}
    with closing(sqlite3.connect(db_path.as_uri() + '?mode=ro',
                                uri=True, timeout=5)) as db:
        db.execute('BEGIN')
        tables = [r[0] for r in db.execute(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
        result = {}
        for table in tables:
            quoted = '"' + table.replace('"', '""') + '"'
            if table in auth:
                result[table] = db.execute('SELECT COUNT(*) FROM ' + quoted).fetchone()
            else:
                result[table] = sorted(db.execute('SELECT * FROM ' + quoted).fetchall(),
                                       key=repr)
        return result


def secret_files(state, directory='secrets'):
    root = state / directory
    if not root.exists():
        return {}
    return {str(p.relative_to(root)): p.read_bytes()
            for p in root.rglob('*') if p.is_file()}


def exercise(artifact, root):
    state = core.beneath(root / 'state', root)
    media = core.beneath(root / 'media', root)
    db = state / 'dvr.sqlite3'
    origin = 'http://127.0.0.1:' + str(core.port())
    env = core.child_env()
    # Do not use core.Host.start: it explicitly opts into synthetic loopback.
    env.update({'TEMP': str(root), 'TMP': str(root), 'TMPDIR': str(root),
                'DVR_STATE_ROOT': str(state), 'DVR_MEDIA_ROOT': str(media),
                'Dvr__ListenUrl': origin, 'Dvr__PublicOrigin': '',
                'Dvr__LocalMcpEnabled': 'true',
                'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'false',
                'DVR_TEST_FAKE_SECRET_STORE': 'false',
                'DVR_TEST_SKIP_ACL': 'false',
                'ASPNETCORE_ENVIRONMENT': 'Production'})
    process = None
    key = None
    before = None
    files_before = None
    mcp_files_before = None
    credential = state / 'local-mcp/credential.dpapi'
    client = Client(origin)
    log_path = root / 'host.log'
    try:
        with log_path.open('wb') as log:
            try:
                process = subprocess.Popen(
                    [str(core.DOT), str(artifact / 'Dvr.Host.dll')],
                    cwd=artifact, env=env, stdin=subprocess.DEVNULL,
                    stdout=log, stderr=subprocess.STDOUT,
                    creationflags=subprocess.CREATE_NO_WINDOW)
                deadline = time.monotonic() + 30
                while True:
                    need(process.poll() is None, 'host-exited-before-ready')
                    try:
                        ready = client.send('GET', '/api/v1/setup')
                        if ready[0] == 200:
                            need(object_body(ready).get('setupRequired') is True,
                                 'fixture-not-fresh')
                            break
                    except (OSError, urllib.error.URLError):
                        pass
                    need(time.monotonic() < deadline, 'host-readiness-timeout')
                    time.sleep(.15)

                need(db.is_file(), 'private-database-missing')
                before = snapshot(db)
                files_before = secret_files(state)
                need(before['users'] == before['sessions'] == (0,),
                     'fixture-created-user-or-session')
                for table in ('sources', 'channels', 'programmes', 'jobs',
                              'recordings', 'ingest_leases', 'stream_secrets'):
                    need(before[table] == [], 'fixture-business-table-not-empty')

                # This assertion precedes JSON parsing and credential reads.
                # RC16 fallback HTML must produce this meaningful RED.
                first = client.send('GET', '/api/local-mcp/v1/status')
                need(first[0] != 404 and first[1] != 'text/html',
                     'local-mcp-route-missing')
                unauthorized(first)
                need(credential.is_file(), 'host-created-credential-missing')
                mcp_files_before = secret_files(state, 'local-mcp')
                need(set(mcp_files_before) == {'credential.dpapi'},
                     'unexpected-local-mcp-files')
                encrypted = mcp_files_before['credential.dpapi']
                key = unprotect(credential)
                response_protocol_unit_checks()

                result = client.signedrequest('GET', '/api/local-mcp/v1/status', key)
                need(result[0] == 200, 'machine-status-not-200')
                status = object_body(result)
                # Proposed minimal DTO contract; agree before backend work.
                need(set(status) == {'enabled', 'metadataOnly'}
                     and status['enabled'] is True
                     and status['metadataOnly'] is True,
                     'machine-status-not-sanitized')
                result = client.signedrequest('GET', '/api/local-mcp/v1/providers', key)
                need(result[0] == 200, 'machine-providers-not-200')
                providers = object_body(result)
                need(set(providers) <= {'items', 'nextCursor'}
                     and providers.get('items') == []
                     and providers.get('nextCursor') is None,
                     'empty-providers-not-sanitized')

                # Invalid auth may be unsigned: assert HTTP denial without
                # treating any response body as authenticated client metadata.
                wrong_key = bytes([key[0] ^ 1]) + key[1:]
                for path in ('/api/local-mcp/v1/status', '/api/local-mcp/v1/providers'):
                    unauthorized(client.send('GET', path))
                    proof = request_proof(wrong_key, 'GET', path)
                    unauthorized(client.rawsend('GET', path, proof=proof))
                    for field in range(3):
                        proof = request_proof(key, 'GET', path)
                        unauthorized(client.rawsend('GET', path,
                                                     proof=proof + [proof[field]]))
                    for offset in (-60_000, 60_000):
                        stamp = str(time.time_ns() // 1_000_000 + offset)
                        proof = request_proof(key, 'GET', path, timestamp=stamp)
                        unauthorized(client.rawsend('GET', path, proof=proof))
                    proof = request_proof(key, 'GET', path)
                    accepted = client.rawsend('GET', path, proof=proof)
                    verify_response(accepted, key, proof)
                    need(accepted[0] == 200, 'replay-first-request-not-200')
                    unauthorized(client.rawsend('GET', path, proof=proof))
                    # Fresh nonce; only the exact transmitted query is changed.
                    proof = request_proof(key, 'GET', path + '?probe=one')
                    unauthorized(client.rawsend('GET', path + '?probe=two',
                                                 proof=proof))
                for path in ('/session', '/settings', '/sources'):
                    result = client.signedrequest('GET', '/api/v1' + path,
                                                  key, legacy=True)
                    need(result[0] in (401, 403),
                         'machine-proof-crossed-legacy-auth-boundary')

                csrf_result = client.send('GET', '/api/v1/csrf')
                need(csrf_result[0] == 200, 'anonymous-csrf-not-200')
                csrf = object_body(csrf_result).get('csrfToken')
                if not isinstance(csrf, str):
                    raise AssertionError('anonymous-csrf-invalid')
                need(len(csrf) >= 32, 'anonymous-csrf-invalid')
                need(any(c.name == 'dvr_csrf' and c.value == csrf for c in client.jar),
                     'anonymous-csrf-cookie-missing')
                client.csrf = csrf
                # These are the actual supplied routes/methods, not invented POSTs.
                for method, path, body in (
                    ('POST', '/schedules', {'programmeId': 'owned-missing-programme'}),
                    ('PATCH', '/settings', {'freeSpaceReserveBytes': 1,
                        'quotaBytes': 2, 'approveStorageRoot': True,
                        'approveStoragePolicy': True, 'expectedStorageRoot': str(media)}),
                    ('PATCH', '/channels/owned-missing-channel', {'enabled': True}),
                ):
                    result = client.signedrequest(method, '/api/v1' + path,
                                                  key, body, legacy=True)
                    # Legacy responses have no machine proof. Check only HTTP
                    # denial, with the actual anonymous CSRF pair and Origin.
                    need(result[0] in (401, 403),
                         'machine-proof-crossed-legacy-auth-boundary')
                need(not any(c.name == 'dvr_session' for c in client.jar),
                     'machine-auth-issued-browser-session')
                need(credential.read_bytes() == encrypted, 'credential-regenerated')
            finally:
                core.stop(process)
    finally:
        core.stop(process)
        if before is not None:
            need(snapshot(db) == before, 'auth-calls-mutated-database')
            after = secret_files(state)
            if files_before is None:
                raise AssertionError('secret-snapshot-unavailable')
            need(after == files_before, 'auth-calls-mutated-other-secret-files')
            if mcp_files_before is not None:
                need(secret_files(state, 'local-mcp') == mcp_files_before,
                     'auth-calls-mutated-local-mcp-files')
            need(not media.exists(), 'auth-calls-created-media-root')
        # Inspect private logs on failure too; never emit contents or keys.
        if log_path.is_file():
            logs = log_path.read_bytes()
            if key is not None:
                need(key not in logs and key.hex().encode('ascii') not in logs,
                     'machine-key-leaked-to-log')
            need(not re.search(rb'(?i)(authorization:|bearer |exception|stack trace)', logs),
                 'host-log-disclosed-auth-or-exception-text')
        key = None


def main():
    result = {'passed': False, 'scope': 'private-empty-host-auth-tracer'}
    root = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'usage-local-mcp-http.py-candidate')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(p.resolve())
                 for p in (core.REPO / 'artifacts', core.SCRATCH)),
             'candidate-outside-artifacts-or-scratch')
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        result['artifactSha256'] = core.digest(artifact / 'Dvr.Host.dll')
        with tempfile.TemporaryDirectory(prefix='dvr-verify-local-mcp-',
                                         dir=core.SCRATCH) as folder:
            root = core.beneath(Path(folder), core.SCRATCH)
            exercise(artifact, root)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9.-]{1,120}', label) else 'fixture-runtime-or-prerequisite-failure'
    finally:
        if root is not None:
            result['cleanupVerified'] = not root.exists()
            if root.exists():
                result['passed'] = False
                result['cleanupFailure'] = 'private-root-removal-failed'
    print(json.dumps(result))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
