#!/usr/bin/env python3
"""Proposal tracer: existing packaged Host + separately supplied existing UI dist."""
import argparse
import base64
import ctypes
from datetime import datetime, timedelta, timezone
import hashlib
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import mimetypes
import os
from pathlib import Path
import queue
import secrets
import shutil
import ssl
import stat
import subprocess
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
from urllib.parse import unquote, urlsplit

PUBLIC = 'https://iptv.example.test'
TEAM = 'team.cloudflareaccess.com'

class Failure(Exception):
    pass

def need(value, label):
    if not value:
        raise Failure(label)

def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    need(spec is not None and spec.loader is not None, 'helper-import-unavailable')
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module

def safe_entry(path):
    info = path.lstat()
    need(not stat.S_ISLNK(info.st_mode) and not (getattr(info, 'st_file_attributes', 0) & 0x400), 'link-or-reparse-point-refused')
    return info

def safe_tree(path):
    info = safe_entry(path)
    if stat.S_ISDIR(info.st_mode):
        for child in path.iterdir():
            safe_tree(child)

def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()

def manifest(root):
    safe_tree(root)
    entries = []
    for path in sorted(root.rglob('*')):
        if path.is_file():
            entries.append({'path': path.relative_to(root).as_posix(), 'sha256': digest(path)})
    need(bool(entries), 'empty-artifact-directory')
    encoded = json.dumps(entries, sort_keys=True, separators=(',', ':')).encode()
    return {'treeSha256': hashlib.sha256(encoded).hexdigest(), 'files': entries}

class Job:
    """Windows Job: kill owned descendants and verify zero active processes."""
    def __init__(self):
        from ctypes import wintypes as w
        self.k = ctypes.WinDLL('kernel32', use_last_error=True)
        self.k.CreateJobObjectW.argtypes = [ctypes.c_void_p, w.LPCWSTR]
        self.k.CreateJobObjectW.restype = w.HANDLE
        self.k.AssignProcessToJobObject.argtypes = [w.HANDLE, w.HANDLE]
        self.k.AssignProcessToJobObject.restype = w.BOOL
        self.k.TerminateJobObject.argtypes = [w.HANDLE, w.UINT]
        self.k.TerminateJobObject.restype = w.BOOL
        self.k.QueryInformationJobObject.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD, ctypes.c_void_p]
        self.k.QueryInformationJobObject.restype = w.BOOL
        self.k.SetInformationJobObject.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD]
        self.k.SetInformationJobObject.restype = w.BOOL
        self.k.CloseHandle.argtypes = [w.HANDLE]
        self.k.CloseHandle.restype = w.BOOL
        self.handle = self.k.CreateJobObjectW(None, None)
        need(bool(self.handle), 'job-create-failed')
        # Native alignment is required: SIZE_T and ULONG_PTR follow pointer size.
        class BasicLimits(ctypes.Structure):
            _fields_ = [('PerProcessUserTimeLimit', ctypes.c_longlong),
                        ('PerJobUserTimeLimit', ctypes.c_longlong),
                        ('LimitFlags', w.DWORD),
                        ('MinimumWorkingSetSize', ctypes.c_size_t),
                        ('MaximumWorkingSetSize', ctypes.c_size_t),
                        ('ActiveProcessLimit', w.DWORD),
                        ('Affinity', ctypes.c_size_t),
                        ('PriorityClass', w.DWORD),
                        ('SchedulingClass', w.DWORD)]
        class IoCounters(ctypes.Structure):
            _fields_ = [(name, ctypes.c_ulonglong) for name in
                        ('ReadOperationCount', 'WriteOperationCount', 'OtherOperationCount',
                         'ReadTransferCount', 'WriteTransferCount', 'OtherTransferCount')]
        class ExtendedLimits(ctypes.Structure):
            _fields_ = [('BasicLimitInformation', BasicLimits),
                        ('IoInfo', IoCounters),
                        ('ProcessMemoryLimit', ctypes.c_size_t),
                        ('JobMemoryLimit', ctypes.c_size_t),
                        ('PeakProcessMemoryUsed', ctypes.c_size_t),
                        ('PeakJobMemoryUsed', ctypes.c_size_t)]
        limits = ExtendedLimits()
        limits.BasicLimitInformation.LimitFlags = 0x00002000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if not self.k.SetInformationJobObject(self.handle, 9, ctypes.byref(limits), ctypes.sizeof(limits)):
            self.k.CloseHandle(self.handle)
            self.handle = None
            raise Failure('job-kill-on-close-configuration-failed')

    def assign(self, process):
        need(bool(self.k.AssignProcessToJobObject(self.handle, int(process._handle))), 'job-assignment-failed')

    def stop(self):
        need(bool(self.k.TerminateJobObject(self.handle, 1)), 'job-termination-failed')
        # JOBOBJECT_BASIC_ACCOUNTING_INFORMATION: four LARGE_INTEGERs,
        # TotalPageFaultCount, TotalProcesses, ActiveProcesses, terminated count.
        buffer = ctypes.create_string_buffer(48)
        until = time.monotonic() + 10
        while True:
            need(bool(self.k.QueryInformationJobObject(self.handle, 1, buffer, len(buffer), None)), 'job-query-failed')
            active = ctypes.c_uint32.from_buffer(buffer, 40).value
            if active == 0:
                break
            need(time.monotonic() < until, 'job-descendants-survived')
            time.sleep(.05)
        need(bool(self.k.CloseHandle(self.handle)), 'job-close-failed')
        self.handle = None

