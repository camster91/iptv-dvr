"""Private native F3 coverage of actual owned media-byte transport.

Synthetic future jobs/growing recordings; genuine DPAPI/ACL Host, browser login
and playback leases. No video decode, provider streaming, or retention invocation.
Media census does not authorize stop; no retention safety inference is made.
"""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import socket
import struct
import sys
import time
import urllib.parse
import urllib.request
import uuid

SPEC = importlib.util.spec_from_file_location(
    'activity_media_races', Path(__file__).with_name('activity-quiescence-races-http.py'))
assert SPEC is not None and SPEC.loader is not None
r = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(r)
a, g, need = r.a, r.g, r.need
CASES = ('slow-expiry-abort', 'slow-release-complete')
SIZE = 32 * 1024 * 1024
CHUNK = bytes(range(256)) * 256
PREFIX_HASH = hashlib.sha256(CHUNK).digest()


def exclusive(path):
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    create = kernel.CreateFileW
    create.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                       ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD,
                       wintypes.HANDLE)
    create.restype = wintypes.HANDLE
    close = kernel.CloseHandle
    close.argtypes, close.restype = (wintypes.HANDLE,), wintypes.BOOL
    handle = create(str(path), 0x80000000, 0, None, 3, 0x80, None)
    if handle == ctypes.c_void_p(-1).value:
        return ctypes.get_last_error()
    need(bool(close(handle)), 'media-exclusive-handle-close-failed')
    return 0


def unchanged(path):
    need(path.stat().st_size == SIZE, 'media-file-size-changed')
    with path.open('rb') as stream:
        need(hashlib.sha256(stream.read(len(CHUNK))).digest() == PREFIX_HASH,
             'media-prefix-hash-changed')


def poll(host, predicate, timeout=5):
    deadline = time.monotonic() + timeout
    while True:
        status, dto = a.request(host, 'GET', '/activity')
        need(status == 200 and isinstance(dto, dict), 'media-activity-invalid')
        need(dto.get('canStop') is False
             and dto.get('stopAuthorization') == 'unavailable'
             and dto.get('futureScheduledJobs') == 1,
             'media-stop-authority-or-future-job-invalid')
        need(type(dto.get('activeOperations')) is int
             and dto['activeOperations'] >= 0, 'media-operation-count-invalid')
        if predicate(dto):
            return dto
        need(time.monotonic() < deadline, 'media-activity-barrier-timeout')
        time.sleep(.01)


def seed(host):
    rid, jid, sid = (uuid.uuid4().hex for _ in range(3))
    now = int(time.time() * 1000)
    r.insert_fixture_row(host, 'jobs', {
        'id': jid, 'recording_id': rid, 'programme_id': None,
        'channel_id': 'synthetic-unresolved-channel', 'title': 'Owned F3 media',
        'state': 'scheduled', 'start_ms': now + 86400000,
        'end_ms': now + 86460000, 'created_ms': now,
        'pre_padding_seconds': 0, 'post_padding_seconds': 0, 'version': 1})
    r.insert_fixture_row(host, 'recordings', {
        'id': rid, 'job_id': jid, 'title': 'Owned F3 media',
        'status': 'growing', 'capture_phase': 'scheduled',
        'deletion_state': 'none', 'has_media': 1, 'created_ms': now,
        'started_ms': None, 'finished_ms': None, 'keep_flag': 0,
        'gap_count': 0, 'coverage_uncertain': 0, 'version': 1})
    return rid, sid, now


