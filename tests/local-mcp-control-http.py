"""Private Windows full-control safe-read tracer; Python 3.11 stdlib."""
from __future__ import annotations
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'local_mcp_auth', Path(__file__).with_name('local-mcp-http.py'))
assert SPEC is not None and SPEC.loader is not None
auth = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(auth)
core, need = auth.core, auth.core.need


def snapshot(path):
    with closing(sqlite3.connect(path.as_uri() + '?mode=ro',
                                uri=True, timeout=5)) as db:
        db.execute('BEGIN')
        tables = db.execute("SELECT name FROM sqlite_master WHERE type='table' "
                            'ORDER BY name').fetchall()
        return {name: sorted(db.execute('SELECT * FROM "' +
                    name.replace('"', '""') + '"').fetchall(), key=repr)
                for (name,) in tables}


def private_body(value):
    if isinstance(value, dict):
        for name, item in value.items():
            need(not re.search(r'credential|url|uri|hash|bootstrap|password|'
                               r'secret|token|signature|cookie', name, re.I),
                 'control-response-private-field')
            private_body(item)
    elif isinstance(value, list):
        for item in value:
            private_body(item)
    elif isinstance(value, str):
        need(not re.search(r'(?i)https?://|bearer ', value),
             'control-response-private-value')


def launch(host):
    core.memory_guard()
    env = dict(host.env)
    env.update({'DVR_STATE_ROOT': str(host.state),
                'DVR_MEDIA_ROOT': str(host.media),
                'Dvr__ListenUrl': host.origin, 'Dvr__PublicOrigin': '',
                'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'false',
                'DVR_TEST_FAKE_SECRET_STORE': 'false',
                'DVR_TEST_SKIP_ACL': 'false',
                'ASPNETCORE_ENVIRONMENT': 'Production'})
    log = (host.root / ('host-' + str(len(host.logs)) + '.log')).open('wb')
    host.logs.append(log)
    host.p = subprocess.Popen(
        [str(core.DOT), str(host.artifact / 'Dvr.Host.dll')],
        cwd=host.artifact, env=env, stdin=subprocess.DEVNULL,
        stdout=log, stderr=subprocess.STDOUT,
        creationflags=subprocess.CREATE_NO_WINDOW)
    deadline = time.monotonic() + 30
    while True:
        need(host.p.poll() is None, 'owned-host-exited-before-ready')
        try:
            body = host.request('GET', '/setup')
            need(isinstance(body, dict), 'setup-response-invalid')
            return body
        except OSError:
            need(time.monotonic() < deadline, 'owned-host-readiness-timeout')
            time.sleep(.15)


def exercise(host):
    need(launch(host) == {'setupRequired': True}, 'fixture-not-fresh')
    host.token = host.request('GET', '/csrf')['csrfToken']
    capability = core.beneath(host.state / 'setup-capability.txt',
                              host.root).read_text().strip()
    need(bool(capability), 'private-bootstrap-capability-missing')
    host.request('POST', '/setup', {
        'username': 'control-tracer-admin', 'password': secrets.token_urlsafe(32),
        'bootstrapCapability': capability})
    users = host.rows('SELECT id,auth_version FROM users')
    need(len(users) == 1 and users[0]['auth_version'] == 1,
         'fixture-actor-version-invalid')
    actor = users[0]['id']
    need(isinstance(actor, str) and bool(actor), 'fixture-actor-id-invalid')
    core.stop(host.p)
    need(host.p.poll() is not None, 'owned-host-stop-unverified')
    host.env.update({'Dvr__LocalMcpScope': 'full',
                     'Dvr__LocalMcpActorUserId': actor,
                     'Dvr__LocalMcpActorAuthVersion': '1'})
    need(launch(host) == {'setupRequired': False}, 'fixture-setup-not-persisted')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    need(len(key) == 32, 'credential-clear-size-invalid')
    before = snapshot(host.db)
    client = auth.Client(host.origin)
    try:
        result = client.signedrequest(
            'GET', '/api/local-mcp/v1/control/capabilities', key)
        need(result[0] != 404, 'machine-full-control-route-missing')
        need(result[0] == 200, 'machine-capabilities-not-200')
        body = auth.object_body(result)
        private_body(body)
        operations = body.get('operations')
        need(body.get('scope') == 'full' and body.get('actorUserId') == actor
             and isinstance(operations, list)
             and all(isinstance(op, str) for op in operations)
             and {'health', 'settings', 'jobs', 'recordings'} <= set(operations),
             'machine-capabilities-invalid')
        for operation in ('health', 'settings', 'jobs', 'recordings'):
            path = '/api/local-mcp/v1/control/' + operation + '?' + urlencode(
                {'expectedActorUserId': actor})
            result = client.signedrequest('GET', path, key)
            need(result[0] == 200, 'machine-' + operation + '-not-200')
            body = auth.object_body(result)
            private_body(body)
            if operation == 'settings':
                approvals = [v for k, v in body.items() if 'approv' in k.lower()]
                need(body.get('storageRoot') == str(host.media)
                     and len(approvals) >= 2 and all(v is False for v in approvals)
                     and all(k in body and body[k] is None for k in
                             ('usedBytes', 'freeSpaceReserveBytes', 'quotaBytes')),
                     'machine-settings-not-unapproved-empty')
            elif operation in ('jobs', 'recordings'):
                need(body.get('items') == [], 'machine-' + operation + '-not-empty')
    finally:
        need(snapshot(host.db) == before, 'control-reads-mutated-database')
        need(credential.read_bytes() == encrypted, 'control-reads-changed-key')
        need(not host.media.exists(), 'control-reads-created-media-root')
        need(host.rows('SELECT COUNT(*) n FROM sessions')[0]['n'] == 0
             and not any(c.name == 'dvr_session' for c in client.jar)
             and not any(c.name == 'dvr_session' for handler in host.opener.handlers
                         if hasattr(handler, 'cookiejar') for c in handler.cookiejar),
             'control-created-browser-session')


def main():
    result: dict[str, object] = {'passed': False, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='control-http-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'fixture-runtime-or-prerequisite-failure'
    finally:
        try:
            if host is not None:
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
    print(json.dumps(result))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
