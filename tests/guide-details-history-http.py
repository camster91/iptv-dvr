"""Private native HTTP history regression proposal; parent owns execution.

Uses genuine UI provisioning, signed actor-bound refreshes and SDK client reads.
Client.call coverage is transport/read fidelity, not MCP output-schema or stdio
acceptance. SQLite ABORT tests rollback after clearing, not lost COMMIT ack.
"""
from __future__ import annotations

from datetime import timedelta
import importlib.util
import json
import os
from pathlib import Path
import re
import sys
import time
import urllib.parse
import uuid


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


g = load('guide_history_guards', Path(__file__).with_name(
    'local-mcp-provider-refresh-guards-http.py'))
DETAIL_MAP = {
    'subtitle': 'subtitle', 'description': 'description',
    'season_number': 'seasonNumber', 'episode_number': 'episodeNumber',
    'original_air_date': 'originalAirDate', 'is_new': 'isNew',
    'is_repeat': 'isRepeat',
}
TITLE = "Anna's Inn"


def identifier(value):
    g.need(isinstance(value, str) and
           re.fullmatch('[A-Za-z0-9_-]{1,128}', value) is not None,
           'history-id-invalid')
    return value


def indexed(rows):
    result = {identifier(row['id']): dict(row) for row in rows}
    g.need(len(result) == len(rows), 'history-duplicate-ids')
    return result


def without(row, *fields):
    return {key: value for key, value in row.items() if key not in fields}


def provider_state(host, source):
    # Every column is retained; joins use the actual source-scoped guide key.
    queries = {
        'sources': 'SELECT * FROM sources WHERE id=? ORDER BY id',
        'channels': 'SELECT * FROM channels WHERE source_id=? ORDER BY id',
        'source_guides': 'SELECT * FROM source_guides WHERE source_id=? ORDER BY id',
        'guide_airings': (
            'SELECT a.* FROM guide_airings a JOIN source_guides g '
            'ON g.id=a.guide_id WHERE g.source_id=? ORDER BY a.id'),
        'programmes': (
            'SELECT p.* FROM programmes p JOIN channels c ON c.id=p.channel_id '
            'WHERE c.source_id=? ORDER BY p.id'),
        'feed_presentations': (
            'SELECT * FROM feed_presentations WHERE source_id=? ORDER BY id'),
        'feed_identity_aliases': (
            'SELECT * FROM feed_identity_aliases WHERE source_id=? '
            'ORDER BY identity_kind,identity_digest'),
        'stream_secrets': (
            'SELECT * FROM stream_secrets WHERE reference IN '
            '(SELECT stream_ref FROM channels WHERE source_id=?) '
            'ORDER BY reference'),
    }
    return {name: host.rows(sql, (source,)) for name, sql in queries.items()}


