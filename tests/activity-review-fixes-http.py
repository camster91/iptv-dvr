"""Private native HTTP regressions; no production, SDK or provider execution."""
from __future__ import annotations
import argparse
import http.client
import importlib.util
import io
import ipaddress
import json
import os
from pathlib import Path
import re
import select
import socket
import sys
import time
import urllib.error
import urllib.parse
import urllib.request


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


a = load('review_activity', 'activity-quiescence-http.py')
r = load('review_races', 'activity-quiescence-races-http.py')
g, need = a.g, a.need
VARIANTS = ('canonical', 'uppercase', 'trailing-slash')
CASES = ('anonymous', 'invalid-mac') + tuple('route-variants/' + v for v in VARIANTS)


def request(host, method, path, body=None, timeout=.4):
    raw = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(host.origin + path, data=raw, method=method,
        headers={'Origin': host.origin, 'X-DVR-CSRF': host.token,
                 'Content-Type': 'application/json', 'Accept': 'application/json'})
    try:
        response = host.opener.open(req, timeout=timeout)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        data = response.read(a.LIMIT + 1)
        need(len(data) <= a.LIMIT, 'behavior-response-too-large')
        return response.code, (json.loads(data) if data and
            response.headers.get_content_type() == 'application/json' else None)


def zero(host, checks):
    deadline, consecutive = time.monotonic() + 5, 0
    while time.monotonic() < deadline:
        status, dto = request(host, 'GET', '/api/v1/activity')
        need(status == 200 and isinstance(dto, dict), 'behavior-cleanup-activity-invalid')
        consecutive = consecutive + 1 if dto.get('activeOperations') == 0 else 0
        if consecutive == 3:
            checks.append('all-sockets-closed-actual-activity-zero-three-probes')
            return
        time.sleep(.04)
    raise AssertionError('behavior-socket-cleanup-activity-not-zero')


def machine_headers(machine, key, path):
    headers = dict(g.auth.request_proof(key, 'POST', path, b'{'))
    signatures = [k for k in headers if k.lower().endswith('-signature')]
    need(len(signatures) == 1, 'prereq-machine-proof-unavailable')
    headers[signatures[0]] = '0' * 64
    return headers


def finite503(data, eof):
    if b'\r\n\r\n' not in data:
        return False
    class MemorySocket:
        def makefile(self, *args, **kwargs):
            return io.BytesIO(data)
    response = http.client.HTTPResponse(MemorySocket())
    try:
        response.begin()
        need(response.status == 503, 'behavior-partial-request-unexpected-response')
        if response.length is None and not response.chunked and not eof:
            return False
        response.read()
        return True
    except (http.client.IncompleteRead, http.client.BadStatusLine):
        return False


