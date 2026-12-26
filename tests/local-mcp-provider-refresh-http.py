"""Private Windows native actor-bound provider refresh HTTP tracer.

Python 3.11 stdlib; explicitly invoke with pinned project Python and CANDIDATE.
Only owned synthetic metadata is fetched. Missing new route is expected RED.
No SDK, media, storage approval, feed activation or release acceptance.
"""
from __future__ import annotations

from contextlib import closing
import http.client
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
import uuid


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


writes = load('provider_refresh_writes', 'local-mcp-control-writes-http.py')
metadata = load('provider_refresh_metadata', 'local-mcp-metadata-http.py')
fixture, base, core, auth, need = (writes.fixture, writes.base, writes.core,
                                 writes.auth, writes.need)
CATALOGUE = frozenset(metadata.CATALOGUE)
SOURCE_PUBLICATION = {'version', 'last_import_ms', 'last_import_error', 'catalog_generation'}
HITS = {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0}


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Machine(auth.Client):
    """Anonymous direct HTTP, bounded reads, no redirect or request retry."""
    def rawsend(self, method, path, raw=b'', proof=None):
        need(path.startswith('/api/') and '?' not in path and '#' not in path,
             'machine-target-invalid')
        need(len(raw) <= 4096, 'machine-body-too-large')
        need(not any(c.name == 'dvr_session' for c in self.jar),
             'machine-browser-session-present')
        headers = [('Accept', 'application/json')]
        if method not in ('GET', 'HEAD', 'OPTIONS'):
            need(isinstance(self.csrf, str), 'machine-csrf-unavailable')
            headers.extend([('Origin', self.origin), ('Content-Type', 'application/json'),
                            ('X-DVR-CSRF', self.csrf)])
        headers.extend(proof or [])
        req = urllib.request.Request(self.origin + path, method=method)
        self.jar.add_cookie_header(req)
        cookie = req.get_header('Cookie')
        if cookie:
            headers.append(('Cookie', cookie))
        with closing(http.client.HTTPConnection('127.0.0.1', self.port,
                                                timeout=30)) as connection:
            connection.putrequest(method, path, skip_accept_encoding=True)
            for name, value in headers:
                connection.putheader(name, value)
            connection.putheader('Content-Length', str(len(raw)))
            connection.endheaders(raw)
            with connection.getresponse() as response:
                self.jar.extract_cookies(response, req)
                data = response.read(262145)
                need(len(data) <= 262144, 'machine-response-too-large')
                return (response.status, response.headers.get_content_type(),
                        data, response.getheaders())


def freeze(value):
    raw = json.dumps(value, ensure_ascii=False, separators=(',', ':'),
                     allow_nan=False).encode('utf-8')
    need(0 < len(raw) <= 4096, 'machine-body-size-invalid')
    return raw


def decode(response):
    def unique(pairs):
        value = {}
        for name, item in pairs:
            need(name not in value, 'response-duplicate-field')
            value[name] = item
        return value
    def nonfinite(value):
        raise AssertionError('response-nonfinite-number')
    value = json.loads(response[2], object_pairs_hook=unique, parse_constant=nonfinite)
    need(isinstance(value, dict), 'response-object-required')
    return value


def stop(host):
    need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
    core.stop(host.p)
    need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')


def state(host):
    return (writes.database(host), fixture.inventory(host),
            auth.secret_files(host.state), auth.secret_files(host.state, 'local-mcp'),
            (host.state / 'local-mcp/credential.dpapi').read_bytes(), host.media.exists())