def segment(host, rid, sid, relative, now):
    # Read the real schema; reject unsupported required columns, never fabricate
    # a default for an unknown column or alter the product schema.
    values = {'id': sid, 'recording_id': rid, 'relative_path': relative,
              'epoch': 0, 'ordinal': 0, 'duration_seconds': 1.0,
              'byte_length': SIZE, 'byte_count': SIZE, 'size_bytes': SIZE,
              'sealed_ms': now, 'created_ms': now, 'start_ms': now, 'end_ms': now + 1000}
    schema = host.rows('PRAGMA table_info(recording_segments)')
    names = {row['name'] for row in schema}
    need({'id', 'recording_id', 'relative_path', 'epoch', 'ordinal',
          'duration_seconds'} <= names, 'media-segment-schema-invalid')
    required = {row['name'] for row in schema
                if row['notnull'] and row['dflt_value'] is None}
    need(required <= values.keys(), 'media-required-segment-column-unsupported')
    columns = [name for name in values if name in names]
    sql = ('INSERT INTO recording_segments(' + ','.join(columns) + ') VALUES('
           + ','.join('?' for _ in columns) + ')')
    need(g.execute(host, sql, tuple(values[name] for name in columns)) == 1,
         'media-segment-insert-invalid')
    rows = host.rows('SELECT relative_path FROM recording_segments WHERE id=?',
                     (sid,))
    need(len(rows) == 1 and rows[0]['relative_path'] == relative,
         'media-exact-relative-path-not-persisted')


def start_response(host, path, owned):
    origin = urllib.parse.urlsplit(host.origin)
    need(origin.scheme == 'http' and origin.hostname == '127.0.0.1'
         and origin.port is not None, 'media-owned-loopback-origin-required')
    opener = r.authenticated_opener(host)
    req = urllib.request.Request(host.origin + path)
    jars = [handler.cookiejar for handler in opener.handlers
            if hasattr(handler, 'cookiejar')]
    need(len(jars) == 1, 'media-cookiejar-not-unique')
    jars[0].add_cookie_header(req)
    cookie = req.get_header('Cookie')
    need(isinstance(cookie, str) and bool(cookie), 'media-session-cookie-missing')
    client = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    owned.append(client)
    client.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4096)
    client.settimeout(5)
    client.connect((origin.hostname, origin.port))
    wire = (f'GET {path} HTTP/1.1\r\nHost: {origin.netloc}\r\n'
            f'Cookie: {cookie}\r\nRange: bytes=0-{SIZE - 1}\r\n'
            'Connection: close\r\n\r\n').encode('ascii')
    client.sendall(wire)
    cookie = wire = None
    data = bytearray()
    deadline = time.monotonic() + 5
    while b'\r\n\r\n' not in data:
        need(time.monotonic() < deadline and len(data) <= 65536,
             'media-header-bound-exceeded')
        part = client.recv(4096)
        need(bool(part), 'media-eof-before-headers')
        data.extend(part)
    raw, body = bytes(data).split(b'\r\n\r\n', 1)
    need(len(raw) <= 65536, 'media-headers-too-large')
    lines = raw.decode('iso-8859-1').split('\r\n')
    need(lines[0].split(' ', 2)[:2] == ['HTTP/1.1', '206'],
         'media-range-status-not-206')
    headers = {}
    for line in lines[1:]:
        name, value = line.split(':', 1)
        name = name.lower()
        need(name not in headers, 'media-duplicate-response-header')
        headers[name] = value.strip()
    need(headers.get('content-range') == f'bytes 0-{SIZE - 1}/{SIZE}'
         and headers.get('content-length') == str(SIZE)
         and 'transfer-encoding' not in headers, 'media-range-headers-invalid')
    if not body:
        body = client.recv(1)
    need(bool(body) and body == CHUNK[:len(body)], 'media-first-bytes-invalid')
    return client, len(body)


def consume(client, count):
    # Increase the receive window only when intentionally completing transport.
    client.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024 * 1024)
    deadline = time.monotonic() + 4
    while count < SIZE:
        remaining = deadline - time.monotonic()
        need(remaining > 0, 'media-body-total-deadline')
        client.settimeout(min(2, remaining))
        part = client.recv(min(65536, SIZE - count))
        need(bool(part), 'media-body-premature-eof')
        offset = count % 256
        expected = (CHUNK + CHUNK)[offset:offset + len(part)]
        need(part == expected, 'media-sentinel-body-mismatch')
        count += len(part)
    client.settimeout(max(.001, deadline - time.monotonic()))
    need(client.recv(1) == b'' and count == SIZE, 'media-body-length-or-eof-invalid')


