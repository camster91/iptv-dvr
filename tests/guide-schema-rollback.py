"""Owned native RC17 -> candidate -> RC17 -> candidate rollback qualification.
No builds, packaged launchers, production state, media or MCP calls.
Static rationale supplied by parent: fda2fb1731da6ae7e76a4d89d0c8463f05853221
uses explicit-column INSERTs; nullable additions retain catalog schema version 3.
Includes populated terminal job, recording and claim references; no media.
Runtime success applies only to the exact hashes supplied to an executed run.
"""
from __future__ import annotations

import argparse
from contextlib import closing
from datetime import timedelta
import http.cookiejar
import importlib.util
import json
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request

REPO = Path(__file__).resolve().parents[1]
SCRATCH = Path(os.environ.get('DVR_TEST_SCRATCH') or tempfile.gettempdir()).resolve()
OLD_HASH = 'cc7d12ca3fe12f6208bf5fa6c962f0b627c4e88a2c0096732f5e89c4c85bfe28'
NEW_HASH = '552f47978c42b1f80bad9f1e2b4ff4e994f7fcc7f9a7598f9a9cdd7a21e0082e'
DETAILS = dict(subtitle='subtitle', description='description',
               season_number='seasonNumber', episode_number='episodeNumber',
               original_air_date='originalAirDate', is_new='isNew', is_repeat='isRepeat')
TITLE = "Anna's Inn"


def need(value, label):
    if not value:
        raise AssertionError(label)


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    need(spec is not None and spec.loader is not None, 'helper-spec')
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def omit(row, fields):
    return {k: v for k, v in row.items() if k not in fields}