def exercise(host, checks, cleanup):
    login = {}
    original = host.request
    server = thread = None
    key = None
    baseline = stable = None
    try:
        def capture(method, path, *args, **kwargs):
            if method == 'POST' and path == '/setup' and args:
                value = args[0]
                login.update(username=value['username'], password=value['password'])
            return original(method, path, *args, **kwargs)
        host.request = capture
        try:
            base.exercise(host)
        finally:
            host.request = original
            stop(host)
        need(set(login) == {'username', 'password'}, 'actual-setup-login-unavailable')
        users = host.rows('SELECT id,auth_version FROM users')
        need(len(users) == 1 and users[0]['auth_version'] == 1,
             'native-actor-version-invalid')
        actor = users[0]['id']
        need(isinstance(actor, str) and re.fullmatch('[A-Za-z0-9_.~-]{1,256}', actor),
             'native-actor-literal-invalid')
        need(host.env.get('Dvr__LocalMcpScope') == 'full'
             and host.env.get('Dvr__LocalMcpActorUserId') == actor
             and host.env.get('Dvr__LocalMcpActorAuthVersion') == '1',
             'native-full-grant-invalid')
        server = metadata.Metadata()
        thread = threading.Thread(target=server.serve_forever,
                                  kwargs={'poll_interval': .1}, daemon=True)
        thread.start()
        core.memory_guard()
        # Host.start permits only this private child's synthetic loopback.
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        try:
            host.request('POST', '/session', login)
        finally:
            login.clear()
        need(any(c.name == 'dvr_session' for handler in host.opener.handlers
                 if hasattr(handler, 'cookiejar') for c in handler.cookiejar),
             'actual-ui-session-missing')
        saved = host.request('POST', '/sources', {
            'name': 'Owned actor-bound refresh fixture', 'enabled': True,
            'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})
        source = saved.get('id')
        need(isinstance(source, str) and re.fullmatch('[A-Za-z0-9_-]{1,128}', source),
             'saved-provider-id-invalid')
        rows = host.rows('SELECT * FROM sources')
        need(len(rows) == 1 and rows[0]['id'] == source
             and type(rows[0]['version']) is int and rows[0]['version'] == 1
             and rows[0]['enabled'] == 1
             and all(isinstance(rows[0][n], str) and rows[0][n]
                     for n in ('playlist_ref', 'epg_ref')),
             'native-source-baseline-invalid')
        version = rows[0]['version']
        # Finish genuine UI bookkeeping before the import baseline.
        host.request('DELETE', '/session')
        credential = host.state / 'local-mcp/credential.dpapi'
        key = auth.unprotect(credential)
        need(len(key) == 32, 'credential-clear-size-invalid')
        machine = Machine(host.origin)
        csrf = machine.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'anonymous-csrf-not-200')
        machine.csrf = auth.object_body(csrf).get('csrfToken')
        need(isinstance(machine.csrf, str) and len(machine.csrf) >= 32
             and any(c.name == 'dvr_csrf' and c.value == machine.csrf for c in machine.jar)
             and not any(c.name == 'dvr_session' for c in machine.jar),
             'anonymous-csrf-cookie-invalid')
        need(server.counts() == dict.fromkeys(HITS, 0), 'setup-fetched-metadata')
        baseline = state(host)
        need(not baseline[-1], 'setup-created-media-root')
        for table in ('jobs', 'recordings', 'ingest_leases', 'channels', 'programmes',
                      'stream_secrets', 'guide_airings'):
            need(baseline[0][table] == [], 'setup-business-table-not-empty')
        checks.append('native-ui-source-and-full-actor-baseline')
        target = '/api/local-mcp/v1/control/providers/' + source + '/refresh'

        def request(payload):
            raw = freeze(payload)
            proof = auth.request_proof(key, 'POST', target, raw)
            # Unknown delivery ends the tracer. Never retry or acquire a new version.
            response = machine.rawsend('POST', target, raw, proof)
            auth.verify_response(response, key, proof)
            need(not any(c.name == 'dvr_session' for c in machine.jar),
                 'machine-created-browser-session')
            return response

        response = request({'expectedActorUserId': actor, 'expectedSourceVersion': version})
        checks.append('refresh-response-signature')
        need(response[0] not in (404, 405),
             'machine-actor-bound-provider-refresh-missing')
        need(response[0] == 200, 'machine-provider-refresh-not-200')
        receipt = decode(response)
        need(set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
             and receipt['sourceId'] == source and receipt['metadataOnly'] is True
             and type(receipt['version']) is int and receipt['version'] == version + 1
             and type(receipt['lastImportMs']) is int and receipt['lastImportMs'] > 0,
             'native-import-receipt-invalid')
        stable = state(host)
        published = writes.row(stable[0], 'sources', source)
        need(published['version'] == receipt['version']
             and published['last_import_ms'] == receipt['lastImportMs']
             and published['last_import_error'] is None,
             'native-publication-receipt-mismatch')
        need(server.counts() == HITS, 'native-import-network-counts-invalid')
        need(set(stable[0]) == set(baseline[0]) and all(
            stable[0][t] == baseline[0][t] for t in baseline[0]
            if t not in CATALOGUE | {'sources'}),
             'import-mutated-nonmetadata-rows')
        old_source = writes.row(baseline[0], 'sources', source)
        need({k: v for k, v in old_source.items() if k not in SOURCE_PUBLICATION}
             == {k: v for k, v in published.items() if k not in SOURCE_PUBLICATION},
             'import-mutated-provider-configuration')
        # First admitted import legitimately initializes exactly one native DPAPI
        # catalogue identity singleton. No existing provider or machine secret changes.
        catalog_file = 'catalog-identity-key.dpapi'
        need(catalog_file not in baseline[2] and catalog_file in stable[2],
             'catalogue-key-initialization-missing')
        expected_secrets = dict(baseline[2])
        expected_secrets[catalog_file] = stable[2][catalog_file]
        expected_inventory = sorted(baseline[1] + [str(Path('secrets') / catalog_file)])
        catalogue_key = auth.unprotect(host.state / 'secrets' / catalog_file)
        need(len(catalogue_key) == 32 and catalogue_key != key,
             'catalogue-key-native-dpapi-invalid')
        catalogue_key = None
        need(stable[1] == expected_inventory and stable[2] == expected_secrets
             and stable[3:] == baseline[3:], 'import-mutated-files-key-or-media')
        feeds = host.rows('SELECT id,enabled FROM channels WHERE source_id=?', (source,))
        airings = host.rows('SELECT start_ms,end_ms FROM guide_airings WHERE current=1')
        need(len(feeds) == len(stable[0]['channels']) == 2
             and all(f['enabled'] == 1 for f in feeds), 'native-physical-feeds-invalid')
        need(len(airings) == len(stable[0]['guide_airings']) == 1
             and airings[0]['start_ms'] == int(server.start.timestamp() * 1000)
             and airings[0]['end_ms'] == int(server.end.timestamp() * 1000)
             and airings[0]['start_ms'] > int(time.time() * 1000) + 5 * 3600000,
             'native-future-airing-invalid')
        checks.extend(['canonical-native-publication-receipt',
                       'two-eligible-feeds-one-future-airing',
                       'metadata-only-native-state-and-network'])

        def refusal(name, expected_actor, expected_version, code):
            before = state(host)
            hits = server.counts()
            response = request({'expectedActorUserId': expected_actor,
                                'expectedSourceVersion': expected_version})
            need(response[0] == 409 and decode(response) == {'code': code},
                 name + '-refusal-invalid')
            need(state(host) == before == stable and server.counts() == hits == HITS,
                 name + '-mutated-state-or-network')
            checks.append(name)

        # Explicit probes only after the first delivery has a trusted 200 receipt.
        refusal('original-version-cas', actor, version, 'provider-version-changed')
        wrong = str(uuid.uuid4())
        need(wrong != actor, 'wrong-actor-probe-collision')
        refusal('wrong-expected-actor', wrong, version, 'machine-actor-changed')
    finally:
        login.clear()
        host.request = original
        key = None
        # Each cleanup action runs even if another cleanup action fails.
        try:
            stop(host)
        except Exception:
            cleanup.append('owned-host-stop-unverified')
        if server is not None:
            try:
                if thread is not None and thread.is_alive():
                    server.shutdown()
            except Exception:
                cleanup.append('metadata-shutdown-failed')
            try:
                server.server_close()
            except Exception:
                cleanup.append('metadata-close-failed')
        if thread is not None:
            try:
                if thread.ident is not None:
                    thread.join(timeout=5)
                if thread.is_alive():
                    cleanup.append('metadata-thread-survived')
            except Exception:
                cleanup.append('metadata-thread-cleanup-failed')
        if baseline is not None:
            try:
                assert server is not None
                need(state(host) == (stable if stable is not None else baseline),
                     'final-native-state-changed')
                need(server.counts() == (HITS if stable is not None else dict.fromkeys(HITS, 0)),
                     'final-metadata-network-changed')
            except Exception:
                cleanup.append('final-native-invariants-failed')


def label(error):
    value = str(error)
    return value if isinstance(error, AssertionError) and re.fullmatch(
        '[a-z0-9-]{1,120}', value) else 'fixture-runtime-or-prerequisite-failure'


def main():
    checks, cleanup = [], []
    result = {'passed': False, 'scope': 'private-native-actor-bound-provider-refresh',
              'checkNames': checks, 'count': 0, 'cleanupVerified': False}
    root = host = None
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() ==
             (core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        need(core.SCRATCH.is_dir(), 'private-scratch-missing')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(
            prefix='provider-refresh-http-', dir=core.SCRATCH)), core.SCRATCH)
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
        exercise(host, checks, cleanup)
        result['passed'] = True
    except Exception as error:
        result['failure'] = label(error)
    finally:
        stopped = host is None
        if host is not None:
            try:
                stop(host)
                stopped = True
            except Exception:
                cleanup.append('owned-host-stop-unverified')
            for log in host.logs:
                try:
                    log.close()
                except Exception:
                    cleanup.append('owned-log-close-failed')
        if root is not None and stopped and 'metadata-thread-survived' not in cleanup:
            try:
                need(root.resolve() != core.SCRATCH.resolve(), 'cleanup-root-invalid')
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            except Exception:
                cleanup.append('owned-fixture-cleanup-failed')
        result['cleanupVerified'] = stopped and (root is None or not root.exists()) and not cleanup
        if cleanup:
            result['cleanupFailures'] = sorted(set(cleanup))
        if not result['cleanupVerified']:
            result['passed'] = False
        result['count'] = len(checks)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
