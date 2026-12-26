"""Private native HTTP qualifications for actor-bound refresh guards.

Invoke with pinned project Python and a private scratch CANDIDATE. Real DPAPI,
SQLite, UI authentication and loopback metadata only. No SDK/release acceptance.
An UPDATE ABORT qualifies that transaction; it does not simulate lost COMMIT ack.
"""
from __future__ import annotations

from concurrent.futures import Future
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import sys
import tempfile
import threading
import urllib.request
import uuid

SPEC = importlib.util.spec_from_file_location(
    'provider_refresh_guard_support',
    Path(__file__).with_name('local-mcp-provider-refresh-http.py'))
assert SPEC is not None and SPEC.loader is not None
support = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(support)
metadata, base, core, auth, need = (
    support.metadata, support.base, support.core, support.auth, support.need)
CASES = ('playlist-revoked', 'guide-revoked', 'publication-abort',
         'unconfigured-readonly')
ZERO = {'playlist': 0, 'guide': 0, 'stream': 0, 'other': 0}
KEYFILE = 'catalog-identity-key.dpapi'


class GuardHandler(metadata.Handler):
    def do_GET(self):
        server = self.server
        if self.path.split('?', 1)[0] == server.hold_path:
            server.entered.set()
            if not server.release.wait(timeout=15):
                server.barrier_expired.set()
                return
        # Native helper counts only after the barrier, then sends real bytes.
        super().do_GET()


class GuardMetadata(metadata.Metadata):
    def __init__(self, hold_path=None):
        super().__init__()
        self.RequestHandlerClass = GuardHandler
        self.hold_path = hold_path
        self.entered = threading.Event()
        self.release = threading.Event()
        self.barrier_expired = threading.Event()

    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(30)
        return connection, address


def snapshot(host):
    # No lock-file reads or SQLite/WAL byte comparisons.
    with closing(sqlite3.connect(host.db.as_uri() + '?mode=ro', uri=True,
                                timeout=5)) as db:
        schema = tuple(db.execute(
            'SELECT type,name,tbl_name,sql FROM sqlite_master '
            'ORDER BY type,name,tbl_name,sql').fetchall())
    return support.state(host), schema


def execute(host, sql, parameters=()):
    with closing(sqlite3.connect(core.beneath(host.db, host.root), timeout=5)) as db:
        with db:
            return db.execute(sql, parameters).rowcount


def client(host):
    machine = support.Machine(host.origin)
    response = machine.send('GET', '/api/v1/csrf')
    need(response[0] == 200, 'anonymous-csrf-not-200')
    machine.csrf = auth.object_body(response).get('csrfToken')
    need(isinstance(machine.csrf, str) and len(machine.csrf) >= 32
         and any(c.name == 'dvr_csrf' and c.value == machine.csrf
                 for c in machine.jar)
         and not any(c.name == 'dvr_session' for c in machine.jar),
         'anonymous-csrf-cookie-invalid')
    return machine


