"""Windows packaged HTTP regression: delayed application of real logout cookies.
Run: python tests/logout-cookie-race-http.py ARTIFACT
Uses the existing explicit core-flow scratch and private runtime. No providers,
media, storage approval, fabricated sessions, or browser certification.
Exit 1 means a failed expectation; inspect outcome to distinguish RED from error.
"""
from contextlib import closing
import http.client
import http.cookiejar
from http.cookies import SimpleCookie
import importlib.util
import json
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import urllib.request
from typing import Any, cast


class CheckFailure(Exception):
    pass


def need(value, label):
    if not value:
        raise CheckFailure(label)


class HeldResponse:
    # The original HTTPMessage preserves repeated Set-Cookie fields unchanged.
    def __init__(self, headers):
        self.headers = headers

    def info(self):
        return self.headers


def run(core, host, result):
    jar = http.cookiejar.CookieJar()
    csrf = ''

    def send(label, method, path, payload=None, cookie=None, apply=True,
             csrf_header=True):
        request = urllib.request.Request(host.origin + '/api/v1' + path,
                                         method=method)
        if cookie is None:
            jar.add_cookie_header(request)
        else:
            request.add_header('Cookie', cookie)
        headers = dict(request.header_items())
        if method != 'GET':
            headers['Origin'] = host.origin
            if csrf_header:
                headers['X-DVR-CSRF'] = csrf
        body = None
        if payload is not None:
            body = json.dumps(payload).encode('utf-8')
            headers['Content-Type'] = 'application/json'
        connection = http.client.HTTPConnection(
            '127.0.0.1', int(host.origin.rsplit(':', 1)[1]), timeout=5)
        try:
            connection.request(method, '/api/v1' + path, body, headers)
            response = connection.getresponse()
            held = HeldResponse(response.headers)
            raw = response.read(1048577)
            result['http'].append({'step': label, 'status': response.status})
            need(len(raw) <= 1048576, 'response-too-large')
            if apply:
                jar.extract_cookies(cast(Any, held), request)
            document = json.loads(raw) if raw else None
            return response.status, document, held, request
        finally:
            connection.close()

    def expect(response, status, label) -> Any:
        need(response[0] == status, label)
        return response[1]

    def cookie_header():
        request = urllib.request.Request(host.origin + '/api/v1/session')
        jar.add_cookie_header(request)
        value = request.get_header('Cookie')
        need(isinstance(value, str) and bool(value), 'cookie-header-missing')
        return value

    def session_cookie():
        values = [c.value for c in jar if c.name == 'dvr_session']
        need(len(values) == 1, 'expected-one-session-cookie')
        return values[0]

    def rows(sql, args=()):
        path = host.db.resolve(strict=True)
        need(path.is_relative_to(host.root), 'database-escaped-fixture')
        with closing(sqlite3.connect(path.as_uri() + '?mode=ro',
                                    uri=True, timeout=5)) as db:
            return db.execute(sql, args).fetchall()

    def sessions():
        return {row[0]: row[1:] for row in rows(
            'SELECT id,user_id,revoked_ms FROM sessions')}

    def business():
        # One read transaction, every persistent table except the two expected
        # session/throttle bookkeeping tables. Includes users, setup, receipts,
        # history, encrypted secrets, settings, and empty playback tables.
        with closing(sqlite3.connect(host.db.as_uri() + '?mode=ro',
                                    uri=True, timeout=5)) as db:
            db.execute('BEGIN')
            names = [r[0] for r in db.execute(
                "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
            snapshot = {}
            for name in names:
                if name in {'sessions', 'auth_attempts'}:
                    continue
                quoted = '"' + name.replace('"', '""') + '"'
                snapshot[name] = sorted(db.execute('SELECT * FROM ' + quoted).fetchall(),
                                        key=repr)
            return snapshot

    def identity(label, cookie=None):
        document = expect(send(label, 'GET', '/session', cookie=cookie),
                          200, label + '-failed')
        need(document == {'userId': actor}, label + '-actor-mismatch')

    def unauthorized(label, cookie=None):
        document = expect(send(label, 'GET', '/session', cookie=cookie),
                          401, label + '-failed')
        need(isinstance(document, dict)
             and document.get('code') == 'authentication-required'
             and 'userId' not in document, label + '-invalid-denial')

    def login(label):
        response = send(label, 'POST', '/session', credentials)
        expect(response, 200, label + '-failed')
        parsed = SimpleCookie()
        for value in response[2].info().get_all('Set-Cookie', []):
            parsed.load(value)
        need('dvr_session' in parsed, label + '-cookie-missing')
        cookie = parsed['dvr_session']
        need(bool(cookie['httponly']) and cookie['samesite'].lower() == 'strict'
             and cookie['path'] == '/', label + '-cookie-attributes')
        # This fixture uses actual HTTP loopback, so Secure is not expected.
        need(not cookie['secure'], label + '-unexpected-secure-loopback-cookie')
        need(cookie.value == session_cookie(), label + '-cookie-not-applied')

    expect(send('fresh-setup', 'GET', '/setup'), 200, 'setup-unavailable')
    need(rows('SELECT COUNT(*) FROM users') == [(0,)], 'fixture-not-fresh')
    csrf = expect(send('csrf', 'GET', '/csrf'), 200, 'csrf-unavailable')['csrfToken']
    need(isinstance(csrf, str) and len(csrf) >= 32, 'csrf-invalid')
    capability_path = (host.state / 'setup-capability.txt').resolve(strict=True)
    need(capability_path.is_relative_to(host.root), 'capability-escaped-fixture')
    credentials = {'username': 'logout-race-' + secrets.token_hex(8),
                   'password': secrets.token_urlsafe(36)}
    capability = capability_path.read_text(encoding='utf-8-sig').strip()
    expect(send('real-admin-setup', 'POST', '/setup',
                dict(credentials, bootstrapCapability=capability)),
           201, 'real-admin-setup-failed')
    capability = None
    users = rows('SELECT id FROM users')
    need(len(users) == 1, 'expected-one-fixture-actor')
    actor = users[0][0]
    baseline = business()
    need(not host.media.exists(), 'unexpected-media-root')
    need(rows('SELECT storage_approved FROM settings') == [(0,)],
         'unexpected-storage-approval')
    need(sessions() == {}, 'unexpected-initial-session')

    login('login-A')
    old_cookie = session_cookie()
    old_header = cookie_header()
    first = sessions()
    need(len(first) == 1, 'login-A-session-count')
    old_id = next(iter(first))
    need(first[old_id] == (actor, None), 'login-A-server-identity')
    identity('identity-A')

    expect(send('logout-without-csrf', 'DELETE', '/session',
                cookie=old_header, apply=False, csrf_header=False),
           403, 'missing-csrf-not-rejected')
    need(sessions() == first, 'csrf-denial-revoked-session')

    # Independent transport, real DELETE, original response headers held solely
    # in memory. The shared cookie jar does not receive this response yet.
    logout = send('logout-A-held', 'DELETE', '/session',
                  cookie=old_header, apply=False)
    expect(logout, 204, 'logout-A-failed')
    revoked = sessions()
    need(set(revoked) == {old_id} and revoked[old_id][0] == actor
         and revoked[old_id][1] is not None, 'logout-A-not-revoked')
    need(session_cookie() == old_cookie, 'held-response-applied-prematurely')
    unauthorized('old-token-after-logout', old_header)
    unauthorized('shared-old-cookie-after-logout')

    login('login-new')
    new_cookie = session_cookie()
    new_header = cookie_header()
    need(new_cookie != old_cookie, 'relogin-reused-token')
    current = sessions()
    new_ids = set(current) - {old_id}
    need(len(new_ids) == 1 and len(current) == 2, 'relogin-session-count')
    new_id = next(iter(new_ids))
    need(current[new_id] == (actor, None)
         and current[old_id] == revoked[old_id], 'relogin-server-state')
    identity('identity-new-before-delay')
    need(business() == baseline, 'business-changed-before-delay')

    # CookieJar handles expiration/deletion from the exact server response.
    # No synthetic Set-Cookie and no manual cookie removal or replacement.
    jar.extract_cookies(cast(Any, logout[2]), logout[3])
    result['sessionCookiePresentAfterDelay'] = any(
        c.name == 'dvr_session' for c in jar)
    delayed = send('shared-identity-after-delay', 'GET', '/session')
    result['delayedStatus'] = delayed[0]
    need(sessions() == current, 'delayed-delivery-mutated-server-sessions')
    identity('new-token-independent-after-delay', new_header)
    unauthorized('old-token-after-delay', old_header)
    need(business() == baseline, 'business-changed-after-delay')
    result['newServerSessionStillValid'] = True
    result['oldSessionRemainsRevoked'] = True

    # Normal immediate logout also uses the real still-valid newer token.
    expect(send('normal-new-logout', 'DELETE', '/session', cookie=new_header),
           204, 'normal-new-logout-failed')
    unauthorized('new-token-after-normal-logout', new_header)
    unauthorized('shared-after-normal-logout')
    final = sessions()
    need(set(final) == {old_id, new_id}
         and final[old_id] == revoked[old_id]
         and final[new_id][0] == actor and final[new_id][1] is not None,
         'normal-logout-server-state')
    need(business() == baseline, 'business-state-changed')
    need(not host.media.exists(), 'unexpected-media-created')
    result['businessUnchanged'] = True
    result['normalLogoutVerified'] = True

    if delayed[0] == 401:
        need(isinstance(delayed[1], dict)
             and delayed[1].get('code') == 'authentication-required',
             'delayed-denial-not-authentication')
        need(not result['sessionCookiePresentAfterDelay'],
             'delayed-401-without-cookie-erasure')
        result['outcome'] = 'RED'
        raise CheckFailure('delayed-old-logout-erased-new-login-cookie')
    need(delayed[0] == 200 and delayed[1] == {'userId': actor},
         'delayed-new-session-not-usable')
    result['outcome'] = 'PASS'


def main():
    result = {'outcome': 'ERROR', 'passed': False, 'cleanupVerified': False,
              'scope': 'real-HTTP/delayed-cookie-application; same actor; Windows packaged host',
              'http': []}
    root = host = core = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'usage-python-test-artifact')
        spec = importlib.util.spec_from_file_location(
            'logout_core_helpers', Path(__file__).with_name('core-flow-live.py'))
        if spec is None or spec.loader is None:
            raise CheckFailure('core-helper-missing')
        core = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(core)
        artifact = (core.REPO / sys.argv[1]).resolve(strict=True)
        scratch = core.SCRATCH.resolve(strict=True)
        need(scratch.is_dir(), 'explicit-scratch-missing')
        need(any(artifact.is_relative_to(p.resolve())
                 for p in (core.REPO / 'artifacts', scratch)),
             'artifact-outside-approved-fixture-locations')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json'):
            need(path.is_file(), 'required-artifact-or-runtime-missing')
        core.memory_guard()
        result['artifactSha256'] = core.digest(artifact / 'Dvr.Host.dll')
        root = Path(tempfile.mkdtemp(prefix='dvr-verify-logout-cookie-',
                                     dir=scratch)).resolve(strict=True)
        need(root.parent == scratch, 'scratch-root-escaped')
        env = core.child_env()
        # Also remove IConfiguration's double-underscore application keys.
        env = {k: v for k, v in env.items()
               if not k.lower().startswith(('dvr_', 'dvr:', 'aspnetcore_', 'dotnet_'))}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   DOTNET_ROOT=str(core.DOT.parent), DOTNET_MULTILEVEL_LOOKUP='0')
        host = core.Host(artifact, root, env)
        need(host.origin != 'http://127.0.0.1:18743', 'production-port-forbidden')
        # Real packaged startup invokes its Windows ACL/DPAPI implementations.
        # No provider harness, FFmpeg process, or synthetic metadata is started.
        host.start()
        run(core, host, result)
        result['passed'] = True
    except CheckFailure as error:
        result['failure'] = str(error)  # Only literal labels constructed here.
    except Exception:
        result['failure'] = 'fixture-runtime-or-prerequisite-failure'
    finally:
        try:
            if host is not None:
                # Popen retains the owned Windows process handle, avoiding PID
                # lookup/reuse and executable-name termination entirely.
                process = host.p
                if process is not None:
                    if process.poll() is None:
                        process.terminate()
                    process.wait(timeout=10)
                    need(process.poll() is not None, 'owned-child-stop-failed')
                for log in host.logs:
                    log.close()
            if root is not None:
                need(core is not None and root.parent == core.SCRATCH.resolve()
                     and root.name.startswith('dvr-verify-logout-cookie-'),
                     'cleanup-root-ownership-failed')
                # Refuse recursive removal if any fixture path is a reparse
                # point. Do not traverse a replaced root or external junction.
                def check_tree(path):
                    need(not (path.lstat().st_file_attributes & 0x400),
                         'cleanup-reparse-point-refused')
                    if path.is_dir():
                        for child in path.iterdir():
                            check_tree(child)
                check_tree(root)
                shutil.rmtree(root)
                need(not root.exists(), 'owned-root-cleanup-failed')
                result['cleanupVerified'] = True
        except Exception:
            result['passed'] = False
            result['outcome'] = 'ERROR'
            result['cleanupFailure'] = 'owned-child-or-root-cleanup-unverified'
    print(json.dumps(result, sort_keys=True))
    return 0 if result['passed'] and result['cleanupVerified'] else 1


if __name__ == '__main__':
    sys.exit(main())