def keyed(rows, fields=('id',)):
    result = {tuple(r[k] for k in fields): r for r in rows}
    need(len(result) == len(rows), 'duplicate-identities')
    return result


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def direct():
    return urllib.request.build_opener(urllib.request.ProxyHandler({}),
                                      NoRedirect(),
                                      urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


def rows(path, sql, args=()):
    with closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        db.row_factory = sqlite3.Row
        return [dict(r) for r in db.execute(sql, args)]


def snapshot(path):
    with closing(sqlite3.connect(path.as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        db.row_factory = sqlite3.Row
        db.execute('BEGIN')
        names = [r[0] for r in db.execute(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
        return {name: sorted([dict(r) for r in db.execute(
            'SELECT * FROM "' + name.replace('"', '""') + '"')], key=repr)
                for name in names}


def integrity(path):
    need(rows(path, 'PRAGMA quick_check') == [{'quick_check': 'ok'}], 'quick-check')
    need(rows(path, 'PRAGMA foreign_key_check') == [], 'foreign-key-check')


def source_transition(before, after, delta):
    need(len(before['sources']) == len(after['sources']) == 1, 'one-source')
    a, b = before['sources'][0], after['sources'][0]
    need(b['version'] == a['version'] + delta and
         b['catalog_generation'] == a['catalog_generation'] + delta,
         'source-publication-increments')
    fields = {'version', 'catalog_generation', 'last_import_ms', 'last_import_error'}
    need(omit(a, fields) == omit(b, fields), 'source-configuration-stable')
    if delta:
        need(b['last_import_error'] is None and type(b['last_import_ms']) is int
             and b['last_import_ms'] > 0, 'source-publication-time')
    else:
        need(a == b, 'startup-source-stable')


def retained(before, after, diagnose=None):
    """Only call on refresh after the populated catalogue baseline exists."""
    mutable = {
        'channels': {'version', 'last_seen_generation'},
        'source_guides': {'generation', 'last_success_ms'},
        'feed_presentations': {'generation'},
        'guide_airings': {'generation', 'current', *DETAILS},
        'programmes': {'projection_state'},
    }
    # Diagnostic output contains only hardcoded schema names and booleans.
    diagnostic_fields = {
        'channels': {'id', 'source_id', 'source_key', 'guide_key',
                     'suggested_guide_key', 'guide_override_state', 'name',
                     'stream_ref', 'enabled', 'version', 'catalog_state',
                     'last_seen_generation', 'identity_version'},
        'source_guides': {'id', 'source_id', 'guide_key', 'generation',
                          'last_success_ms', 'anchor_channel_id'},
        'feed_presentations': {'id', 'source_id', 'channel_id', 'name',
                               'guide_key', 'group_title', 'language',
                               'advertised_quality', 'presentation_key', 'generation'},
        'guide_airings': {'id', 'guide_id', 'title', 'start_ms', 'end_ms',
                         'episode_key', 'identity', 'category', 'metadata_fingerprint',
                         'generation', 'current', 'subtitle', 'description',
                         'season_number', 'episode_number', 'original_air_date',
                         'is_new', 'is_repeat'},
        'programmes': {'id', 'channel_id', 'title', 'start_ms', 'end_ms',
                       'episode_key', 'identity', 'category', 'airing_id',
                       'projection_state', 'projection_origin'},
    }
    retained_rows = {table: (keyed(before[table]), keyed(after[table]))
                     for table in mutable}
    if diagnose is not None:
        diagnostic = {}
        for table, (old, new) in retained_rows.items():
            changed = set()
            for key in old.keys() & new.keys():
                a, b = old[key], new[key]
                changed.update(field for field in a.keys() | b.keys()
                               if field not in a or field not in b
                               or type(a[field]) is not type(b[field])
                               or a[field] != b[field])
            diagnostic[table] = {
                'changedFields': sorted(changed & diagnostic_fields[table]),
                'unknownChangedFields': bool(changed - diagnostic_fields[table]),
            }
        diagnose(diagnostic)
    for table, ignored in mutable.items():
        old, new = retained_rows[table]
        need(old.keys() <= new.keys(), 'retained-' + table + '-ids')
        for key, row in old.items():
            need(omit(row, ignored) == omit(new[key], ignored),
                 'retained-' + table + '-immutable')
            if table == 'channels':
                current = new[key]
                need(type(row['version']) is int
                     and type(current['version']) is int
                     and current['version'] == row['version'] + 1,
                     'retained-channels-version-increment')
                previous_generation = before['sources'][0]['catalog_generation']
                generation = after['sources'][0]['catalog_generation']
                need(type(previous_generation) is int and type(generation) is int
                     and generation == previous_generation + 1
                     and type(row['last_seen_generation']) is int
                     and type(current['last_seen_generation']) is int
                     and row['last_seen_generation'] == previous_generation
                     and current['last_seen_generation'] == generation,
                     'retained-channels-generation-exact')
    need(before['feed_identity_aliases'] == after['feed_identity_aliases'],
         'identity-aliases-stable')
    need(before['stream_secrets'] == after['stream_secrets'], 'stream-secrets-stable')


def business(before, after):
    allowed = {'sources', 'channels', 'source_guides', 'guide_airings',
               'programmes', 'feed_presentations', 'feed_identity_aliases',
               'stream_secrets', 'sessions', 'auth_attempts'}
    need(before.keys() == after.keys(), 'table-set-stable')
    for table in before.keys() - allowed:
        need(before[table] == after[table], 'business-' + table + '-stable')


def qualify(core, metadata, old, new, root, result, save):
    hosts = []
    server = None
    thread = None
    cleanup = []
    active = None
    key_hash = None
    sentinel = None
    password = secrets.token_urlsafe(36)
    username = 'rollback-' + secrets.token_hex(8)
    env = core.child_env()
    env = {k: v for k, v in env.items() if not k.lower().startswith(
        ('dvr', 'aspnetcore', 'dotnet', 'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy'))}
    env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root),
               DOTNET_ROOT=str(core.DOT.parent),
               DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false',
               Dvr__LocalMcpEnabled='false', Dvr__AccessTeamDomain='',
               Dvr__AccessAudience='', Dvr__AccessEmail='', Dvr__AccessCertsUrl='')

    def check(label, condition=True):
        need(condition, label)
        result['checks'].append(label)
        save()

    def halt():
        nonlocal active
        if active is not None:
            core.stop(active.p)
            need(active.p is not None and active.p.poll() is not None, 'owned-exit-unverified')
            for handle in active.logs:
                handle.close()
            active = None

    def start(artifact, phase):
        nonlocal active
        need(active is None and all(h.p is not None and h.p.poll() is not None
                                   for h in hosts), 'sequential-host-ownership')
        result['phase'] = phase
        save()
        # Rebind the exact bytes immediately before each launch.
        need(core.digest(artifact / 'Dvr.Host.dll') ==
             (OLD_HASH if artifact == old else NEW_HASH), 'launch-artifact-hash')
        host = core.Host(artifact, root, env)
        host.opener = direct()
        hosts.append(host)
        active = host
        host.start()
        return host

    def login(host):
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', {'username': username, 'password': password})

    def stable_files(host):
        identity = host.state / 'secrets/catalog-identity-key.dpapi'
        need(identity.is_file(), 'catalog-identity-key-required')
        need(core.digest(identity) == key_hash, 'catalog-identity-key-stable')
        need(not (host.state / 'secrets/.synthetic-test-key').exists(), 'native-secrets-required')

    def safety(host, expected_airings):
        state = snapshot(host.db)
        need(len(state['channels']) == 2 and all(c['enabled'] == 0 for c in state['channels']),
             'two-disabled-feeds')
        need(len(state['sources']) == 1 and state['settings'][0]['storage_approved'] == 0,
             'storage-unapproved')
        for table in ('ingest_leases', 'recording_segments',
                      'recording_epochs', 'playback_leases', 'gaps', 'recording_intents'):
            need(state[table] == [], 'zero-' + table)
        need(not host.media.exists(), 'media-root-absent')
        need(len(state['guide_airings']) == expected_airings and
             len(state['programmes']) == expected_airings, 'exact-catalogue-counts')
        need(len(state['source_guides']) == 1 and len(state['feed_presentations']) == 2,
             'exact-guide-presentation-counts')
        need(len({(r['airing_id'], r['channel_id']) for r in state['programmes']}) ==
             expected_airings, 'unique-projection-links')
        guide = state['source_guides'][0]
        channels = {c['id']: c for c in state['channels']}
        airings = {a['id']: a for a in state['guide_airings']}
        need(guide['source_id'] == source and guide['guide_key'] == 'shared', 'guide-source-link')
        for p in state['programmes']:
            a, c = airings[p['airing_id']], channels[p['channel_id']]
            need(a['guide_id'] == guide['id'] and c['source_id'] == source
                 and c['guide_key'] == 'shared' and p['channel_id'] == guide['anchor_channel_id']
                 and all(p[k] == a[k] for k in
                         ('title', 'start_ms', 'end_ms', 'episode_key', 'identity', 'category')),
                 'exact-projection-linkage')
        if sentinel is not None:
            need(state['jobs'] == sentinel['jobs'] and state['recordings'] == sentinel['recordings'],
                 'populated-job-recording-rows-exact')
            job, recording = state['jobs'][0], state['recordings'][0]
            need(job['recording_id'] == recording['id'] and recording['job_id'] == job['id']
                 and job['programme_id'] == sentinel['programme']['id']
                 and job['channel_id'] == sentinel['programme']['channel_id']
                 and state['series_episode_claims'][0]['job_id'] == job['id'],
                 'populated-job-recording-claim-links-exact')
            need(state['series_rules'] == sentinel['series_rules'] and
                 state['series_episode_claims'] == sentinel['series_episode_claims'],
                 'nonempty-sentinel-exact')
            claim = state['series_episode_claims'][0]
            p = next(p for p in state['programmes'] if p['id'] == claim['programme_id'])
            need(p == sentinel['programme'] or
                 omit(p, {'projection_state'}) == omit(sentinel['programme'], {'projection_state'}),
                 'sentinel-programme-link-exact')
            need(state['series_rules'][0]['channel_id'] == p['channel_id'], 'sentinel-channel-link-exact')
        else:
            need(state['jobs'] == [] and state['recordings'] == [], 'initial-empty-library')
        stable_files(host)
        integrity(host.db)
        return state

    def refresh(host, guide, expected, initial=False):
        before = snapshot(host.db)
        hits = server.counts()
        server.guide = guide
        host.request('POST', '/sources/' + source + '/imports')
        after = safety(host, expected)
        source_transition(before, after, 1)
        business(before, after)
        if initial:
            # Empty catalogue -> populated catalogue is intentionally NOT a
            # retained-row/identity/secret invariant comparison.
            for table in ('channels', 'programmes', 'source_guides', 'guide_airings',
                          'feed_presentations', 'feed_identity_aliases', 'stream_secrets'):
                need(before[table] == [], 'initial-empty-' + table)
            need(before['users'] == after['users'] and before['settings'] == after['settings'],
                 'initial-account-settings-stable')
            need(after['feed_identity_aliases'] and len(after['stream_secrets']) == 2,
                 'initial-identities-and-stream-secrets')
        else:
            def diagnose(changes):
                result.setdefault('retainedChangedFields', []).append(changes)
                save()
            retained(before, after, diagnose=diagnose)
        need(server.counts() == dict(hits, playlist=hits['playlist'] + 1,
                                     guide=hits['guide'] + 1), 'exact-refresh-requests')
        need(server.counts()['stream'] == server.counts()['other'] == 0, 'zero-stream-other')
        check('initial-import' if initial else 'refresh-' + result['phase'])
        return after

    def reads(host, rich):
        before = snapshot(host.db)
        hits = server.counts()
        query = urllib.parse.urlencode({'search': TITLE, 'limit': 10,
            'fromUtcMs': int((server.start - timedelta(hours=1)).timestamp() * 1000),
            'toUtcMs': int((server.start + timedelta(hours=4)).timestamp() * 1000)})
        groups = host.request('GET', '/find?' + query)
        current = sorted([a for a in before['guide_airings'] if a['current']],
                         key=lambda a: (a['start_ms'], a['id']))
        need(groups.get('nextCursor') is None and len(groups['items']) == 1
             and groups['items'][0]['airingCount'] == len(current), 'http-find-count')
        page = host.request('GET', '/find/groups/' + urllib.parse.quote(
            groups['items'][0]['id'], safe='') + '/airings?' + query)
        need(page.get('nextCursor') is None and len(page['items']) == len(current), 'http-airings-count')
        for item, row in zip(page['items'], current):
            need(item['id'] == row['id'] and item['title'] == TITLE
                 and item['feedCount'] == 2 and item['startUtcMs'] == row['start_ms']
                 and item['endUtcMs'] == row['end_ms'], 'http-airing-link')
            if rich:
                for native, wire in DETAILS.items():
                    value = row[native]
                    if native in ('is_new', 'is_repeat') and value is not None:
                        value = bool(value)
                    need(wire in item and item[wire] == value, 'http-rich-details')
            feeds = host.request('GET', '/find/airings/' + urllib.parse.quote(
                row['id'], safe='') + '/feeds?' + query)
            need(feeds['totalCount'] == 2 and len(feeds['items']) == 2
                 and {f['id'] for f in feeds['items']} == {c['id'] for c in before['channels']}
                 and all(f['enabled'] is False for f in feeds['items']), 'http-disabled-feeds')
        after = snapshot(host.db)
        need({k: v for k, v in before.items() if k != 'sessions'} ==
             {k: v for k, v in after.items() if k != 'sessions'}
             and server.counts() == hits, 'http-reads-no-catalogue-write-or-network')
        check('http-reads-' + result['phase'])

    def expected_details(index):
        return dict(subtitle='Episode ' + str(index + 1), description='First line. Second line.',
                    season_number=1, episode_number=index + 1, original_air_date='2020-10-05',
                    is_new=1 if index == 0 else None, is_repeat=None if index == 0 else 1)

    def detail_check(state, indices, rich):
        ordered = sorted(state['guide_airings'], key=lambda a: a['start_ms'])
        for index in indices:
            need({k: ordered[index][k] for k in DETAILS} ==
                 (expected_details(index) if rich else dict.fromkeys(DETAILS)), 'stored-details')

    try:
        server = metadata.Metadata()
        need(server.server_port != 18743, 'fixture-forbidden-port')
        thread = threading.Thread(target=server.serve_forever,
                                  kwargs={'poll_interval': .1}, daemon=True)
        thread.start()
        elements = []
        for i in range(3):
            start_time = server.start + timedelta(minutes=30 * i)
            end_time = start_time + timedelta(minutes=30)
            elements.append(
                f'<programme channel="shared" start="{start_time:%Y%m%d%H%M%S} +0000" '
                f'stop="{end_time:%Y%m%d%H%M%S} +0000"><title>{TITLE}</title>'
                '<category>Series</category><sub-title>Episode ' + str(i + 1) + '</sub-title>'
                '<desc>First line.\nSecond line.</desc><episode-num system="xmltv_ns">0.'
                + str(i) + '.</episode-num><date>20201005</date>'
                + ('<new/>' if i == 0 else '<previously-shown/>') + '</programme>')
        initial_xml = ('<tv>' + ''.join(elements[:2]) + '</tv>').encode()
        all_xml = ('<tv>' + ''.join(elements) + '</tv>').encode()
        omitted_xml = ('<tv>' + ''.join(elements[1:]) + '</tv>').encode()
        host = start(old, 'old-initialize')
        need(host.request('GET', '/setup') == {'setupRequired': True}, 'fresh-setup')
        host.token = host.request('GET', '/csrf')['csrfToken']
        capability = (host.state / 'setup-capability.txt').read_text().strip()
        host.request('POST', '/setup', {'username': username, 'password': password,
                                      'bootstrapCapability': capability})
        capability = None
        login(host)
        source = host.request('POST', '/sources', {'name': 'Owned rollback fixture',
            'enabled': True, 'playlistUrl': server.urls[0], 'epgUrl': server.urls[1]})['id']
        need(server.counts() == {'playlist': 0, 'guide': 0, 'stream': 0, 'other': 0}, 'save-no-fetch')
        # Identity key is initialized by the first actual import, not provisioning.
        server.guide = initial_xml
        before = snapshot(host.db)
        host.request('POST', '/sources/' + source + '/imports')
        identity = host.state / 'secrets/catalog-identity-key.dpapi'
        need(identity.is_file(), 'catalog-identity-key-required')
        key_hash = core.digest(identity)
        baseline = safety(host, 2)
        source_transition(before, baseline, 1)
        business(before, baseline)
        for table in ('channels', 'programmes', 'source_guides', 'guide_airings',
                      'feed_presentations', 'feed_identity_aliases', 'stream_secrets'):
            need(before[table] == [], 'initial-empty-' + table)
        need(before['users'] == baseline['users'] and before['settings'] == baseline['settings']
             and len(baseline['stream_secrets']) == 2 and baseline['feed_identity_aliases'],
             'initial-account-settings-identities')
        need(server.counts() == {'playlist': 1, 'guide': 1, 'stream': 0, 'other': 0}, 'initial-exact-fetch')
        old_columns = rows(host.db, 'PRAGMA table_info(guide_airings)')
        need(not set(DETAILS) & {c['name'] for c in old_columns}, 'rc17-original-schema')
        reads(host, False)
        check('initial-specific-assertions')
        halt()
        # Inert terminal jobs preserve real catalogue references without capture.
        programme = sorted(baseline['programmes'], key=lambda p: p['start_ms'])[0]
        with closing(sqlite3.connect(host.db, timeout=5)) as db:
            db.execute('PRAGMA foreign_keys=ON')
            with db:
                db.execute('INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,reason,recording_id,version,created_ms) VALUES(?,?,?,?,?,?,\'cancelled\',\'owned-inert-sentinel\',?,1,?)',
                           ('owned-rollback-job', programme['channel_id'], programme['id'], TITLE,
                            programme['start_ms'], programme['end_ms'], 'owned-rollback-recording', int(time.time()*1000)))
                db.execute('INSERT INTO recordings(id,job_id,title,status,capture_phase) VALUES(?,?,?,\'cancelled\',\'cancelled\')',
                           ('owned-rollback-recording', 'owned-rollback-job', TITLE))
                db.execute('INSERT INTO series_rules(id,channel_id,title,enabled,pre_padding_seconds,post_padding_seconds,created_ms,version) VALUES(?,?,?,0,0,0,?,1)',
                           ('owned-rollback-rule', programme['channel_id'], TITLE, int(time.time() * 1000)))
                db.execute('INSERT INTO series_episode_claims(rule_id,episode_key,programme_id,job_id,disposition,reason,created_ms) VALUES(?,?,?,\'owned-rollback-job\',?,?,?)',
                           ('owned-rollback-rule', 'owned-inert-claim', programme['id'],
                            'skipped', 'owned-disabled-sentinel', int(time.time() * 1000)))
        seeded = snapshot(host.db)
        sentinel = {k: seeded[k] for k in ('series_rules', 'series_episode_claims', 'jobs', 'recordings')}
        sentinel['programme'] = programme
        need(len(sentinel['series_episode_claims']) == 1 and
             sentinel['series_rules'][0]['enabled'] == 0, 'nonempty-inert-claim-required')
        safety(host, 2)
        check('nonempty-stopped-host-claim-seeded')
        baseline = seeded

        host = start(new, 'combined-migrate')
        migrated = safety(host, 2)
        columns = rows(host.db, 'PRAGMA table_info(guide_airings)')
        added = {c['name']: c for c in columns if c['name'] in DETAILS}
        need(set(added) == set(DETAILS) and len(columns) == len(old_columns) + 7
             and all(c['notnull'] == 0 and c['dflt_value'] is None for c in added.values()),
             'seven-nullable-additions')
        need(migrated['catalog_schema'] == baseline['catalog_schema'] == [{'id': 1, 'version': 3}],
             'schema-version-three')
        detail_check(migrated, (0, 1), False)
        need({k: v for k, v in migrated.items() if k != 'guide_airings'} ==
             {k: v for k, v in baseline.items() if k != 'guide_airings'} and
             [omit(a, set(DETAILS)) for a in migrated['guide_airings']] == baseline['guide_airings'],
             'startup-only-nullable-migration')
        check('pre-refresh-existing-details-null')
        login(host)
        rich = refresh(host, initial_xml, 2)
        detail_check(rich, (0, 1), True)
        reads(host, True)
        halt()
        stopped_rich = snapshot(host.db)

        host = start(old, 'old-expanded-schema')
        need(snapshot(host.db) == stopped_rich, 'old-reopen-state-stable')
        login(host)
        reads(host, False)
        inserted = refresh(host, all_xml, 3)
        detail_check(inserted, (0, 1), True)
        detail_check(inserted, (2,), False)
        need(len(set(keyed(inserted['guide_airings'])) - set(keyed(rich['guide_airings']))) == 1
             and len(set(keyed(inserted['programmes'])) - set(keyed(rich['programmes']))) == 1,
             'old-actual-new-inserts')
        check('old-insert-expanded-schema')
        historical = refresh(host, omitted_xml, 3)
        ordered = sorted(historical['guide_airings'], key=lambda a: a['start_ms'])
        need(ordered[0]['current'] == 0 and ordered[0]['subtitle'] is not None
             and ordered[0]['description'] is not None, 'old-omission-retains-rich-history')
        detail_check(historical, (0, 1), True)
        detail_check(historical, (2,), False)
        reads(host, False)
        check('old-omission-does-not-clear-rich-history')
        halt()
        stopped_old = snapshot(host.db)

        host = start(new, 'combined-final')
        need(snapshot(host.db) == stopped_old, 'final-reopen-state-stable')
        login(host)
        final = refresh(host, omitted_xml, 3)
        detail_check(final, (1, 2), True)
        ordered = sorted(final['guide_airings'], key=lambda a: a['start_ms'])
        need(ordered[0]['current'] == 0 and ordered[0]['subtitle'] is None
             and ordered[0]['description'] is None
             and omit(ordered[0], {'subtitle', 'description'}) ==
             omit(sorted(historical['guide_airings'], key=lambda a: a['start_ms'])[0],
                  {'subtitle', 'description'}), 'final-historical-clear-only')
        reads(host, True)
        safety(host, 3)
        check('final-rich-current-historical-cleared')
        need(server.counts() == {'playlist': 5, 'guide': 5, 'stream': 0, 'other': 0},
             'final-exact-network-counts')
        result.update(playlistRequests=5, guideRequests=5, streamRequests=0,
                      otherRequests=0, claimReferences=1, jobReferences=1, recordingReferences=1,
                      populatedJobReferenceCoverage=True,
                      oldOmissionClearsHistoricalDetails=False,
                      identityKeySha256=key_hash)
        halt()
        integrity(host.db)
        check('final-stopped-integrity')
    finally:
        # Collect independent cleanup failures; preserve the primary check name.
        for host in hosts:
            try:
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-survived')
            except Exception:
                cleanup.append('owned-host-cleanup')
            for handle in host.logs:
                try:
                    handle.close()
                except Exception:
                    cleanup.append('host-log-close')
        if server is not None:
            if thread is not None and thread.ident is not None:
                try:
                    server.shutdown()
                except Exception:
                    cleanup.append('server-shutdown')
                try:
                    thread.join(timeout=5)
                    need(not thread.is_alive(), 'server-thread-survived')
                except Exception:
                    cleanup.append('server-thread-join')
            try:
                server.server_close()
            except Exception:
                cleanup.append('server-close')
            counts = server.counts()
            result.update(playlistRequests=counts['playlist'], guideRequests=counts['guide'],
                          streamRequests=counts['stream'], otherRequests=counts['other'])
            if counts['stream'] or counts['other']:
                cleanup.append('unexpected-fixture-request')
        password = None
        if cleanup:
            result['cleanupChecksFailed'] = cleanup
        save()
        # Do not replace an active primary error with a cleanup error.
        if cleanup and sys.exc_info()[0] is None:
            raise AssertionError('cleanup-failed')


def main():
    global OLD_HASH, NEW_HASH
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--old-artifact', required=True)
    parser.add_argument('--new-artifact', required=True)
    parser.add_argument('--output', required=True)
    parser.add_argument('--old-sha256', default=OLD_HASH)
    parser.add_argument('--new-sha256', required=True)
    args = parser.parse_args()
    OLD_HASH, NEW_HASH = args.old_sha256, args.new_sha256
    result = {'passed': False, 'checks': [], 'phase': 'preflight',
              'cleanupVerified': False, 'staticExplicitColumnProofSupplied': True,
              'staticNullableVersionThreeProofSupplied': True,
              'runtimeExecuted': False, 'nonemptyClaimCoverageMet': False}
    root = None
    output = None

    def save():
        if output is not None:
            output.write_text(json.dumps(result, indent=2, allow_nan=False), encoding='utf-8')

    try:
        need(os.name == 'nt', 'windows-native-required')
        old = Path(args.old_artifact).resolve(strict=True)
        new = Path(args.new_artifact).resolve(strict=True)
        need(old in {(REPO / 'artifacts/IPTV-DVR-win-x64-rc17-reviewed').resolve(),
                     (REPO / 'artifacts/IPTV-DVR-win-x64-rc17-deployed').resolve()}, 'exact-old-artifact')
        need(new != old and (new.is_relative_to(SCRATCH.resolve()) or new.is_relative_to((REPO / 'artifacts').resolve())), 'owned-new-artifact')
        need(SCRATCH.is_dir(), 'scratch-required')
        candidate_output = Path(args.output).resolve()
        need(candidate_output.is_relative_to(SCRATCH.resolve()) and
             candidate_output.parent.is_dir() and not candidate_output.exists()
             and not candidate_output.is_relative_to(new), 'fresh-scratch-output-required')
        # Reserve a fresh evidence file; never overwrite existing evidence.
        with candidate_output.open('x', encoding='utf-8'):
            pass
        output = candidate_output
        save()
        core = load('rollback_core', REPO / 'tests/core-flow-live.py')
        need(core.REPO.resolve() == REPO.resolve(), 'absolute-helper-repository')
        for name in ('Host', 'child_env', 'memory_guard', 'stop', 'digest'):
            need(callable(getattr(core, name, None)), 'core-helper-' + name)
        metadata = load('rollback_metadata', REPO / 'tests/local-mcp-metadata-http.py')
        need(callable(getattr(metadata, 'Metadata', None)), 'metadata-helper')
        for artifact in (old, new):
            for relative in ('Dvr.Host.dll', 'Dvr.Host.runtimeconfig.json', 'wwwroot/index.html'):
                need((artifact / relative).is_file(), 'artifact-files-required')
        need(core.DOT.is_file(), 'dotnet-required')
        need(core.digest(old / 'Dvr.Host.dll') == OLD_HASH and
             core.digest(new / 'Dvr.Host.dll') == NEW_HASH, 'bound-artifact-hashes')
        core.memory_guard()
        # Host.start calls this module-global function. Replace only readiness
        # transport so EVERY parent HTTP request bypasses ambient proxies.
        def ready(url, process):
            need(urllib.parse.urlsplit(url).hostname == '127.0.0.1' and
                 urllib.parse.urlsplit(url).port != 18743, 'owned-readiness-origin')
            opener = direct()
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                need(process.poll() is None, 'owned-readiness-process-exited')
                try:
                    with opener.open(url, timeout=1) as response:
                        if response.status == 200:
                            return
                except OSError:
                    pass
                time.sleep(.15)
            raise AssertionError('owned-readiness-timeout')
        core.ready = ready
        result.update(oldArtifactPath=str(old), newArtifactPath=str(new),
                      oldArtifactSha256=OLD_HASH, newArtifactSha256=NEW_HASH)
        root = Path(tempfile.mkdtemp(prefix='guide-schema-rollback-', dir=SCRATCH)).resolve()
        need(root.is_relative_to(SCRATCH.resolve()) and not output.is_relative_to(root),
             'owned-root-output-separation')
        result['runtimeExecuted'] = True
        qualify(core, metadata, old, new, root, result, save)
        result['nonemptyClaimCoverageMet'] = True
        result['passed'] = True
    except Exception as error:
        # Preserve first controlled helper/assertion error; never emit exception
        # messages that could contain credentials, URLs, sessions or native logs.
        label = str(error) if isinstance(error, AssertionError) else ''
        result['failureCheck'] = label if label and all(
            c in 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_' for c in label
        ) and len(label) <= 120 else 'runtime-or-helper-failure'
    finally:
        if root is not None:
            try:
                shutil.rmtree(root)
            except Exception:
                result.setdefault('cleanupChecksFailed', []).append('root-removal')
            result['cleanupVerified'] = not root.exists() and not result.get('cleanupChecksFailed')
            if not result['cleanupVerified']:
                result['passed'] = False
        if result.get('cleanupChecksFailed'):
            result['passed'] = False
        try:
            save()
        except Exception:
            result['passed'] = False
            result['evidenceWriteFailed'] = True
        print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] and result['cleanupVerified'] else 1


if __name__ == '__main__':
    sys.exit(main())