def flood(host, server, name, checks, work, evidence):
    actor, source, key, _, _ = r.login_fixture(host, server, False)
    a.read_activity(host, 'open')
    machine = g.client(host)
    checks.append('genuine-browser-login-and-anonymous-double-submit-csrf')
    target = '/api/v1/sources' if name == 'anonymous' else '/api/local-mcp/v1/control/providers/refresh'
    headers = {} if name == 'anonymous' else machine_headers(machine, key, target)
    cookie_request = urllib.request.Request(host.origin + target)
    machine.jar.add_cookie_header(cookie_request)
    headers = {k: v for k, v in headers.items() if k.lower() not in
               ('content-length', 'connection', 'cookie', 'origin', 'x-dvr-csrf')}
    headers.update({'Host': urllib.parse.urlsplit(host.origin).netloc,
        'Origin': host.origin, 'X-DVR-CSRF': machine.csrf,
        'Cookie': cookie_request.get_header('Cookie', ''), 'Content-Length': '4096',
        'Content-Type': 'application/json', 'Connection': 'close'})
    payload = ('POST ' + target + ' HTTP/1.1\r\n' + ''.join(
        k + ': ' + v + '\r\n' for k, v in headers.items()) + '\r\n').encode() + b'{'
    address = urllib.parse.urlsplit(host.origin)
    need(ipaddress.ip_address(address.hostname).is_loopback, 'prereq-loopback-required')
    sockets, offsets, buffers, rejected = [], {}, {}, set()
    evidence['socketCleanupVerified'] = False
    try:
        started = time.monotonic()
        for _ in range(128):
            sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            sockets.append(sock)
            sock.setblocking(False)
            sock.connect_ex((address.hostname, address.port))
            offsets[sock], buffers[sock] = 0, b''
        stable, previous, next_probe = 0, None, started
        while True:
            need(time.monotonic() - started < 2, 'prereq-establish-barrier-under-two-seconds')
            live = [s for s in sockets if s not in rejected]
            readable, writable, exceptional = select.select(live,
                [s for s in live if offsets[s] < len(payload)], live, .005)
            need(not exceptional, 'prereq-loopback-socket-exception')
            for sock in writable:
                need(sock.getsockopt(socket.SOL_SOCKET, socket.SO_ERROR) == 0,
                     'prereq-loopback-connect-failed')
                try:
                    offsets[sock] += sock.send(payload[offsets[sock]:])
                except BlockingIOError:
                    pass
            for sock in readable:
                try:
                    chunk = sock.recv(65536)
                except BlockingIOError:
                    continue
                buffers[sock] += chunk
                need(len(buffers[sock]) <= a.LIMIT, 'behavior-rejection-too-large')
                if finite503(buffers[sock], not chunk):
                    rejected.add(sock)
                elif not chunk:
                    raise AssertionError('behavior-rejection-not-finite-503')
            if time.monotonic() >= next_probe and all(v == len(payload) for v in offsets.values()):
                remaining = 2 - (time.monotonic() - started)
                status, dto = request(host, 'GET', '/api/v1/activity', timeout=min(.15, max(.001, remaining)))
                need(status == 200 and isinstance(dto, dict), 'behavior-barrier-activity-invalid')
                count = dto.get('activeOperations')
                stable = stable + 1 if type(count) is int and count == previous and count in (16, 128) else 0
                previous, next_probe = count, time.monotonic() + .02
                if stable >= 2 and len(rejected) == 128 - count:
                    break
        need(time.monotonic() - started < 2, 'prereq-establish-barrier-under-two-seconds')
        checks.append('counted-inflight-barrier-' + str(count) + '-finite503-' + str(len(rejected)))
        status, _ = request(host, 'GET', '/api/v1/sources')
        need(not (count == 128 and status == 503), 'preauth-starves-authenticated-work')
        need(status == 200, 'behavior-authenticated-sources-not-200')
        checks.append('authenticated-browser-sources-200-during-partial-post-barrier')
        signed_path = '/api/local-mcp/v1/control/settings?' + urllib.parse.urlencode({'expectedActorUserId': actor})
        proof = g.auth.request_proof(key, 'GET', signed_path)
        signed = g.auth.Client.rawsend(machine, 'GET', signed_path, b'', proof)
        g.auth.verify_response(signed, key, proof)
        need(signed[0] == 200, 'bodyless-authenticated-machine-work-starved')
        checks.append('actual-signed-bodyless-machine-settings-200-during-intake-saturation')
        rename = {'id': source, 'name': 'Owned intake reservation rename', 'enabled': True}
        status, _ = request(host, 'POST', '/api/v1/sources', rename)
        need(status in (200, 201, 204), 'authenticated-browser-write-starved')
        need(host.rows('SELECT name FROM sources WHERE id=?', (source,))[0]['name'] == rename['name'],
             'authenticated-browser-write-not-persisted')
        checks.append('authenticated-browser-write-real-native-readback-during-saturation')
        a.refusal(request(host, 'POST', '/api/v1/activity/quiescence',
                          {'drainTimeoutMs': 100, 'holdMs': 1000}), 503, 'activity-drain-timeout')
        status, dto = request(host, 'GET', '/api/v1/activity')
        need(status == 200 and dto['activeOperations'] == count and dto['quiescenceState'] == 'open',
             'intake-drain-timeout-accounting-invalid')
        checks.append('pending-intake-counted-in-real-drain-timeout-no-stop-authority')
    finally:
        for sock in sockets:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            finally:
                sock.close()
        try:
            zero(host, checks)
            evidence['socketCleanupVerified'] = True
        except Exception as error:
            evidence['socketCleanupFailure'] = g.support.label(error)
            if sys.exc_info()[0] is None:
                raise


