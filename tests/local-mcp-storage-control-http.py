"""Private native storage-policy HTTP acceptance; Windows, Python 3.11.
No providers, capture, browser login, production parameters or retention consent.
Unknown delivery fails without retry. Parent owns execution and RED/GREEN.
"""
from __future__ import annotations
from contextlib import closing
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from urllib.parse import urlencode

SPEC = importlib.util.spec_from_file_location(
    'storage_write_fixture', Path(__file__).with_name('local-mcp-control-writes-http.py'))
assert SPEC is not None and SPEC.loader is not None
writes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(writes)
fixture, auth, core, base, need = (writes.fixture, writes.auth, writes.core,
                                  writes.base, writes.need)
CHECKS = []
PATH = fixture.PREFIX + 'settings/storage'
RESERVE, QUOTA = 1048576, 1073741824


def freeze(value):
    return value if isinstance(value, bytes) else json.dumps(
        value, separators=(',', ':'), allow_nan=False).encode('utf-8')


def exercise(host):
    base.exercise(host)  # Actual setup, exact existing actor, full restart, safe reads.
    credential = host.state / 'local-mcp/credential.dpapi'
    encrypted = credential.read_bytes()
    key = auth.unprotect(credential)
    client = auth.Client(host.origin)  # Separate anonymous cookie jar.
    actor = host.rows('SELECT id FROM users')[0]['id']
    csrf_result = client.send('GET', '/api/v1/csrf')
    need(csrf_result[0] == 200, 'csrf-prerequisite-not-200')
    csrf = json.loads(csrf_result[2]).get('csrfToken')
    need(isinstance(csrf, str) and len(csrf) >= 32, 'csrf-invalid')
    need(any(c.name == 'dvr_csrf' and c.value == csrf for c in client.jar),
         'csrf-cookie-missing')
    client.csrf = csrf
    original = {k: host.env[k] for k in ('Dvr__LocalMcpScope',
                'Dvr__LocalMcpActorUserId', 'Dvr__LocalMcpActorAuthVersion')}

    def get_settings():
        target = fixture.PREFIX + 'settings?' + urlencode({'expectedActorUserId': actor})
        proof = auth.request_proof(key, 'GET', target, b'')
        response = client.rawsend('GET', target, b'', proof)
        auth.verify_response(response, key, proof)
        need(response[0] == 200, 'settings-read-failed')
        # This is the intended settings disclosure, including the private root.
        dto = json.loads(response[2])
        need(isinstance(dto, dict), 'settings-object-required')
        return dto

    settings = get_settings()
    literal = settings.get('storageRoot')
    version = settings.get('version')
    need(isinstance(literal, str) and literal, 'actual-storage-root-required')
    need(type(version) is int and version > 0, 'actual-settings-version-required')
    media = core.beneath(Path(literal), host.root)
    need(not media.exists(), 'fixture-media-root-must-be-absent')
    need(settings.get('storageRootApproved') is False
         and settings.get('storagePolicyApproved') is False
         and all(settings.get(k) is None for k in
                 ('usedBytes', 'freeSpaceReserveBytes', 'quotaBytes')),
         'initial-storage-disclosure-invalid')
    initial = writes.row(writes.database(host), 'settings', 1)
    need(initial['retention_enabled'] == 0 and initial['version'] == version,
         'initial-private-policy-invalid')
    valid = {'expectedActorUserId': actor, 'expectedSettingsVersion': version,
             'expectedStorageRoot': literal, 'freeSpaceReserveBytes': RESERVE,
             'quotaBytes': QUOTA, 'approveStorageRoot': True,
             'approveStoragePolicy': True}

    def identity():
        if not media.exists():
            return None
        need(media.is_dir() and not any(media.iterdir()), 'unexpected-media-content')
        stat = media.stat()
        need(stat.st_ino != 0, 'native-directory-identity-unavailable')
        return stat.st_dev, stat.st_ino

    def post(label, value, statuses=(422,), success=False, target=PATH, legacy=False):
        # Probe the real legacy DTO, not a malformed machine-only body rejected by binding.
        legacy_fields = {'freeSpaceReserveBytes', 'quotaBytes', 'approveStorageRoot',
                         'approveStoragePolicy', 'expectedStorageRoot'}
        payload = freeze({k: v for k, v in value.items() if k in legacy_fields}
                         if legacy else value)  # Freeze exact bytes once.
        before = writes.database(host)
        baseline = base.snapshot(host.db)
        files, secrets = fixture.inventory(host), auth.secret_files(host.state)
        prior_identity = identity()
        accepted = False
        try:
            if legacy:
                proof = auth.request_proof(key, 'PATCH', target, payload)
                response = client.rawsend('PATCH', target, payload, proof)
            else:
                response = writes.signed_post(client, target, key, payload)
            if label == 'first-root-guard':
                need(response[0] not in (404, 405), 'machine-storage-control-missing')
            need(response[0] in statuses, 'storage-' + label + '-status-' + str(response[0]))
            if not success:
                fixture.error_body(response)
                need(writes.database(host) == before and base.snapshot(host.db) == baseline,
                     'refusal-mutated-database')
            else:
                dto = json.loads(response[2])
                request = json.loads(payload)
                expected_version = request['expectedSettingsVersion'] + 1
                need(isinstance(dto, dict) and type(dto.get('settingsVersion')) is int
                     and dto['settingsVersion'] == expected_version
                     and dto.get('storageRoot') == literal
                     and dto.get('storageRootApproved') is True
                     and dto.get('storagePolicyApproved') is True
                     and type(dto.get('freeSpaceReserveBytes')) is int
                     and dto['freeSpaceReserveBytes'] == request['freeSpaceReserveBytes']
                     and type(dto.get('quotaBytes')) is int
                     and dto['quotaBytes'] == request['quotaBytes'], 'storage-receipt-invalid')
                after = writes.database(host)
                current = writes.row(after, 'settings', 1)
                need(all(isinstance(current[k], str) and current[k]
                         for k in ('root_volume', 'root_file_id')),
                     'native-root-identity-not-persisted')
                fields = {'version': expected_version, 'storage_approved': 1,
                          'reserve_bytes': request['freeSpaceReserveBytes'],
                          'quota_bytes': request['quotaBytes'],
                          'root_volume': current['root_volume'],
                          'root_file_id': current['root_file_id']}
                writes.assert_delta(before, after, [('settings', 1, fields)])
                need(current['retention_enabled'] == 0, 'approval-enabled-retention')
                observed_identity = identity()
                need(observed_identity is not None, 'approved-root-not-created')
                if prior_identity is not None:
                    old = writes.row(before, 'settings', 1)
                    need(observed_identity == prior_identity and all(
                        old[k] == current[k] for k in ('root_volume', 'root_file_id')),
                        'policy-update-rebound-root')
                observed = get_settings()
                need(observed.get('version') == expected_version
                     and observed.get('storageRoot') == literal
                     and observed.get('storageRootApproved') is True
                     and observed.get('storagePolicyApproved') is True
                     and observed.get('retentionExecutionEnabled') is False
                     and observed.get('freeSpaceReserveBytes') == request['freeSpaceReserveBytes']
                     and observed.get('quotaBytes') == request['quotaBytes'],
                     'approved-settings-roundtrip-invalid')
                accepted = True
            CHECKS.append(label)
        finally:
            if not success:
                need(writes.database(host) == before and base.snapshot(host.db) == baseline,
                     'refused-storage-mutated-state')
                need(identity() == prior_identity and fixture.inventory(host) == files,
                     'refused-storage-created-or-rebound-root')
            elif accepted:
                need(identity() is not None, 'approved-root-disappeared')
            need(credential.read_bytes() == encrypted, 'credential-changed')
            need(auth.secret_files(host.state) == secrets, 'secret-files-changed')
            need(not any(c.name == 'dvr_session' for c in client.jar),
                 'browser-session-created')

    post('first-root-guard', dict(valid, expectedStorageRoot=literal + '-changed'), (409,))
    post('future-version', dict(valid, expectedSettingsVersion=version + 1), (409,))
    changed_case = ''.join(c.swapcase() if c.isalpha() else c for c in literal)
    need(changed_case != literal, 'case-probe-unavailable')
    post('ordinal-root-case', dict(valid, expectedStorageRoot=changed_case), (409,))
    post('wrong-actor', dict(valid, expectedActorUserId='private-other-actor'), (409,))
    for field in valid:
        missing = dict(valid)
        del missing[field]
        post('missing-' + field.lower(), missing)
        if field.startswith('approve'):
            values = (False, None, 0, 1, 'true')
        elif field in ('expectedActorUserId', 'expectedStorageRoot'):
            values = (None, 1, False, {}, [])
        else:
            values = (None, True, False, 1.0, '1', 0, -1)
        for index, value in enumerate(values):
            post('invalid-' + field.lower() + '-' + str(index), dict(valid, **{field: value}))
    post('quota-equals-reserve', dict(valid, quotaBytes=RESERVE))
    post('quota-below-reserve', dict(valid, quotaBytes=RESERVE - 1))
    for field in ('extra', 'retentionEnabled', 'storageRoot'):
        post('unknown-' + field.lower(), dict(valid, **{field: True}))
    for query in ('?extra=1', '?expectedActorUserId=' + actor, '?quotaBytes=1'):
        post('query-' + str(len(CHECKS)), valid, target=PATH + query)
    raw = freeze(valid)
    for field, value in valid.items():
        duplicate = raw[:-1] + b',' + freeze(field) + b':' + freeze(value) + b'}'
        post('duplicate-' + field.lower(), duplicate)
    post('legacy-before-approval', valid, (401,), target='/api/v1/settings', legacy=True)
    frozen_original = freeze(valid)
    post('approve-private-storage', frozen_original, (200,), success=True)
    post('fresh-nonce-old-body', frozen_original, (409,))
    updated = dict(valid, expectedSettingsVersion=version + 1, quotaBytes=2 * QUOTA)
    post('explicit-private-policy-update', updated, (200,), success=True)
    current = dict(updated, expectedSettingsVersion=version + 2)
    post('approved-wrong-root', dict(current, expectedStorageRoot=literal + '-changed'), (409,))
    post('approved-stale-version', updated, (409,))
    post('legacy-after-approval', current, (401,), target='/api/v1/settings', legacy=True)
    fixture.mutate(host, 'UPDATE users SET auth_version=2 WHERE id=?', (actor,))
    try:
        post('live-actor-revocation', current, (403, 409))
    finally:
        fixture.mutate(host, 'UPDATE users SET auth_version=1 WHERE id=?', (actor,))

    def restart(binding):
        core.stop(host.p)
        need(host.p.poll() is not None, 'owned-host-stop-unverified')
        for field in original:
            host.env.pop(field, None)
        host.env.update(binding)
        core.memory_guard()
        need(base.launch(host) == {'setupRequired': False}, 'restart-setup-unhealthy')
        need(credential.read_bytes() == encrypted, 'restart-changed-credential')

    for label, binding in (
        ('default-scope', {k: v for k, v in original.items() if k != 'Dvr__LocalMcpScope'}),
        ('metadata-scope', dict(original, Dvr__LocalMcpScope='metadata')),
        ('invalid-grant', dict(original, Dvr__LocalMcpActorAuthVersion='bad')),
        ('unknown-actor', dict(original, Dvr__LocalMcpActorUserId='private-missing-actor'))):
        try:
            restart(binding)
            post(label, current, (403,))  # Baselines captured after restart.
        finally:
            restart(original)
    get_settings()


