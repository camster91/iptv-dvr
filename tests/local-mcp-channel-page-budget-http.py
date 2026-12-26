"""Private native channel response-budget counterexamples; Windows stdlib.
Explicit private candidate only; no storage approval, media or scheduling.
The 80 KiB native DTO contract does not qualify an SDK response envelope.
"""
from __future__ import annotations
import base64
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
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'channel_budget_fixture', Path(__file__).with_name('local-mcp-recording-intents-http.py'))
assert SPEC is not None and SPEC.loader is not None
recording = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(recording)
fixture, auth, core, base, need = (recording.fixture, recording.auth,
                                   recording.core, recording.base, recording.need)
writes, metadata = recording.writes, recording.metadata
PREFIX = fixture.PREFIX
PAGE_BYTES = 81920
ITEM = {'id', 'name', 'guideKey', 'suggestedGuideKey',
        'guideOverrideState', 'enabled', 'version'}
CHECKS = []


def freeze(value):
    return json.dumps(value, separators=(',', ':'), ensure_ascii=False,
                      allow_nan=False).encode('utf-8')


def safe_failure(error):
    label = str(error)
    if isinstance(error, AssertionError) and label == 'available-memory-must-exceed-3GiB':
        return 'insufficient-available-memory'
    return label if isinstance(error, AssertionError) and re.fullmatch(
        '[a-z0-9-]{1,120}', label) else 'channel-budget-fixture-failed'


def expanded_metadata(server):
    guide_key = 'Ж' * 1024
    names = ['Ω' * 1021 + f'{i:03d}' for i in range(45)]
    # Reuse the fixture's existing future XMLTV timestamps and literal payload.
    # Locate the owned payload rather than assuming its attribute's spelling.
    candidates = []
    for name, value in vars(server).items():
        if isinstance(value, (bytes, str)):
            text = value.decode('utf-8') if isinstance(value, bytes) else value
            if '<programme' in text and 'channel="shared"' in text:
                candidates.append((name, value, text))
    need(len(candidates) == 1, 'private-guide-payload-not-unique')
    attribute, original, text = candidates[0]
    text = text.replace('channel="shared"', 'channel="' + guide_key + '"')
    setattr(server, attribute, text.encode('utf-8') if isinstance(original, bytes) else text)
    server.playlist = ('#EXTM3U\n' + ''.join(
        '#EXTINF:-1 tvg-id="' + guide_key + '",' + name + '\n'
        + server.base + f'/stream/feed-{i}\n'
        for i, name in enumerate(names))).encode('utf-8')
    need(all(len(n.encode('utf-16-le')) == 2048 and len(n.encode('utf-8')) < 4096
             for n in names), 'private-legal-name-length-invalid')
    return names, guide_key


def validate_item(item, oracle):
    need(isinstance(item, dict) and set(item) == ITEM
         and isinstance(item['id'], str) and item['id'] in oracle,
         'channel-budget-item-shape-invalid')
    row = oracle[item['id']]
    need(item == {'id': row['id'], 'name': row['name'],
                  'guideKey': row['guide_key'],
                  'suggestedGuideKey': row['suggested_guide_key'],
                  'guideOverrideState': row['guide_override_state'],
                  'enabled': bool(row['enabled']), 'version': row['version']}
         and type(item['enabled']) is bool and type(item['version']) is int,
         'channel-budget-native-literal-mismatch')


def legal_pages(host, request, target, rows, source, source_version):
    oracle = {r['id']: r for r in rows}
    expected = [r['id'] for r in rows]
    seen, cursors, cursor = [], set(), None
    for unused in range(46):
        response = request('GET', target(limit=40, **({'cursor': cursor} if cursor else {})))
        # request() verifies the MAC before status, body or byte interpretation.
        need(response[0] == 200 and 0 < len(response[2]) <= PAGE_BYTES,
             'machine-channel-page-byte-budget')
        page = recording.decode(response)
        need(isinstance(page, dict)
             and set(page) == {'sourceId', 'sourceVersion', 'items', 'nextCursor'}
             and page['sourceId'] == source
             and type(page['sourceVersion']) is int
             and page['sourceVersion'] == source_version
             and isinstance(page['items'], list) and 1 <= len(page['items']) <= 40,
             'channel-budget-page-shape-invalid')
        ids = []
        for item in page['items']:
            validate_item(item, oracle)
            ids.append(item['id'])
        need(ids == expected[len(seen):len(seen) + len(ids)],
             'channel-budget-binary-order-invalid')
        seen.extend(ids)
        cursor = page['nextCursor']
        if cursor is None:
            break
        need(isinstance(cursor, str) and 0 < len(cursor) <= 4096
             and re.fullmatch('[A-Za-z0-9_-]+', cursor) is not None
             and cursor not in cursors, 'channel-budget-cursor-invalid')
        cursors.add(cursor)
        # White-box oracle only: subsequent requests always reuse the exact token.
        try:
            native_cursor = json.loads(base64.urlsafe_b64decode(
                cursor + '=' * (-len(cursor) % 4)))
        except Exception:
            raise AssertionError('channel-budget-cursor-invalid') from None
        need(isinstance(native_cursor, dict) and native_cursor.get('after') == ids[-1]
             and len(seen) < 45, 'channel-budget-cursor-not-last-emitted')
    need(cursor is None and seen == expected and len(set(seen)) == 45
         and len(cursors) > 0, 'channel-budget-physical-coverage-invalid')
    CHECKS.append('legal-encoded-expansion-bounded-pages')


