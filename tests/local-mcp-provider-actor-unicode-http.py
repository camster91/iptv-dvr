"""One private native HTTP qualification for an unpaired actor surrogate."""
from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import sys

SPEC = importlib.util.spec_from_file_location(
    'provider_actor_unicode_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)
observations = {}


def qualify_unicode(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    before = g.snapshot(host)
    raw = b'{"expectedActorUserId":"\\uD800","expectedSourceVersion":1}'
    target = '/api/local-mcp/v1/control/providers/' + source + '/refresh'
    proof = g.auth.request_proof(key, 'POST', target, raw)
    response = g.send(machine, key, (target, raw, proof))
    dto = g.support.decode(response)
    code = dto.get('code') if isinstance(dto, dict) else None
    observations[case] = {
        'status': response[0] if type(response[0]) is int
        and 100 <= response[0] <= 599 else None,
        'code': code if isinstance(code, str) and code in (
            'machine-control-body-invalid', 'machine-control-read-unavailable')
        else 'unexpected-code'}
    g.need(before == g.snapshot(host) and server.counts() == g.ZERO,
           'unpaired-actor-refusal-side-effect')
    checks.append('unpaired-actor-native-state-and-network-readonly')
    g.need(response[0] == 422 and dto == {'code': 'machine-control-body-invalid'},
           'machine-provider-unpaired-actor-body-refusal')
    checks.extend(['signed-native-unpaired-actor-response',
                   'machine-provider-unpaired-actor-body-refusal'])
    key = None


def main():
    result = {'passed': False, 'case': {}, 'observation': {},
              'count': 0, 'cleanupVerified': False}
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
        case = g.run_case(artifact, 'unpaired-actor-string', qualify_unicode)
        result.update(passed=case['passed'], case=case,
                      observation=observations.get('unpaired-actor-string', {}),
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
