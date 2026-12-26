"""Private native Favorites INSERT/UPDATE ABORT HTTP qualification.
Parent executes RED/GREEN. No automatic resend; ABORT is not a lost COMMIT ack.
"""
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
import urllib.parse

spec = importlib.util.spec_from_file_location('favorites_fault_find', Path(__file__).with_name('core-find-http.py'))
assert spec is not None and spec.loader is not None
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)
case = m.FindTests('test_complete_get_flow_is_catalogue_and_provider_read_only')
result = {'passed': False, 'checks': [], 'cleanupVerified': False}


def sql(statement):
    with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
        with db:
            db.execute(statement)


def schema():
    with closing(sqlite3.connect(case.host.db.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as db:
        return db.execute('SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type,name,tbl_name,sql').fetchall()


def exact(path, guide, favorite, version):
    status, body = case.host.request('GET', path)
    m.need(status == 200 and body == {'guideId': guide, 'isFavorite': favorite,
           'version': version, 'available': True}, 'favorite-fault-exact-readback-invalid')
    m.need(type(body['isFavorite']) is bool and type(body['version']) is int
           and type(body['available']) is bool, 'favorite-fault-readback-types-invalid')
    case.safe(body)


try:
    m.need(os.name == 'nt', 'windows-real-dpapi-required')
    m.need(len(sys.argv) == 2, 'candidate-argument-required')
    m.ARTIFACT = (m.REPO / sys.argv[1]).resolve()
    m.need(m.ARTIFACT.is_relative_to(m.SCRATCH.resolve()), 'candidate-not-private-scratch')
    m.need((m.ARTIFACT / 'Dvr.Host.dll').is_file(), 'candidate-artifact-missing')
    case.setUp()
    with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
        guide = db.execute('SELECT id FROM source_guides ORDER BY id LIMIT 1').fetchone()[0]
    path = '/guide/channels/' + urllib.parse.quote(guide, safe='') + '/favorite'
    exact(path, guide, False, 0)
    hits = case.fixture.counts()
    for operation, favorite, version in (('INSERT', False, 0), ('UPDATE', True, 1)):
        trigger = 'private_favorites_fault_' + operation.lower()
        original_schema = schema()
        sql('CREATE TRIGGER ' + trigger + ' BEFORE ' + operation + ' ON guide_favorites '
            "BEGIN SELECT RAISE(ABORT,'private-favorites-sqlite-fault'); END")
        try:
            before, installed = case.snapshot(), schema()
            m.need(any(row[0] == 'trigger' and row[1] == trigger for row in installed),
                   'favorite-fault-trigger-install-unverified')
            status, body = case.host.request('PUT', path,
                {'isFavorite': not favorite, 'expectedVersion': version})
            m.need(status == 503 and body == {'type': 'about:blank',
                   'title': 'machine-command-outcome-unknown', 'status': 503,
                   'code': 'machine-command-outcome-unknown'},
                   'favorite-fault-http-contract-invalid')
            case.safe(body)
            exact(path, guide, favorite, version)
            m.need(case.snapshot() == before and schema() == installed,
                   'favorite-fault-mutated-native-state')
            m.need(case.fixture.counts() == hits, 'favorite-fault-provider-access')
            result['checks'].append('favorite-' + operation.lower() + '-abort-503-exact-unchanged')
        finally:
            sql('DROP TRIGGER IF EXISTS ' + trigger)
        m.need(schema() == original_schema, 'favorite-fault-trigger-cleanup-unverified')
        if operation == 'INSERT':
            # Separate fixture preparation after completed failure and exact readback.
            # Never resend the failed command.
            with closing(sqlite3.connect(case.host.db, timeout=5)) as db:
                actor = db.execute('SELECT id FROM users').fetchone()[0]
                with db:
                    db.execute('INSERT INTO guide_favorites(user_id,guide_id,is_favorite,version) VALUES(?,?,1,1)', (actor, guide))
            exact(path, guide, True, 1)
    result['passed'] = True
except Exception as error:
    result['failure'] = (str(error) if isinstance(error, AssertionError)
        and re.fullmatch('[a-z0-9-]{1,120}', str(error)) else 'favorite-fault-qualification-failed')
finally:
    cleaned = case.doCleanups()
    temp = getattr(case, 'temp', None)
    result['cleanupVerified'] = bool(cleaned and temp is not None and not Path(temp.name).exists())
    result['passed'] = bool(result['passed'] and result['cleanupVerified'])
result['count'] = len(result['checks'])
print(json.dumps(result, allow_nan=False))
sys.exit(0 if result['passed'] else 1)
