"""Proposal: private native HTTP tracer for actor-bound provider administration.

Parent owns execution. No provider requests, backend mocks or release acceptance.
The first unsupported LIST must fail as machine-provider-admin-missing.
"""
from __future__ import annotations

from copy import deepcopy
import importlib.util
import json
import os
from pathlib import Path
import sys
import uuid

SPEC = importlib.util.spec_from_file_location(
    'provider_admin_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)
observations = []
ROOT = '/api/local-mcp/v1/control/providers'
CODES = frozenset((
    'machine-control-body-invalid', 'machine-control-query-invalid',
    'provider-version-changed', 'machine-actor-changed',
    'provider-not-found', 'machine-method-not-allowed',
    'machine-route-not-found', 'machine-control-target-invalid',
    'provider-version-invalid', 'provider-command-cancelled',
    'machine-control-read-unavailable', 'machine-command-outcome-unknown'))
FIELDS = {'sourceId', 'name', 'enabled', 'version', 'lastImportMs',
          'playlistConfigured', 'epgConfigured', 'needsSecretProvisioning'}


def freeze(value):
    return json.dumps(value, ensure_ascii=True, allow_nan=False,
                      separators=(',', ':')).encode('utf-8')


def without_sources(snapshot):
    result = deepcopy(snapshot)
    result[0][0]['sources'] = []
    return result


def qualify_admin(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    baseline = g.snapshot(host)
    rows = host.rows('SELECT * FROM sources')
    g.need(len(rows) == 1 and rows[0]['id'] == source,
           'admin-fixture-source-invalid')
    original = dict(rows[0])
    g.need(original['version'] == 1 and original['enabled'] == 1
           and original['playlist_ref'] is not None
           and original['epg_ref'] is not None
           and server.counts() == g.ZERO, 'admin-baseline-invalid')
    target = ROOT + '/' + source
    query = ROOT + '?expectedActorUserId=' + actor

    def send(method, path, raw=b''):
        proof = g.auth.request_proof(key, method, path, raw)
        response = g.auth.Client.rawsend(machine, method, path, raw, proof)
        g.auth.verify_response(response, key, proof)
        dto = g.support.decode(response)
        code = dto.get('code') if isinstance(dto, dict) else None
        observations.append({
            'status': response[0] if type(response[0]) is int
            and 100 <= response[0] <= 599 else None,
            'code': code if isinstance(code, str) and code in CODES
            else (None if response[0] == 200 else 'unexpected-code')})
        g.need(not any(c.name == 'dvr_session' for c in machine.jar),
               'admin-machine-created-browser-session')
        return response[0], dto

    def readonly(before):
        g.need(g.snapshot(host) == before and server.counts() == g.ZERO,
               'admin-refusal-side-effect')

    def refuse(label, method, path, raw, status, code):
        before = g.snapshot(host)
        g.need(server.counts() == g.ZERO, 'admin-refusal-network-baseline')
        actual, dto = send(method, path, raw)
        readonly(before)
        g.need(actual == status and dto == {'code': code}, label)
        checks.append(label)

    def item(row):
        return {'sourceId': source, 'name': row['name'],
                'enabled': bool(row['enabled']), 'version': row['version'],
                'lastImportMs': row['last_import_ms'],
                'playlistConfigured': row['playlist_ref'] is not None,
                'epgConfigured': row['epg_ref'] is not None,
                'needsSecretProvisioning': row['playlist_ref'] is None
                or row['epg_ref'] is None}

    def receipt(dto, expected):
        g.need(isinstance(dto, dict) and set(dto) == FIELDS
               and dto == item(expected)
               and type(dto['version']) is int
               and all(type(dto[k]) is bool for k in (
                   'enabled', 'playlistConfigured', 'epgConfigured',
                   'needsSecretProvisioning'))
               and (dto['lastImportMs'] is None
                    or type(dto['lastImportMs']) is int),
               'admin-receipt-invalid')

    status, dto = send('GET', query)
    readonly(baseline)
    g.need(status == 200, 'machine-provider-admin-missing')
    g.need(isinstance(dto, dict)
           and set(dto) == {'items', 'nextAfter', 'unsupportedIds'}
           and dto['nextAfter'] is None
           and type(dto['unsupportedIds']) is int and dto['unsupportedIds'] == 0
           and isinstance(dto['items'], list) and len(dto['items']) <= 40,
           'admin-list-envelope-invalid')
    # The owned fixture contains exactly one source; exact keys prevent leaks.
    g.need(len(dto['items']) == 1, 'admin-list-fixture-count-invalid')
    receipt(dto['items'][0], original)
    ids = [entry['sourceId'] for entry in dto['items']]
    g.need(ids == sorted(ids), 'admin-list-order-invalid')
    checks.append('signed-admin-list')
    listed = dto['items'][0]
    status, dto = send('GET', target + '?expectedActorUserId=' + actor)
    readonly(baseline)
    g.need(status == 200 and dto == listed, 'admin-item-readback')
    receipt(dto, original)
    checks.append('admin-item-readback')
    other = str(uuid.uuid4())
    while other == actor:
        other = str(uuid.uuid4())
    refuse('admin-list-wrong-actor', 'GET',
           ROOT + '?expectedActorUserId=' + other, b'',
           409, 'machine-actor-changed')
    for label, path in (
            ('admin-list-extra-query', query + '&limit=40'),
            ('admin-list-duplicate-query', query + '&expectedActorUserId=' + actor),
            ('admin-list-missing-query', ROOT)):
        refuse(label, 'GET', path, b'', 422, 'machine-control-query-invalid')

    body = {'expectedActorUserId': actor, 'expectedSourceVersion': 1,
            'name': ' Renamed owned provider ', 'enabled': False,
            'clearPlaylist': False, 'clearEpg': False}

    def update(expected, label):
        before = g.snapshot(host)
        g.need(server.counts() == g.ZERO, 'admin-update-network-baseline')
        status, dto = send('POST', target, freeze(body))
        g.need(status == 200, label)
        receipt(dto, expected)
        g.need(host.rows('SELECT * FROM sources') == [expected]
               and without_sources(g.snapshot(host)) == without_sources(before)
               and server.counts() == g.ZERO, 'admin-update-side-effect')
        checks.append(label)

    renamed = dict(original, name=body['name'], enabled=0, version=2)
    update(renamed, 'admin-rename-disable-preserve')
    refuse('admin-stale-version', 'POST', target, freeze(body),
           409, 'provider-version-changed')
    body['expectedSourceVersion'] = 2
    refuse('admin-update-wrong-actor', 'POST', target,
           freeze(dict(body, expectedActorUserId=other)),
           409, 'machine-actor-changed')
    missing = str(uuid.uuid4())
    while missing == source:
        missing = str(uuid.uuid4())
    refuse('admin-unknown-source', 'POST', ROOT + '/' + missing,
           freeze(body), 404, 'provider-not-found')
    refuse('admin-read-unknown-source', 'GET',
           ROOT + '/' + missing + '?expectedActorUserId=' + actor,
           b'', 404, 'provider-not-found')
    refuse('admin-read-wrong-actor', 'GET',
           target + '?expectedActorUserId=' + other,
           b'', 409, 'machine-actor-changed')
    body['clearEpg'] = True
    cleared = dict(renamed, version=3, epg_ref=None)
    update(cleared, 'admin-clear-epg-deferred-gc')
    # Entire stream_secrets and secrets-file inventory remained byte-identical
    # in update(), including the detached EPG secret; no GC is permitted here.
    body.update(expectedSourceVersion=3, clearEpg=False)
    bad = [
        ('admin-empty-name', dict(body, name='')),
        ('admin-c1-control-name', dict(body, name='\u0085x')),
        ('admin-control-name', dict(body, name='bad\u0007name')),
        ('admin-long-name', dict(body, name='x' * 101)),
        ('admin-null-enabled', dict(body, enabled=None)),
        ('admin-string-clear', dict(body, clearPlaylist='false')),
        ('admin-extra-url', dict(body, playlistUrl='https://x.invalid/')),
        ('admin-missing-clear', {k: v for k, v in body.items()
                                 if k != 'clearEpg'}),
    ]
    for label, invalid in bad:
        refuse(label, 'POST', target, freeze(invalid),
               422, 'machine-control-body-invalid')
    duplicate = freeze(body)[:-1] + b',"name":"duplicate"}'
    refuse('admin-duplicate-name', 'POST', target, duplicate,
           422, 'machine-control-body-invalid')
    refuse('admin-read-missing-query', 'GET', target, b'',
           422, 'machine-control-query-invalid')
    refuse('admin-item-other-method', 'PUT', target, b'',
           405, 'machine-method-not-allowed')
    # POST Root is now provider create; an update-shaped body is a closed-body refusal.
    refuse('admin-post-root-update-body', 'POST', ROOT, freeze(body),
           422, 'machine-control-body-invalid')
    refuse('admin-post-item-query', 'POST',
           target + '?expectedActorUserId=' + actor, freeze(body),
           422, 'machine-control-target-invalid')
    for index, alias in enumerate((ROOT.replace('providers', 'Providers'),
                                   ROOT + '/', target + '/', ROOT + '/%41bc')):
        refuse('admin-target-alias-%d' % index, 'POST', alias, freeze(body),
               422, 'machine-control-target-invalid')
    refuse('admin-version-exhausted', 'POST', target,
           freeze(dict(body, expectedSourceVersion=9223372036854775807)),
           422, 'provider-version-invalid')
    body.update(clearPlaylist=True)
    playlist_cleared = dict(cleared, version=4, playlist_ref=None)
    update(playlist_cleared, 'admin-clear-playlist-alone-deferred-gc')
    body.update(expectedSourceVersion=4, clearPlaylist=False, enabled=True)
    reenabled = dict(playlist_cleared, version=5, enabled=1)
    update(reenabled, 'admin-enable-roundtrip')
    body.update(expectedSourceVersion=5, name=' ')
    spaced = dict(reenabled, version=6, name=' ')
    update(spaced, 'admin-space-only-name-preserved')
    body.update(expectedSourceVersion=6, clearPlaylist=True, clearEpg=True)
    both_cleared = dict(spaced, version=7)
    update(both_cleared, 'admin-clear-both-idempotent')

    for index in range(41):
        g.execute(host, 'INSERT INTO sources(id,name,enabled,version) VALUES(?,?,0,1)',
                  ('zz-page-%02d' % index, 'Pagination fixture'))
    baseline = g.snapshot(host)
    expected_ids = sorted(row['id'] for row in host.rows('SELECT id FROM sources'))

    def page(path, unsupported):
        status, dto = send('GET', path)
        readonly(baseline)
        g.need(status == 200 and isinstance(dto, dict)
               and set(dto) == {'items', 'nextAfter', 'unsupportedIds'}
               and type(dto['unsupportedIds']) is int
               and dto['unsupportedIds'] == unsupported
               and isinstance(dto['items'], list) and len(dto['items']) <= 40,
               'admin-page-envelope-invalid')
        for entry in dto['items']:
            g.need(isinstance(entry, dict) and set(entry) == FIELDS,
                   'admin-page-receipt-fields-invalid')
        return dto

    first = page(query, 0)
    g.need(len(first['items']) == 40
           and first['nextAfter'] == first['items'][-1]['sourceId'],
           'admin-first-page-invalid')
    second = page(query + '&after=' + first['nextAfter'], 0)
    combined = [entry['sourceId'] for entry in first['items'] + second['items']]
    g.need(second['nextAfter'] is None and len(second['items']) == 2
           and combined == expected_ids, 'admin-pagination-incomplete')
    checks.append('admin-pagination-over-forty')
    for label, path in (
            ('admin-after-first', ROOT + '?after=zz-page-00&expectedActorUserId=' + actor),
            ('admin-after-empty', query + '&after='),
            ('admin-after-duplicate', query + '&after=zz-page-00&after=zz-page-01'),
            ('admin-after-percent', query + '&after=%7A%7A-page-00'),
            ('admin-actor-percent', ROOT + '?expectedActorUserId=%' +
             format(ord(actor[0]), '02X') + actor[1:])):
        refuse(label, 'GET', path, b'', 422, 'machine-control-query-invalid')
    refuse('admin-read-extra-query', 'GET',
           target + '?expectedActorUserId=' + actor + '&after=zz-page-00',
           b'', 422, 'machine-control-query-invalid')
    g.execute(host, 'INSERT INTO sources(id,name,enabled,version) VALUES(?,?,0,1)',
              ('bad id', 'Unsupported fixture'))
    baseline = g.snapshot(host)
    first = page(query, 1)
    second = page(query + '&after=' + first['nextAfter'], 1)
    combined = [entry['sourceId'] for entry in first['items'] + second['items']]
    g.need(combined == expected_ids and 'bad id' not in combined
           and second['nextAfter'] is None, 'admin-unsupported-id-not-skipped')
    checks.append('admin-unsupported-id-counted-without-disclosure')
    previous_unsupported = first['unsupportedIds']
    for index in range(45):
        g.execute(host, 'INSERT INTO sources(id,name,enabled,version) VALUES(?,?,0,1)',
                  ('!bad-%02d' % index, 'Unsupported prefix fixture'))
    baseline = g.snapshot(host)
    unsupported = previous_unsupported + 45
    first = page(query, unsupported)
    first_ids = [entry['sourceId'] for entry in first['items']]
    g.need(first_ids == expected_ids[:40]
           and first['nextAfter'] == expected_ids[39]
           and not any('!' in source_id for source_id in first_ids),
           'admin-unsupported-prefix-first-page-invalid')
    checks.append('admin-unsupported-prefix-first-forty')
    second = page(query + '&after=' + first['nextAfter'], unsupported)
    second_ids = [entry['sourceId'] for entry in second['items']]
    g.need(first_ids + second_ids == expected_ids
           and second['nextAfter'] is None
           and not any('!' in source_id for source_id in second_ids),
           'admin-unsupported-prefix-pagination-invalid')
    checks.append('admin-unsupported-prefix-counted-without-disclosure')
    after = 'zz-page-00a'
    g.need(after not in expected_ids, 'admin-nonexistent-after-fixture-invalid')
    expected_after = [source_id for source_id in expected_ids if source_id > after]
    positioned = page(query + '&after=' + after, unsupported)
    positioned_ids = [entry['sourceId'] for entry in positioned['items']]
    g.need(positioned_ids == expected_after[:40]
           and all(source_id > after for source_id in positioned_ids)
           and positioned['nextAfter'] == (
               expected_after[39] if len(expected_after) > 40 else None)
           and not any('!' in source_id for source_id in positioned_ids),
           'admin-nonexistent-after-position-invalid')
    checks.append('admin-nonexistent-after-position')
    # Corrupt legacy rows: TEXT PRIMARY KEY permits NULL ids in SQLite rowid tables.
    for index in range(45):
        g.execute(host, 'INSERT INTO sources(id,name,enabled,version) VALUES(NULL,?,0,1)',
                  ('Null id fixture %02d' % index,))
    baseline = g.snapshot(host)
    unsupported += 45
    nulls = page(query, unsupported)
    g.need([entry['sourceId'] for entry in nulls['items']] == expected_ids[:40]
           and nulls['nextAfter'] == expected_ids[39],
           'admin-null-id-page-invalid')
    checks.append('admin-null-ids-bounded-and-counted')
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
                     artifact / 'wwwroot/index.html'):
            g.need(path.is_file(), 'required-artifact-or-tool-missing')
        case = g.run_case(artifact, 'provider-admin', qualify_admin)
        case['observations'] = observations
        result.update(passed=case['passed'], case=case,
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