def routes(host, server, name, checks, work, evidence):
    r.login_fixture(host, server, False)
    variant = name.split('/')[1]
    def path(value):
        value = '/api/v1/activity' + value
        return value.upper() if variant == 'uppercase' else value + ('/' if variant == 'trailing-slash' else '')
    identity = None
    try:
        status, dto = request(host, 'GET', path(''))
        need(status == 200 and isinstance(dto, dict), 'behavior-variant-activity-get-invalid')
        a.refusal(request(host, 'DELETE', path('/quiescence/' + str(a.uuid.uuid4()))),
                  404, 'activity-quiescence-not-found')
        status, dto = request(host, 'POST', path('/quiescence'), {'drainTimeoutMs': 100, 'holdMs': 1000})
        identity = dto.get('id') if isinstance(dto, dict) else None
        need(status == 200, 'behavior-variant-begin-self-drains')
        need(isinstance(identity, str), 'behavior-variant-receipt-missing')
        need(a.uuid.UUID(identity).int != 0, 'behavior-variant-receipt-invalid')
        a.snapshot(dto, 'held')
        status, dto = request(host, 'GET', path(''))
        need(status == 200, 'behavior-held-variant-get-not-200')
        a.snapshot(dto, 'held')
        a.refusal(request(host, 'DELETE', path('/quiescence/' + str(a.uuid.uuid4()))),
                  404, 'activity-quiescence-not-found')
        a.refusal(request(host, 'POST', path('/quiescence'), {'drainTimeoutMs': 100, 'holdMs': 1000}), 409, 'activity-quiescence-conflict')
        status, _ = request(host, 'DELETE', path('/quiescence/' + identity))
        need(status == 204, 'behavior-variant-release-not-204')
        identity = None
        checks.append('variant-get-begin-held-get-conflict-delete-' + variant)
        # A genuine authenticated unfinished request is the response/admission
        # barrier; no invented session rows or substitute endpoint responses.
        address = urllib.parse.urlsplit(host.origin)
        cookie_req = urllib.request.Request(host.origin + '/api/v1/sources')
        jars = [h.cookiejar for h in host.opener.handlers if hasattr(h, 'cookiejar')]
        need(len(jars) == 1, 'prereq-genuine-browser-cookiejar-required')
        jars[0].add_cookie_header(cookie_req)
        sock = socket.create_connection((address.hostname, address.port), timeout=2)
        begin_thread = None
        try:
            raw = f"POST /api/v1/sources HTTP/1.1\r\nHost: {address.netloc}\r\nOrigin: {host.origin}\r\nX-DVR-CSRF: {host.token}\r\nCookie: {cookie_req.get_header('Cookie', '')}\r\nContent-Type: application/json\r\nContent-Length: 4096\r\nConnection: close\r\n\r\n{{".encode()
            sock.sendall(raw)
            deadline = time.monotonic() + 2
            while True:
                status, dto = request(host, 'GET', '/api/v1/activity')
                need(status == 200, 'draining-barrier-activity-unavailable')
                if dto['activeOperations'] == 1:
                    break
                need(time.monotonic() < deadline, 'draining-authenticated-body-barrier-missing')
                time.sleep(.01)
            begin_thread, begun = r.launch(lambda: request(host, 'POST', path('/quiescence'),
                {'drainTimeoutMs': 1500, 'holdMs': 1000}, timeout=3))
            begin_thread.start()
            deadline = time.monotonic() + 1
            while True:
                status, dto = request(host, 'GET', path(''))
                need(status == 200, 'variant-draining-get-inaccessible')
                if dto['quiescenceState'] == 'draining':
                    need(dto['activeOperations'] == 1, 'variant-begin-counted-itself')
                    break
                need(time.monotonic() < deadline and not begun.done(), 'variant-draining-not-observed')
                time.sleep(.01)
            a.refusal(request(host, 'POST', path('/quiescence'),
                {'drainTimeoutMs': 100, 'holdMs': 1000}), 409, 'activity-quiescence-conflict')
            a.refusal(request(host, 'DELETE', path('/quiescence/' + str(a.uuid.uuid4()))),
                404, 'activity-quiescence-not-found')
            a.refusal(begun.result(timeout=3), 503, 'activity-drain-timeout')
            checks.append('variant-draining-get-conflict-wrong-release-no-self-count-' + variant)
        finally:
            sock.shutdown(socket.SHUT_RDWR)
            sock.close()
            if begin_thread is not None:
                begin_thread.join(timeout=4)
                need(not begin_thread.is_alive(), 'variant-begin-thread-survived')
            zero(host, checks)
    finally:
        if identity is not None:
            status, _ = request(host, 'DELETE', '/api/v1/activity/quiescence/' + identity)
            need(status == 204, 'behavior-receipt-cleanup-release-not-204')
            checks.append('actual-receipt-cleanup-release-204')


def main():
    result = {'passed': False, 'cases': [], 'cleanupVerified': False}
    try:
        parser = argparse.ArgumentParser()
        parser.add_argument('candidate')
        parser.add_argument('--case', action='append', choices=CASES + ('route-variants',))
        args = parser.parse_args()
        need(os.name == 'nt', 'prereq-windows-real-dpapi-required')
        need(Path(sys.executable).resolve() == (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(), 'prereq-pinned-project-python-required')
        artifact = (g.core.REPO / args.candidate).resolve()
        need(g.core.SCRATCH.is_dir() and artifact.is_relative_to(g.core.SCRATCH.resolve()), 'prereq-private-scratch-candidate-required')
        need(all(p.is_file() for p in (g.core.DOT, artifact / 'Dvr.Host.dll', artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html')), 'prereq-required-artifact-or-tool-missing')
        selected = set(args.case or CASES)
        for name in CASES:
            if name not in selected and not ('route-variants' in selected and name.startswith('route-variants/')):
                continue
            evidence = {}
            callback = routes if name.startswith('route-variants/') else flood
            case = g.run_case(artifact, name, lambda h, s, n, c, w: callback(h, s, n, c, w, evidence))
            case.update(evidence)
            case['passed'] &= evidence.get('socketCleanupVerified', True)
            case['failureKind'] = 'prerequisite' if case.get('failure', '').startswith('prereq-') else ('behavioral-or-native-fixture' if not case['passed'] else None)
            result['cases'].append(case)
        result.update(passed=bool(result['cases']) and all(c['passed'] for c in result['cases']), count=sum(c['count'] for c in result['cases']), cleanupVerified=bool(result['cases']) and all(c['cleanupVerified'] and c.get('socketCleanupVerified', True) for c in result['cases']))
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