class Server(ThreadingHTTPServer):
    # Failed cleanup must not leave Python waiting for non-daemon threads.
    daemon_threads = True
    block_on_close = False
    allow_reuse_address = False

    def __init__(self, address, handler, *, tls_context=None):
        self.tls_context = tls_context
        self.active_requests = set()
        self.active_lock = threading.Lock()
        super().__init__(address, handler)

    def get_request(self):
        connection, address = super().get_request()
        try:
            connection.settimeout(5)
            if self.tls_context is not None:
                connection = self.tls_context.wrap_socket(connection, server_side=True)
            return connection, address
        except BaseException:
            connection.close()
            raise

    def process_request(self, request, address):
        with self.active_lock:
            self.active_requests.add(request)
        try:
            super().process_request(request, address)
        except BaseException:
            with self.active_lock:
                self.active_requests.discard(request)
            raise

    def process_request_thread(self, request, address):
        try:
            super().process_request_thread(request, address)
        finally:
            with self.active_lock:
                self.active_requests.discard(request)

    def stop(self):
        self.shutdown()
        self.server_close()
        until = time.monotonic() + 6
        while True:
            with self.active_lock:
                if not self.active_requests:
                    return
            need(time.monotonic() < until, 'request-thread-survived')
            time.sleep(.05)


