"""Private Windows native legacy-refresh fence tracer; Python 3.11 stdlib.

No configured provider URL, provider listener, media producer or publication proof.
Explicit invocation: pinned project Python, this file, CANDIDATE.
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
import urllib.request

SPEC = importlib.util.spec_from_file_location(
    'refresh_fence_writes', Path(__file__).with_name('local-mcp-control-writes-http.py'))
assert SPEC is not None and SPEC.loader is not None
writes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(writes)
fixture, base = writes.fixture, writes.base
core, auth, need = writes.core, writes.auth, writes.need
CASES = ('full-current', 'full-revoked', 'full-deleted',
         'full-malformed-binding', 'metadata-compatibility')
FENCE = {'code': 'machine-actor-bound-refresh-required'}


class FenceFailure(AssertionError):
    def __init__(self, observation, checks):
        super().__init__('machine-full-legacy-refresh-not-fenced')
        self.observation = observation
        self.checks = checks


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def stop(host):
    need(host.p is None or isinstance(host.p, subprocess.Popen),
         'owned-process-invalid')
    core.stop(host.p)
    need(host.p is None or host.p.poll() is not None,
         'owned-host-stop-unverified')


def state(host):
    # Compare native rows privately; never compare SQLite/WAL file bytes.
    return (writes.database(host), fixture.inventory(host),
            auth.secret_files(host.state),
            auth.secret_files(host.state, 'local-mcp'),
            (host.state / 'local-mcp/credential.dpapi').read_bytes(),
            host.media.exists())


def mutate(host, sql, actor):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            cursor = db.execute(sql, (actor,))
            need(cursor.rowcount == 1, 'actor-mutation-not-unique')


def exercise(host, case):
    # Capture only the actual generated setup login, privately in memory. The
    # original request still performs genuine HTTP setup with native auth.
    request = host.request
    login = {}

    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup' and args:
            value = args[0]
            login.update(username=value['username'], password=value['password'])
        return request(method, path, *args, **kwargs)

    host.request = capture
    try:
        base.exercise(host)
    finally:
        host.request = request
        stop(host)
    need(base.launch(host) == {'setupRequired': False}, 'restart-setup-unhealthy')
    need(set(login) == {'username', 'password'}, 'actual-setup-login-unavailable')
    # base.exercise deliberately permits no browser session. Establish a real
    # session using its generated credentials and retained private UI opener.
    host.token = host.request('GET', '/csrf')['csrfToken']
    host.request('POST', '/session', login)
    login.clear()
    need(any(c.name == 'dvr_session' for handler in host.opener.handlers
             if hasattr(handler, 'cookiejar') for c in handler.cookiejar),
         'actual-ui-session-missing')
    saved = host.request('POST', '/sources', {
        'name': 'Owned empty refresh fence', 'enabled': True})
    source = saved.get('id')
    need(isinstance(source, str)
         and re.fullmatch('[A-Za-z0-9_-]{1,128}', source) is not None,
         'saved-provider-id-invalid')
    rows = host.rows('SELECT id,version,playlist_ref,epg_ref,last_import_error '
                     'FROM sources')
    need(len(rows) == 1 and rows[0]['id'] == source
         and rows[0]['version'] == 1 and rows[0]['playlist_ref'] is None
         and rows[0]['epg_ref'] is None and rows[0]['last_import_error'] is None,
         'empty-provider-invariant-invalid')
    actor = host.rows('SELECT id FROM users')[0]['id']
    stop(host)
    if case == 'full-revoked':
        mutate(host, 'UPDATE users SET auth_version=auth_version+1 WHERE id=?', actor)
    elif case == 'full-deleted':
        # Native SQLite fixture deletion, including dependent owned sessions.
        with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
            with db:
                db.execute('DELETE FROM sessions')
                cursor = db.execute('DELETE FROM users WHERE id=?', (actor,))
                need(cursor.rowcount == 1, 'actor-mutation-not-unique')
    elif case in ('full-malformed-binding', 'metadata-compatibility'):
        host.env['Dvr__LocalMcpActorAuthVersion'] = 'not-a-version'
    host.env['Dvr__LocalMcpScope'] = (
        'metadata' if case == 'metadata-compatibility' else 'full')
    need(base.launch(host) == {'setupRequired': False}, 'restart-setup-unhealthy')
    credential = host.state / 'local-mcp/credential.dpapi'
    key = auth.unprotect(credential)
    need(len(key) == 32, 'credential-clear-size-invalid')
    client = auth.Client(host.origin)
    csrf = client.send('GET', '/api/v1/csrf')
    need(csrf[0] == 200, 'anonymous-csrf-not-200')
    client.csrf = auth.object_body(csrf).get('csrfToken')
    need(isinstance(client.csrf, str) and len(client.csrf) >= 32
         and any(c.name == 'dvr_csrf' and c.value == client.csrf for c in client.jar),
         'anonymous-csrf-cookie-missing')
    need(not any(c.name == 'dvr_session' for c in client.jar),
         'machine-browser-session-present')
    before = state(host)
    need(not before[-1], 'setup-created-media-root')
    for table in ('jobs', 'recordings', 'ingest_leases', 'channels', 'programmes',
                  'stream_secrets'):
        need(before[0][table] == [], 'setup-business-table-not-empty')
    checks = ['empty-provider-no-configured-network', 'private-native-baseline']
    # Exact old actorless contract, UTF-8, fresh proof, no redirects or retry.
    raw = b'{"expectedVersion":1}'
    path = '/api/local-mcp/v1/providers/' + source + '/refresh'
    proof = auth.request_proof(key, 'POST', path, raw)
    response = client.rawsend('POST', path, raw, proof)
    auth.verify_response(response, key, proof)
    checks.append('native-response-signature')
    after = state(host)
    observation = {'responseStatus': response[0], 'stateChanged': after != before}
    need(response[0] != 404, 'machine-legacy-refresh-route-missing')
    body = auth.object_body(response)
    if case != 'metadata-compatibility':
        if response[0] == 422 and after != before:
            raise FenceFailure(observation, checks)
        need(response[0] == 403 and body == FENCE,
             'machine-full-legacy-refresh-not-fenced')
        checks.append('configured-full-exact-refusal')
        need(after == before, 'full-refusal-mutated-native-state')
        checks.append('full-refusal-state-unchanged')
    else:
        # Native unconfigured playlist maps through the actual finite ImportFailure allowlist.
        need(response[0] == 422 and body == {'code': 'playlist-not-configured'},
             'metadata-legacy-failure-envelope-invalid')
        checks.append('metadata-legacy-finite-import-failure')
        expected = {table: [dict(row) for row in rows]
                    for table, rows in before[0].items()}
        old = writes.row(expected, 'sources', source)
        current = writes.row(after[0], 'sources', source)
        failure = current['last_import_error']
        need(failure == 'playlist-not-configured',
             'metadata-failure-accounting-missing')
        old['last_import_error'] = failure
        need(current['version'] == 1 and current['playlist_ref'] is None
             and current['epg_ref'] is None and after[0] == expected
             and after[1:] == before[1:],
             'metadata-failure-unexpected-native-change')
        checks.append('metadata-only-failure-accounting')
    need(not any(c.name == 'dvr_session' for c in client.jar),
         'machine-created-browser-session')
    return checks, observation


def label(error):
    value = str(error)
    return value if isinstance(error, AssertionError) and re.fullmatch(
        '[a-z0-9-]{1,120}', value) else 'fixture-runtime-or-prerequisite-failure'


def run_case(artifact, case):
    result = {'case': case, 'passed': False, 'checks': [], 'count': 0,
              'cleanupVerified': False}
    root = host = None
    try:
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(
            prefix='full-refresh-fence-' + case + '-', dir=core.SCRATCH)), core.SCRATCH)
        env = {k: v for k, v in core.child_env().items()
               if not k.lower().startswith('dvr')}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_ALLOW_SYNTHETIC_LOOPBACK='false',
                   DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false',
                   ASPNETCORE_ENVIRONMENT='Production')
        host = core.Host(artifact, root, env)
        host.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}), NoRedirect(),
            urllib.request.HTTPCookieProcessor())
        checks, observation = exercise(host, case)
        result.update(passed=True, checks=checks, **observation)
    except Exception as error:
        result['failure'] = label(error)
        result['checks'] = getattr(error, 'checks', [])
        result.update(getattr(error, 'observation', {}))
    finally:
        # Cleanup failures are separate evidence and never replace the case's
        # original refusal/failure result. Never remove a live host's root.
        stopped = host is None
        if host is not None:
            try:
                stop(host)
                stopped = True
            except Exception:
                result['cleanupFailure'] = 'owned-host-stop-unverified'
            for log in host.logs:
                try:
                    log.close()
                except Exception:
                    result['cleanupFailure'] = 'owned-log-close-failed'
        if root is not None and stopped:
            try:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            except Exception:
                result['cleanupFailure'] = 'owned-fixture-cleanup-failed'
        result['cleanupVerified'] = stopped and (root is None or not root.exists())
        if not result['cleanupVerified'] or 'cleanupFailure' in result:
            result['passed'] = False
        result['count'] = len(result['checks'])
    return result


def main():
    result = {'passed': False, 'scope': 'private-native-full-refresh-fence',
              'cases': [], 'count': 0, 'cleanupVerified': False}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() == (core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(any(artifact.is_relative_to(root.resolve()) for root in
                 (core.SCRATCH, core.REPO / 'artifacts')),
             'candidate-outside-artifacts-or-scratch')
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        for case in CASES:
            result['cases'].append(run_case(artifact, case))
        result['count'] = sum(item['count'] for item in result['cases'])
        result['cleanupVerified'] = all(item['cleanupVerified']
                                        for item in result['cases'])
        result['passed'] = len(result['cases']) == 5 and all(
            item['passed'] for item in result['cases'])
    except Exception as error:
        result['failure'] = label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
