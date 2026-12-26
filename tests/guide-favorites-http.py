"""One synthetic authenticated Guide favorites tracer.
Run: python tests/guide-favorites-http.py CANDIDATE
Uses the unchanged FindTests setup, account, private host and cleanup.
"""
from contextlib import closing
import importlib.util
import json
from pathlib import Path
import sqlite3
import sys
import urllib.parse
import urllib.request

spec = importlib.util.spec_from_file_location('favorites_find_fixture', Path(__file__).with_name('core-find-http.py'))
assert spec is not None and spec.loader is not None
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)
case = m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
result = {'passed': False, 'checks': [], 'cleanupVerified': False, 'failure': None}


def need(value, message):
    if not value:
        raise AssertionError(message)


def snapshot():
    # Sessions renew during authenticated HTTP. Observe them separately below.
    # Only narrowly named, structurally bounded favorite preference tables may
    # differ; every other table (including secrets and sqlite_sequence) stays.
    preference_names = {'guide_favorites', 'guide_channel_favorites'}
    allowed_columns = {'account_id', 'user_id', 'guide_id', 'is_favorite', 'version',
                       'created_ms', 'updated_ms'}
    with closing(sqlite3.connect(case.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        db.execute('BEGIN')
        tables = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name<>'sessions' ORDER BY name")]
        state = {}
        for name in tables:
            quoted = '"' + name.replace('"', '""') + '"'
            if name in preference_names:
                columns = {r[1] for r in db.execute('PRAGMA table_info(' + quoted + ')')}
                need({'guide_id', 'is_favorite', 'version'} <= columns <= allowed_columns,
                     'favorite-preference-table-exclusion-too-broad')
                continue
            state[name] = sorted(db.execute('SELECT * FROM ' + quoted).fetchall(), key=repr)
        return state


def sessions():
    with closing(sqlite3.connect(case.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        return sorted(db.execute('SELECT * FROM sessions').fetchall(), key=repr)


def page(**extra):
    params = {'fromUtcMs': case.from_ms, 'toUtcMs': case.from_ms + 86400000, **extra}
    status, body = case.host.request('GET', '/guide/channels?' + urllib.parse.urlencode(params))
    return status, body


def preference(path, favorite, version, method='GET', payload=None):
    status, body = case.host.request(method, path, payload)
    need(status == 200 and isinstance(body, dict), 'guide-favorite-response-invalid')
    need(set(body) == {'guideId', 'isFavorite', 'version', 'available'}, 'guide-favorite-response-shape')
    need(body == {'guideId': guide_id, 'isFavorite': favorite, 'version': version, 'available': True},
         'guide-favorite-response-value')
    need(type(body['isFavorite']) is bool and type(body['version']) is int and type(body['available']) is bool,
         'guide-favorite-response-types')
    case.safe(body)
    return body


try:
    need(len(sys.argv) == 2, 'Usage: guide-favorites-http.py CANDIDATE')
    m.ARTIFACT = (m.REPO / sys.argv[1]).resolve()
    need((m.ARTIFACT / 'Dvr.Host.dll').is_file(), 'Prerequisite: candidate artifact missing')
    case.setUp()
    status, first = page()
    # First feature assertion: finite, intentional RED on the old artifact.
    need(status == 200 and isinstance(first, dict) and isinstance(first.get('items'), list)
         and bool(first['items']) and all(isinstance(row, dict)
         and type(row.get('isFavorite')) is bool and type(row.get('favoriteVersion')) is int
         for row in first['items']), 'guide-favorites-fields-missing')
    need(first.get('nextCursor') is None and len(first['items']) > 1, 'guide-favorites-fixture-page-incomplete')
    need(all(row['isFavorite'] is False and row['favoriteVersion'] == 0 for row in first['items']),
         'guide-favorites-defaults-invalid')
    case.safe(first)
    result['checks'].append('guide-favorite-fields-and-defaults')
    # Select a later row: applying LIMIT before the favorites filter loses it.
    guide_id = first['items'][-1]['id']
    path = '/guide/channels/' + urllib.parse.quote(guide_id, safe='') + '/favorite'
    before = snapshot()
    hits = case.fixture.counts()
    preference(path, False, 0)
    anonymous = urllib.request.build_opener()
    need(case.host.send(anonymous, 'GET', path)[0] == 401, 'guide-favorite-anonymous-get-allowed')
    need(case.host.send(anonymous, 'GET', '/guide/channels')[0] == 401, 'guide-favorites-anonymous-list-allowed')
    need(case.host.send(anonymous, 'PUT', path,
         json.dumps({'isFavorite': True, 'expectedVersion': 0}).encode(),
         {'Origin': case.host.origin, 'Content-Type': 'application/json', 'X-DVR-CSRF': case.host.token})[0] in (401, 403),
         'guide-favorite-anonymous-put-allowed')
    result['checks'].append('exact-default-and-unauthenticated-denial')
    status, empty = page(scope='favorites', limit=1)
    need(status == 200 and isinstance(empty, dict) and empty.get('items') == [] and empty.get('nextCursor') is None,
         'guide-favorites-empty-scope-invalid')
    preference(path, True, 1, 'PUT', {'isFavorite': True, 'expectedVersion': 0})
    preference(path, True, 1)
    status, filtered = page(scope='favorites', limit=1)
    need(status == 200 and isinstance(filtered, dict) and len(filtered.get('items', [])) == 1
         and filtered['items'][0]['id'] == guide_id and filtered.get('nextCursor') is None,
         'guide-favorites-filter-must-precede-paging')
    need(filtered['items'][0]['isFavorite'] is True and type(filtered['items'][0]['favoriteVersion']) is int
         and filtered['items'][0]['favoriteVersion'] == 1, 'guide-favorites-list-version-invalid')
    case.safe(filtered)
    result['checks'].append('star-exact-read-and-filter-before-paging')
    def saved(**params):
        return case.host.request('GET', '/guide/favorites?' + urllib.parse.urlencode(params))
    status, selections = saved(limit=1)
    need(status == 200 and isinstance(selections, dict) and len(selections.get('items', [])) == 1,
         'saved-favorites-session-list-missing')
    selection = selections['items'][0]
    need(set(selection) == {'guideId', 'name', 'sourceName', 'isFavorite', 'version', 'available'}
         and selection['guideId'] == guide_id and selection['isFavorite'] is True
         and selection['version'] == 1 and selection['available'] is True,
         'saved-favorites-session-list-invalid')
    case.safe(selections)
    need(case.host.send(anonymous, 'GET', '/guide/favorites?limit=1')[0] == 401,
         'saved-favorites-anonymous-list-allowed')
    for query in ('limit=0', 'limit=41', 'limit=1&limit=2', 'fromUtcMs=1', 'expectedActorUserId=other', 'cursor=bad!', 'cursor='):
        need(case.host.request('GET', '/guide/favorites?' + query)[0] == 422,
             'saved-favorites-invalid-query-accepted')
    with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
        owner, enabled, source_version = db.execute(
            'SELECT s.id,s.enabled,s.version FROM sources s JOIN source_guides g ON g.source_id=s.id WHERE g.id=?',
            (guide_id,)).fetchone()
        with db:
            db.execute('UPDATE sources SET enabled=0,version=version+1 WHERE id=?', (owner,))
    try:
        status, unavailable = saved(limit=1)
        need(status == 200 and unavailable['items'][0]['guideId'] == guide_id
             and unavailable['items'][0]['available'] is False and unavailable['items'][0]['version'] == 1,
             'saved-favorites-unavailable-selection-hidden')
    finally:
        with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
            with db:
                db.execute('UPDATE sources SET enabled=?,version=? WHERE id=?', (enabled, source_version, owner))
    result['checks'].append('session-saved-list-unavailable-independent-of-window-and-closed-query')
    status, conflict = case.host.request('PUT', path, {'isFavorite': False, 'expectedVersion': 0})
    need(status == 409 and isinstance(conflict, dict) and conflict.get('code') == 'favorite-version-conflict',
         'guide-favorite-stale-setter-conflict-missing')
    case.safe(conflict)
    preference(path, True, 1)
    preference(path, False, 2, 'PUT', {'isFavorite': False, 'expectedVersion': 1})
    preference(path, False, 2)
    status, empty = page(scope='favorites', limit=1)
    need(status == 200 and isinstance(empty, dict) and empty.get('items') == [] and empty.get('nextCursor') is None,
         'guide-favorites-unstar-still-listed')
    status, final = page()
    need(status == 200 and isinstance(final, dict), 'guide-favorites-final-list-invalid')
    expected = [dict(row, favoriteVersion=2) if row['id'] == guide_id else row for row in first['items']]
    need(final.get('items') == expected, 'guide-favorites-unrelated-guide-row-changed')
    result['checks'].append('stale-conflict-and-unstar-version-two')
    need(snapshot() == before, 'guide-favorites-mutated-business-state')
    need(case.fixture.counts() == hits, 'guide-favorites-fetched-provider-or-stream')
    result['checks'].append('business-state-and-provider-unchanged')
    # No requests during this observation: ordinary session renewal is allowed
    # above, while an idle private host must leave session rows alone.
    idle = sessions()
    m.threading.Event().wait(0.2)
    need(sessions() == idle, 'guide-favorites-idle-session-mutation')
    result['checks'].append('normal-session-idle-stable')
    # The supplied contract exposes start/stop, but no authenticated restart
    # helper or documented restart safety contract. Do not invent one here.
    result['checks'].append('restart-not-exercised-no-supported-helper-in-supplied-contract')
    result['passed'] = True
except Exception as error:
    result['failure'] = str(error) if isinstance(error, AssertionError) else 'guide-favorites-fixture-failed:' + type(error).__name__
finally:
    cleaned = case.doCleanups()
    temp = getattr(case, 'temp', None)
    result['cleanupVerified'] = bool(cleaned and temp is not None and not Path(temp.name).exists())
    result['passed'] = bool(result['passed'] and result['cleanupVerified'])
    if not result['cleanupVerified'] and result['failure'] is None:
        result['failure'] = 'guide-favorites-cleanup-failed'
print(json.dumps(result))
sys.exit(0 if result['passed'] else 1)