def bounded_cleanup(action, timeout):
    errors = []
    def run():
        try:
            action()
        except BaseException:
            errors.append(True)
    worker = threading.Thread(target=run, daemon=True)
    worker.start()
    worker.join(timeout=timeout)
    need(not worker.is_alive() and not errors, 'cleanup-failed-or-timed-out')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--delay-logout', action='store_true')
    for name in ('repo', 'backend', 'ui-dist', 'scratch', 'evidence', 'node', 'playwright-module', 'chromium'):
        parser.add_argument('--' + name, required=True, type=Path)
    args = parser.parse_args()
    result = {'protocol': 'access-real/1', 'passed': False, 'executed': True, 'cleanupVerified': False}
    root = host = job = child = None
    servers, workers = [], []
    evidence = None
    cleanup_errors = []
    try:
        need(os.name == 'nt', 'windows-dpapi-and-job-required')
        import jwt
        from cryptography import x509
        from cryptography.hazmat.primitives import hashes, serialization
        from cryptography.hazmat.primitives.asymmetric import rsa
        from cryptography.x509.oid import NameOID
        repo, backend, ui, scratch, node, playwright, chromium = [p.resolve(strict=True) for p in (args.repo, args.backend, args.ui_dist, args.scratch, args.node, args.playwright_module, args.chromium)]
        need(all(p.is_dir() for p in (repo, backend, ui, scratch)), 'explicit-directory-required')
        need(all(p.is_file() for p in (node, chromium)), 'explicit-executable-missing')
        need(playwright.is_file() or (playwright.is_dir() and (playwright / 'package.json').is_file()), 'explicit-playwright-module-missing')
        for p in (backend / 'Dvr.Host.dll', backend / 'Dvr.Host.runtimeconfig.json', ui / 'index.html', repo / 'tests/access-sso-http.py', Path(__file__).with_name('access-sso-real-browser.mjs')):
            need(p.is_file(), 'required-input-missing')
        # Check only the shared directory itself; unrelated scratch is not owned.
        need(stat.S_ISDIR(safe_entry(args.scratch.absolute()).st_mode), 'scratch-directory-required')
        need(stat.S_ISDIR(safe_entry(scratch).st_mode), 'scratch-directory-required')
        need(not any(scratch.is_relative_to(p) for p in (repo, backend, ui)), 'scratch-overlaps-input')
        # No implicit artifact discovery or artifact substitution.
        candidate_evidence = args.evidence.absolute()
        candidate_parent = candidate_evidence.parent.resolve(strict=True)
        candidate_evidence = candidate_parent / candidate_evidence.name
        need(candidate_parent.is_relative_to(scratch) and not os.path.lexists(candidate_evidence), 'new-scratch-evidence-path-required')
        need(candidate_evidence.name not in ('', '.', '..') and not any(candidate_evidence.is_relative_to(p) for p in (repo, backend, ui)), 'evidence-overlaps-input')
        evidence = candidate_evidence
        result['backendArtifact'] = manifest(backend)
        result['uiArtifact'] = manifest(ui)
        helper = load('owned_access_http_fixture', repo / 'tests/access-sso-http.py')
        dotnet = helper.find_dotnet(backend)
        need(dotnet.is_file() and dotnet.parent != Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'dotnet', 'private-dotnet-required')
        root = Path(tempfile.mkdtemp(prefix='access-real-', dir=scratch)).resolve(strict=True)
        need(root.parent == scratch, 'temporary-root-escaped')
        job = Job()
        # Fixture uses the original helper file and exact existing signatures.
        # Assign its Popen before start() performs readiness requests. Host runs
        # only a fresh empty state, with no providers/media/storage approval.
        def owned_popen(*values, **options):
            process = subprocess.Popen(*values, **options)
            try:
                job.assign(process)
            except Exception:
                process.terminate()
                process.wait(timeout=10)
                raise
            return process
        helper.subprocess = SimpleNamespace(Popen=owned_popen, DEVNULL=subprocess.DEVNULL, STDOUT=subprocess.STDOUT, CREATE_NO_WINDOW=subprocess.CREATE_NO_WINDOW, TimeoutExpired=subprocess.TimeoutExpired)
        signing = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        numbers = signing.public_key().public_numbers()
        def integer(value):
            return base64.urlsafe_b64encode(value.to_bytes((value.bit_length() + 7) // 8, 'big')).rstrip(b'=').decode()
        kid = secrets.token_hex(12)
        jwks = json.dumps({'keys': [{'kty': 'RSA', 'alg': 'RS256', 'use': 'sig', 'kid': kid, 'n': integer(numbers.n), 'e': integer(numbers.e)}]}).encode()
        jwks_hits = []
        class Keys(BaseHTTPRequestHandler):
            def do_GET(self):
                allowed = self.path == '/certs'
                if allowed:
                    jwks_hits.append(200)
                self.send_response(200 if allowed else 404)
                self.send_header('Content-Length', str(len(jwks) if allowed else 0))
                self.send_header('Content-Type', 'application/json')
                self.end_headers()
                if allowed:
                    self.wfile.write(jwks)
            def log_message(self, *_):
                pass
        def start(server):
            servers.append(server)
            worker = threading.Thread(target=server.serve_forever, kwargs={'poll_interval': .1}, daemon=True)
            workers.append(worker)
            worker.start()
        keys = Server(('127.0.0.1', 0), Keys)
        start(keys)
        username = 'sso-' + secrets.token_hex(8) + '@example.test'
        password = secrets.token_urlsafe(36)
        audience = secrets.token_hex(32)
        host = helper.Fixture(backend, dotnet, root / 'host', {
            'Dvr__AccessTeamDomain': TEAM, 'Dvr__AccessAudience': audience,
            'Dvr__AccessEmail': username,
            'Dvr__AccessCertsUrl': 'http://127.0.0.1:%d/certs' % keys.server_port,
            'DVR_ALLOW_SYNTHETIC_LOOPBACK': 'true'})
        host.start()
        capability_path = host.state / 'setup-capability.txt'
        safe_tree(capability_path)
        need(capability_path.resolve(strict=True).is_relative_to(root), 'setup-capability-escaped')
        capability = capability_path.read_text(encoding='utf-8-sig').strip()
        try:
            document = json.loads(capability)
        except ValueError:
            document = None
        if isinstance(document, str):
            capability = document
        elif isinstance(document, dict):
            capability = document.get('bootstrapCapability', document.get('capability'))
        need(isinstance(capability, str) and bool(capability), 'setup-capability-invalid')
        response = host.request('POST', '/setup', host.headers(), {'username': username, 'password': password, 'bootstrapCapability': capability})
        need(response[0] == 201, 'real-setup-failed')
        capability = None
        users = host.rows('SELECT id FROM users WHERE username=?', (username,))
        need(len(users) == 1, 'real-setup-actor-missing')
        actor = users[0][0]
        need(host.rows('SELECT COUNT(*) FROM sessions') == [(0,)], 'setup-created-unexpected-session')
        now = int(time.time())
        assertion = jwt.encode({'iss': 'https://' + TEAM, 'aud': [audience], 'email': username.upper(), 'sub': secrets.token_hex(16), 'iat': now - 10, 'nbf': now - 10, 'exp': now + 600}, signing, algorithm='RS256', headers={'kid': kid})
        tlskey = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, 'localhost')])
        stamp = datetime.now(timezone.utc)
        certificate = (x509.CertificateBuilder().subject_name(subject).issuer_name(subject).public_key(tlskey.public_key()).serial_number(x509.random_serial_number()).not_valid_before(stamp - timedelta(minutes=1)).not_valid_after(stamp + timedelta(hours=1)).add_extension(x509.SubjectAlternativeName([x509.DNSName('localhost')]), critical=False).sign(tlskey, hashes.SHA256()))
        certfile, keyfile = root / 'tls.pem', root / 'tls.key'
        certfile.write_bytes(certificate.public_bytes(serialization.Encoding.PEM))
        keyfile.write_bytes(tlskey.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        trace = []
        delayed = threading.Event()
        release_delayed = threading.Event()
        exchange_lock = threading.Lock()
        exchange_count = 0
        origin = None
        class Proxy(BaseHTTPRequestHandler):
            protocol_version = 'HTTP/1.0'
            def log_message(self, *_):
                pass
            def reply(self, status, body=b'', headers=()):
                self.send_response(status)
                for name, value in headers:
                    if name.lower() not in {'connection', 'transfer-encoding', 'content-length', 'server', 'date'}:
                        self.send_header(name, value)
                self.send_header('Content-Length', str(len(body)))
                self.send_header('Connection', 'close')
                self.end_headers()
                if self.command != 'HEAD':
                    self.wfile.write(body)
            def dispatch(self):
                nonlocal exchange_count
                status = 500
                label = 'rejected'
                try:
                    need(self.headers.get_all('Host') == [origin.removeprefix('https://')], 'fixture-host-rejected')
                    target = urlsplit(self.path)
                    need(not target.scheme and not target.netloc and not target.fragment and self.path.startswith('/'), 'request-target-rejected')
                    mutation = self.command not in ('GET', 'HEAD')
                    origins = self.headers.get_all('Origin', [])
                    need(not mutation or origins == [origin], 'fixture-origin-rejected')
                    need(not self.headers.get('Transfer-Encoding'), 'transfer-encoding-rejected')
                    lengths = self.headers.get_all('Content-Length', [])
                    need(len(lengths) <= 1, 'duplicate-length-rejected')
                    length = int(lengths[0]) if lengths else 0
                    need(0 <= length <= 262144, 'request-body-limit')
                    body = self.rfile.read(length) if length else None
                    need(body is None or len(body) == length, 'short-request-body')
                    if args.delay_logout and target.path == '/fixture/delay-status' and self.command == 'GET':
                        self.reply(200, json.dumps({'held': delayed.is_set()}).encode(), [('Content-Type', 'application/json')])
                        return
                    if args.delay_logout and target.path == '/fixture/delay-release' and self.command == 'POST':
                        release_delayed.set()
                        self.reply(204)
                        return
                    if target.path.startswith('/api/'):
                        label = 'api'
                        allowed_mutation = (self.command, target.path) in {('POST', '/api/v1/session/access'), ('POST', '/api/v1/session'), ('DELETE', '/api/v1/session')}
                        need(not mutation or allowed_mutation, 'unapproved-browser-mutation')
                        values = {}
                        banned = {'host', 'origin', 'forwarded', 'cf-access-jwt-assertion', 'connection', 'proxy-authorization', 'proxy-connection', 'transfer-encoding', 'content-length', 'upgrade', 'te', 'trailer'}
                        for name, value in self.headers.items():
                            lower = name.lower()
                            if lower not in banned and not lower.startswith(('x-forwarded-', 'cf-access-')):
                                need(lower not in {k.lower() for k in values}, 'duplicate-request-header')
                                values[name] = value
                        values.update({'Host': 'iptv.example.test', 'X-Forwarded-Proto': 'https', 'Connection': 'close'})
                        if origins:
                            need(origins == [origin], 'fixture-origin-rejected')
                            values['Origin'] = PUBLIC
                        if self.command == 'POST' and target.path == '/api/v1/session/access':
                            values['Cf-Access-Jwt-Assertion'] = assertion
                        connection = http.client.HTTPConnection('127.0.0.1', host.port, timeout=5)
                        try:
                            connection.request(self.command, self.path, body, values)
                            upstream = connection.getresponse()
                            data = upstream.read(2097153)
                            need(len(data) <= 2097152, 'api-response-limit')
                            status = upstream.status
                            if args.delay_logout and self.command == 'POST' and target.path == '/api/v1/session/access':
                                with exchange_lock:
                                    exchange_count += 1
                                    hold = exchange_count == 1
                                if hold:
                                    delayed.set()
                                    need(release_delayed.wait(25), 'delayed-exchange-release-timeout')
                            self.reply(status, data, upstream.getheaders())
                        finally:
                            connection.close()
                    else:
                        label = 'ui'
                        need(self.command in ('GET', 'HEAD') and not target.query, 'static-request-rejected')
                        decoded = unquote(target.path, errors='strict')
                        need('\\' not in decoded and '\x00' not in decoded, 'static-path-rejected')
                        file = (ui / decoded.lstrip('/')).resolve()
                        need(file.is_relative_to(ui), 'static-path-escaped')
                        if not file.is_file():
                            need(not Path(decoded).suffix, 'static-file-missing')
                            file = ui / 'index.html'
                        need(file.stat().st_size <= 16777216, 'static-response-limit')
                        data = file.read_bytes()
                        status = 200
                        mime = {'.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html', '.svg': 'image/svg+xml'}.get(file.suffix, mimetypes.guess_type(str(file))[0] or 'application/octet-stream')
                        self.reply(status, data, [('Content-Type', mime), ('Cache-Control', 'no-store'), ('X-Content-Type-Options', 'nosniff')])
                except Exception:
                    status = 403
                    try:
                        self.reply(status)
                    except OSError:
                        pass
                finally:
                    # No URL query, cookies, JWT, headers, bodies or exception text.
                    trace.append({'kind': label, 'method': self.command, 'path': target.path if label == 'api' else '[ui]', 'status': status})
            do_GET = do_HEAD = do_POST = do_DELETE = do_PATCH = do_PUT = do_OPTIONS = dispatch
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.minimum_version = ssl.TLSVersion.TLSv1_2
        tls.load_cert_chain(certfile, keyfile)
        proxy = Server(('127.0.0.1', 0), Proxy, tls_context=tls)
        origin = 'https://localhost:%d' % proxy.server_port
        start(proxy)
        env = {k: v for k, v in os.environ.items() if k.lower() not in {'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'node_options', 'node_path', 'sslkeylogfile'} and not k.lower().startswith(('playwright_', 'pw_'))}
        env.update({'TEMP': str(root), 'TMP': str(root), 'TMPDIR': str(root)})
        child = subprocess.Popen([str(node), str(Path(__file__).with_name('access-sso-real-browser.mjs'))], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding='utf-8', env=env, cwd=root, creationflags=subprocess.CREATE_NO_WINDOW)
        # Child cannot launch Chromium until the following input is delivered.
        job.assign(child)
        messages = queue.Queue()
        def read_child():
            try:
                line = child.stdout.readline(65537)
                messages.put(json.loads(line) if len(line) <= 65536 else None)
            except Exception:
                messages.put(None)
        reader = threading.Thread(target=read_child, daemon=True)
        reader.start()
        child.stdin.write(json.dumps({'origin': origin, 'actor': actor, 'playwright': str(playwright), 'chromium': str(chromium), 'delayLogout': args.delay_logout}) + '\n')
        child.stdin.flush()
        browser = messages.get(timeout=90)
        need(isinstance(browser, dict) and browser.get('protocol') == 'access-real-browser/1', 'browser-result-invalid')
        result['browser'] = browser
        # Preserve sanitized ingress evidence even when browser acceptance fails.
        result['proxyTrace'] = list(trace)
        need(browser.get('passed') is True and browser.get('browserClosed') is True, 'browser-acceptance-failed')
        # Read-only DB corroboration: exactly two actual SSO sessions, one revoked.
        sessions = host.rows('SELECT user_id,revoked_ms FROM sessions')
        expected_sessions = 3 if args.delay_logout else 2
        need(len(sessions) == expected_sessions and all(row[0] == actor for row in sessions) and sum(row[1] is not None for row in sessions) == 1, 'real-session-database-contract')
        result['databaseCorroboration'] = {'sessionCount': len(sessions), 'allActorsMatch': True, 'revokedCount': 1}
        need(bool(jwks_hits), 'loopback-jwks-not-requested')
        result['jwksRequests'] = len(jwks_hits)
        result['proxyTrace'] = trace
        exchanges = [x for x in trace if x['method'] == 'POST' and x['path'] == '/api/v1/session/access']
        need(len(exchanges) == expected_sessions and all(x['status'] == 200 for x in exchanges), 'proxy-exchange-count-mismatch')
        need(result['backendArtifact'] == manifest(backend) and result['uiArtifact'] == manifest(ui), 'input-artifacts-changed')
        result['passed'] = True
    except Failure as error:
        result['failure'] = str(error)
    except Exception:
        result['failure'] = 'runtime-prerequisite-or-timeout-failure'
    finally:
        # Stop ingress first, then kill the owned process tree, then release Host
        # handles and remove only the allocated disposable tree.
        for server in reversed(servers):
            try:
                bounded_cleanup(server.stop, 13)
            except Exception:
                cleanup_errors.append('server-cleanup-failed')
        for worker in workers:
            worker.join(timeout=1)
            if worker.is_alive():
                cleanup_errors.append('server-thread-survived')
        if job is not None:
            try:
                job.stop()
            except Exception:
                cleanup_errors.append('job-cleanup-unverified')
        if child is not None:
            try:
                if child.poll() is None:
                    child.terminate()
                child.wait(timeout=10)
                if 'reader' in locals():
                    reader.join(timeout=5)
                    need(not reader.is_alive(), 'reader-survived')
                for stream in (child.stdin, child.stdout):
                    if stream:
                        bounded_cleanup(stream.close, 2)
            except Exception:
                cleanup_errors.append('node-cleanup-unverified')
        if host is not None:
            try:
                bounded_cleanup(host.close, 12)
            except Exception:
                cleanup_errors.append('host-cleanup-unverified')
        if root is not None and not cleanup_errors:
            try:
                need(root.parent == scratch and root.name.startswith('access-real-'), 'cleanup-ownership-failed')
                safe_tree(root)
                shutil.rmtree(root)
                need(not root.exists(), 'temporary-root-survived')
                result['cleanupVerified'] = True
            except Exception:
                cleanup_errors.append('root-cleanup-unverified')
        if cleanup_errors:
            result['cleanupFailures'] = cleanup_errors
        result['passed'] = result['passed'] and result['cleanupVerified'] and not cleanup_errors
    output = json.dumps(result, indent=2, sort_keys=True)
    if evidence is not None:
        try:
            with evidence.open('x', encoding='utf-8') as stream:
                stream.write(output + '\n')
        except Exception:
            result['passed'] = False
            result['evidenceFailure'] = 'evidence-write-failed'
    print(json.dumps(result, sort_keys=True))
    return 0 if result['passed'] else 1

if __name__ == '__main__':
    sys.exit(main())
