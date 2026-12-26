"""Private physical-feed catalogue/control HTTP tracer; Windows stdlib.
Run explicitly with a private candidate artifact argument. No storage approval,
media access, recording, production configuration or operational retries.
"""
from __future__ import annotations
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
import uuid
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'channel_recording_fixture', Path(__file__).with_name('local-mcp-recording-intents-http.py'))
assert SPEC is not None and SPEC.loader is not None
recording = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(recording)
fixture, auth, core, base, need = (recording.fixture, recording.auth,
                                   recording.core, recording.base, recording.need)
writes, metadata = recording.writes, recording.metadata
decode = recording.decode

def freeze(value):
    return json.dumps(value, separators=(',', ':'), ensure_ascii=False, allow_nan=False).encode('utf-8')

def problem(dto, status, code):
    need(dto == {'code': code}, 'channel-problem-shape-invalid')
PREFIX = fixture.PREFIX
CHECKS = []
ITEM = {'id', 'name', 'guideKey', 'suggestedGuideKey', 'guideOverrideState', 'enabled', 'version'}
RECEIPT = {'feedId', 'feedVersion', 'sourceId', 'sourceVersion', 'enabled',
           'guideKey', 'guideOverrideState'}


def clip(text):
    return text.encode('utf-8')[:4096].decode('utf-8', errors='ignore')


