#!/usr/bin/env python3
"""Run: python test_public_origin.py ARTIFACT_FOLDER
Requires TMPDIR and a project-private .dotnet/dotnet executable.
Completes setup only in newly allocated isolated fixtures, using synthetic credentials
and bootstrap files generated inside those fixtures.
"""
import argparse
import http.client
import json
import os
from pathlib import Path
from http.cookies import SimpleCookie
import socket
import subprocess
import sys
import tempfile
import time
import uuid

PUBLIC = 'https://dvr.example.test'
COUNT = 0
FAILURES = []


def check(name, fn):
    global COUNT
    COUNT += 1
    try:
        fn()
        print('PASS ' + name, flush=True)
    except Exception as exc:
        FAILURES.append(name)
        print('FAIL ' + name + ': ' + str(exc), flush=True)


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def expect(response, status, code=None):
    actual, headers, body = response
    require(actual == status, 'expected HTTP %s%s; got HTTP %s %r' %
            (status, (' ' + code) if code else '', actual, body[:400]))
    if code:
        require(json.loads(body).get('code') == code,
                'expected code %s; got %r' % (code, body[:400]))


def denied(response):
    require(response[0] in (400, 403),
            'expected HTTP 400/403 denial; got HTTP %s %r' %
            (response[0], response[2][:400]))


def find_dotnet(artifact):
    names = ('dotnet.exe', 'dotnet') if os.name == 'nt' else ('dotnet',)
    for root in (artifact, *artifact.parents):
        for relative in ('.dotnet', 'dotnet', '.tools/dotnet', 'tools/dotnet'):
            for name in names:
                candidate = root / relative / name
                if candidate.is_file():
                    return candidate.resolve()
    raise RuntimeError('project-private dotnet not found in artifact ancestry; PATH fallback is intentionally disabled')


class Fixture:
    def __init__(self, artifact, dotnet, scratch, label, enabled):
        self.artifact = artifact
        self.dotnet = dotnet
        self.root = scratch / label
        self.root.mkdir()
        self.enabled = enabled
        self.process = None
        self.log = None
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
            sock.bind(('127.0.0.1', 0))
            self.port = sock.getsockname()[1]
        self.host = '127.0.0.1:%d' % self.port
        self.origin = 'http://' + self.host

    def request(self, method, path, headers=None, payload=None):
        connection = http.client.HTTPConnection('127.0.0.1', self.port, timeout=3)
        values = {'Host': self.host, 'Connection': 'close'}
        values.update(headers or {})
        body = None
        if payload is not None:
            body = json.dumps(payload).encode('utf-8')
            values['Content-Type'] = 'application/json'
        try:
            connection.request(method, path, body=body, headers=values)
            response = connection.getresponse()
            data = response.read(1024 * 1024)
            return response.status, response.getheaders(), data.decode('utf-8', 'replace')
        finally:
            connection.close()

    def start(self):
        env = dict(os.environ)
        # Clear inherited application settings before assigning isolated roots.
        for key in list(env):
            if key.lower().startswith(('dvr_', 'dvr__')) or key.upper() in (
                    'ASPNETCORE_URLS', 'ASPNETCORE_HTTP_PORTS', 'ASPNETCORE_HTTPS_PORTS'):
                del env[key]
        env.update({
            'DVR_STATE_ROOT': str(self.root / 'state'),
            'Dvr__StateRoot': str(self.root / 'state'),
            'Dvr__MediaRoot': str(self.root / 'media'),
            'DVR_MEDIA_ROOT': str(self.root / 'media'),
            'Dvr__ListenUrl': self.origin,
            'Dvr__PublicOrigin': PUBLIC if self.enabled else '',
            'DOTNET_ROOT': str(self.dotnet.parent),
            'DOTNET_MULTILEVEL_LOOKUP': '0',
            'DOTNET_NOLOGO': '1',
            'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
            'ASPNETCORE_ENVIRONMENT': 'Production',
            # A deployment environment must not enable automatic peer rewriting.
            'ASPNETCORE_FORWARDEDHEADERS_ENABLED': 'true',
            'DOTNET_ENVIRONMENT': 'Production',
        })
        self.log = (self.root / 'host.log').open('wb')
        self.process = subprocess.Popen(
            [str(self.dotnet), str(self.artifact / 'Dvr.Host.dll')],
            cwd=str(self.artifact), env=env, stdin=subprocess.DEVNULL,
            stdout=self.log, stderr=subprocess.STDOUT)
        deadline = time.monotonic() + 40
        last = 'no response'
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise RuntimeError('host exited with %s; log: %s' %
                                   (self.process.returncode, self.root / 'host.log'))
            try:
                response = self.request('GET', '/api/v1/setup')
                last = 'HTTP %s %r' % (response[0], response[2][:200])
                if response[0] == 200:
                    return
            except (OSError, http.client.HTTPException) as exc:
                last = str(exc)
            time.sleep(0.15)
        raise RuntimeError('readiness timeout: ' + last)

    def close(self):
        try:
            if self.process is not None:
                if self.process.poll() is None:
                    self.process.terminate()
                    try:
                        self.process.wait(timeout=8)
                    except subprocess.TimeoutExpired:
                        self.process.kill()
                        self.process.wait(timeout=8)
                else:
                    self.process.wait()
        finally:
            if self.log is not None:
                self.log.close()

    def login(self, headers):
        return self.request('POST', '/api/v1/session', headers, {
            'username': 'integration_missing_' + uuid.uuid4().hex,
            'password': 'synthetic-test-password-only'})


