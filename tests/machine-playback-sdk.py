"""Private native machine playback contract through the delivered SDK bridge.

Synthetic nonmedia fixtures only. Uses the HTTP tracer's genuine native setup,
private lifecycle runner and SQLite helpers. No production adapter substitutes.
Run with pinned project Python and a private scratch candidate.
"""
from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid

SPEC = importlib.util.spec_from_file_location(
    'machine_playback_http', Path(__file__).with_name('machine-playback-http.py'))
assert SPEC is not None and SPEC.loader is not None
p = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(p)
r, a, g, need = p.r, p.a, p.g, p.need
MISSING = 'mcp-playback-tools-missing'
ACTOR = 'expected_actor_user_id'
TOOLS = {'create_playback_lease', 'get_playback_lease',
         'renew_playback_lease', 'release_playback_lease'}
API_READS = {'control_capabilities', 'health', 'settings',
             'list_jobs', 'list_recordings'}
METADATA = {'status', 'providers', 'find_shows', 'list_airings',
            'list_feeds', 'refresh_guide'}

# Discovery uses the official SDK and the packaged server, independently of the
# bridge's fixed allowlist. Application calls always use delivered call.py.
DISCOVERY = '''
import asyncio, json, os, sys
from mcp import ClientSession
from mcp.client.stdio import StdioServerParameters, stdio_client
async def main():
    params = StdioServerParameters(command=sys.executable, args=[
        sys.argv[1], '--scope', sys.argv[2], '--base-url', sys.argv[3],
        '--state-root', sys.argv[4], '--auth-mode', sys.argv[5]],
        env=dict(os.environ))
    with open(os.devnull, 'w', encoding='utf-8') as diagnostics:
        async with stdio_client(params, errlog=diagnostics) as (read, write):
            async with ClientSession(read, write, read_timeout_seconds=20.0) as session:
                await session.initialize()
                result = await session.list_tools()
                print(json.dumps({'tools': [
                    {'name': tool.name, 'schema': tool.input_schema}
                    for tool in result.tools]}, allow_nan=False))
try:
    asyncio.run(main())
except BaseException:
    print(json.dumps({'discoveryFailure': 'sdk-discovery-failed'}))
    sys.exit(1)
'''