def install_legacy(host, rows, actor):
    feed = rows[0]
    guide = 'Ω' * 50000
    before, files = writes.database(host), fixture.inventory(host)
    # Actual browser API permits UTF-8 within its 256KiB request limit; the
    # generic fixture helper's ensure_ascii=True would inflate this legal input.
    from urllib.request import Request
    raw = freeze({'enabled': False, 'guideKey': guide})
    req = Request(host.origin + '/api/v1/channels/' + feed['id'], data=raw,
                  method='PATCH', headers={'Origin': host.origin,
                  'X-DVR-CSRF': host.token, 'Content-Type': 'application/json'})
    with host.opener.open(req, timeout=20) as response:
        need(response.status == 200, 'legacy-large-mapping-not-installed')
        raw_reply = response.read(1048577)
        need(len(raw_reply) <= 1048576, 'legacy-large-response-too-big')
        reply = json.loads(raw_reply)
    native = host.rows('SELECT id,name,guide_key,suggested_guide_key,guide_override_state,'
                       'enabled,version FROM channels WHERE id=?', (feed['id'],))[0]
    need(isinstance(reply, dict) and reply == native
         and native['guide_key'] == guide and native['enabled'] == 0
         and native['version'] == feed['version'] + 1
         and native['guide_override_state'] == 'manual',
         'legacy-large-mapping-not-installed')
    after = writes.database(host)
    changes = [('channels', feed['id'], {'version': native['version'],
                'guide_key': guide, 'guide_override_state': 'manual'})]
    sessions = []
    for old in before['sessions']:
        current = writes.row(after, 'sessions', old['id'])
        if old != current:
            need({k for k in old if old[k] != current[k]} == {'idle_expires_ms'}
                 and current['user_id'] == actor and current['revoked_ms'] is None
                 and old['idle_expires_ms'] <= current['idle_expires_ms']
                 <= current['absolute_expires_ms'], 'legacy-session-idle-change-invalid')
            sessions.append(('sessions', current['id'],
                             {'idle_expires_ms': current['idle_expires_ms']}))
    need(len(sessions) <= 1, 'legacy-session-idle-change-invalid')
    writes.assert_delta(before, after, changes + sessions)
    need(fixture.inventory(host) == files, 'legacy-mapping-created-files')
    CHECKS.append('legacy-large-mapping-native-ui-install')