def qualify(host, server, case, checks, work):
    login = {}
    original = host.request

    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/setup' and args:
            login.update(username=args[0]['username'], password=args[0]['password'])
        return original(method, path, *args, **kwargs)

    # setup creates only A. Capture its real temporary setup credentials so B
    # can be provisioned directly through the authenticated POST /sources route.
    try:
        host.request = capture
        try:
            actor, source_a, key, machine, probe = g.setup(host, server, True)
        finally:
            host.request = original
        identifier(source_a)
        g.need(set(login) == {'username', 'password'},
               'history-setup-login-unavailable')
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
        try:
            source_b = identifier(host.request('POST', '/sources', {
                'name': 'Owned history provider B', 'enabled': True,
                'playlistUrl': server.urls[0], 'epgUrl': server.urls[1],
            }).get('id'))
        finally:
            host.request('DELETE', '/session')
    finally:
        login.clear()
        host.request = original
    g.need(source_a != source_b and len(host.rows('SELECT id FROM sources')) == 2
           and server.counts() == g.ZERO, 'history-provider-provisioning-invalid')
    checks.append('history-two-authenticated-ui-providers')

    client_module = load('guide_history_sdk_client',
                         g.core.REPO / 'tools/dvr-mcp/client.py')
    sdk = client_module.Client(host.origin, str(host.state), scope='full')
    start = server.start
    g.need(int(start.timestamp() * 1000) > int(time.time() * 1000) + 18000000,
           'history-fixture-not-future')
    starts = [start + timedelta(minutes=30 * index) for index in range(3)]
    values = {
        'search': TITLE, 'limit': 10,
        'fromUtcMs': int((start - timedelta(hours=1)).timestamp() * 1000),
        'toUtcMs': int((starts[-1] + timedelta(hours=1)).timestamp() * 1000),
    }
    sdk_values = {
        'search': TITLE, 'limit': 10,
        'from_utc_ms': values['fromUtcMs'], 'to_utc_ms': values['toUtcMs'],
    }

    def programme(index, provider):
        when = starts[index]
        extra = ''
        if index != 2:
            extra = (
                '<sub-title> ' + provider + ' episode ' + str(index + 1)
                + ' </sub-title><desc> ' + provider
                + ' first line.\nSecond line. </desc>'
                '<episode-num system="xmltv_ns">0.' + str(index) + '.</episode-num>'
                '<date>20201005</date>'
                + ('<new/>' if index == 0 else '<previously-shown/>'))
        return (
            f'<programme channel="shared" start="{when:%Y%m%d%H%M%S} +0000" '
            f'stop="{when + timedelta(minutes=30):%Y%m%d%H%M%S} +0000">'
            '<title>' + TITLE + '</title><category>Series</category>'
            + extra + '</programme>')

    # Exact element bytes for the included A row are reused in every import.
    elements_a = tuple(programme(i, 'A') for i in range(3))
    elements_b = tuple(programme(i, 'B') for i in range(3))
    initial_a = ('<tv>' + ''.join(elements_a) + '</tv>').encode('utf-8')
    initial_b = ('<tv>' + ''.join(elements_b) + '</tv>').encode('utf-8')
    refresh_a = ('<tv>' + ''.join(elements_a[1:]) + '</tv>').encode('utf-8')
    playlist = bytes(server.playlist)

    def source_row(source):
        rows = host.rows('SELECT * FROM sources WHERE id=?', (source,))
        g.need(len(rows) == 1, 'history-source-missing')
        return rows[0]

    def refresh(source, guide):
        previous = source_row(source)
        hits = server.counts()
        server.playlist, server.guide = playlist, guide
        response = g.send(machine, key, g.envelope(
            actor, source, key, previous['version']))
        receipt = g.support.decode(response)
        g.need(response[0] == 200 and isinstance(receipt, dict)
               and set(receipt) == {'sourceId', 'version', 'lastImportMs', 'metadataOnly'}
               and receipt['sourceId'] == source
               and type(receipt['version']) is int
               and receipt['version'] == previous['version'] + 1
               and type(receipt['lastImportMs']) is int
               and receipt['lastImportMs'] > 0 and receipt['metadataOnly'] is True,
               'history-refresh-receipt-invalid')
        published = source_row(source)
        g.need(published['version'] == receipt['version']
               and published['last_import_ms'] == receipt['lastImportMs']
               and published['catalog_generation'] == previous['catalog_generation'] + 1
               and published['last_import_error'] is None
               and without(published, 'version', 'last_import_ms', 'catalog_generation')
               == without(previous, 'version', 'last_import_ms', 'catalog_generation'),
               'history-source-publication-invalid')
        g.need(server.counts() == dict(hits, playlist=hits['playlist'] + 1,
                                      guide=hits['guide'] + 1)
               and server.counts()['stream'] == server.counts()['other'] == 0,
               'history-refresh-network-invalid')
        return published

    def page(path):
        target = path + '?' + urllib.parse.urlencode(values)
        proof = g.auth.request_proof(key, 'GET', target, b'')
        response = g.auth.Client.rawsend(machine, 'GET', target, b'', proof)
        g.auth.verify_response(response, key, proof)
        body = g.support.decode(response)
        g.need(response[0] == 200 and isinstance(body, dict)
               and isinstance(body.get('items'), list)
               and body.get('nextCursor') is None
               and not any(c.name == 'dvr_session' for c in machine.jar),
               'history-signed-page-invalid')
        return body

    def reads(expected_count):
        before, hits = g.snapshot(host), server.counts()
        groups = page('/api/local-mcp/v1/find')
        g.need(len(groups['items']) == 1
               and groups['items'][0]['title'] == TITLE
               and groups['items'][0]['category'] == 'tv'
               and type(groups['items'][0]['airingCount']) is int
               and groups['items'][0]['airingCount'] == expected_count,
               'history-logical-airing-count-invalid')
        group_id = identifier(groups['items'][0]['id'])
        airings = page('/api/local-mcp/v1/find/groups/' + group_id + '/airings')
        # Use the supplied SDK transport directly with its actual constructor
        # and call API. This does not validate an MCP SDK output schema.
        sdk_groups = sdk.call('find_shows', dict(sdk_values))
        sdk_airings = sdk.call('list_airings', dict(sdk_values, group_id=group_id))
        g.need(sdk_groups == groups and sdk_airings == airings,
               'history-sdk-read-fidelity-invalid')
        rows = host.rows(
            'SELECT a.*,s.name AS source_name FROM guide_airings a '
            'JOIN source_guides g ON g.id=a.guide_id '
            'JOIN sources s ON s.id=g.source_id WHERE a.current=1 '
            'ORDER BY a.start_ms,a.id')
        items = airings['items']
        g.need(len(items) == len(rows) == expected_count,
               'history-current-read-count-invalid')
        for item, row in zip(items, rows):
            expected = {
                'id': row['id'], 'title': row['title'],
                'startUtcMs': row['start_ms'], 'endUtcMs': row['end_ms'],
                'episodeIdentityVerified': row['identity'] == 'verified',
                'feedCount': 2, 'sourceName': row['source_name'],
            }
            for native, wire in DETAIL_MAP.items():
                value = row[native]
                if native in ('is_new', 'is_repeat') and value is not None:
                    value = value == 1
                if native == 'description' and value is not None:
                    value = value[:500]
                expected[wire] = value
            g.need(item == expected, 'history-native-read-details-invalid')
            g.need(type(item['feedCount']) is int
                   and type(item['episodeIdentityVerified']) is bool
                   and type(item['startUtcMs']) is int
                   and type(item['endUtcMs']) is int,
                   'history-read-scalar-types-invalid')
            for field in ('seasonNumber', 'episodeNumber'):
                g.need(item[field] is None or type(item[field]) is int,
                       'history-read-number-type-invalid')
            for field in ('isNew', 'isRepeat'):
                g.need(item[field] is None or type(item[field]) is bool,
                       'history-read-flag-type-invalid')
        g.need(any(all(item[field] is None for field in DETAIL_MAP.values())
                   for item in items), 'history-current-null-details-missing')
        g.need(g.snapshot(host) == before and server.counts() == hits,
               'history-read-mutated-native-state-or-network')
        return items

    refresh(source_a, initial_a)
    refresh(source_b, initial_b)
    baseline_a = provider_state(host, source_a)
    baseline_b = provider_state(host, source_b)
    guides_a, guides_b = baseline_a['source_guides'], baseline_b['source_guides']
    g.need(len(guides_a) == len(guides_b) == 1
           and guides_a[0]['guide_key'] == guides_b[0]['guide_key'] == 'shared'
           and guides_a[0]['id'] != guides_b[0]['id']
           and len(baseline_a['channels']) == len(baseline_b['channels']) == 2
           and all(row['guide_key'] == 'shared' and row['enabled'] == 1
                   for row in baseline_a['channels'] + baseline_b['channels']),
           'history-source-guide-collision-premise-invalid')
    checks.append('history-same-guide-key-distinct-provider-guides-two-feeds')

    def verify_baseline(state, provider):
        rows = sorted(state['guide_airings'], key=lambda row: row['start_ms'])
        g.need(len(rows) == 3, 'history-baseline-logical-count-invalid')
        for index, row in enumerate(rows):
            expected = dict.fromkeys(DETAIL_MAP)
            if index != 2:
                expected.update(subtitle=provider + ' episode ' + str(index + 1),
                                description=provider + ' first line. Second line.',
                                season_number=1, episode_number=index + 1,
                                original_air_date='2020-10-05',
                                is_new=1 if index == 0 else None,
                                is_repeat=1 if index == 1 else None)
            g.need({field: row[field] for field in DETAIL_MAP} == expected
                   and row['title'] == TITLE and row['category'] == 'tv'
                   and row['start_ms'] == int(starts[index].timestamp() * 1000)
                   and row['end_ms'] == int((starts[index] + timedelta(minutes=30)).timestamp() * 1000)
                   and row['identity'] == 'titleOnly' and row['episode_key'] is None
                   and row['current'] == 1,
                   'history-baseline-parser-values-invalid')
            projections = [p for p in state['programmes'] if p['airing_id'] == row['id']]
            g.need(bool(projections)
                   and len({p['channel_id'] for p in projections}) == len(projections)
                   and all(p['projection_state'] == 'current'
                           and p['title'] == row['title']
                           and p['start_ms'] == row['start_ms']
                           and p['end_ms'] == row['end_ms']
                           and p['episode_key'] == row['episode_key']
                           and p['identity'] == row['identity']
                           and p['category'] == row['category'] for p in projections),
                   'history-baseline-projections-invalid')
        g.need(len(state['programmes']) == sum(
            len([p for p in state['programmes'] if p['airing_id'] == row['id']])
            for row in rows), 'history-unlinked-projection')
        return rows

    initial_rows = verify_baseline(baseline_a, 'A')
    verify_baseline(baseline_b, 'B')
    historical_id = identifier(initial_rows[0]['id'])
    reads(6)
    checks.extend(['history-rich-parser-baseline-and-sanitization',
                   'history-signed-http-and-sdk-current-null-read-fidelity'])

    def verify_omission(before, after):
        old = indexed(before['guide_airings'])
        new = indexed(after['guide_airings'])
        g.need(old.keys() == new.keys(), 'history-airing-ids-or-count-changed')
        generation = after['sources'][0]['catalog_generation']
        for airing_id, row in old.items():
            expected = dict(row)
            if airing_id == historical_id:
                expected.update(current=0, subtitle=None, description=None)
                g.need(without(new[airing_id], 'subtitle', 'description', 'current')
                       == without(row, 'subtitle', 'description', 'current'),
                       'history-omitted-other-metadata-changed')
            else:
                expected.update(generation=generation)
                g.need(without(new[airing_id], 'generation') == without(row, 'generation'),
                       'history-included-row-not-restored')
            g.need(new[airing_id] == expected, 'history-airing-transition-invalid')
        old_p, new_p = indexed(before['programmes']), indexed(after['programmes'])
        g.need(old_p.keys() == new_p.keys(), 'history-projection-ids-or-count-changed')
        for projection_id, row in old_p.items():
            expected = dict(row)
            if row['airing_id'] == historical_id:
                expected['projection_state'] = 'historical'
            g.need(new_p[projection_id] == expected,
                   'history-projection-metadata-changed')
        g.need(provider_state(host, source_b) == baseline_b,
               'history-other-provider-mutated')

    refresh(source_a, refresh_a)
    omitted_a = provider_state(host, source_a)
    verify_omission(baseline_a, omitted_a)
    current = reads(5)
    g.need(historical_id not in {item['id'] for item in current},
           'history-omitted-airing-still-findable')
    checks.append('history-omission-clears-only-details-preserves-all-other-columns')
    refresh(source_a, refresh_a)
    repeated_a = provider_state(host, source_a)
    verify_omission(omitted_a, repeated_a)
    reads(5)
    checks.append('history-identical-refresh-stable-ids-no-duplicates-version-advances')

    # Restore a nonempty detail baseline through another genuine metadata import.
    refresh(source_a, initial_a)
    restored_a = provider_state(host, source_a)
    verify_baseline(restored_a, 'A')
    restored_rows = indexed(restored_a['guide_airings'])
    g.need(restored_rows.keys() == indexed(baseline_a['guide_airings']).keys()
           and all(without(row, 'generation') == without(
               indexed(baseline_a['guide_airings'])[airing_id], 'generation')
               for airing_id, row in restored_rows.items())
           and restored_a['programmes'] == baseline_a['programmes']
           and provider_state(host, source_b) == baseline_b,
           'history-restored-baseline-invalid')
    reads(6)
    checks.append('history-rollback-nonempty-details-baseline')

    # Identifiers are strictly validated before SQL interpolation. Only actual
    # guide_airings detail columns participate in the after-clear predicate.
    identifier(source_a)
    identifier(historical_id)
    trigger = 'owned_refresh_fault_' + uuid.uuid4().hex
    work['trigger'] = trigger
    g.execute(host, 'CREATE TRIGGER ' + trigger + ' BEFORE UPDATE ON sources '
              "WHEN OLD.id='" + source_a + "' AND NEW.version>OLD.version "
              'AND EXISTS(SELECT 1 FROM guide_airings '
              "WHERE id='" + historical_id + "' AND subtitle IS NULL "
              'AND description IS NULL) '
              "BEGIN SELECT RAISE(ABORT,'owned-refresh-fault'); END")
    g.need(any(row['name'] == trigger for row in host.rows(
        "SELECT name FROM sqlite_master WHERE type='trigger'")),
        'history-owned-trigger-install-unverified')
    before = g.snapshot(host)
    version = source_row(source_a)['version']
    hits = server.counts()
    server.playlist, server.guide = playlist, refresh_a
    response = g.send(machine, key, g.envelope(actor, source_a, key, version))
    g.refusal(response, 503, 'machine-command-outcome-unknown')
    g.need(g.snapshot(host) == before,
           'history-after-clear-abort-mutated-native-state')
    g.need(provider_state(host, source_a) == restored_a
           and provider_state(host, source_b) == baseline_b,
           'history-abort-provider-state-changed')
    g.need(server.counts() == dict(hits, playlist=hits['playlist'] + 1,
                                  guide=hits['guide'] + 1)
           and server.counts()['stream'] == server.counts()['other'] == 0,
           'history-abort-network-invalid')
    reads(6)
    g.need(g.snapshot(host) == before and not host.media.exists(),
           'history-abort-final-state-invalid')
    checks.extend(['history-signed-after-clear-publication-abort',
                   'history-abort-full-native-rollback-details-versions-timestamps',
                   'history-metadata-only-no-stream-access'])
    # The shared runner removes work['trigger'], verifies removal and disposes
    # its host/server/private root even if an assertion above fails.
    sdk._key = None
    key = None


def main():
    result = {'passed': False, 'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        g.need(os.name == 'nt', 'windows-real-dpapi-required')
        g.need(Path(sys.executable).resolve() ==
               (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
               'pinned-project-python-required')
        g.need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        g.need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        g.need(artifact.is_relative_to(g.core.SCRATCH.resolve()),
               'candidate-not-private-scratch')
        for path in (g.core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html',
                     g.core.REPO / 'tools/dvr-mcp/client.py'):
            g.need(path.is_file(), 'required-artifact-or-tool-missing')
        case = g.run_case(artifact, 'guide-details-history', qualify)
        result.update(passed=case['passed'], case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
