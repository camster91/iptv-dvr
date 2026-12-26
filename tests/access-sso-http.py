#!/usr/bin/env python3
"""Packaged-host Access SSO tracer. Run: python tests/access-sso-http.py ARTIFACT
Requires explicit TMPDIR, a project-private dotnet runtime, cryptography and PyJWT.
Uses only newly allocated state, synthetic credentials and a loopback JWKS server.
No Cloudflare account, deployment, provider, storage approval or browser is used.
"""
import argparse
import base64
from contextlib import closing
from datetime import datetime, timezone
import hashlib
import http.client
from http.cookies import SimpleCookie
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import sqlite3
import stat
import subprocess
import sys
import tempfile
import threading
import time

PUBLIC = 'https://iptv.example.test'
PROXY = {'Host': 'iptv.example.test', 'X-Forwarded-Proto': 'https'}
TEAM = 'team.cloudflareaccess.com'


class Failure(Exception):
    pass


def need(value, label):
    if not value:
        raise Failure(label)


def expect(response, status, code=None):
    need(response[0] == status, 'unexpected-http-status')
    if code is not None:
        document = json.loads(response[2])
        need(isinstance(document, dict) and document.get('code') == code,
             'unexpected-problem-code')


def cookies(response):
    parsed = SimpleCookie()
    for name, value in response[1]:
        if name.lower() == 'set-cookie':
            parsed.load(value)
    return parsed


def no_session(response):
    need('dvr_session' not in cookies(response), 'denial-issued-session-cookie')


def find_dotnet(artifact):
    names = ('dotnet.exe', 'dotnet') if os.name == 'nt' else ('dotnet',)
    repo = Path(__file__).resolve().parents[1]
    for root in (artifact, *artifact.parents, repo):
        for relative in ('.dotnet', 'dotnet', '.tools/dotnet', 'tools/dotnet'):
            for name in names:
                candidate = root / relative / name
                if candidate.is_file():
                    return candidate.resolve(strict=True)
    raise Failure('project-private-dotnet-missing')


