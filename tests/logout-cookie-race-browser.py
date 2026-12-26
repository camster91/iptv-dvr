"""Private Windows browser regression. Credentials arrive as one stdin JSON line.
Usage: python tests/logout-cookie-race-browser.py ARTIFACT
Input: {"username": generated_fixture_username, "password": generated_password}
Requires existing cached Playwright/Chromium and project-private dotnet.
"""
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import queue
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading


class Failure(Exception):
    pass


def need(value, label):
    if not value:
        raise Failure(label)


def read_line(stream, timeout):
    messages = queue.Queue(maxsize=1)

    def read():
        try:
            messages.put(stream.readline(16385))
        except Exception:
            messages.put('')

    threading.Thread(target=read, daemon=True).start()
    line = messages.get(timeout=timeout)
    need(bool(line) and len(line) <= 16384, 'bounded-input-required')
    return json.loads(line)


def snapshot(host):
    need(host.db.resolve(strict=True).is_relative_to(host.root), 'database-escaped')
    with closing(sqlite3.connect(host.db.as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        db.execute('BEGIN')
        names = [row[0] for row in db.execute(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
        result = {}
        for name in names:
            if name not in {'sessions', 'auth_attempts'}:
                quoted = '"' + name.replace('"', '""') + '"'
                result[name] = sorted(db.execute('SELECT * FROM ' + quoted).fetchall(), key=repr)
        return result


def main():
    result = {'outcome': 'ERROR', 'passed': False, 'cleanupVerified': False,
              'scope': 'two real browser pages; shared context; same actor; HTTP loopback'}
    core = host = node = root = None
    try:
        need(os.name == 'nt' and len(sys.argv) == 2, 'windows-artifact-required')
        credentials = read_line(sys.stdin, 15)
        need(isinstance(credentials, dict) and set(credentials) == {'username', 'password'},
             'fixture-credentials-required')
        need(isinstance(credentials['username'], str) and 3 <= len(credentials['username']) <= 64
             and isinstance(credentials['password'], str) and 12 <= len(credentials['password']) <= 256,
             'fixture-credentials-invalid')
        spec = importlib.util.spec_from_file_location(
            'logout_browser_core', Path(__file__).with_name('core-flow-live.py'))
        if spec is None or spec.loader is None:
            raise Failure('core-helper-missing')
        core = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(core)
        scratch = core.SCRATCH.resolve(strict=True)
        artifact = (core.REPO / sys.argv[1]).resolve(strict=True)
        need(any(artifact.is_relative_to(p.resolve()) for p in (core.REPO / 'artifacts', scratch)),
             'artifact-outside-fixture-locations')
        for path in (core.DOT, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json'):
            need(path.is_file(), 'private-runtime-or-artifact-missing')
        node_exe = shutil.which('node')
        if node_exe is None:
            raise Failure('cached-node-required')
        need(Path(os.environ.get('PLAYWRIGHT_MODULE', '')).is_file()
             and Path(os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH', '')).is_file(),
             'cached-browser-tools-required')
        core.memory_guard()
        result['artifactSha256'] = core.digest(artifact / 'Dvr.Host.dll')
        root = Path(tempfile.mkdtemp(prefix='dvr-verify-logout-browser-', dir=scratch)).resolve(strict=True)
        need(root.parent == scratch, 'scratch-root-escaped')
        env = {k: v for k, v in core.child_env().items()
               if not k.lower().startswith(('dvr_', 'dvr:', 'aspnetcore_', 'dotnet_', 'debug', 'pwdebug', 'node_options'))}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   DOTNET_ROOT=str(core.DOT.parent), DOTNET_MULTILEVEL_LOOKUP='0')
        host = core.Host(artifact, root, env)
        need(host.origin != 'http://127.0.0.1:18743', 'production-port-forbidden')
        # Use Host's paths/readiness/request helpers, but omit its unrelated
        # synthetic-provider bypass, FFmpeg settings and playback test overrides.
        host_env = dict(env)
        host_env.update(DVR_STATE_ROOT=str(host.state), DVR_MEDIA_ROOT=str(host.media),
                        Dvr__ListenUrl=host.origin, Dvr__PublicOrigin='',
                        ASPNETCORE_ENVIRONMENT='Production')
        host.p = subprocess.Popen([str(core.DOT), str(artifact / 'Dvr.Host.dll')],
                                 cwd=artifact, env=host_env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                 creationflags=subprocess.CREATE_NO_WINDOW)
        core.ready(host.origin + '/api/v1/setup', host.p)
        need(host.request('GET', '/setup') == {'setupRequired': True}, 'fresh-setup-required')
        host.token = host.request('GET', '/csrf')['csrfToken']
        capability_path = (host.state / 'setup-capability.txt').resolve(strict=True)
        need(capability_path.is_relative_to(root), 'capability-escaped')
        capability = capability_path.read_text(encoding='utf-8-sig').strip()
        host.request('POST', '/setup', dict(credentials, bootstrapCapability=capability))
        capability = None
        users = host.rows('SELECT id FROM users')
        need(len(users) == 1, 'one-fixture-user-required')
        need(not host.rows('SELECT id FROM sessions'), 'unexpected-fixture-session')
        baseline = snapshot(host)
        need(not host.media.exists(), 'unexpected-media-root')
        core.memory_guard()
        node = subprocess.Popen([node_exe, str(Path(__file__).with_suffix('.mjs'))],
                                cwd=core.REPO, env=env, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                text=True, encoding='utf-8', creationflags=subprocess.CREATE_NO_WINDOW)
        if node.stdin is None or node.stdout is None:
            raise Failure('owned-node-pipes-required')
        fixture = dict(credentials, origin=host.origin, actor=users[0]['id'])
        node.stdin.write(json.dumps(fixture) + '\n')
        node.stdin.flush()
        credentials = fixture = None
        message = read_line(node.stdout, 100)
        need(isinstance(message, dict) and message.get('protocol') == 'logout-browser/1',
             'browser-protocol-invalid')
        # Copy only finite fields; never relay arbitrary child text.
        outcome = message.get('outcome')
        need(outcome in {'PASS', 'RED', 'ERROR'}, 'browser-outcome-invalid')
        result['outcome'] = outcome
        for field in ('delayedStatus', 'deleteSetCookieCount', 'blockedRequests'):
            value = message.get(field)
            if type(value) is int and 0 <= value <= 999:
                result[field] = value
        for field in ('newServerSessionStillValid', 'oldSessionRemainsRevoked',
                      'normalLogoutVerified', 'browserClosed', 'cookieErased'):
            result[field] = message.get(field) is True
        need(snapshot(host) == baseline, 'business-state-changed')
        need(not host.media.exists(), 'unexpected-media-created')
        result['businessUnchanged'] = True
        need(message.get('browserClosed') is True, 'browser-close-unverified')
        if outcome != 'ERROR':
            rows = host.rows('SELECT user_id,revoked_ms FROM sessions')
            need(len(rows) == 2 and all(r['user_id'] == users[0]['id']
                 and r['revoked_ms'] is not None for r in rows), 'final-session-revocation-invalid')
            need(all(result[k] for k in ('newServerSessionStillValid',
                 'oldSessionRemainsRevoked', 'normalLogoutVerified')), 'browser-evidence-incomplete')
        result['passed'] = outcome == 'PASS'
    except Failure as error:
        result.update(outcome='ERROR', passed=False, failure=str(error))
    except Exception:
        result.update(outcome='ERROR', passed=False, failure='fixture-or-browser-failure')
    finally:
        cleanup_ok = True
        # Node deliberately remains alive after its report, preserving its owned
        # process-tree root until core.stop completes, including failure cases.
        for process in (node, getattr(host, 'p', None)):
            if process is not None:
                try:
                    if core is None:
                        raise Failure('process-helper-unavailable')
                    core.stop(process)
                    need(process.poll() is not None, 'owned-process-stop-unverified')
                except Exception:
                    cleanup_ok = False
        if node is not None:
            for stream in (node.stdin, node.stdout):
                try:
                    if stream is not None:
                        stream.close()
                except Exception:
                    cleanup_ok = False
        if root is not None and cleanup_ok:
            try:
                if core is None:
                    raise Failure('cleanup-helper-unavailable')
                need(root.parent == core.SCRATCH.resolve()
                     and root.name.startswith('dvr-verify-logout-browser-'), 'cleanup-root-invalid')

                def check_tree(path):
                    need(not (path.lstat().st_file_attributes & 0x400), 'cleanup-reparse-refused')
                    if path.is_dir():
                        for child in path.iterdir():
                            check_tree(child)

                check_tree(root)
                shutil.rmtree(root)
                need(not root.exists(), 'cleanup-root-survived')
                result['cleanupVerified'] = True
            except Exception:
                cleanup_ok = False
        if not cleanup_ok:
            result.update(outcome='ERROR', passed=False,
                          cleanupFailure='owned-process-or-root-cleanup-unverified')
    print(json.dumps(result, sort_keys=True))
    return 0 if result['passed'] and result['cleanupVerified'] else 1


if __name__ == '__main__':
    sys.exit(main())