def setup(host, server, configured):
    login = {}
    original = host.request

    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup' and args:
            login.update(username=args[0]['username'], password=args[0]['password'])
        return original(method, path, *args, **kwargs)

    try:
        host.request = capture
        try:
            # Only genuine setup; never invoke support.exercise's full import.
            base.exercise(host)
        finally:
            host.request = original
            support.stop(host)
        need(set(login) == {'username', 'password'}, 'actual-login-unavailable')
        users = host.rows('SELECT id,auth_version FROM users')
        need(len(users) == 1 and users[0]['auth_version'] == 1,
             'native-actor-version-invalid')
        actor = users[0]['id']
        need(isinstance(actor, str)
             and re.fullmatch('[A-Za-z0-9_.~-]{1,256}', actor),
             'native-actor-literal-invalid')
        need(host.env.get('Dvr__LocalMcpScope') == 'full'
             and host.env.get('Dvr__LocalMcpActorUserId') == actor
             and host.env.get('Dvr__LocalMcpActorAuthVersion') == '1',
             'native-full-grant-invalid')
        core.memory_guard()
        host.start()
        # Host.start grants loopback only in its child copy; host.env stays sanitized.
        need(host.env.get('DVR_TEST_FAKE_SECRET_STORE') == 'false'
             and host.env.get('DVR_TEST_SKIP_ACL') == 'false',
             'native-child-flags-invalid')
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        need(any(c.name == 'dvr_session' for h in host.opener.handlers
                 if hasattr(h, 'cookiejar') for c in h.cookiejar),
             'actual-ui-session-missing')
        payload = {'name': 'Owned refresh guards fixture', 'enabled': True}
        if configured:
            payload.update(playlistUrl=server.urls[0], epgUrl=server.urls[1])
        source = host.request('POST', '/sources', payload).get('id')
        need(isinstance(source, str)
             and re.fullmatch('[A-Za-z0-9_-]{1,128}', source),
             'native-source-literal-invalid')
        rows = host.rows('SELECT * FROM sources')
        need(len(rows) == 1 and rows[0]['id'] == source
             and type(rows[0]['version']) is int and rows[0]['version'] == 1
             and rows[0]['enabled'] == 1 and rows[0]['last_import_error'] is None,
             'native-source-baseline-invalid')
        for field in ('playlist_ref', 'epg_ref'):
            need((isinstance(rows[0][field], str) and bool(rows[0][field]))
                 if configured else rows[0][field] is None,
                 'native-source-configuration-invalid')
        host.request('DELETE', '/session')
        key = auth.unprotect(host.state / 'local-mcp/credential.dpapi')
        need(len(key) == 32, 'credential-clear-size-invalid')
        machine = client(host)
        probe = client(host)
        initial = snapshot(host)
        need(server.counts() == ZERO and not initial[0][-1]
             and KEYFILE not in initial[0][2], 'setup-side-effect-invalid')
        for table in ('jobs', 'recordings', 'ingest_leases', 'channels',
                      'programmes', 'stream_secrets', 'guide_airings'):
            need(initial[0][0][table] == [], 'setup-business-table-not-empty')
        return actor, source, key, machine, probe
    finally:
        login.clear()
        host.request = original


def envelope(actor, source, key, version):
    path = '/api/local-mcp/v1/control/providers/' + source + '/refresh'
    raw = support.freeze({'expectedActorUserId': actor,
                          'expectedSourceVersion': version})
    return path, raw, auth.request_proof(key, 'POST', path, raw)


def send(machine, key, envelope):
    path, raw, proof = envelope
    response = machine.rawsend('POST', path, raw, proof)
    auth.verify_response(response, key, proof)
    need(not any(c.name == 'dvr_session' for c in machine.jar),
         'machine-created-browser-session')
    return response


def refusal(response, status, code):
    need(response[0] == status and support.decode(response) == {'code': code},
         'signed-refusal-envelope-invalid')