def exercise(host, expanded):
    login = {}
    original = host.request
    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup':
            login.update(username=args[0]['username'], password=args[0]['password'])
        return original(method, path, *args, **kwargs)
    host.request = capture
    try:
        base.exercise(host)
    finally:
        host.request = original
    need(set(login) == {'username', 'password'}, 'private-login-unavailable')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    need(len(key) == 32, 'native-key-size-invalid')
    users = host.rows('SELECT id FROM users')
    need(len(users) == 1, 'private-actor-not-unique')
    actor = users[0]['id']
    server = metadata.Metadata()
    thread = None
    hits = secrets = None
    try:
        names, guide = expanded_metadata(server) if expanded else (None, None)
        thread = threading.Thread(target=server.serve_forever,
                                  kwargs={'poll_interval': .1}, daemon=True)
        thread.start()
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        core.memory_guard()
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        login.clear()
        source = host.request('POST', '/sources', {
            'name': 'Owned channel budget fixture', 'enabled': True,
            'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})['id']
        client = auth.Client(host.origin)
        csrf = client.send('GET', '/api/v1/csrf')
        need(csrf[0] == 200, 'anonymous-csrf-not-200')
        client.csrf = auth.object_body(csrf).get('csrfToken')
        need(isinstance(client.csrf, str) and len(client.csrf) >= 32
             and any(c.name == 'dvr_csrf' and c.value == client.csrf for c in client.jar),
             'anonymous-csrf-cookie-missing')
        def request(method, target, raw=b''):
            proof = auth.request_proof(key, method, target, raw)
            response = client.rawsend(method, target, raw, proof)
            auth.verify_response(response, key, proof)
            return response
        version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        response = request('POST', '/api/local-mcp/v1/control/providers/' + source + '/refresh',
                           freeze({'expectedActorUserId': actor, 'expectedSourceVersion': version}))
        need(response[0] == 200, 'private-metadata-import-failed')
        recording.decode(response)
        hits = server.counts()
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'private-metadata-network-invalid')
        secrets = auth.secret_files(host.state)
        rows = host.rows('SELECT * FROM channels WHERE source_id=? ORDER BY id COLLATE BINARY',
                         (source,))
        need(len(rows) == (45 if expanded else 2)
             and len({r['id'] for r in rows}) == len(rows)
             and all(r['enabled'] == 0 and r['version'] == 1 for r in rows),
             'physical-feed-import-invalid')
        airings = host.rows('SELECT start_ms FROM guide_airings WHERE current=1')
        need(bool(airings) and all(r['start_ms'] > int(time.time() * 1000) + 5 * 3600000
                                   for r in airings), 'private-guide-not-safely-future')
        source_version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        def target(**values):
            return PREFIX + 'channels?' + urlencode(
                {'expectedActorUserId': actor, 'sourceId': source, **values})
        if expanded:
            assert names is not None
            need(sorted(r['name'] for r in rows) == sorted(names)
                 and all(r['guide_key'] == guide and r['suggested_guide_key'] == guide
                         for r in rows), 'legal-metadata-native-literal-mismatch')
        else:
            install_legacy(host, rows, actor)
        before, files = writes.database(host), fixture.inventory(host)
        try:
            if expanded:
                legal_pages(host, request, target, rows, source, source_version)
            else:
                response = request('GET', target(limit=1))
                need(response[0] == 422 and 0 < len(response[2]) <= PAGE_BYTES,
                     'machine-channel-item-too-large-refusal')
                need(recording.decode(response) == {'code': 'machine-channel-item-too-large'},
                     'machine-channel-item-too-large-refusal')
                CHECKS.append('legacy-oversized-item-signed-finite-refusal')
        finally:
            need(writes.database(host) == before, 'channel-budget-read-mutated-database')
            need(fixture.inventory(host) == files, 'channel-budget-read-created-files')
        need(not any(c.name == 'dvr_session' for c in client.jar), 'machine-created-session')
    finally:
        login.clear()
        core.stop(host.p)
        need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
        if thread is not None:
            server.shutdown()
        server.server_close()
        if thread is not None:
            thread.join(timeout=5)
            need(not thread.is_alive(), 'metadata-thread-survived')
        counts = server.counts()
        need(counts['stream'] == counts['other'] == 0, 'channel-budget-unexpected-fetch')
        if hits is not None:
            need(counts == hits, 'channel-budget-refetched-provider')
        need(credential.read_bytes() == encrypted, 'machine-credential-changed')
        if secrets is not None:
            need(auth.secret_files(host.state) == secrets, 'channel-budget-changed-secrets')
        need(not host.media.exists(), 'channel-budget-created-storage-root')
        for table in ('jobs', 'recordings', 'ingest_leases'):
            need(host.rows('SELECT COUNT(*) n FROM ' + table)[0]['n'] == 0,
                 'channel-budget-created-producer')
        key = None


def run_case(artifact, expanded):
    result = {'case': 'legal-encoded-expansion' if expanded else 'legacy-oversized-mapping',
              'passed': False, 'cleanupVerified': False}
    root = host = None
    try:
        core.memory_guard()
        root = core.beneath(Path(tempfile.mkdtemp(prefix='channel-budget-', dir=core.SCRATCH)),
                            core.SCRATCH)
        env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_TEST_FAKE_SECRET_STORE='false',
                   DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host, expanded)
        result['passed'] = True
    except Exception as error:
        result['failure'] = safe_failure(error)
    finally:
        try:
            if host is not None:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                need(root.resolve() != core.SCRATCH.resolve(), 'cleanup-root-invalid')
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
    return result


def main():
    result = {'passed': False, 'cases': [], 'checkNames': CHECKS, 'count': 0}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (core.REPO / sys.argv[1]).resolve()
        need(artifact.is_relative_to(core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        # Independent roots and outcomes: the first counterexample cannot hide the second.
        result['cases'] = [run_case(artifact, True), run_case(artifact, False)]
        result['passed'] = all(c['passed'] and c['cleanupVerified'] for c in result['cases'])
    except Exception as error:
        result['failure'] = safe_failure(error)
    result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