def process(host, arguments, payload=None):
    env = {key: value for key, value in os.environ.items()
           if not key.upper().startswith('PYTHON')}
    with tempfile.TemporaryDirectory(
            prefix='machine-playback-sdk-', dir=g.core.SCRATCH) as scratch:
        env.update(TEMP=scratch, TMP=scratch, TMPDIR=scratch)
        try:
            completed = subprocess.run(
                [str(g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe'),
                 *arguments], input=payload, stdout=subprocess.PIPE,
                stderr=subprocess.PIPE, cwd=g.core.REPO, env=env,
                timeout=25, check=False)
        except subprocess.TimeoutExpired:
            raise AssertionError('sdk-helper-timeout') from None
    # Raw diagnostics never enter the result or an assertion message.
    need(len(completed.stdout) <= 262145, 'sdk-helper-output-too-large')
    try:
        reply = json.loads(completed.stdout.decode('utf-8'))
    except (UnicodeError, ValueError):
        raise AssertionError('sdk-helper-json-invalid') from None
    need(type(reply) is dict, 'sdk-helper-object-required')
    return completed.returncode, reply


def call(host, name, arguments, first=False):
    status, reply = process(host, [
        str(g.core.REPO / 'tools/dvr-mcp/call.py'), '--scope', 'full',
        '--base-url', host.origin, '--state-root', str(host.state)],
        json.dumps({'tool': name, 'arguments': arguments},
                   allow_nan=False).encode('utf-8'))
    if first and status == 1 and reply == {
            'bridgeFailure': {'code': 'bridge-tool-unavailable',
                              'outcome': 'unknown'}}:
        # This is the exact delivered helper's local missing-tool envelope.
        # No HTTP fallback, fabricated receipt or automatic retry follows.
        raise AssertionError(MISSING)
    need(status == 0 and 'bridgeFailure' not in reply,
         'sdk-helper-execution-failed')
    need(type(reply.get('isError')) is bool
         and type(reply.get('content')) is list
         and type(reply.get('structuredContent')) is dict,
         'sdk-helper-result-invalid')
    texts = reply['content']
    need(len(texts) == 1 and type(texts[0]) is dict
         and texts[0].get('type') == 'text'
         and type(texts[0].get('text')) is str,
         'sdk-helper-text-result-invalid')
    try:
        text = json.loads(texts[0]['text'])
    except ValueError:
        raise AssertionError('sdk-helper-text-json-invalid') from None
    need(text == reply['structuredContent'], 'sdk-helper-dual-result-mismatch')
    return reply


def inventory(host, scope, mode='legacy'):
    status, reply = process(host, [
        '-c', DISCOVERY, str(g.core.REPO / 'tools/dvr-mcp/server.py'),
        scope, host.origin, str(host.state), mode])
    need(status == 0 and set(reply) == {'tools'}
         and type(reply['tools']) is list, 'sdk-discovery-failed')
    tools = reply['tools']
    need(all(type(tool) is dict and set(tool) == {'name', 'schema'}
             and type(tool['name']) is str for tool in tools),
         'sdk-discovery-shape-invalid')
    names = [tool['name'] for tool in tools]
    need(len(names) == len(set(names)), 'sdk-discovery-duplicate-tool')
    return {tool['name']: tool['schema'] for tool in tools}


def qualify(host, server, case, checks, work):
    host.env['Dvr__PlaybackLeaseSeconds'] = '30'
    host.env['Dvr__PlaybackRenewSeconds'] = '2'
    actor, source, key, machine, probe = r.login_fixture(host, server, False)
    key = machine = probe = None
    sessions = host.rows('SELECT id FROM sessions ORDER BY id')
    sources = host.rows('SELECT * FROM sources ORDER BY id')
    catalogue = {table: host.rows('SELECT * FROM ' + table)
                 for table in ('channels', 'programmes', 'stream_secrets',
                               'guide_airings')}
    need(bool(sessions) and server.counts() == g.ZERO,
         'sdk-playback-native-setup-invalid')
    checks.append('genuine-native-host-dpapi-browser-login-zero-network')

    def invariants():
        need(host.rows('SELECT id FROM sessions ORDER BY id') == sessions,
             'sdk-playback-browser-session-baseline-changed')
        need(host.rows('SELECT * FROM sources ORDER BY id') == sources,
             'sdk-playback-sources-changed')
        need(all(host.rows('SELECT * FROM ' + table) == baseline
                 for table, baseline in catalogue.items()),
             'sdk-playback-catalogue-changed')
        need(server.counts() == g.ZERO, 'sdk-playback-network-used')

    rid, jid = uuid.uuid4().hex, uuid.uuid4().hex
    now = int(time.time() * 1000)
    r.insert_fixture_row(host, 'jobs', {
        'id': jid, 'recording_id': rid, 'programme_id': None,
        'channel_id': 'synthetic-unresolved-channel',
        'title': 'Synthetic nonmedia SDK playback fixture',
        'state': 'scheduled', 'start_ms': now + 86400000,
        'end_ms': now + 86460000, 'created_ms': now,
        'pre_padding_seconds': 0, 'post_padding_seconds': 0, 'version': 1})
    r.insert_fixture_row(host, 'recordings', {
        'id': rid, 'job_id': jid,
        'title': 'Synthetic nonmedia SDK playback fixture',
        'status': 'growing', 'capture_phase': 'scheduled',
        'deletion_state': 'none', 'has_media': 0, 'created_ms': now,
        'started_ms': None, 'finished_ms': None, 'keep_flag': 1,
        'gap_count': 0, 'coverage_uncertain': 0, 'version': 1})
    jobs = host.rows('SELECT * FROM jobs WHERE id=?', (jid,))
    recordings = host.rows('SELECT * FROM recordings WHERE id=?', (rid,))
    need(len(jobs) == len(recordings) == 1
         and jobs[0]['recording_id'] == rid
         and jobs[0]['state'] == 'scheduled'
         and recordings[0]['job_id'] == jid
         and recordings[0]['has_media'] == 0
         and recordings[0]['keep_flag'] == 1
         and recordings[0]['deletion_state'] == 'none',
         'sdk-playback-synthetic-fixture-readback-invalid')
    owner = 'Owned.literal-' + uuid.uuid4().hex

    def args(identity=None, who=owner, expected=actor):
        value = {ACTOR: expected, 'owner_id': who}
        value['recording_id' if identity is None else 'lease_id'] = (
            rid if identity is None else identity)
        return value

    # First delivered application call is a valid playback create. Missing-tool
    # RED is recognized only from call.py's exact known failure envelope.
    first_reply = call(host, 'create_playback_lease', args(), first=True)
    invariants()
    need({item['name'] for item in host.rows(
        'PRAGMA table_info(machine_playback_leases)')} == p.COLUMNS,
        'sdk-playback-native-schema-invalid')

    def rows():
        return host.rows('SELECT * FROM machine_playback_leases ORDER BY id')

    def browsers():
        return host.rows('SELECT * FROM playback_leases ORDER BY id')

    browser_baseline = browsers()
    need(browser_baseline == [], 'sdk-playback-browser-lease-baseline-invalid')

    def row(identity):
        found = host.rows('SELECT * FROM machine_playback_leases WHERE id=?',
                          (identity,))
        need(len(found) == 1, 'sdk-playback-native-row-not-unique')
        return found[0]

    def receipt(reply, state, identity=None):
        if reply['isError'] is not False:
            dto = reply.get('structuredContent', {})
            code = dto.get('code', 'unknown') if type(dto) is dict else 'invalid'
            need(type(code) is str and code.replace('-', '').isalnum(), 'sdk-playback-error-code-invalid')
            raise AssertionError('sdk-playback-receipt-error-' + code)
        dto = reply['structuredContent']
        need(set(dto) == p.FIELDS, 'sdk-playback-flat-receipt-shape-invalid')
        need(type(dto['id']) is str and bool(dto['id'])
             and (identity is None or dto['id'] == identity)
             and dto['recordingId'] == rid and dto['ownerId'] == owner
             and dto['actorUserId'] == actor
             and type(dto['actorAuthVersion']) is int
             and dto['actorAuthVersion'] == 1 and dto['state'] == state
             and type(dto['leaseSeconds']) is int and dto['leaseSeconds'] == 30
             and type(dto['renewAfterSeconds']) is int
             and dto['renewAfterSeconds'] == 2,
             'sdk-playback-receipt-values-invalid')
        native = row(dto['id'])
        need(native['recording_id'] == rid and native['owner_id'] == owner
             and native['actor_user_id'] == actor
             and native['actor_auth_version'] == 1
             and type(native['expires_ms']) is int
             and native['expires_ms'] == p.utc_ms(dto['expiresAtUtc'])
             and ((type(native['ended_ms']) is int) if state == 'released'
                  else native['ended_ms'] is None),
             'sdk-playback-native-receipt-readback-invalid')
        if state == 'expired':
            need(native['expires_ms'] <= int(time.time() * 1000),
                 'sdk-playback-expiry-not-elapsed')
        need(browsers() == browser_baseline,
             'sdk-playback-browser-leases-mutated')
        invariants()
        return dto

    def invoke(name, identity=None, state='active'):
        before = rows()
        dto = receipt(call(host, name, args(identity)), state, identity)
        after = rows()
        if name == 'get_playback_lease':
            need(after == before, 'sdk-playback-get-mutated-rows')
        elif name == 'create_playback_lease':
            need(len(after) == len(before) + 1
                 and [item for item in after if item['id'] != dto['id']] == before,
                 'sdk-playback-create-unrelated-row-mutation')
        else:
            need([item for item in after if item['id'] != identity] ==
                 [item for item in before if item['id'] != identity],
                 'sdk-playback-mutation-changed-unrelated-row')
        return dto

    def refused(name, arguments, code, unsigned=False):
        before, before_browser = rows(), browsers()
        reply = call(host, name, arguments)
        # SafeError becomes exactly {'code': code}; it is not an HTTP receipt.
        accepted = {code, 'response-authentication-failed', 'csrf-unavailable'} if unsigned else {code}
        dto = reply['structuredContent']
        need(reply['isError'] is True and set(dto) == {'code'}
             and type(dto['code']) is str and dto['code'] in accepted,
             'sdk-playback-refusal-invalid')
        if unsigned:
            checks.append('sdk-held-' + name.replace('_', '-') + '-finite-' + dto['code'])
        need(rows() == before and browsers() == before_browser,
             'sdk-playback-denied-mutation-changed-native-rows')
        invariants()

    first = receipt(first_reply, 'active')
    identity = first['id']
    need(len(rows()) == 1, 'sdk-playback-first-create-row-count-invalid')
    observed = invoke('get_playback_lease', identity)
    need(observed == first, 'sdk-playback-get-changed-receipt')
    renewed = invoke('renew_playback_lease', identity)
    need(p.utc_ms(renewed['expiresAtUtc']) > p.utc_ms(first['expiresAtUtc']),
         'sdk-playback-renew-did-not-extend')
    before_release = row(identity)
    released = invoke('release_playback_lease', identity, 'released')
    need(row(identity)['expires_ms'] == before_release['expires_ms'],
         'sdk-playback-release-changed-expiry')
    released_rows = rows()
    need(invoke('release_playback_lease', identity, 'released') == released
         and rows() == released_rows, 'sdk-playback-release-not-idempotent')
    need(invoke('get_playback_lease', identity, 'released') == released,
         'sdk-playback-released-get-invalid')
    refused('renew_playback_lease', args(identity), 'playback-lease-expired')
    checks.append('delivered-helper-create-get-renew-release-native-flat-receipts')

    full = inventory(host, 'full')
    need(TOOLS <= set(full), MISSING)
    for name in TOOLS:
        fields = {ACTOR, 'owner_id',
                  'recording_id' if name == 'create_playback_lease' else 'lease_id'}
        schema = full[name]
        need(type(schema) is dict and schema.get('type') == 'object'
             and type(schema.get('properties')) is dict
             and set(schema['properties']) == fields
             and type(schema.get('required')) is list
             and len(schema['required']) == len(fields)
             and set(schema['required']) == fields
             and schema.get('additionalProperties') is False,
             'sdk-playback-discovered-schema-invalid')
    need(set(inventory(host, 'metadata')) == METADATA,
         'sdk-playback-metadata-inventory-changed')
    need(set(inventory(host, 'full', 'api-credential')) == API_READS,
         'sdk-playback-api-read-inventory-changed')
    invariants()
    checks.append('official-sdk-initialize-list-full-playback-metadata6-api5')

    for name in ('get_playback_lease', 'renew_playback_lease',
                 'release_playback_lease'):
        refused(name, args(identity, who=owner.swapcase()),
                'playback-lease-not-found')
    wrong_actor = actor.swapcase()
    need(wrong_actor != actor, 'sdk-playback-actor-case-fixture-invalid')
    for name in TOOLS:
        refused(name, args(None if name == 'create_playback_lease' else identity,
                           expected=wrong_actor), 'machine-actor-changed')
    checks.append('sdk-owner-not-found-and-expected-actor-refusals-native-unchanged')

    users = host.rows('SELECT * FROM users WHERE id=?', (actor,))
    need(len(users) == 1 and users[0]['auth_version'] == 1,
         'sdk-playback-revocation-baseline-invalid')
    need(g.execute(host, 'UPDATE users SET auth_version=2 WHERE id=? '
                   'AND auth_version=1', (actor,)) == 1,
         'sdk-playback-revocation-write-invalid')
    try:
        need(host.rows('SELECT * FROM users WHERE id=?', (actor,)) ==
             [dict(users[0], auth_version=2)],
             'sdk-playback-revocation-readback-invalid')
        for name in TOOLS:
            refused(name, args(None if name == 'create_playback_lease' else identity),
                    'machine-actor-revoked')
    finally:
        need(g.execute(host, 'UPDATE users SET auth_version=1 WHERE id=? '
                       'AND auth_version=2', (actor,)) == 1,
             'sdk-playback-private-actor-restore-invalid')
        need(host.rows('SELECT * FROM users WHERE id=?', (actor,)) == users,
             'sdk-playback-private-actor-restore-readback-invalid')
    checks.append('sdk-revoked-real-user-all-four-refused-private-version-restored')

    def health(count, state):
        before = rows()
        reply = call(host, 'health', {ACTOR: actor})
        need(reply['isError'] is False,
             'sdk-playback-health-unavailable-' + state)
        activity = reply['structuredContent'].get('activity')
        need(type(activity) is dict
             and type(activity.get('machinePlaybackLeases')) is int
             and activity['machinePlaybackLeases'] == count
             and activity.get('machinePlaybackState') == 'supported'
             and activity.get('quiescenceState') == state
             and activity.get('canStop') is False
             and activity.get('stopAuthorization') == 'unavailable'
             and activity.get('browserPlaybackLeases') == 0
             and activity.get('futureScheduledJobs') == 1,
             'sdk-playback-health-census-invalid')
        need(rows() == before and browsers() == browser_baseline,
             'sdk-playback-health-mutated-native-rows')
        invariants()

    health(0, 'open')
    held_lease = invoke('create_playback_lease')
    health(1, 'open')
    hold_status, hold_dto = a.request(host, 'POST', '/activity/quiescence',
                                    {'drainTimeoutMs': 1000, 'holdMs': 30000})
    need(hold_status == 200 and type(hold_dto) is dict
         and hold_dto.get('quiescenceState') == 'held'
         and hold_dto.get('machinePlaybackLeases') == 1
         and hold_dto.get('futureScheduledJobs') == 1
         and hold_dto.get('canStop') is False
         and hold_dto.get('stopAuthorization') == 'unavailable'
         and type(hold_dto.get('id')) is str, 'sdk-playback-hold-receipt-invalid')
    hold = hold_dto['id']
    try:
        refused('create_playback_lease', args(), 'activity-quiescing', unsigned=True)
        refused('renew_playback_lease', args(held_lease['id']),
                'activity-quiescing', unsigned=True)
        health(1, 'held')
        checks.append('sdk-held-create-renew-fail-closed-health-supported-one')
    finally:
        status, _ = a.request(host, 'DELETE', '/activity/quiescence/' + hold)
        need(status == 204, 'sdk-playback-original-hold-release-invalid')
    invoke('release_playback_lease', held_lease['id'], 'released')
    health(0, 'open')
    checks.append('sdk-health-supported-zero-one-original-hold-released')

    expiring = invoke('create_playback_lease')
    before_expiry = rows()
    deadline = time.monotonic() + 33
    while int(time.time() * 1000) <= p.utc_ms(expiring['expiresAtUtc']):
        need(time.monotonic() < deadline, 'sdk-playback-thirty-second-expiry-timeout')
        time.sleep(.05)
    expired = invoke('get_playback_lease', expiring['id'], 'expired')
    need(expired['expiresAtUtc'] == expiring['expiresAtUtc'],
         'sdk-playback-expired-get-changed-expiry')
    refused('renew_playback_lease', args(expiring['id']), 'playback-lease-expired')
    need(rows() == before_expiry and row(expiring['id'])['ended_ms'] is None,
         'sdk-playback-expiry-resurrected-or-cleaned-row')
    health(0, 'open')
    checks.append('sdk-actual-thirty-second-expiry-readonly-renew-refused-no-resurrection')
    need(host.rows('SELECT * FROM jobs WHERE id=?', (jid,)) == jobs
         and host.rows('SELECT * FROM recordings WHERE id=?', (rid,)) == recordings,
         'sdk-playback-synthetic-lifecycle-changed')
    invariants()
    checks.append('final-native-sessions-catalogue-sources-zero-network-invariants')


def main():
    result = {'passed': False, 'scope': 'private-native-machine-playback-sdk',
              'case': {}, 'count': 0, 'cleanupVerified': False}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() ==
             (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        need(artifact.is_relative_to(g.core.SCRATCH.resolve()),
             'candidate-not-private-scratch')
        for path in (g.core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json',
                     artifact / 'wwwroot/index.html',
                     g.core.REPO / 'tools/dvr-mcp/call.py',
                     g.core.REPO / 'tools/dvr-mcp/server.py'):
            need(path.is_file(), 'required-artifact-or-tool-missing')

        def traced(host, server, name, checks, work):
            try:
                return qualify(host, server, name, checks, work)
            except AssertionError as error:
                if str(error) in {MISSING, 'sdk-playback-health-unavailable-open',
                                  'sdk-playback-health-unavailable-held'}:
                    result['observedFailure'] = str(error)
                raise

        case = g.run_case(artifact, 'machine-playback-sdk', traced)
        result.update(case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'],
                      passed=case['passed'] and case['cleanupVerified'] is True)
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
