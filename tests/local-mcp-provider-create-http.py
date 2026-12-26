"""Proposal: private native HTTP tracer for actor-bound provider CREATE.

Parent owns execution. Links remain provisioned through authenticated UI.
The first unsupported CREATE must fail as machine-provider-create-missing.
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
    'provider_create_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)
observations = []
ROOT = '/api/local-mcp/v1/control/providers'
CODES = frozenset((
    'machine-control-body-invalid', 'machine-actor-changed',
    'provider-already-exists', 'provider-limit-reached',
    'machine-method-not-allowed', 'machine-route-not-found',
    'machine-control-target-invalid', 'provider-command-cancelled',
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


def qualify_create(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    rows = host.rows('SELECT * FROM sources')
    g.need(len(rows) == 1 and rows[0]['id'] == source
           and rows[0]['version'] == 1 and rows[0]['enabled'] == 1
           and rows[0]['playlist_ref'] is not None
           and rows[0]['epg_ref'] is not None
           and server.counts() == g.ZERO, 'create-baseline-invalid')
    original = dict(rows[0])
    new_id = 'create_' + uuid.uuid4().hex
    body = {'expectedActorUserId': actor, 'newSourceId': new_id,
            'expectedAbsent': True, 'name': ' Empty owned provider ',
            'enabled': False}

    def send(method, path, raw=b''):
        g.need(server.counts() == g.ZERO, 'create-probe-network-baseline')
        proof = g.auth.request_proof(key, method, path, raw)
        response = g.auth.Client.rawsend(machine, method, path, raw, proof)
        g.auth.verify_response(response, key, proof)
        dto = g.support.decode(response)
        code = dto.get('code') if isinstance(dto, dict) else None
        observations.append({
            'status': response[0] if type(response[0]) is int
            and 100 <= response[0] <= 599 else None,
            'code': code if isinstance(code, str) and code in CODES
            else (None if response[0] in (200, 201) else 'unexpected-code')})
        g.need(not any(c.name == 'dvr_session' for c in machine.jar),
               'create-machine-created-browser-session')
        g.need(server.counts() == g.ZERO, 'create-probe-provider-contact')
        return response[0], dto

    def readonly(before):
        g.need(g.snapshot(host) == before and server.counts() == g.ZERO,
               'create-readonly-side-effect')

    def refuse(label, method, path, raw, status, code):
        before = g.snapshot(host)
        actual, dto = send(method, path, raw)
        readonly(before)
        g.need(actual == status and dto == {'code': code}, label)
        checks.append(label)

    def expected_item(identifier, name, enabled):
        return {'sourceId': identifier, 'name': name, 'enabled': enabled,
                'version': 1, 'lastImportMs': None,
                'playlistConfigured': False, 'epgConfigured': False,
                'needsSecretProvisioning': True}

    def receipt(dto, expected):
        g.need(isinstance(dto, dict) and set(dto) == FIELDS
               and dto == expected and type(dto['version']) is int
               and all(type(dto[field]) is bool for field in (
                   'enabled', 'playlistConfigured', 'epgConfigured',
                   'needsSecretProvisioning'))
               and dto['lastImportMs'] is None, 'create-receipt-invalid')

    if case == 'provider-create-limit':
        for index in range(39):
            g.need(g.execute(
                host, 'INSERT INTO sources(id,name,enabled,version) VALUES(?,?,0,1)',
                ('quota_%02d' % index, 'Owned quota fixture')) == 1,
                'create-quota-insert-invalid')
        g.need(len(host.rows('SELECT id FROM sources')) == 40,
               'create-quota-baseline-invalid')
        refuse('create-forty-source-limit', 'POST', ROOT, freeze(body),
               409, 'provider-limit-reached')
        key = None
        return

    def create(command, label):
        before = g.snapshot(host)
        prior = host.rows('SELECT * FROM sources ORDER BY id COLLATE BINARY')
        status, dto = send('POST', ROOT, freeze(command))
        after = g.snapshot(host)
        if status != 201:
            readonly(before)
        g.need(status == 201, label)
        expected = expected_item(command['newSourceId'], command['name'],
                                 command['enabled'])
        receipt(dto, expected)
        inserted = host.rows('SELECT * FROM sources WHERE id=?',
                             (command['newSourceId'],))
        g.need(len(inserted) == 1, 'create-row-count-invalid')
        row = inserted[0]
        g.need(row['id'] == command['newSourceId']
               and row['name'] == command['name']
               and type(row['enabled']) is int
               and row['enabled'] == int(command['enabled'])
               and type(row['version']) is int and row['version'] == 1
               and row['playlist_ref'] is None and row['epg_ref'] is None
               and row['last_import_ms'] is None
               and row['last_import_error'] is None,
               'create-row-invalid')
        current = host.rows('SELECT * FROM sources ORDER BY id COLLATE BINARY')
        g.need(current == sorted(prior + inserted, key=lambda entry: entry['id'])
               and without_sources(after) == without_sources(before)
               and server.counts() == g.ZERO, 'create-publication-side-effect')
        checks.append(label)
        return expected

    created = create(body, 'machine-provider-create-missing')
    checks.append('signed-create-empty-disabled')
    refuse('create-replay-collision', 'POST', ROOT, freeze(body),
           409, 'provider-already-exists')
    refuse('create-existing-never-updates', 'POST', ROOT,
           freeze(dict(body, newSourceId=source, name='Must not replace',
                       enabled=False)), 409, 'provider-already-exists')
    g.need(host.rows('SELECT * FROM sources WHERE id=?', (source,)) == [original],
           'create-existing-source-changed')
    other = uuid.uuid4().hex
    while other == actor:
        other = uuid.uuid4().hex
    fresh = dict(body, newSourceId='fresh_' + uuid.uuid4().hex)
    refuse('create-wrong-actor', 'POST', ROOT,
           freeze(dict(fresh, expectedActorUserId=other)),
           409, 'machine-actor-changed')
    invalid = [
        ('create-absence-false', dict(fresh, expectedAbsent=False)),
        ('create-absence-missing', {k: v for k, v in fresh.items()
                                    if k != 'expectedAbsent'}),
        ('create-extra-url', dict(fresh, url='https://x.invalid/')),
        ('create-extra-playlist-url', dict(fresh, playlistUrl='https://x.invalid/')),
        ('create-path-id', dict(fresh, newSourceId='../x')),
        ('create-long-id', dict(fresh, newSourceId='x' * 129)),
        ('create-empty-id', dict(fresh, newSourceId='')),
        ('create-empty-name', dict(fresh, name='')),
        ('create-long-name', dict(fresh, name='x' * 101)),
        ('create-utf16-long-name', dict(fresh, name='\U0001f600' * 51)),
        ('create-c0-name', dict(fresh, name='bad\u0007name')),
        ('create-c1-name', dict(fresh, name='bad\u0085name')),
        ('create-null-enabled', dict(fresh, enabled=None)),
        ('create-string-enabled', dict(fresh, enabled='false')),
        ('create-missing-enabled', {k: v for k, v in fresh.items()
                                    if k != 'enabled'}),
    ]
    for label, command in invalid:
        refuse(label, 'POST', ROOT, freeze(command),
               422, 'machine-control-body-invalid')
    refuse('create-duplicate-name', 'POST', ROOT,
           freeze(fresh)[:-1] + b',"name":"duplicate"}',
           422, 'machine-control-body-invalid')
    refuse('create-escaped-property', 'POST', ROOT,
           freeze(fresh).replace(b'"name":', b'"na\\u006de":', 1),
           422, 'machine-control-body-invalid')

    baseline = g.snapshot(host)
    status, dto = send('GET', ROOT + '?expectedActorUserId=' + actor)
    readonly(baseline)
    g.need(status == 200 and isinstance(dto, dict)
           and set(dto) == {'items', 'nextAfter', 'unsupportedIds'}
           and dto['nextAfter'] is None
           and type(dto['unsupportedIds']) is int and dto['unsupportedIds'] == 0
           and isinstance(dto['items'], list) and len(dto['items']) == 2,
           'create-list-envelope-invalid')
    ids = [entry['sourceId'] for entry in dto['items']]
    g.need(ids == sorted([source, new_id]), 'create-list-targets-invalid')
    for entry in dto['items']:
        g.need(isinstance(entry, dict) and set(entry) == FIELDS,
               'create-list-item-fields-invalid')
    receipt(next(entry for entry in dto['items']
                 if entry['sourceId'] == new_id), created)
    checks.append('create-root-get-retained')
    status, dto = send('GET', ROOT + '/' + new_id
                       + '?expectedActorUserId=' + actor)
    readonly(baseline)
    g.need(status == 200, 'create-item-readback-status')
    receipt(dto, created)
    checks.append('create-item-readback')
    create(dict(fresh, name=' ', enabled=True),
           'create-explicit-enabled-space-name-preserved')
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
        case = g.run_case(artifact, 'provider-create', qualify_create)
        case['observations'] = list(observations)
        result.update(passed=case['passed'], case=case,
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
        if case['passed']:
            observations.clear()
            limit = g.run_case(artifact, 'provider-create-limit', qualify_create)
            limit['observations'] = list(observations)
            case['limitCase'] = limit
            result.update(passed=case['passed'] and limit['passed'],
                          count=case['count'] + limit['count'],
                          cleanupVerified=case['cleanupVerified']
                          and limit['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