def qualify(host, server, case, checks, work):
    host.env['Dvr__PlaybackLeaseSeconds'] = '6'
    host.env['Dvr__PlaybackRenewSeconds'] = '2'
    _, source, _, _, _ = r.login_fixture(host, server, False)
    a.read_activity(host, 'open')
    baseline = host.rows('SELECT * FROM sources WHERE id=?', (source,))
    rid, sid, now = seed(host)
    directory = host.media / ('owned-f3-' + uuid.uuid4().hex)
    path = directory / 'sentinel.ts'
    owned, thread, future, hold = [], None, None, None
    try:
        directory.mkdir(parents=True)
        with path.open('xb') as stream:
            for _ in range(SIZE // len(CHUNK)):
                need(stream.write(CHUNK) == len(CHUNK), 'media-sentinel-write-short')
        unchanged(path)
        segment(host, rid, sid, path.relative_to(host.media).as_posix(), now)
        status, dto = a.request(host, 'POST',
            '/recordings/' + rid + '/playback-sessions', {})
        need(status == 201 and isinstance(dto, dict)
             and dto.get('recordingId') == rid and dto.get('leaseSeconds') == 6
             and isinstance(dto.get('id'), str), 'media-genuine-lease-invalid')
        lease = dto['id']
        route = '/playback-sessions/' + lease + '/segments/' + sid
        client, count = start_response(host, '/api/v1' + route, owned)
        poll(host, lambda d: d.get('quiescenceState') == 'open'
             and d.get('browserPlaybackLeases') == 1 and d['activeOperations'] >= 1)
        need(exclusive(path) == 32, 'media-pending-file-not-sharing-violation-32')
        unchanged(path)
        checks.append('genuine-login-lease-206-owned-32mib-pending-operation-file-sharing-32')
        opener = r.authenticated_opener(host)
        if case == 'slow-expiry-abort':
            a.refusal(a.request(host, 'POST', '/activity/quiescence',
                {'drainTimeoutMs': 200, 'holdMs': 1000}, opener=opener),
                503, 'activity-drain-timeout')
            poll(host, lambda d: d.get('quiescenceState') == 'open'
                 and d['activeOperations'] >= 1)
            checks.append('actual-slow-response-drain-timeout-503-reopens-with-operation')
            poll(host, lambda d: d.get('browserPlaybackLeases') == 0
                 and d.get('quiescenceState') == 'open'
                 and d['activeOperations'] >= 1, timeout=8)
            status, dto = a.request(host, 'GET', route)
            need(status == 410 and isinstance(dto, dict)
                 and dto.get('code') == 'playback-lease-expired',
                 'media-fresh-expired-get-not-410')
            need(exclusive(path) == 32, 'media-expired-pending-file-not-shared')
            unchanged(path)
            checks.append('real-six-second-expiry-zero-leases-operation-pending-fresh-get-410')
            client.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER,
                              struct.pack('HH', 1, 0))
            client.close()
        else:
            status, _ = a.request(host, 'DELETE', '/playback-sessions/' + lease)
            need(status == 204, 'media-browser-release-not-204')
            poll(host, lambda d: d.get('browserPlaybackLeases') == 0
                 and d['activeOperations'] >= 1)
            thread, future = r.launch(lambda: a.request(host, 'POST',
                '/activity/quiescence', {'drainTimeoutMs': 5000, 'holdMs': 1000},
                opener=opener))
            work.update(thread=thread, future=future)
            thread.start()
            poll(host, lambda d: d.get('quiescenceState') == 'draining'
                 and d['activeOperations'] >= 1 and not future.done(), timeout=2)
            checks.append('genuine-delete-zero-leases-draining-actual-response-pending')
            consume(client, count)
            status, dto = future.result(timeout=6)
            need(status == 200 and isinstance(dto, dict)
                 and isinstance(dto.get('id'), str), 'media-completion-begin-invalid')
            hold = dto['id']
            need(uuid.UUID(hold).int != 0, 'media-hold-id-invalid')
            thread.join(timeout=1)
            need(not thread.is_alive(), 'media-begin-thread-survived')
            r.activity(host, 'held', 0, 1)
            status, _ = a.request(host, 'DELETE', '/activity/quiescence/' + hold)
            need(status == 204, 'media-exact-hold-release-not-204')
            hold = None
            checks.append('full-sentinel-range-eof-drain-200-held-zero-operation-release-204')
        poll(host, lambda d: d.get('quiescenceState') == 'open'
             and d['activeOperations'] == 0 and d.get('browserPlaybackLeases') == 0)
        need(exclusive(path) == 0, 'media-exact-file-exclusive-after-transport-failed')
        unchanged(path)
        need(host.rows('SELECT * FROM sources WHERE id=?', (source,)) == baseline
             and server.counts() == g.ZERO, 'media-source-or-provider-network-changed')
        checks.append('exact-file-exclusive-after-transport-no-stop-authority-no-retention-inference')
    finally:
        for client in owned:
            client.close()
        if thread is not None:
            thread.join(timeout=7)
            if future.done() and future.exception() is None:
                status, dto = future.result()
                if status == 200 and isinstance(dto, dict):
                    hold = dto.get('id')
        if hold is not None:
            status, _ = a.request(host, 'DELETE', '/activity/quiescence/' + hold)
            need(status in (204, 404), 'media-cleanup-hold-release-failed')
        need(thread is None or not thread.is_alive(), 'media-cleanup-thread-survived')
        poll(host, lambda d: d['activeOperations'] == 0, timeout=8)
        if path.exists():
            deadline = time.monotonic() + 5
            while exclusive(path) != 0:
                need(time.monotonic() < deadline, 'media-cleanup-file-still-shared')
                time.sleep(.025)
            path.unlink()
        if directory.exists():
            directory.rmdir()
        need(not path.exists() and not directory.exists(), 'media-owned-file-cleanup-failed')
    checks.append('owned-socket-thread-operation-and-exact-file-cleanup-verified')