class Fixture:
    def __init__(self, artifact, dotnet, root, config):
        self.root = root
        self.artifact = artifact
        self.dotnet = dotnet
        self.config = config
        self.process = None
        self.log = None
        root.mkdir()
        self.state = root / 'state'
        self.db = self.state / 'dvr.sqlite3'
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            self.port = sock.getsockname()[1]
        need(self.port != 18743, 'production-port-forbidden')
        self.origin = 'http://127.0.0.1:%d' % self.port

    def request(self, method, path, headers=None, payload=None):
        values = {'Host': '127.0.0.1:%d' % self.port, 'Connection': 'close'}
        values.update(headers or {})
        body = None
        if payload is not None:
            body = json.dumps(payload).encode('utf-8')
            values['Content-Type'] = 'application/json'
        connection = http.client.HTTPConnection('127.0.0.1', self.port, timeout=5)
        try:
            connection.request(method, '/api/v1' + path, body, values)
            response = connection.getresponse()
            raw = response.read(1048577)
            need(len(raw) <= 1048576, 'response-too-large')
            return response.status, response.getheaders(), raw
        finally:
            connection.close()

    def start(self):
        env = {k: v for k, v in os.environ.items()
               if not k.lower().startswith(('dvr_', 'dvr:', 'aspnetcore_', 'dotnet_'))}
        env.update({
            'DVR_STATE_ROOT': str(self.state), 'Dvr__StateRoot': str(self.state),
            'DVR_MEDIA_ROOT': str(self.root / 'media'),
            'Dvr__MediaRoot': str(self.root / 'media'),
            'Dvr__ListenUrl': self.origin, 'Dvr__PublicOrigin': PUBLIC,
            'Dvr__AccessTeamDomain': '', 'Dvr__AccessAudience': '',
            'Dvr__AccessEmail': '', 'Dvr__AccessCertsUrl': '',
            'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'true',
            'DOTNET_ROOT': str(self.dotnet.parent), 'DOTNET_MULTILEVEL_LOOKUP': '0',
            'DOTNET_NOLOGO': '1', 'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
            'ASPNETCORE_ENVIRONMENT': 'Production', 'DOTNET_ENVIRONMENT': 'Production',
            'TEMP': str(self.root), 'TMP': str(self.root), 'TMPDIR': str(self.root),
        })
        env.update(self.config)
        self.log = (self.root / 'host.log').open('wb')
        self.process = subprocess.Popen(
            [str(self.dotnet), str(self.artifact / 'Dvr.Host.dll')],
            cwd=str(self.artifact), env=env, stdin=subprocess.DEVNULL,
            stdout=self.log, stderr=subprocess.STDOUT,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        deadline = time.monotonic() + 40
        while time.monotonic() < deadline:
            need(self.process.poll() is None, 'owned-host-exited-before-ready')
            try:
                response = self.request('GET', '/setup')
                if response[0] == 200:
                    expected_setup = self.config.get('Dvr__CloudflareOnly') != 'true'
                    need(json.loads(response[2]).get('setupRequired') is expected_setup,
                         'fixture-not-fresh')
                    return
            except (OSError, http.client.HTTPException):
                pass
            time.sleep(0.15)
        raise Failure('owned-host-readiness-timeout')

    def headers(self, proxy=True):
        response = self.request('GET', '/csrf', PROXY if proxy else {})
        expect(response, 200)
        token = json.loads(response[2]).get('csrfToken')
        need(isinstance(token, str) and len(token) >= 32, 'invalid-csrf-token')
        parsed = cookies(response)
        need('dvr_csrf' in parsed and parsed['dvr_csrf'].value == token,
             'csrf-cookie-mismatch')
        need(bool(parsed['dvr_csrf']['secure']) == proxy, 'csrf-secure-mismatch')
        headers = dict(PROXY) if proxy else {}
        headers.update({'Origin': PUBLIC if proxy else self.origin,
                        'Cookie': 'dvr_csrf=' + token, 'X-DVR-CSRF': token})
        return headers

    def rows(self, sql, args=()):
        path = self.db.resolve(strict=True)
        need(path.is_relative_to(self.root.resolve()), 'database-escaped-fixture')
        with closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True,
                                    timeout=5)) as database:
            return database.execute(sql, args).fetchall()

    def close(self):
        if self.process is not None:
            if self.process.poll() is None:
                self.process.terminate()
                try:
                    self.process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait(timeout=8)
            need(self.process.poll() is not None, 'owned-host-stop-failed')
        if self.log is not None:
            self.log.close()


def safe_tree(path):
    info = path.lstat()
    need(not stat.S_ISLNK(info.st_mode)
         and not (getattr(info, 'st_file_attributes', 0) & 0x400),
         'cleanup-link-or-reparse-point-refused')
    if stat.S_ISDIR(info.st_mode):
        for child in path.iterdir():
            safe_tree(child)


