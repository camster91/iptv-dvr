"""Private native HTTP activity/quiescence tracer; missing route is expected RED.

Invoke with pinned project Python and a private scratch CANDIDATE. Uses genuine
Windows DPAPI/ACL setup and UI login. No service, SDK or release acceptance.
"""
from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import sys
import time
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timezone

SPEC = importlib.util.spec_from_file_location(
    'activity_quiescence_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)
need = g.need
LIMIT = 65536


def request(host, method, path, body=None, opener=None):
    raw = None if body is None else json.dumps(body, allow_nan=False).encode('utf-8')
    req = urllib.request.Request(
        host.origin + '/api/v1' + path, data=raw, method=method,
        headers={'Origin': host.origin, 'X-DVR-CSRF': host.token,
                 'Content-Type': 'application/json', 'Accept': 'application/json'})
    try:
        response = (opener if opener is not None else host.opener).open(req, timeout=5)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        status = response.code
        json_response = response.headers.get_content_type() == 'application/json'
        data = response.read(LIMIT + 1)
    need(len(data) <= LIMIT, 'activity-response-too-large')
    # Old Host falls through to its HTML SPA even for missing API paths.
    return status, json.loads(data) if data and json_response else None


def refusal(response, status, code):
    need(response == (status, {'code': code}), code + '-response-invalid')


def snapshot(dto, state):
    need(isinstance(dto, dict), 'activity-object-required')
    need(dto.get('canStop') is False
         and dto.get('stopAuthorization') == 'unavailable'
         and type(dto.get('machinePlaybackLeases')) is int
         and dto['machinePlaybackLeases'] == 0
         and dto.get('machinePlaybackState') == 'supported'
         and dto.get('admissionCoverage') == 'http-and-hosted-producers'
         and dto.get('quiescenceState') == state,
         'activity-authority-or-state-invalid')
    for name in ('activeOperations', 'browserPlaybackLeases',
                 'unreleasedIngestLeases', 'unresolvedFinalizationOutputs',
                 'activeJobs', 'futureScheduledJobs'):
        need(type(dto.get(name)) is int and dto[name] >= 0
             and (name == 'activeOperations' and state != 'held' or dto[name] == 0),
             'activity-zero-' + name.lower() + '-invalid')


def read_activity(host, state):
    status, dto = request(host, 'GET', '/activity')
    need(status not in (404, 405) and isinstance(dto, dict), 'activity-route-missing-expected-red')
    need(status == 200, 'activity-get-not-200')
    snapshot(dto, state)
    return dto


def begin(host, hold_ms):
    status, dto = request(host, 'POST', '/activity/quiescence',
                          {'drainTimeoutMs': 1000, 'holdMs': hold_ms})
    need(status == 200, 'activity-begin-not-200')
    snapshot(dto, 'held')
    identity = dto.get('id')
    need(isinstance(identity, str), 'activity-hold-id-missing')
    try:
        parsed = uuid.UUID(identity)
        expires = datetime.fromisoformat(dto['expiresAtUtc'].replace('Z', '+00:00'))
    except (ValueError, TypeError, KeyError, AttributeError):
        raise AssertionError('activity-hold-receipt-invalid') from None
    need(parsed.int != 0 and expires.tzinfo is not None
         and expires.utcoffset() == timezone.utc.utcoffset(expires),
         'activity-hold-receipt-invalid')
    return identity


def qualify(host, server, case, checks, work):
    login = {}
    original = host.request

    def capture(method, path, *args, **kwargs):
        if method == 'POST' and path == '/session':
            payload = args[0] if args else kwargs.get('body')
            if isinstance(payload, dict):
                login.update(username=payload.get('username'),
                             password=payload.get('password'))
        return original(method, path, *args, **kwargs)

    try:
        host.request = capture
        try:
            # Native helper creates a genuine source and logs the browser out.
            actor, source, key, machine, probe = g.setup(host, server, False)
        finally:
            host.request = original
        key = None
        need(set(login) == {'username', 'password'}
             and all(isinstance(value, str) and value for value in login.values()),
             'actual-login-unavailable')
        host.token = host.request('GET', '/csrf')['csrfToken']
        host.request('POST', '/session', login)
    finally:
        host.request = original
        login.clear()
    need(any(cookie.name == 'dvr_session' for handler in host.opener.handlers
             if hasattr(handler, 'cookiejar') for cookie in handler.cookiejar),
         'actual-ui-session-missing')
    checks.append('genuine-native-setup-and-browser-relogin')

    # First feature probe: the old artifact must fail here, before any hold.
    read_activity(host, 'open')
    checks.append('activity-baseline-zero-no-stop-authority-no-machine-count')
    baseline = host.rows('SELECT * FROM sources WHERE id=?', (source,))
    need(len(baseline) == 1 and server.counts() == g.ZERO,
         'activity-source-baseline-invalid')
    rename = {'id': source, 'name': 'Owned activity renamed fixture', 'enabled': True}
    target = '/sources'

    identity = begin(host, 1000)
    checks.append('authenticated-begin-held-zero-operations')
    read_activity(host, 'held')
    checks.append('activity-control-get-excluded-from-operations')
    refusal(request(host, 'POST', target, rename),
            503, 'activity-quiescing')
    need(host.rows('SELECT * FROM sources WHERE id=?', (source,)) == baseline
         and server.counts() == g.ZERO,
         'held-rename-mutated-source-or-network')
    checks.append('held-authenticated-rename-refused-native-source-unchanged')

    wrong = str(uuid.uuid4())
    need(uuid.UUID(wrong) != uuid.UUID(identity), 'wrong-hold-id-collision')
    refusal(request(host, 'DELETE', '/activity/quiescence/' + wrong),
            404, 'activity-quiescence-not-found')
    read_activity(host, 'held')
    checks.append('wrong-release-not-found-preserves-hold')
    refusal(request(host, 'POST', '/activity/quiescence',
                    {'drainTimeoutMs': 1000, 'holdMs': 1000}),
            409, 'activity-quiescence-conflict')
    read_activity(host, 'held')
    checks.append('competing-begin-conflict-preserves-hold')

    status, _ = request(host, 'DELETE', '/activity/quiescence/' + identity)
    need(status in (200, 204), 'activity-release-not-successful')
    read_activity(host, 'open')
    checks.append('matching-release-opens-admission')
    status, _ = request(host, 'POST', target, rename)
    need(status in (200, 201, 204), 'open-source-rename-not-successful')
    renamed = host.rows('SELECT * FROM sources WHERE id=?', (source,))
    need(len(renamed) == 1 and renamed[0]['name'] == rename['name']
         and renamed[0]['name'] != baseline[0]['name']
         and server.counts() == g.ZERO,
         'open-source-rename-not-persisted-or-network-used')
    checks.append('released-legitimate-source-rename-persisted-without-network')

    begin(host, 150)
    # Real elapsed time; bounded polling uses the control exception only.
    time.sleep(.16)
    deadline = time.monotonic() + 3
    while True:
        status, dto = request(host, 'GET', '/activity')
        need(status == 200 and isinstance(dto, dict), 'expiry-activity-get-invalid')
        state = dto.get('quiescenceState')
        need(state in ('held', 'open'), 'expiry-quiescence-state-invalid')
        snapshot(dto, state)
        if state == 'open':
            break
        need(time.monotonic() < deadline, 'activity-hold-expiry-timeout')
        time.sleep(.025)
    checks.append('short-hold-real-elapsed-expiry-opens-within-three-seconds')

    refusal(request(host, 'POST', '/activity/quiescence',
                    {'drainTimeoutMs': 0, 'holdMs': 1000}),
            422, 'activity-quiescence-invalid')
    read_activity(host, 'open')
    checks.append('invalid-begin-422-preserves-open-admission')
    anonymous = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), g.support.NoRedirect())
    status, _ = request(host, 'GET', '/activity', opener=anonymous)
    need(status == 401, 'anonymous-activity-not-401')
    checks.append('anonymous-activity-401')
    need(host.rows('SELECT * FROM sources WHERE id=?', (source,)) == renamed
         and server.counts() == g.ZERO,
         'activity-final-source-or-network-changed')
    checks.append('final-native-source-and-owned-network-invariants')


def main():
    result = {'passed': False, 'scope': 'private-native-activity-quiescence',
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
                     artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        def traced(host, server, name, checks, work):
            try:
                return qualify(host, server, name, checks, work)
            except AssertionError as error:
                # Only literal assertion labels authored in this tracer.
                label = str(error)
                if label in ('activity-route-missing-expected-red',):
                    result['observedFailure'] = label
                raise
        case = g.run_case(artifact, 'activity-quiescence', traced)
        result.update(passed=case['passed'], case=case,
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