def diagnostic_qualify(*args):
    try:
        return qualify(*args)
    except Exception as error:
        import traceback
        print(json.dumps({'diagnosticType': type(error).__name__, 'frames': [
            {'file': Path(f.filename).name, 'line': f.lineno, 'function': f.name}
            for f in traceback.extract_tb(error.__traceback__)]}), flush=True)
        raise


def main():
    result = {'passed': False, 'scope': 'private-native-f3-media-lifetime-coverage',
              'cases': [], 'count': 0, 'cleanupVerified': False}
    try:
        need(os.name == 'nt', 'windows-real-dpapi-required')
        need(Path(sys.executable).resolve() ==
             (g.core.REPO / '.tools/dvr-mcp-runtime/Scripts/python.exe').resolve(),
             'pinned-project-python-required')
        need(len(sys.argv) == 2, 'candidate-argument-required')
        artifact = (g.core.REPO / sys.argv[1]).resolve()
        need(g.core.SCRATCH.is_dir(), 'private-scratch-missing')
        need(artifact.is_relative_to(g.core.SCRATCH.resolve()), 'candidate-not-private-scratch')
        for path in (g.core.DOT, artifact / 'Dvr.Host.dll',
                     artifact / 'Dvr.Host.runtimeconfig.json', artifact / 'wwwroot/index.html'):
            need(path.is_file(), 'required-artifact-or-tool-missing')
        for case in CASES:
            result['cases'].append(g.run_case(artifact, case, diagnostic_qualify))
        result['count'] = sum(case['count'] for case in result['cases'])
        result['cleanupVerified'] = all(case['cleanupVerified'] for case in result['cases'])
        result['passed'] = len(result['cases']) == len(CASES) and all(
            case['passed'] for case in result['cases'])
    except Exception as error:
        result['failure'] = g.support.label(error)
    print(json.dumps(result, allow_nan=False))
    return 0 if result['passed'] else 1


if __name__ == '__main__':
    sys.exit(main())