def main():
    result = {'passed': False, 'checks': [], 'count': 0, 'cleanupVerified': False}
    fixtures = []
    root = scratch = server = worker = None

    def check(name, action):
        entry = {'name': name, 'passed': False}
        result['checks'].append(entry)
        try:
            action()
            entry['passed'] = True
        except Failure as error:
            entry['failure'] = str(error)
        except Exception:
            entry['failure'] = 'fixture-runtime-or-prerequisite-failure'

    try:
        parser = argparse.ArgumentParser(description=__doc__)
        parser.add_argument('artifact_folder', type=Path)
        args = parser.parse_args()
        import jwt
        from cryptography.hazmat.primitives.asymmetric import rsa

        artifact = args.artifact_folder.resolve(strict=True)
        for name in ('Dvr.Host.dll', 'Dvr.Host.runtimeconfig.json'):
            need((artifact / name).is_file(), 'packaged-artifact-missing')
        need(bool(os.environ.get('TMPDIR')), 'explicit-tmpdir-required')
        scratch = Path(os.environ['TMPDIR']).resolve(strict=True)
        need(scratch.is_dir(), 'scratch-directory-missing')
        dotnet = find_dotnet(artifact)
        root = Path(tempfile.mkdtemp(prefix='dvr-access-sso-', dir=str(scratch))).resolve()
        need(root.parent == scratch, 'scratch-root-escaped')
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        other_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        kid = secrets.token_hex(12)
        numbers = key.public_key().public_numbers()

        def integer(value):
            raw = value.to_bytes((value.bit_length() + 7) // 8, 'big')
            return base64.urlsafe_b64encode(raw).rstrip(b'=').decode('ascii')

        jwks = json.dumps({'keys': [{'kty': 'RSA', 'n': integer(numbers.n),
                                    'e': integer(numbers.e), 'kid': kid,
                                    'alg': 'RS256', 'use': 'sig'}]}).encode('ascii')

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                if self.path != '/certs':
                    self.send_response(404)
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header('Content-Type', 'application/json')
                self.send_header('Content-Length', str(len(jwks)))
                self.end_headers()
                self.wfile.write(jwks)

            def log_message(self, *_args):
                pass

        server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        server.daemon_threads = True
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        username = 'sso-' + secrets.token_hex(8) + '@example.test'
        password = secrets.token_urlsafe(36)
        audience = secrets.token_hex(32)
        config = {'Dvr__AccessTeamDomain': TEAM, 'Dvr__AccessAudience': audience,
                  'Dvr__AccessEmail': username,
                  'Dvr__AccessCertsUrl': 'http://127.0.0.1:%d/certs' % server.server_port}
        host = Fixture(artifact, dotnet, root / 'enabled', config)
        fixtures.append(host)
        host.start()
        headers = host.headers()
        capability_path = (host.state / 'setup-capability.txt').resolve(strict=True)
        need(capability_path.is_relative_to(host.root.resolve()), 'capability-escaped-fixture')
        capability = capability_path.read_text(encoding='utf-8-sig').strip()
        try:
            document = json.loads(capability)
        except json.JSONDecodeError:
            document = None
        if isinstance(document, str):
            capability = document
        elif isinstance(document, dict):
            capability = document.get('bootstrapCapability', document.get('capability'))
        need(isinstance(capability, str) and bool(capability), 'invalid-bootstrap-format')
        expect(host.request('POST', '/setup', headers,
                            {'username': username, 'password': password,
                             'bootstrapCapability': capability}), 201)
        capability = None
        users = host.rows('SELECT id FROM users WHERE username=?', (username,))
        need(len(users) == 1, 'setup-user-missing')
        actor = users[0][0]

        def token(overrides=None, signing_key=None, token_kid=None, algorithm='RS256'):
            now = int(time.time())
            claims = {'iss': 'https://' + TEAM, 'aud': [audience],
                      'email': username.upper(), 'sub': secrets.token_hex(16),
                      'iat': now - 10, 'nbf': now - 10, 'exp': now + 600}
            claims.update(overrides or {})
            return jwt.encode(claims, key if signing_key is None else signing_key,
                              algorithm=algorithm, headers={'kid': token_kid or kid})

        valid = token()

        def access(assertion, proxy=True, csrf=True):
            values = host.headers(proxy)
            if assertion is not None:
                values['Cf-Access-Jwt-Assertion'] = assertion
            if not csrf:
                del values['X-DVR-CSRF']
            return host.request('POST', '/session/access', values), values

        def session_contract(response, values):
            expect(response, 200)
            document = json.loads(response[2])
            need(isinstance(document, dict)
                 and document.get('csrfToken') == values['X-DVR-CSRF'],
                 'session-csrf-mismatch')
            expires = datetime.fromisoformat(document['expiresAtUtc'].replace('Z', '+00:00'))
            remaining = (expires - datetime.now(timezone.utc)).total_seconds()
            need(43140 <= remaining <= 43260, 'session-absolute-lifetime-mismatch')
            parsed = cookies(response)
            need('dvr_session' in parsed, 'session-cookie-missing')
            session = parsed['dvr_session']
            need(bool(session['secure']) and bool(session['httponly'])
                 and session['samesite'].lower() == 'strict'
                 and session['path'] == '/' and not session['domain']
                 and session['max-age'] == '43200', 'session-cookie-attributes')
            digest = hashlib.sha256(session.value.encode('utf-8')).hexdigest()
            rows = host.rows('SELECT user_id,csrf_hash,absolute_expires_ms FROM sessions '
                             'WHERE lower(token_hash)=?', (digest,))
            need(len(rows) == 1 and rows[0][0] == actor, 'session-server-user-mismatch')
            need(rows[0][1].lower() == hashlib.sha256(
                values['X-DVR-CSRF'].encode('utf-8')).hexdigest(), 'session-csrf-hash-mismatch')
            need(abs(rows[0][2] / 1000 - expires.timestamp()) < 1,
                 'session-server-expiry-mismatch')
            authenticated = dict(values)
            authenticated['Cookie'] += '; dvr_session=' + session.value
            identity = host.request('GET', '/session', authenticated)
            expect(identity, 200)
            need(json.loads(identity[2]) == {'userId': actor}, 'session-identity-mismatch')

        def valid_probe():
            response, values = access(valid)
            if response[0] in (404, 405):
                raise Failure('access-sso-missing')
            session_contract(response, values)

        check('valid-access-token', valid_probe)

        def rejected(assertion):
            before = host.rows('SELECT COUNT(*) FROM sessions')[0][0]
            response, _ = access(assertion)
            expect(response, 401, 'access-sso-rejected')
            no_session(response)
            need(host.rows('SELECT COUNT(*) FROM sessions')[0][0] == before,
                 'denial-created-server-session')

        def email_header_only():
            before = host.rows('SELECT COUNT(*) FROM sessions')[0][0]
            values = host.headers()
            values['Cf-Access-Authenticated-User-Email'] = username
            response = host.request('POST', '/session/access', values)
            expect(response, 401, 'access-sso-rejected')
            no_session(response)
            need(host.rows('SELECT COUNT(*) FROM sessions')[0][0] == before,
                 'denial-created-server-session')

        check('email-header-only-rejected', email_header_only)

        for name, make in (
                ('empty-assertion', lambda: ''),
                ('combined-assertions', lambda: valid + ',' + valid),
                ('missing-assertion', lambda: None),
                ('wrong-audience', lambda: token({'aud': [secrets.token_hex(32)]})),
                ('wrong-issuer', lambda: token({'iss': 'https://other.example.test'})),
                ('expired', lambda: token({'iat': int(time.time()) - 1200,
                                          'nbf': int(time.time()) - 1200,
                                          'exp': int(time.time()) - 300})),
                ('other-email', lambda: token({'email': 'other@example.test'})),
                ('different-signing-key-same-kid', lambda: token(signing_key=other_key)),
                ('unknown-kid', lambda: token(token_kid=secrets.token_hex(12))),
                ('algorithm-none', lambda: token(signing_key='', algorithm='none')),
                ('algorithm-hs256', lambda: token(signing_key=secrets.token_bytes(32),
                                                 algorithm='HS256')),
                ('future-nbf', lambda: token({'nbf': int(time.time()) + 600})),
                ('future-iat', lambda: token({'iat': int(time.time()) + 600}))):
            check(name, lambda make=make: rejected(make()))

        def denial_probe(proxy, csrf_header, status, code):
            before = host.rows('SELECT COUNT(*) FROM sessions')[0][0]
            response, _ = access(valid, proxy=proxy, csrf=csrf_header)
            expect(response, status, code)
            no_session(response)
            need(host.rows('SELECT COUNT(*) FROM sessions')[0][0] == before,
                 'denial-created-server-session')

        check('plain-local-unavailable', lambda: denial_probe(
            False, True, 403, 'access-sso-unavailable'))
        check('missing-csrf-header', lambda: denial_probe(
            True, False, 403, 'csrf-rejected'))

        def password_probe():
            values = host.headers()
            response = host.request('POST', '/session', values,
                                    {'username': username, 'password': password})
            session_contract(response, values)

        check('password-login-unchanged', password_probe)

        def disabled_probe():
            disabled = Fixture(artifact, dotnet, root / 'disabled', {})
            fixtures.append(disabled)
            disabled.start()
            values = disabled.headers()
            values['Cf-Access-Jwt-Assertion'] = valid
            response = disabled.request('POST', '/session/access', values)
            expect(response, 404, 'access-sso-disabled')
            no_session(response)

        check('missing-config-disabled', disabled_probe)

        def cloudflare_only_probe():
            only = Fixture(artifact, dotnet, root / 'cloudflare-only', {**config, 'Dvr__CloudflareOnly': 'true'})
            fixtures.append(only)
            only.start()
            values = only.headers()
            expect(only.request('GET', '/session', {**PROXY}), 401, 'access-sso-rejected')
            expect(only.request('GET', '/session'), 403, 'cloudflare-public-address-required')
            need(not (only.state / 'setup-capability.txt').exists(), 'cloudflare-only-created-bootstrap-file')
            expect(only.request('POST', '/session/access', {**values, 'Cf-Access-Jwt-Assertion': token({'email': 'wrong@example.test'})}), 401, 'access-sso-rejected')
            need(only.rows('SELECT COUNT(*) FROM users') == [(0,)], 'invalid-assertion-created-user')
            values['Cf-Access-Jwt-Assertion'] = valid
            expect(only.request('POST', '/setup-capability/renew', values), 403, 'local-sign-in-disabled')
            expect(only.request('POST', '/session', values, {'username': username, 'password': password}), 403, 'local-sign-in-disabled')
            response = only.request('POST', '/session/access', values)
            expect(response, 200)
            session = cookies(response)['dvr_session']
            signed_in = {**values, 'Cookie': values['Cookie'] + '; dvr_session=' + session.value}
            users = only.rows('SELECT id,length(password_hash) FROM users')
            need(len(users) == 1 and users[0][1] == 0, 'cloudflare-only-actor-invalid')
            expect(only.request('GET', '/session', signed_in), 200)
            need(json.loads(only.request('GET', '/session', signed_in)[2]) == {'userId': users[0][0]}, 'cloudflare-only-session-actor-mismatch')
            expect(only.request('GET', '/session', {**signed_in, 'Cf-Access-Jwt-Assertion': ''}), 401, 'access-sso-rejected')
            expect(only.request('POST', '/session/access', values), 200)
            need(only.rows('SELECT id,length(password_hash) FROM users') == users, 'cloudflare-only-actor-duplicated')

        check('cloudflare-only-first-use-and-assertion-per-request', cloudflare_only_probe)
    except Failure as error:
        check('fixture-preparation', lambda: need(False, str(error)))
    except Exception:
        check('fixture-preparation', lambda: need(False, 'fixture-runtime-or-prerequisite-failure'))
    finally:
        cleanup_ok = True
        for fixture in reversed(fixtures):
            try:
                fixture.close()
            except Exception:
                cleanup_ok = False
        if server is not None:
            try:
                server.shutdown()
                server.server_close()
                if worker is not None:
                    worker.join(timeout=5)
                    need(not worker.is_alive(), 'jwks-thread-stop-failed')
            except Exception:
                cleanup_ok = False
        if root is not None and cleanup_ok:
            try:
                need(root.parent == scratch and root.name.startswith('dvr-access-sso-'),
                     'cleanup-root-ownership-failed')
                safe_tree(root)
                shutil.rmtree(root)
                need(not root.exists(), 'owned-root-cleanup-failed')
                result['cleanupVerified'] = True
            except Exception:
                cleanup_ok = False
        if not cleanup_ok:
            check('cleanup', lambda: need(False, 'owned-process-or-root-cleanup-unverified'))
    result['count'] = len(result['checks'])
    result['passed'] = (result['cleanupVerified'] and bool(result['checks'])
                        and all(entry['passed'] for entry in result['checks']))
    print(json.dumps(result, sort_keys=True))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
