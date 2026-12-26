"""Private native/official-SDK health observation across browser quiescence."""
from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

SPEC = importlib.util.spec_from_file_location(
    'activity_quiescence_races',
    Path(__file__).with_name('activity-quiescence-races-http.py'))
assert SPEC is not None and SPEC.loader is not None
races = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(races)
a, g, need = races.a, races.g, races.need


def health(host, actor, state):
    python = g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe'
    helper = g.core.REPO / 'tools/dvr-mcp/call.py'
    env = {key: value for key, value in os.environ.items()
           if not key.upper().startswith('PYTHON')}
    envelope = {'tool': 'health',
                'arguments': {'expected_actor_user_id': actor}}
    with tempfile.TemporaryDirectory(
            prefix='activity-sdk-', dir=g.core.SCRATCH) as scratch:
        env.update(TMP=scratch, TEMP=scratch, TMPDIR=scratch)
        try:
            completed = subprocess.run(
                [str(python), str(helper), '--scope', 'full',
                 '--base-url', host.origin, '--state-root', str(host.state)],
                input=json.dumps(envelope, allow_nan=False).encode('utf-8'),
                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                env=env, cwd=g.core.REPO, timeout=25, check=False)
        except subprocess.TimeoutExpired:
            raise AssertionError('sdk-helper-timeout') from None
    need(len(completed.stdout) <= 262145, 'sdk-helper-output-too-large')
    try:
        reply = json.loads(completed.stdout.decode('utf-8'))
    except (UnicodeError, ValueError):
        raise AssertionError('sdk-helper-json-invalid') from None
    need(completed.returncode == 0 and isinstance(reply, dict)
         and 'bridgeFailure' not in reply, 'sdk-helper-execution-failed')
    need(type(reply.get('isError')) is bool
         and isinstance(reply.get('content'), list), 'sdk-helper-result-invalid')
    unavailable = ('sdk-health-unavailable-during-held-quiescence'
                   if state == 'held' else 'sdk-health-unavailable-open')
    need(reply['isError'] is False, unavailable)
    structured = reply.get('structuredContent')
    need(isinstance(structured, dict), 'sdk-health-structured-content-invalid')
    a.snapshot(structured.get('activity'), state)


def qualify(host, server, case, checks, work):
    actor, source, key, machine, probe = races.login_fixture(host, server, False)
    key = machine = probe = None
    checks.append('genuine-native-setup-and-browser-relogin')
    baseline = host.rows('SELECT * FROM sources WHERE id=?', (source,))
    need(len(baseline) == 1 and server.counts() == g.ZERO,
         'sdk-source-baseline-invalid')
    health(host, actor, 'open')
    checks.append('official-sdk-open-health-activity-no-stop-authority')
    identity = a.begin(host, 30000)
    try:
        health(host, actor, 'held')
        checks.append('official-sdk-held-health-zero-operations-no-stop-authority')
    finally:
        try:
            a.refusal(a.request(host, 'POST', '/sources', {
                'id': source, 'name': 'Owned refused SDK rename', 'enabled': True}),
                503, 'activity-quiescing')
            need(host.rows('SELECT * FROM sources WHERE id=?', (source,))
                 == baseline and server.counts() == g.ZERO,
                 'sdk-held-mutation-changed-source-or-network')
            checks.append('held-browser-mutation-refused-source-unchanged-zero-streams')
        finally:
            status, _ = a.request(
                host, 'DELETE', '/activity/quiescence/' + identity)
            need(status == 204, 'sdk-original-hold-release-invalid')
            a.read_activity(host, 'open')
            need(host.rows('SELECT * FROM sources WHERE id=?', (source,))
                 == baseline and server.counts() == g.ZERO,
                 'sdk-final-source-or-network-changed')
            checks.append('original-hold-released-source-unchanged-zero-streams')


def main():
    result = {'passed': False, 'scope': 'private-native-official-sdk-activity',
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
                     g.core.REPO / 'tools/dvr-mcp/call.py'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        def traced(host, server, name, checks, work):
            try:
                return qualify(host, server, name, checks, work)
            except AssertionError as error:
                if str(error) == 'sdk-health-unavailable-during-held-quiescence':
                    result['observedFailure'] = str(error)
                raise
        case = a.g.run_case(artifact, 'activity-quiescence-sdk', traced)
        result.update(case=case, count=case['count'],
                      cleanupVerified=case['cleanupVerified'],
                      passed=case['passed'] and case['cleanupVerified'] is True)
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