def csrf(response):
    expect(response, 200)
    token = json.loads(response[2]).get('csrfToken')
    require(isinstance(token, str) and len(token) >= 32, 'missing/short csrfToken')
    cookies = SimpleCookie()
    for key, value in response[1]:
        if key.lower() == 'set-cookie':
            cookies.load(value)
    require('dvr_csrf' in cookies, 'missing dvr_csrf Set-Cookie')
    morsel = cookies['dvr_csrf']
    require(morsel.value == token, 'cookie and response token differ')
    return token, morsel


def run_fixture(fixture, label):
    try:
        fixture.start()
        def local_setup():
            response = fixture.request('GET', '/api/v1/setup')
            expect(response, 200)
            require(json.loads(response[2]).get('setupRequired') is True,
                    'fresh isolated store must require setup')
        check(label + ': local GET setup', local_setup)
        local = {}
        def local_csrf():
            local['token'], _ = csrf(fixture.request('GET', '/api/v1/csrf'))
        check(label + ': local GET csrf', local_csrf)
        def local_login():
            token = local['token']
            expect(fixture.login({'Origin': fixture.origin,
                                  'Cookie': 'dvr_csrf=' + token,
                                  'X-DVR-CSRF': token}), 401, 'invalid-login')
        check(label + ': local csrf passes middleware', local_login)
        check(label + ': local sources require session', lambda:
              expect(fixture.request('GET', '/api/v1/sources'), 401, 'authentication-required'))

        def local_cross_origin():
            token = local['token']
            expect(fixture.login({'Origin': 'https://attacker.invalid',
                                  'Cookie': 'dvr_csrf=' + token,
                                  'X-DVR-CSRF': token}), 403, 'origin-rejected')
        check(label + ': local cross-origin write denied', local_cross_origin)
        check(label + ': local missing csrf denied', lambda:
              expect(fixture.login({'Origin': fixture.origin}), 403, 'csrf-rejected'))

        proxy = {'X-Forwarded-Host': 'dvr.example.test',
                 'X-Forwarded-Proto': 'https'}
        remote = {}
        cloudflared = {'Host': 'dvr.example.test', 'X-Forwarded-Proto': 'https'}
        if fixture.enabled:
            def cloudflared_csrf():
                _, morsel = csrf(fixture.request('GET', '/api/v1/csrf', cloudflared))
                require(bool(morsel['secure']), 'cloudflared csrf cookie lacks Secure')
            check(label + ': cloudflared Host plus proto GET issues Secure csrf', cloudflared_csrf)

            def cloudflared_headers():
                token, _ = csrf(fixture.request('GET', '/api/v1/csrf', cloudflared))
                return dict(cloudflared, Origin=PUBLIC, Cookie='dvr_csrf=' + token,
                            **{'X-DVR-CSRF': token})

            check(label + ': cloudflared login reaches authentication', lambda:
                  expect(fixture.login(cloudflared_headers()), 401, 'invalid-login'))
            check(label + ': ambient forwarding cannot rewrite socket peer via XFF', lambda:
                  expect(fixture.request('GET', '/api/v1/setup', dict(cloudflared,
                         **{'X-Forwarded-For': '192.0.2.5'})), 200))
            check(label + ': Cloudflare identity headers do not authenticate app', lambda:
                  expect(fixture.request('GET', '/api/v1/sources', dict(cloudflared,
                         **{'Cf-Access-Authenticated-User-Email': 'owner@example.test',
                            'Cf-Access-Jwt-Assertion': 'invalid-test-jwt'})),
                         401, 'authentication-required'))
            def cloudflared_cross_origin():
                headers = cloudflared_headers()
                headers['Origin'] = fixture.origin
                expect(fixture.login(headers), 403, 'origin-rejected')
            check(label + ': cloudflared rejects local origin', cloudflared_cross_origin)
            check(label + ': cloudflared missing csrf denied', lambda:
                  expect(fixture.login(dict(cloudflared, Origin=PUBLIC)), 403, 'csrf-rejected'))

            invalid_forwarding = [
                {'X-Forwarded-Proto': 'http'},
                {'X-Forwarded-Proto': 'https,http'},
                {'X-Forwarded-Proto': 'https,https'},
                {'X-Forwarded-Host': 'dvr.example.test,dvr.example.test'},
                {'X-Forwarded-Host': 'dvr.example.test:444'},
                {'X-Forwarded-Host': 'https://dvr.example.test'},
                {'X-Forwarded-Host': 'user@dvr.example.test'},
                {'X-Forwarded-Host': 'dvr.example.test/path'},
                {'Host': 'unknown.invalid'},
                {'Host': 'dvr.example.test:444'},
                {'Host': 'unknown.invalid', 'X-Forwarded-Host': 'dvr.example.test'},
            ]
            for index, overrides in enumerate(invalid_forwarding):
                headers = dict(proxy, **overrides)
                check(label + ': malformed forwarding GET denied %d' % index,
                      lambda headers=headers: denied(fixture.request('GET', '/api/v1/csrf', headers)))

            def remote_csrf():
                response = fixture.request('GET', '/api/v1/csrf', proxy)
                token, morsel = csrf(response)
                remote['token'] = token
                require(bool(morsel['secure']), 'proxied HTTPS csrf cookie lacks Secure')
            check(label + ': proxy GET csrf 200 with Secure cookie', remote_csrf)

            def remote_headers():
                # Fetch independently so a failed Secure assertion cannot skip login.
                token, _ = csrf(fixture.request('GET', '/api/v1/csrf', proxy))
                return dict(proxy, Origin=PUBLIC, Cookie='dvr_csrf=' + token,
                            **{'X-DVR-CSRF': token})

            check(label + ': positive external-origin login reaches invalid-login (RC6 returns 403 origin-rejected)',
                  lambda: expect(fixture.login(remote_headers()), 401, 'invalid-login'))
            def cross_origin():
                headers = remote_headers()
                headers['Origin'] = 'https://attacker.invalid'
                expect(fixture.login(headers), 403, 'origin-rejected')
            check(label + ': cross-origin write denied', cross_origin)
            def missing_csrf():
                expect(fixture.login(dict(proxy, Origin=PUBLIC)), 403, 'csrf-rejected')
            check(label + ': missing csrf denied', missing_csrf)
            def missing_header():
                headers = remote_headers()
                del headers['X-DVR-CSRF']
                expect(fixture.login(headers), 403, 'csrf-rejected')
            check(label + ': missing csrf header denied', missing_header)
            def missing_cookie():
                headers = remote_headers()
                del headers['Cookie']
                expect(fixture.login(headers), 403, 'csrf-rejected')
            check(label + ': missing csrf cookie denied', missing_cookie)
            def bad_csrf():
                headers = remote_headers()
                headers['X-DVR-CSRF'] = 'incorrect-' + uuid.uuid4().hex
                expect(fixture.login(headers), 403, 'csrf-rejected')
            check(label + ': mismatched csrf denied', bad_csrf)
            check(label + ': proxied sources require session', lambda:
                  expect(fixture.request('GET', '/api/v1/sources', proxy), 401, 'authentication-required'))
        else:
            def disabled_remote():
                token, _ = csrf(fixture.request('GET', '/api/v1/csrf'))
                headers = dict(proxy, Origin=PUBLIC, Cookie='dvr_csrf=' + token,
                               **{'X-DVR-CSRF': token})
                denied(fixture.login(headers))
            check(label + ': disabled PublicOrigin rejects external-origin write', disabled_remote)
            def disabled_cookie():
                response = fixture.request('GET', '/api/v1/csrf', proxy)
                if response[0] in (400, 403):
                    return
                _, morsel = csrf(response)
                require(not morsel['secure'], 'disabled proxy settings trusted forwarded HTTPS')
            check(label + ': disabled PublicOrigin does not enable proxy HTTPS', disabled_cookie)
            check(label + ': disabled PublicOrigin rejects actual cloudflared shape', lambda:
                  denied(fixture.request('GET', '/api/v1/csrf',
                         {'Host': 'dvr.example.test', 'X-Forwarded-Proto': 'https'})))

        unknown = {'X-Forwarded-Host': 'unknown.invalid', 'X-Forwarded-Proto': 'https'}
        def unknown_write():
            token, _ = csrf(fixture.request('GET', '/api/v1/csrf'))
            headers = dict(unknown, Origin='https://unknown.invalid',
                           Cookie='dvr_csrf=' + token, **{'X-DVR-CSRF': token})
            denied(fixture.login(headers))
        check(label + ': unknown forwarded hostname write denied', unknown_write)
        if fixture.enabled:
            check(label + ': unknown forwarded hostname GET denied', lambda:
                  denied(fixture.request('GET', '/api/v1/csrf', unknown)))
        check(label + ': raw external Host GET denied', lambda:
              denied(fixture.request('GET', '/api/v1/csrf', {'Host': 'dvr.example.test'})))
        def raw_write():
            token, _ = csrf(fixture.request('GET', '/api/v1/csrf'))
            denied(fixture.login({'Host': 'dvr.example.test', 'Origin': PUBLIC,
                                  'Cookie': 'dvr_csrf=' + token, 'X-DVR-CSRF': token}))
        check(label + ': raw external Host write denied', raw_write)

        if fixture.enabled:
            def authenticated_roundtrip():
                # This fixture owns its newly generated state; never inspect deployment data.
                state = (fixture.root / 'state').resolve(strict=True)
                candidates = [state / 'setup-capability.txt']
                require(candidates[0].is_file(),
                        'expected generated setup capability file in isolated state')
                bootstrap = candidates[0].resolve(strict=True)
                require(state in bootstrap.parents, 'bootstrap file escapes isolated state')
                capability = bootstrap.read_text(encoding='utf-8-sig').strip()
                try:
                    document = json.loads(capability)
                except json.JSONDecodeError:
                    document = None
                if isinstance(document, str):
                    capability = document
                elif isinstance(document, dict):
                    capability = document.get('bootstrapCapability', document.get('capability'))
                require(isinstance(capability, str) and bool(capability),
                        'unrecognized generated bootstrap capability format')
                username = 'origin_test_' + uuid.uuid4().hex
                password = 'Synthetic-only-' + uuid.uuid4().hex
                headers = cloudflared_headers()
                token = headers['X-DVR-CSRF']
                expect(fixture.request('POST', '/api/v1/setup', headers, {
                    'username': username, 'password': password,
                    'bootstrapCapability': capability}), 201)
                response = fixture.request('POST', '/api/v1/session', headers, {
                    'username': username, 'password': password})
                expect(response, 200)
                cookies = SimpleCookie()
                for key, value in response[1]:
                    if key.lower() == 'set-cookie':
                        cookies.load(value)
                require('dvr_session' in cookies, 'login lacks session cookie')
                session = cookies['dvr_session']
                require(bool(session['secure']), 'remote session cookie lacks Secure')
                require(bool(session['httponly']), 'session cookie lacks HttpOnly')
                require(session['samesite'].lower() == 'strict', 'session cookie lacks Strict SameSite')
                headers['Cookie'] = 'dvr_csrf=' + token + '; dvr_session=' + session.value
                expect(fixture.request('GET', '/api/v1/sources', headers), 200)
                wrong_origin = dict(headers, Origin=fixture.origin)
                expect(fixture.request('DELETE', '/api/v1/session', wrong_origin), 403, 'origin-rejected')
                no_csrf = dict(headers)
                del no_csrf['X-DVR-CSRF']
                expect(fixture.request('DELETE', '/api/v1/session', no_csrf), 403, 'csrf-rejected')
                other_token, _ = csrf(fixture.request('GET', '/api/v1/csrf', cloudflared))
                swapped = dict(headers)
                swapped['Cookie'] = 'dvr_csrf=' + other_token + '; dvr_session=' + session.value
                swapped['X-DVR-CSRF'] = other_token
                expect(fixture.request('DELETE', '/api/v1/session', swapped),
                       401, 'authentication-required')
                expect(fixture.request('GET', '/api/v1/sources', headers), 200)
                response = fixture.request('DELETE', '/api/v1/session', headers)
                expect(response, 204)
                # Logout revokes server authentication without mutating the shared cookie.
                # Secure remains required on issuance; there is no deletion cookie to check.
                for key, value in response[1]:
                    require(key.lower() != 'clear-site-data',
                            'logout must not emit Clear-Site-Data')
                    if key.lower() == 'set-cookie':
                        cookie_name = value.split(';', 1)[0].partition('=')[0].strip()
                        require(cookie_name != 'dvr_session',
                                'logout must not mutate the shared session cookie')
                expect(fixture.request('GET', '/api/v1/sources', headers), 401, 'authentication-required')
            check(label + ': isolated remote setup login authenticated logout roundtrip', authenticated_roundtrip)
    finally:
        fixture.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('artifact_folder', type=Path)
    args = parser.parse_args()
    try:
        artifact = args.artifact_folder.resolve(strict=True)
        require((artifact / 'Dvr.Host.dll').is_file(), 'artifact lacks Dvr.Host.dll')
        tmp_value = os.environ.get('TMPDIR')
        if not tmp_value:
            raise RuntimeError('TMPDIR must be explicitly set; no system-temp fallback')
        tmp_root = Path(tmp_value).resolve(strict=True)
        require(tmp_root.is_dir(), 'TMPDIR must be a directory')
        dotnet = find_dotnet(artifact)
        print('Private runtime: ' + str(dotnet), flush=True)
        # Only this newly allocated directory is ever removed.
        with tempfile.TemporaryDirectory(prefix='dvr-origin-test-', dir=str(tmp_root)) as owned:
            scratch = Path(owned)
            for label, enabled in (('public-origin-enabled', True), ('public-origin-disabled', False)):
                check(label + ': fixture execution', lambda label=label, enabled=enabled:
                      run_fixture(Fixture(artifact, dotnet, scratch, label, enabled), label))
    except Exception as exc:
        check('test prerequisites', lambda: require(False, str(exc)))
    print('%d assertions; %d passed; %d failed' % (COUNT, COUNT - len(FAILURES), len(FAILURES)), flush=True)
    return 1 if FAILURES else 0


if __name__ == '__main__':
    sys.exit(main())