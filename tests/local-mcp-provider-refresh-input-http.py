"""Private native HTTP qualification for strict provider refresh inputs."""
from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import sys
import uuid

SPEC = importlib.util.spec_from_file_location(
    'provider_refresh_strict_input_guards',
    Path(__file__).with_name('local-mcp-provider-refresh-guards-http.py'))
assert SPEC is not None and SPEC.loader is not None
g = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(g)
observations = {}
CODES = ('machine-control-body-invalid', 'provider-version-changed',
         'machine-actor-changed', 'machine-control-target-invalid',
         'provider-not-found', 'machine-method-not-allowed')


def qualify_inputs(host, server, case, checks, work):
    actor, source, key, machine, probe = g.setup(host, server, True)
    checks.append('native-ui-full-actor-baseline')
    before = g.snapshot(host)
    g.need(server.counts() == g.ZERO, 'strict-input-baseline-network-invalid')
    canonical = '/api/local-mcp/v1/control/providers/' + source + '/refresh'
    ACTOR = json.dumps(actor).encode('utf-8')
    current = (b'{"expectedActorUserId":' + ACTOR
               + b',"expectedSourceVersion":1}')

    def probe_input(name, raw, expected_status, expected_code,
                    target=canonical, method='POST'):
        observations[case] = {'name': name, 'status': None, 'code': None}
        proof = g.auth.request_proof(key, method, target, raw)
        response = g.auth.Client.rawsend(machine, method, target, raw, proof)
        g.auth.verify_response(response, key, proof)
        dto = g.support.decode(response)
        code = dto.get('code') if isinstance(dto, dict) else None
        observations[case].update(
            status=response[0] if type(response[0]) is int
            and 100 <= response[0] <= 599 else None,
            code=code if isinstance(code, str) and code in CODES
            else 'unexpected-code')
        g.need(g.snapshot(host) == before and server.counts() == g.ZERO,
               'strict-input-refusal-side-effect')
        g.need(not any(c.name == 'dvr_session' for c in machine.jar),
               'strict-input-created-browser-session')
        g.need(response[0] == expected_status
               and dto == {'code': expected_code},
               'strict-input-refusal-envelope-invalid')
        checks.append(name)

    escaped_actor = (b'"\\u' + ('%04X' % ord(actor[0])).encode('ascii')
                     + actor[1:].encode('ascii') + b'"')
    bodies = [
        ('omitted-actor', b'{"expectedSourceVersion":1}'),
        ('omitted-version', b'{"expectedActorUserId":' + ACTOR + b'}'),
        ('extra-url', current[:-1] + b',"url":"https://rejected.invalid/"}'),
        ('duplicate-actor', current[:-1] + b',"expectedActorUserId":'
         + ACTOR + b'}'),
        ('duplicate-version', current[:-1] + b',"expectedSourceVersion":1}'),
        ('escaped-property', b'{"expectedActorUser\\u0049d":' + ACTOR
         + b',"expectedSourceVersion":1}'),
        ('wrong-property-case', b'{"ExpectedActorUserId":' + ACTOR
         + b',"expectedSourceVersion":1}'),
        ('escaped-actual-actor', b'{"expectedActorUserId":' + escaped_actor
         + b',"expectedSourceVersion":1}'),
        ('empty-body', b''),
        ('array-root', b'[]'),
        ('nested-root', b'{"wrapper":' + current + b'}'),
        ('invalid-utf8', b'\xff'),
    ]
    for name, token in (
            ('actor-null', b'null'), ('actor-true', b'true'),
            ('actor-number', b'1'), ('actor-object', b'{}'),
            ('actor-nested-object', b'{"nested":{}}'),
            ('actor-unpaired-surrogate', b'"\\uD800"')):
        bodies.append((name, b'{"expectedActorUserId":' + token
                       + b',"expectedSourceVersion":1}'))
    for name, token in (
            ('version-null', b'null'), ('version-true', b'true'),
            ('version-false', b'false'), ('version-zero', b'0'),
            ('version-negative', b'-1'), ('version-string', b'"1"'),
            ('version-fraction', b'1.0'), ('version-exponent', b'1e0'),
            ('version-overflow', b'9223372036854775808')):
        bodies.append((name, b'{"expectedActorUserId":' + ACTOR
                       + b',"expectedSourceVersion":' + token + b'}'))
    for name, raw in bodies:
        probe_input(name, raw, 422, 'machine-control-body-invalid')
    for name, version in (('changed-version', 2),
                          ('max-int64-version', 9223372036854775807)):
        raw = (b'{"expectedActorUserId":' + ACTOR
               + b',"expectedSourceVersion":' + str(version).encode('ascii')
               + b'}')
        probe_input(name, raw, 409, 'provider-version-changed')
    other_actor = str(uuid.uuid4())
    while other_actor == actor:
        other_actor = str(uuid.uuid4())
    raw = json.dumps({'expectedActorUserId': other_actor,
                      'expectedSourceVersion': 1}).encode('utf-8')
    probe_input('different-actor', raw, 409, 'machine-actor-changed')
    escaped_source = '%%%02X' % ord(source[0]) + source[1:]
    for name, target in (
            ('query-target', canonical + '?a=1'),
            ('case-alias-target', canonical.replace('/providers/', '/Providers/')),
            ('trailing-slash-target', canonical + '/'),
            ('escaped-source-target', '/api/local-mcp/v1/control/providers/'
             + escaped_source + '/refresh')):
        probe_input(name, current, 422, 'machine-control-target-invalid', target)
    missing = str(uuid.uuid4())
    while missing == source:
        missing = str(uuid.uuid4())
    probe_input('missing-source', current, 404, 'provider-not-found',
                '/api/local-mcp/v1/control/providers/' + missing + '/refresh')
    probe_input('get-method', b'', 405, 'machine-method-not-allowed',
                method='GET')
    key = None


def main():
    result = {'passed': False, 'case': {}, 'lastProbe': {},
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
        case = g.run_case(artifact, 'strict-input', qualify_inputs)
        result.update(passed=case['passed'], case=case,
                      lastProbe=observations.get('strict-input', {}),
                      count=case['count'], cleanupVerified=case['cleanupVerified'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] and result['cleanupVerified'] else 1


if __name__ == '__main__':
    sys.exit(main())