def qualify(host, server, case, checks, work):
    actor, source, key, machine, probe = setup(
        host, server, case != 'unconfigured-readonly')
    checks.append('native-ui-full-actor-baseline')
    original = envelope(actor, source, key, 1)
    if case.endswith('-revoked'):
        future = Future()

        def worker():
            try:
                future.set_result(send(machine, key, original))
            except BaseException as error:
                future.set_exception(error)

        thread = threading.Thread(target=worker, daemon=True)
        work.update(thread=thread, future=future)
        thread.start()
        need(server.entered.wait(timeout=5), 'actual-network-await-not-entered')
        need(not future.done(), 'original-command-not-pending')
        checks.append('actual-http-await-pending')
        before = snapshot(host)
        key_expected = case == 'guide-revoked'
        need((KEYFILE in before[0][2]) == key_expected,
             'await-native-key-presence-invalid')
        if key_expected:
            catalogue_key = auth.unprotect(host.state / 'secrets' / KEYFILE)
            need(len(catalogue_key) == 32 and catalogue_key != key,
                 'native-catalogue-key-invalid')
            catalogue_key = None
        checks.append('actual-await-key-presence')
        if case == 'playlist-revoked':
            refusal(send(probe, key, envelope(actor, source, key, 1)),
                    409, 'metadata-refresh-busy')
            need(snapshot(host) == before and server.counts() == ZERO
                 and not future.done(), 'busy-probe-side-effect')
            checks.append('live-common-gate-busy')
        need(execute(host, 'UPDATE users SET auth_version=2 '
                     'WHERE id=? AND auth_version=1', (actor,)) == 1,
             'actor-revocation-not-unique')
        revoked = snapshot(host)
        need(not future.done() and not server.barrier_expired.is_set(),
             'revocation-missed-held-response')
        server.release.set()
        response = future.result(timeout=30)
        refusal(response, 403, 'machine-actor-revoked')
        need(snapshot(host) == revoked, 'revoked-command-mutated-native-state')
        expected = dict(ZERO, playlist=1, guide=int(key_expected))
        need(server.counts() == expected and not server.barrier_expired.is_set(),
             'revoked-command-network-invalid')
        checks.extend(['signed-original-actor-revoked',
                       'key-side-effect-blocked-or-preserved',
                       'publication-readonly-after-revocation'])
    elif case == 'publication-abort':
        response = send(machine, key, original)
        receipt = support.decode(response)
        need(response[0] == 200 and set(receipt) ==
             {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
             and receipt['sourceId'] == source and type(receipt['version']) is int
             and receipt['version'] == 2 and receipt['metadataOnly'] is True
             and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0,
             'fixture-canonical-receipt-invalid')
        stable = snapshot(host)
        row = support.writes.row(stable[0][0], 'sources', source)
        need(row['version'] == 2 and row['last_import_ms'] == receipt['lastImportMs']
             and row['last_import_error'] is None and KEYFILE in stable[0][2]
             and server.counts() == support.HITS, 'fixture-publication-invalid')
        catalogue_key = auth.unprotect(host.state / 'secrets' / KEYFILE)
        need(len(catalogue_key) == 32 and catalogue_key != key,
             'fixture-catalogue-key-invalid')
        catalogue_key = None
        checks.append('legitimate-first-publication-baseline')
        trigger = 'owned_refresh_fault_' + uuid.uuid4().hex
        work['trigger'] = trigger
        execute(host, 'CREATE TRIGGER ' + trigger + ' BEFORE UPDATE ON sources '
                "WHEN OLD.id='" + source + "' AND NEW.version>OLD.version "
                "BEGIN SELECT RAISE(ABORT,'owned-refresh-fault'); END")
        baseline = snapshot(host)
        need(any(r[0] == 'trigger' and r[1] == trigger for r in baseline[1]),
             'owned-trigger-install-unverified')
        hits = server.counts()
        response = send(machine, key, envelope(actor, source, key, 2))
        refusal(response, 503, 'machine-command-outcome-unknown')
        need(snapshot(host) == baseline, 'publication-abort-mutated-native-state')
        need(server.counts() == dict(hits, playlist=hits['playlist'] + 1,
                                    guide=hits['guide'] + 1)
             and server.counts()['stream'] == server.counts()['other'] == 0,
             'publication-abort-network-invalid')
        checks.extend(['signed-publication-outcome-unknown',
                       'native-update-abort-transaction-unchanged',
                       'publication-abort-no-failure-accounting'])
    else:
        baseline = snapshot(host)
        response = send(machine, key, original)
        refusal(response, 422, 'playlist-not-configured')
        need(snapshot(host) == baseline and server.counts() == ZERO
             and KEYFILE not in baseline[0][2],
             'unconfigured-command-side-effect')
        checks.extend(['signed-finite-import-failure',
                       'full-failure-deliberately-no-accounting',
                       'unconfigured-full-failure-readonly'])
    key = None


def run_case(artifact, case, qualify_case=None):
    result = {'case': case, 'passed': False, 'checks': [],
              'count': 0, 'cleanupVerified': False}
    root = host = server = listener = None
    work, cleanup = {}, []
    try:
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(
            prefix='provider-refresh-guards-', dir=core.SCRATCH)), core.SCRATCH)
        env = {k: v for k, v in core.child_env().items()
               if not k.lower().startswith('dvr')}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_ALLOW_SYNTHETIC_LOOPBACK='false',
                   DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false',
                   ASPNETCORE_ENVIRONMENT='Production')
        host = core.Host(artifact, root, env)
        host.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}), support.NoRedirect(),
            urllib.request.HTTPCookieProcessor())
        hold = {'playlist-revoked': '/playlist.m3u',
                'guide-revoked': '/guide.xml'}.get(case)
        server = GuardMetadata(hold)
        listener = threading.Thread(target=server.serve_forever,
                                    kwargs={'poll_interval': .1}, daemon=True)
        listener.start()
        (qualify_case or qualify)(host, server, case, result['checks'], work)
        result['passed'] = True
    except Exception as error:
        result['failure'] = support.label(error)
    finally:
        # Release and drain before snapshots, host stop or root removal, even on failure.
        if server is not None:
            server.release.set()
        drained = True
        worker = work.get('thread')
        if worker is not None:
            try:
                worker.join(timeout=35)
                drained = not worker.is_alive()
            except Exception:
                drained = False
            if not drained:
                cleanup.append('owned-worker-survived')
        if host is not None and drained and 'trigger' in work:
            try:
                trigger = work['trigger']
                need(re.fullmatch('owned_refresh_fault_[a-f0-9]{32}', trigger),
                     'owned-trigger-name-invalid')
                execute(host, 'DROP TRIGGER IF EXISTS ' + trigger)
                need(not any(r['name'] == trigger for r in host.rows(
                    "SELECT name FROM sqlite_master WHERE type='trigger'")),
                    'owned-trigger-removal-unverified')
            except Exception:
                cleanup.append('owned-trigger-cleanup-failed')
        stopped = host is None
        if host is not None and drained:
            try:
                support.stop(host)
                stopped = True
            except Exception:
                cleanup.append('owned-host-stop-unverified')
        listener_stopped = listener is None
        if server is not None:
            try:
                if listener is not None and listener.is_alive():
                    # HTTPServer handles requests on this thread; release is bounded.
                    server.shutdown()
                server.server_close()
                if listener is not None:
                    listener.join(timeout=5)
                listener_stopped = listener is None or not listener.is_alive()
            except Exception:
                cleanup.append('metadata-server-cleanup-failed')
            if not listener_stopped:
                cleanup.append('metadata-thread-survived')
        if host is not None and stopped and drained:
            for log in host.logs:
                try:
                    log.close()
                except Exception:
                    cleanup.append('owned-log-close-failed')
        if root is not None and drained and stopped and listener_stopped:
            try:
                need(root.resolve() != core.SCRATCH.resolve(), 'cleanup-root-invalid')
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            except Exception:
                cleanup.append('owned-root-cleanup-failed')
        result['cleanupVerified'] = (drained and stopped and listener_stopped
                                    and (root is None or not root.exists())
                                    and not cleanup)
        if cleanup:
            result['cleanupFailures'] = sorted(set(cleanup))
        result['passed'] = result['passed'] and result['cleanupVerified']
        result['count'] = len(result['checks'])
    return result


def main():
    result = {'passed': False, 'scope': 'private-native-provider-refresh-guards',
              'cases': [], 'count': 0, 'cleanupVerified': False}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() ==
             (core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        need(artifact.is_relative_to(core.SCRATCH.resolve()),
             'candidate-not-private-scratch')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        for case in CASES:
            result['cases'].append(run_case(artifact, case))
        result['count'] = sum(case['count'] for case in result['cases'])
        result['cleanupVerified'] = all(case['cleanupVerified'] for case in result['cases'])
        result['passed'] = len(result['cases']) == len(CASES) and all(
            case['passed'] for case in result['cases'])
    except Exception as error:
        result['failure'] = support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