def exercise(host):
    login = {}
    original_request = host.request
    def setup_request(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup':
            value = args[0]
            login.update(username=value['username'], password=value['password'])
        return original_request(method, path, *args, **kwargs)
    host.request = setup_request
    try:
        base.exercise(host)
    finally:
        host.request = original_request
    need(set(login) == {'username', 'password'}, 'private-login-unavailable')
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    actor = host.rows('SELECT id FROM users')[0]['id']
    server = metadata.Metadata()
    # Distinct physical URLs, including feeds with no XMLTV assignment.
    server.playlist = ('#EXTM3U\n' + ''.join(
        '#EXTINF:-1 tvg-id="' + ('' if i % 11 == 0 else 'shared') + '",'
        + ('Fixture long ' + 'é' * 1000 if i == 44 else f'Fixture {i:02d}')
        + '\n' + server.base + f'/stream/feed-{i}\n' for i in range(45))).encode('utf-8')
    thread = threading.Thread(target=server.serve_forever,
                              kwargs={'poll_interval': .1}, daemon=True)
    thread.start()
    hits = secrets_before = None
    try:
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        core.memory_guard()
        host.start()
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        login.clear()
        source = host.request('POST', '/sources', {
            'name': 'Owned channel fixture', 'enabled': True,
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
        if response[0] != 200:
            safe = decode(response).get('code')
            allowed = {'playlist-metadata-limit', 'playlist-metadata-invalid',
                       'guide-metadata-limit', 'source-http-rejected',
                       'source-configuration-invalid', 'import-failed'}
            raise AssertionError('private-metadata-' + safe if safe in allowed
                                 else 'private-metadata-import-failed')
        hits = server.counts()
        need(hits == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0},
             'private-metadata-network-invalid')
        secrets_before = auth.secret_files(host.state)
        rows = host.rows('SELECT * FROM channels WHERE source_id=? ORDER BY id COLLATE BINARY',
                         (source,))
        need(len(rows) == 45 and all(r['enabled'] == 1 and r['version'] == 1 for r in rows),
             'physical-feed-import-invalid')
        need(any(not r['guide_key'] for r in rows)
             and any(r['guide_key'] == 'shared' for r in rows), 'unmapped-coverage-missing')
        source_version = host.rows('SELECT version FROM sources WHERE id=?', (source,))[0]['version']
        expected_ids = [r['id'] for r in rows]
        by_id = {r['id']: r for r in rows}
        need(len(by_id) == 45, 'physical-feed-identities-not-unique')
        need(not host.media.exists(), 'import-created-storage-root')

        def target(**overrides):
            values = {'expectedActorUserId': actor, 'sourceId': source}
            values.update(overrides)
            return PREFIX + 'channels?' + urlencode(values)

        def unchanged(label, method, path, raw=b'', status=200, code=None):
            before, files = writes.database(host), fixture.inventory(host)
            try:
                response = request(method, path, raw)
                if label == 'first-catalogue' and response[0] == 404:
                    problem(decode(response), 404, 'machine-route-not-found')
                    need(False, 'machine-channel-catalogue-missing')
                need(response[0] == status, 'channel-http-status-invalid')
                dto = decode(response)
                if code is not None:
                    problem(dto, status, code)
                CHECKS.append(label)
                return dto
            finally:
                need(writes.database(host) == before, 'channel-read-or-refusal-mutated-database')
                need(fixture.inventory(host) == files, 'channel-read-or-refusal-created-files')

        def validate_page(dto, limit, oracle):
            need(set(dto) == {'sourceId', 'sourceVersion', 'items', 'nextCursor'}
                 and dto['sourceId'] == source and type(dto['sourceVersion']) is int
                 and dto['sourceVersion'] == source_version
                 and isinstance(dto['items'], list) and len(dto['items']) <= limit,
                 'channel-page-shape-invalid')
            cursor = dto['nextCursor']
            need(cursor is None or isinstance(cursor, str) and 0 < len(cursor) <= 4096,
                 'channel-cursor-shape-invalid')
            for item in dto['items']:
                need(isinstance(item, dict) and set(item) == ITEM
                     and isinstance(item['id'], str) and item['id'] in oracle,
                     'channel-item-shape-invalid')
                row = oracle[item['id']]
                need(item == {'id': row['id'], 'name': clip(row['name']),
                     'guideKey': row['guide_key'], 'suggestedGuideKey': row['suggested_guide_key'],
                     'guideOverrideState': row['guide_override_state'],
                     'enabled': bool(row['enabled']), 'version': row['version']}
                     and type(item['enabled']) is bool and type(item['version']) is int
                     and item['version'] > 0 and item['guideOverrideState'] in
                     {'provider', 'manual', 'cleared'}, 'channel-item-native-mismatch')
                need(server.base not in json.dumps(item) and 'db:' not in json.dumps(item),
                     'channel-private-value-disclosed')

        first = unchanged('first-catalogue', 'GET', target(limit=10))
        validate_page(first, 10, by_id)
        saved_cursor = first['nextCursor']
        need(saved_cursor is not None, 'catalogue-pagination-missing')
        seen, cursors, page = [], set(), first
        while True:
            validate_page(page, 10, by_id)
            seen.extend(item['id'] for item in page['items'])
            cursor = page['nextCursor']
            if cursor is None:
                break
            need(cursor not in cursors and len(cursors) < 5, 'catalogue-pagination-loop')
            cursors.add(cursor)
            page = unchanged('catalogue-page', 'GET', target(limit=10, cursor=cursor))
        need(seen == expected_ids and len(set(seen)) == 45, 'catalogue-physical-coverage-invalid')
        default = unchanged('default-limit', 'GET', target())
        validate_page(default, 20, by_id)
        need(len(default['items']) == 20 and default['nextCursor'] is not None,
             'catalogue-default-limit-invalid')
        search = 'fixture 0'
        oracle_ids = [r['id'] for r in rows if search.casefold() in r['name'].casefold()]
        found = unchanged('ascii-search', 'GET', target(search=search, limit=40))
        validate_page(found, 40, by_id)
        need([r['id'] for r in found['items']] == oracle_ids and found['nextCursor'] is None,
             'catalogue-ascii-search-invalid')
        unicode_search = 'É'
        unicode_ids = [r['id'] for r in rows if unicode_search.casefold() in r['name'].casefold()]
        unicode_page = unchanged('unicode-search', 'GET', target(search=unicode_search, limit=40))
        validate_page(unicode_page, 40, by_id)
        need([item['id'] for item in unicode_page['items']] == unicode_ids
             and unicode_page['nextCursor'] is None, 'channel-unicode-search-fidelity')
        wrong = uuid.uuid4().hex
        need(wrong not in {actor, source, *expected_ids}, 'private-unknown-id-collision')
        unchanged('cursor-other-search', 'GET', target(search='Fixture', cursor=saved_cursor),
                  status=409, code='machine-control-cursor-stale')
        unchanged('cursor-other-source', 'GET', target(sourceId=wrong, cursor=saved_cursor),
                  status=409, code='machine-control-cursor-stale')
        unchanged('wrong-actor-read', 'GET', target(expectedActorUserId=wrong),
                  status=409, code='machine-actor-changed')
        for suffix in ('&limit=10', '&extra=1', '&%73ourceId=' + source):
            unchanged('strict-query', 'GET', target(limit=10) + suffix,
                      status=422, code='machine-control-query-invalid')
        for values in ({'limit': 0}, {'limit': 41}, {'limit': '1.0'},
                       {'search': 'x' * 121}, {'cursor': 'x' * 4097}):
            unchanged('query-bounds', 'GET', target(**values),
                      status=422, code='machine-control-query-invalid')
        for missing in ('expectedActorUserId', 'sourceId'):
            values = {'expectedActorUserId': actor, 'sourceId': source}
            del values[missing]
            unchanged('missing-query-' + missing.lower(), 'GET',
                      PREFIX + 'channels?' + urlencode(values), status=422,
                      code='machine-control-query-invalid')

        feed = rows[0]
        path = PREFIX + 'channels/' + feed['id']
        command = {'expectedActorUserId': actor, 'expectedFeedVersion': 1,
                   'expectedSourceId': source, 'expectedSourceVersion': source_version,
                   'enabled': False, 'guideAction': 'preserve', 'guideKey': None}

        def commit(label, value, version, enabled, guide, state):
            before, files = writes.database(host), fixture.inventory(host)
            response = request('POST', path, freeze(value))
            need(response[0] == 200, 'channel-command-not-successful')
            dto = decode(response)
            need(set(dto) == RECEIPT and dto == {
                'feedId': feed['id'], 'feedVersion': version, 'sourceId': source,
                'sourceVersion': source_version, 'enabled': enabled, 'guideKey': guide,
                'guideOverrideState': state} and type(dto['enabled']) is bool
                and type(dto['feedVersion']) is int and type(dto['sourceVersion']) is int,
                'channel-receipt-invalid')
            writes.assert_delta(before, writes.database(host), [('channels', feed['id'], {
                'version': version, 'enabled': int(enabled), 'guide_key': guide,
                'guide_override_state': state})])
            need(fixture.inventory(host) == files, 'channel-command-created-files')
            CHECKS.append(label)

        commit('explicit-disable-preserve', command, 2, False,
               feed['guide_key'], feed['guide_override_state'])
        unchanged('fresh-nonce-stale-feed', 'POST', path, freeze(command), 409,
                  'channel-version-changed')
        unchanged('write-invalidates-cursor', 'GET', target(limit=10, cursor=saved_cursor),
                  status=409, code='machine-control-cursor-stale')
        command.update(expectedFeedVersion=2, guideAction='set', guideKey='Schéma guide', enabled=True)
        commit('explicit-map', command, 3, True, 'Schéma guide', 'manual')
        command.update(expectedFeedVersion=3, guideAction='clear', guideKey=None)
        commit('explicit-clear', command, 4, True, None, 'cleared')
        command.update(expectedFeedVersion=4, guideAction='preserve', enabled=False)
        commit('disable-preserves-cleared', command, 5, False, None, 'cleared')
        command['expectedFeedVersion'] = 5
        for field, value, code in (
            ('expectedActorUserId', wrong, 'machine-actor-changed'),
            ('expectedSourceId', wrong, 'channel-source-changed'),
            ('expectedSourceVersion', source_version + 1, 'provider-version-changed'),
            ('expectedFeedVersion', 6, 'channel-version-changed')):
            unchanged('precondition-' + field.lower(), 'POST', path,
                      freeze(dict(command, **{field: value})), 409, code)
        unchanged('missing-feed', 'POST', PREFIX + 'channels/' + wrong, freeze(command),
                  404, 'channel-not-found')
        for field in command:
            invalid = dict(command)
            del invalid[field]
            unchanged('missing-body-' + field.lower(), 'POST', path, freeze(invalid),
                      422, 'machine-control-body-invalid')
        for field, value in (('enabled', 1), ('enabled', None),
                             ('expectedFeedVersion', True), ('expectedFeedVersion', 5.0),
                             ('expectedSourceVersion', 0), ('expectedSourceVersion', '2'),
                             ('guideAction', 'unknown'), ('guideAction', None),
                             ('guideKey', 'shared')):
            unchanged('strict-body-type', 'POST', path,
                      freeze(dict(command, **{field: value})), 422, 'machine-control-body-invalid')
        for action, guide in (('set', None), ('set', ''), ('clear', 'shared'),
                              ('set', 'bad\u0000key')):
            unchanged('guide-action-conflict', 'POST', path,
                      freeze(dict(command, guideAction=action, guideKey=guide)),
                      422, 'machine-control-body-invalid')
        unchanged('unknown-body-field', 'POST', path, freeze(dict(command, extra=True)),
                  422, 'machine-control-body-invalid')
        unchanged('duplicate-body-field', 'POST', path,
                  freeze(command)[:-1] + b',"enabled":false}', 422, 'machine-control-body-invalid')
        escaped = PREFIX + 'channels/%' + format(ord(feed['id'][0]), '02X') + feed['id'][1:]
        unchanged('escaped-feed-alias', 'POST', escaped, freeze(command),
                  422, 'machine-control-target-invalid')
        unchanged('post-query', 'POST', path + '?extra=1', freeze(command),
                  422, 'machine-control-target-invalid')
        recording.mutate(host, 'UPDATE users SET auth_version=2 WHERE id=? AND auth_version=1', (actor,))
        try:
            unchanged('revoked-catalogue', 'GET', target(), status=403, code='machine-actor-revoked')
            unchanged('revoked-command', 'POST', path, freeze(command), 403, 'machine-actor-revoked')
        finally:
            recording.mutate(host, 'UPDATE users SET auth_version=1 WHERE id=? AND auth_version=2', (actor,))
        # Real logged-in browser path retains the established dictionary DTO.
        before = writes.database(host)
        legacy = host.request('PATCH', '/channels/' + feed['id'], {'enabled': False})
        native = host.rows('SELECT id,name,guide_key,suggested_guide_key,guide_override_state,enabled,version '
                           'FROM channels WHERE id=?', (feed['id'],))[0]
        need(set(legacy) == set(native) and legacy == native and native['version'] == 6
             and native['guide_key'] is None and native['guide_override_state'] == 'cleared',
             'legacy-channel-dto-or-policy-changed')
        after_legacy = writes.database(host)
        changes = [('channels', feed['id'], {'version': 6})]
        session_changes = []
        for old_session in before['sessions']:
            current = writes.row(after_legacy, 'sessions', old_session['id'])
            if current != old_session:
                need({name for name in old_session if old_session[name] != current[name]}
                     == {'idle_expires_ms'} and current['user_id'] == actor
                     and current['revoked_ms'] is None
                     and old_session['idle_expires_ms'] <= current['idle_expires_ms']
                     <= current['absolute_expires_ms'], 'legacy-session-idle-change-invalid')
                session_changes.append(('sessions', current['id'],
                                        {'idle_expires_ms': current['idle_expires_ms']}))
        need(len(session_changes) <= 1, 'legacy-session-idle-change-invalid')
        writes.assert_delta(before, after_legacy, changes + session_changes)
        CHECKS.append('browser-legacy-patch')
        before, files = writes.database(host), fixture.inventory(host)
        legacy_path = '/api/v1/channels/' + feed['id']
        raw = freeze({'enabled': False})
        proof = auth.request_proof(key, 'PATCH', legacy_path, raw)
        response = client.rawsend('PATCH', legacy_path, raw, proof)
        need(response[0] == 401, 'machine-key-authenticated-legacy-channel')
        need(writes.database(host) == before and fixture.inventory(host) == files,
             'legacy-refusal-mutated-state')
        CHECKS.append('anonymous-legacy-refused')
        need(not any(c.name == 'dvr_session' for c in client.jar), 'machine-created-session')
    finally:
        login.clear()
        core.stop(host.p)
        need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)
        need(not thread.is_alive(), 'metadata-thread-survived')
        need(server.counts()['stream'] == server.counts()['other'] == 0, 'channel-tracer-opened-stream')
        if hits is not None:
            need(server.counts() == hits, 'channel-control-refetched-provider')
        need(credential.read_bytes() == encrypted, 'machine-credential-changed')
        if secrets_before is not None:
            need(auth.secret_files(host.state) == secrets_before, 'channel-control-changed-secrets')
        need(not host.media.exists(), 'channel-control-created-storage-root')
        for table in ('jobs', 'recordings', 'ingest_leases'):
            need(host.rows('SELECT COUNT(*) n FROM ' + table)[0]['n'] == 0,
                 'channel-control-created-producer')
        key = None


def main():
    result = {'passed': False, 'count': 0, 'checkNames': CHECKS, 'cleanupVerified': False}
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
        root = core.beneath(Path(tempfile.mkdtemp(prefix='channel-machine-', dir=core.SCRATCH)), core.SCRATCH)
        env = {k: v for k, v in core.child_env().items() if not k.lower().startswith('dvr')}
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
                   Dvr__LocalMcpEnabled='true', DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        if isinstance(error, AssertionError) and label == 'available-memory-must-exceed-3GiB':
            result['failure'] = 'insufficient-available-memory'
        else:
            result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
                '[a-z0-9-]{1,120}', label) else 'channel-machine-fixture-failed'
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
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