def main():
    result: dict[str, object] = {'passed': False, 'checkNames': CHECKS,
                                'count': 0, 'cleanupVerified': False}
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
        root = core.beneath(Path(tempfile.mkdtemp(prefix='storage-control-', dir=core.SCRATCH)), core.SCRATCH)
        env = core.child_env()
        env.update(TEMP=str(root), TMP=str(root), TMPDIR=str(root), Dvr__LocalMcpEnabled='true',
                   DVR_ALLOW_SYNTHETIC_LOOPBACK='false', DVR_TEST_FAKE_SECRET_STORE='false', DVR_TEST_SKIP_ACL='false')
        host = core.Host(artifact, root, env)
        exercise(host)
        result['passed'] = True
    except Exception as error:
        label = str(error)
        result['failure'] = label if isinstance(error, AssertionError) and re.fullmatch(
            '[a-z0-9-]{1,120}', label) else 'storage-control-acceptance-failed'
    finally:
        try:
            if host is not None:
                need(host.p is None or isinstance(host.p, subprocess.Popen), 'owned-process-invalid')
                core.stop(host.p)
                need(host.p is None or host.p.poll() is not None, 'owned-host-stop-unverified')
                for log in host.logs:
                    log.close()
            if root is not None:
                shutil.rmtree(core.beneath(root, core.SCRATCH))
            result['cleanupVerified'] = root is None or not root.exists()
        except Exception:
            result.update(passed=False, cleanupFailure='owned-fixture-cleanup-failed')
        result['count'] = len(CHECKS)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
